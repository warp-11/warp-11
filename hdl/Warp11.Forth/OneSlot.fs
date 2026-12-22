/// **A Forth core with one thread in it at a time** (`notes/ONE_SLOT_CORE.md`).
///
/// The thread that is running has its state in registers: where it is in
/// the program, the top of its data stack and its two stack pointers. Every
/// other thread's state is a word of a table. A thread's stacks are its
/// part of two memories the whole core has, found from the thread's number,
/// and stay there whether it is running or not; nothing but the turn reads
/// or writes them. So changing thread is one record written and one loaded,
/// and the next ready thread's record is read ahead so that it runs in the
/// cycle after the thread before it leaves.
///
/// A window, a socket or a stream that has not answered is waited for in
/// place, for as long as the build's `patience`; then, if another thread
/// is ready, the thread is parked on the port, which finishes its request
/// and puts it back among the ready.
///
/// The core has one memory of cells: a block for each thread, its own
/// cells and its mailbox, found from its number, and the blocks the
/// program's allocators hand out. Messages, making threads and the
/// allocators are words of a kernel in Forth (`Compiler.kernelSource`);
/// what the core gives them is a few instructions: hold the core, wait,
/// wake, give way, make a thread. There is no debug port yet, and the
/// instructions for messages of the other core stop their thread with
/// the core's fault.
module Warp11.Forth.OneSlot

open Warp11
open Warp11.Forth.Instructions
open Warp11.Forth.Ports
open Warp11.Forth.Layer

/// How a core with one slot is built.
type OneSlotBuild =
    { /// Threads the core holds, each known by its number. A power of two,
      /// two at least.
      threads: int
      /// Instructions a thread runs while another is ready before it gives
      /// the core up. Zero: it keeps the core until it ends.
      slice: int
      /// Cycles a thread waits in place for a port before it leaves the
      /// core to a thread that is ready. Zero: it waits however long.
      patience: int
      /// Where the table of threads' records is.
      table: MemoryStorage
      dataStack: MemoryStorage
      returnStack: MemoryStorage
      /// Where the memory of cells is: threads' blocks and allocators'.
      cells: MemoryStorage }

type OneSlotCore<'ports> =
    { ports: 'ports
      /// A thread is made at the address offered here, when the core has a
      /// thread's number free.
      start: StreamInputPorts<Expr list>
      /// A thread overran a stack, or ran an instruction this core has not
      /// got, and was stopped. Stays up.
      fault: Expr
      /// No thread is running or ready.
      idle: Expr }

/// A core of `kind` running `program`, one thread at a time.
let forthOneSlot (build: OneSlotBuild) (kind: ForthKind<'ports>) (program: ForthProgram) : TypedModule<OneSlotCore<'ports>> =
    let name = kind.kind.name
    let cellWidth = kind.kind.cellWidth
    let threadBits = bitsToHold build.threads
    let dataBits = bitsToHold (kind.depths.data + 1)
    let returnBits = bitsToHold (kind.depths.returns + 1)
    let cellBits = bitsToHold (max 2 program.memoryCells - 1)
    let blockBits = program.threadBlockBits
    let recordWidth = addressWidth + cellWidth + dataBits + returnBits + cellBits
    let indexed = List.indexed (externalOperations kind.kind)
    let indexOf (operation: ExternalOperation) = indexed |> List.find (snd >> (=) operation) |> fst

    if build.threads < 2 || build.threads <> (1 <<< threadBits) then
        failwith $"core kind '{name}': a table of %d{build.threads} threads; the rings wrap by overflow, so the count is a power of two, two at least"

    if program.memoryCells < (build.threads <<< blockBits) || blockBits = 0 then
        failwith $"core kind '{name}': the program was not compiled for a core with one slot of %d{build.threads} threads (`compileFor (OneSlot ...)`)"

    if program.instructions.Length > (1 <<< addressWidth) then
        failwith $"core kind '{name}': %d{program.instructions.Length} instructions; a core holds %d{1 <<< addressWidth}"

    if program.dataDepth > kind.depths.data then
        failwith $"core kind '{name}': the program's data stack reaches %d{program.dataDepth} cells and the kind states %d{kind.depths.data}"

    if program.returnDepth > kind.depths.returns then
        failwith $"core kind '{name}': the program's return stack reaches %d{program.returnDepth} cells and the kind states %d{kind.depths.returns}"

    let words =
        let encoded = program.instructions |> Array.map (encode >> uint64)
        let size = 1 <<< max 1 (ceilLog2 encoded.Length)
        Array.append encoded (Array.create (size - encoded.Length) (uint64 (encode (Jump 0))))

    let fetchBits = ceilLog2 words.Length
    let reached = ResizeArray<ForthPort * LayerPort list>()

    defModule
        name
        (fun p ->
            reached.Clear()

            { ports = kind.declare p (fun port pins -> reached.Add(port, pins))
              start = streamInputPortsAs p "start" (layoutOfList [ "entry", unsignedInt addressWidth ])
              fault = p.outPort "fault" 1
              idle = p.outPort "idle" 1 })
        (fun io ->
            let code = blockRom "code" instructionWidth words
            let table = memoryOf build.table "thread_records" threadBits recordWidth
            let dataStack = memoryOf build.dataStack "data_stack" (threadBits + dataBits) cellWidth
            let returnStack = memoryOf build.returnStack "return_stack" (threadBits + returnBits) cellWidth
            let cells = memoryOf build.cells "cells" cellBits cellWidth

            // The thread in the core.
            let running = regBit "running"
            let thread = reg "thread" threadBits
            let pc = reg "pc" addressWidth
            let top = reg "top" cellWidth
            let dataPointer = reg "data_pointer" dataBits
            let returnPointer = reg "return_pointer" returnBits
            let inUse = reg "in_use" cellBits
            // A kernel word's reads and writes of a mailbox are one step
            // to every other thread: no other runs until it is done.
            let holdsCore = regBit "holding"

            // What the turn reads was addressed the cycle before.
            let fetchAddress = wire "fetch_address" fetchBits
            let nextAt = wire "next_at" (threadBits + dataBits)
            let returnTopAt = wire "return_top_at" (threadBits + returnBits)
            let fetched = wire "fetched" instructionWidth
            (memReadPort code fetchAddress).data ==> fetched
            let nextRead = readOf build.dataStack dataStack "next_read" cellWidth nextAt
            let returnTopRead = readOf build.returnStack returnStack "return_top_read" cellWidth returnTopAt

            // A cell written this cycle is not yet what the memory reads
            // back for the next instruction, so it is handed on.
            let nextKept = regBit "next_kept"
            let nextKeptCell = reg "next_kept_cell" cellWidth
            let returnTopKept = regBit "return_top_kept"
            let returnTopKeptCell = reg "return_top_kept_cell" cellWidth
            let next = wire "next" cellWidth
            mux nextKept nextKeptCell nextRead ==> next
            let returnTop = wire "return_top" cellWidth
            mux returnTopKept returnTopKeptCell returnTopRead ==> returnTop

            // ---- the instruction ----
            let bit (position: int) = slice position position fetched
            let isLiteral = bit 15
            let group = slice 14 13 fetched
            let isJump = wireBit "is_jump"
            (bnot isLiteral &&& eq group 0UL) ==> isJump
            let isBranch = wireBit "is_branch"
            (bnot isLiteral &&& eq group 1UL) ==> isBranch
            let isCall = wireBit "is_call"
            (bnot isLiteral &&& eq group 2UL) ==> isCall
            let isCompute = wireBit "is_compute"
            (bnot isLiteral &&& eq group 3UL &&& bnot (bit 12)) ==> isCompute
            let isExternal = wireBit "is_external"
            (bnot isLiteral &&& eq group 3UL &&& bit 12 &&& bnot (bit 7)) ==> isExternal
            let isOwn = wireBit "is_own"
            (bnot isLiteral &&& eq group 3UL &&& bit 12 &&& bit 7) ==> isOwn
            let target = slice (addressWidth - 1) 0 fetched
            let returns = wireBit "returns"
            ((isCompute ||| isExternal ||| isOwn) &&& bit 11) ==> returns
            let named (index: int) = eq (slice 6 0 fetched) (lit (uint64 index) 7)

            let ones = lit (cellMask cellWidth) cellWidth
            let zero = lit 0UL cellWidth
            let flag (holds: Expr) = mux holds ones zero

            let computed = wire "computed" cellWidth

            selectIndexed
                (slice 4 0 fetched)
                [ top
                  next
                  returnTop
                  next + top
                  next - top
                  next &&& top
                  next ||| top
                  next ^^^ top
                  bnot top
                  flag (eq next top)
                  flag (lt (asSInt next) (asSInt top))
                  flag (lt next top)
                  flag (eq top 0UL)
                  cat (slice (cellWidth - 2) 0 top) (lit 0UL 1)
                  cat (slice (cellWidth - 1) (cellWidth - 1) top) (slice (cellWidth - 1) 1 top)
                  cat (lit 0UL 1) (slice (cellWidth - 1) 1 top)
                  cat (slice (cellWidth - literalWidth - 1) 0 next) (lit 0UL literalWidth) ||| top ]
            ==> computed

            let dataMove = wire "data_move" 2
            mux isLiteral (lit 1UL 2) (mux isBranch (lit 3UL 2) (mux isCompute (slice 8 7 fetched) (mux (isExternal ||| isOwn) (slice 9 8 fetched) (lit 0UL 2)))) ==> dataMove
            let returnMove = wire "return_move" 2
            mux isCall (lit 1UL 2) (mux isCompute (slice 6 5 fetched) (mux ((isExternal ||| isOwn) &&& bit 11) (lit 3UL 2) (lit 0UL 2))) ==> returnMove
            let moved (pointer: Expr) (move: Expr) = mux (eq move 1UL) (pointer + 1UL) (mux (eq move 3UL) (pointer - 1UL) pointer)
            let dataPointerNext = wire "data_pointer_next" dataBits
            moved dataPointer dataMove ==> dataPointerNext
            let returnPointerNext = wire "return_pointer_next" returnBits
            moved returnPointer returnMove ==> returnPointerNext

            // ---- the ports ----
            // A thread waits in place for a port. When it has waited
            // `patience` cycles and another thread is ready, it leaves: on
            // a port that is free it is parked, and the port goes on with
            // its request and wakes it when it is done; on a port another
            // parked thread holds, it only steps aside, to ask again on its
            // next turn.
            let turn = wireBit "turn"
            running ==> turn
            let completes = wireBit "completes"
            let parks = wireBit "parks"
            let asks (index: int) = turn &&& isExternal &&& named index
            let waits = ResizeArray<Expr>()
            let parkable = ResizeArray<Expr>()
            let answers = ResizeArray<Expr * Expr>()
            let known = ResizeArray<Expr>()
            let wakes = ResizeArray<Expr * Expr * Expr>()
            let helds = ResizeArray<Expr>()

            let narrowed (wireName: string) (format: NumberFormat) (cell: Expr) =
                let bits = if format.totalWidth = cellWidth then cell else slice (format.totalWidth - 1) 0 cell
                let narrow = wire wireName (if format.signed then SInt format.totalWidth else UInt format.totalWidth)
                (if format.signed then asSInt bits else bits) ==> narrow
                narrow

            let widened (narrow: Expr) = asUInt (pad cellWidth narrow)

            /// The cell a held port sends: what was kept when its thread
            /// parked, or what the running thread has.
            let chosen (wireName: string) (held: Expr) (kept: Expr) (live: Expr) =
                let cell = wire wireName cellWidth
                mux held kept live ==> cell
                cell

            /// What a port keeps for a thread parked on it: whether one is,
            /// which, whether its request is done, and whether it has still
            /// to be put back among the ready.
            let holding (pinsName: string) =
                let held = regBit $"{pinsName}_held"
                let owner = reg $"{pinsName}_owner" threadBits
                let finished = regBit $"{pinsName}_finished"
                let waking = regBit $"{pinsName}_waking"
                let woken = wireBit $"{pinsName}_woken"
                let mine = wireBit $"{pinsName}_mine"
                (held &&& eq owner thread) ==> mine
                let other = wireBit $"{pinsName}_other"
                (held &&& bnot (eq owner thread)) ==> other
                wakes.Add(waking, owner, woken)
                helds.Add held
                held, owner, finished, waking, woken, mine, other

            let woke (waking: Expr) (woken: Expr) (event: Expr) =
                ifElse
                    [ event, (fun () -> 1UL ==> waking)
                      woken, (fun () -> 0UL ==> waking) ]

            for port, pins in reached do
                for pin in pins do
                    let portName = portName port

                    match pin with
                    | Asked socket ->
                        let pinsName = if port.IsWindow then $"{portName}_read" else portName

                        let index, operands =
                            indexed
                            |> List.pick (fun (index, operation) ->
                                match operation with
                                | Exchange(exchanged, operands) when exchanged = portName -> Some(index, operands)
                                | _ -> None)

                        let held, owner, finished, waking, woken, mine, other = holding pinsName
                        let asked = wireBit $"{pinsName}_asked"
                        asks index ==> asked
                        let issued = regBit $"{pinsName}_issued"
                        let formats = socket.request.layout.fields
                        let live = if operands = 2 then [ next; top ] else [ top ]
                        let kept = [ for fieldName, _ in formats -> reg $"{pinsName}_{fieldName}_kept" cellWidth ]
                        let requesting = wireBit $"{pinsName}_requesting"
                        (bnot issued &&& ((held &&& bnot finished) ||| (asked &&& bnot held))) ==> requesting

                        streamDrive
                            socket.request
                            requesting
                            [ for ((fieldName, format), live), kept in List.zip (List.zip formats live) kept ->
                                  narrowed $"{pinsName}_{fieldName}_sent" format (chosen $"{pinsName}_{fieldName}_cell" held kept live) ]

                        let response = streamSource socket.response
                        let result = wire $"{pinsName}_result" cellWidth
                        widened (List.head (socket.response.layout.pack response.payload)) ==> result
                        let latched = reg $"{pinsName}_latched" cellWidth
                        let liveAnswered = wireBit $"{pinsName}_answered"
                        (asked &&& bnot held &&& response.valid) ==> liveAnswered
                        let heldAnswered = wireBit $"{pinsName}_held_answered"
                        (held &&& bnot finished &&& response.valid) ==> heldAnswered
                        (liveAnswered ||| heldAnswered) ==> response.ready
                        let complete = wireBit $"{pinsName}_complete"
                        (asked &&& (liveAnswered ||| (mine &&& finished))) ==> complete

                        ifElse
                            [ liveAnswered ||| heldAnswered, (fun () -> 0UL ==> issued)
                              requesting &&& socket.request.ready, (fun () -> 1UL ==> issued) ]

                        ifElse
                            [ parks &&& asked &&& bnot held,
                              (fun () ->
                                  1UL ==> held
                                  thread ==> owner
                                  0UL ==> finished

                                  for kept, live in List.zip kept live do
                                      live ==> kept)
                              complete &&& mine,
                              (fun () ->
                                  0UL ==> held
                                  0UL ==> finished)
                              heldAnswered,
                              (fun () ->
                                  1UL ==> finished
                                  result ==> latched) ]

                        woke waking woken heldAnswered
                        waits.Add(asked &&& bnot complete)
                        parkable.Add(asked &&& bnot held)
                        answers.Add(named index, chosen $"{pinsName}_answer" mine latched result)
                        known.Add(named index)
                    | Taken ports ->
                        let fields = ports.layout.fields
                        let source = streamSource ports
                        let cells = ports.layout.pack source.payload |> List.map widened
                        let indices = [ for field in 0 .. fields.Length - 1 -> indexOf (TakeField(portName, field, (field = fields.Length - 1))) ]
                        let held, owner, finished, waking, woken, mine, other = holding portName
                        let firstAsked = asks indices.Head
                        let lastAsked = asks (List.last indices)
                        let taken = wireBit $"{portName}_taken"
                        (lastAsked &&& source.valid &&& bnot other) ==> taken
                        taken ==> source.ready
                        let arrived = wireBit $"{portName}_arrived"
                        (held &&& bnot finished &&& source.valid) ==> arrived

                        ifElse
                            [ parks &&& firstAsked &&& bnot held,
                              (fun () ->
                                  1UL ==> held
                                  thread ==> owner
                                  0UL ==> finished)
                              taken &&& mine,
                              (fun () ->
                                  0UL ==> held
                                  0UL ==> finished)
                              arrived, (fun () -> 1UL ==> finished) ]

                        woke waking woken arrived
                        parkable.Add(firstAsked &&& bnot held)

                        for index, cell in List.zip indices cells do
                            waits.Add(asks index &&& (bnot source.valid ||| other))
                            answers.Add(named index, cell)
                            known.Add(named index)
                    | Offered ports ->
                        let fields = ports.layout.fields
                        let offer = indexOf (Offer portName)
                        let held, owner, finished, waking, woken, mine, other = holding portName
                        let cells = [ for fieldName, _ in fields.Tail -> reg $"{portName}_{fieldName}_cell" cellWidth ]
                        let keptTop = reg $"{portName}_kept_top" cellWidth
                        let asked = wireBit $"{portName}_asked"
                        asks offer ==> asked
                        let offering = wireBit $"{portName}_offering"
                        ((held &&& bnot finished) ||| (asked &&& bnot held)) ==> offering

                        streamDrive
                            ports
                            offering
                            [ for (fieldName, format), cell in List.zip fields (chosen $"{portName}_first" held keptTop top :: cells) ->
                                  narrowed $"{portName}_{fieldName}_sent" format cell ]

                        let heldTaken = wireBit $"{portName}_held_taken"
                        (held &&& bnot finished &&& ports.ready) ==> heldTaken
                        let complete = wireBit $"{portName}_complete"
                        (asked &&& ((bnot held &&& ports.ready) ||| (mine &&& finished))) ==> complete

                        ifElse
                            [ parks &&& asked &&& bnot held,
                              (fun () ->
                                  1UL ==> held
                                  thread ==> owner
                                  0UL ==> finished
                                  top ==> keptTop)
                              complete &&& mine,
                              (fun () ->
                                  0UL ==> held
                                  0UL ==> finished)
                              heldTaken, (fun () -> 1UL ==> finished) ]

                        woke waking woken heldTaken
                        waits.Add(asked &&& bnot complete)
                        parkable.Add(asked &&& bnot held)
                        known.Add(named offer)

                        for field, cell in List.indexed cells do
                            let put = indexOf (PutField(portName, field + 1))
                            waits.Add(asks put &&& other)
                            If (completes &&& isExternal &&& named put) (fun () -> top ==> cell)
                            known.Add(named put)
                    | Written ports ->
                        let index = indexOf (WriteWord portName)
                        let pinsName = $"{portName}_write"
                        let held, owner, finished, waking, woken, mine, other = holding pinsName
                        let asked = wireBit $"{pinsName}_asked"
                        asks index ==> asked
                        let keptIndex = reg $"{pinsName}_kept_index" cellWidth
                        let keptWord = reg $"{pinsName}_kept_word" cellWidth
                        let writing = wireBit $"{pinsName}_writing"
                        ((held &&& bnot finished) ||| (asked &&& bnot held)) ==> writing
                        let fields = ports.layout.fields

                        streamDrive
                            ports
                            writing
                            [ narrowed $"{pinsName}_index_sent" (snd fields[0]) (chosen $"{pinsName}_index_cell" held keptIndex top)
                              narrowed $"{pinsName}_word_sent" (snd fields[1]) (chosen $"{pinsName}_word_cell" held keptWord next) ]

                        let heldTaken = wireBit $"{pinsName}_held_taken"
                        (held &&& bnot finished &&& ports.ready) ==> heldTaken
                        let complete = wireBit $"{pinsName}_complete"
                        (asked &&& ((bnot held &&& ports.ready) ||| (mine &&& finished))) ==> complete

                        ifElse
                            [ parks &&& asked &&& bnot held,
                              (fun () ->
                                  1UL ==> held
                                  thread ==> owner
                                  0UL ==> finished
                                  top ==> keptIndex
                                  next ==> keptWord)
                              complete &&& mine,
                              (fun () ->
                                  0UL ==> held
                                  0UL ==> finished)
                              heldTaken, (fun () -> 1UL ==> finished) ]

                        woke waking woken heldTaken
                        waits.Add(asked &&& bnot complete)
                        parkable.Add(asked &&& bnot held)
                        known.Add(named index)
                    | Bound address ->
                        let index = indexOf (PushDestination portName)
                        answers.Add(named index, address)
                        known.Add(named index)

            // A cell of the memory: of the thread's own block at a place,
            // of the block in use at a place, or at an address. The place
            // is in the instruction or on top. A read waits a cycle for
            // the memory; a write is done in the cycle.
            let ownWrites = wireBit "own_writes"
            (isOwn &&& bnot (bit 10)) ==> ownWrites
            let onTop = bit Instructions.ownOnTopBit
            let absolute = wireBit "own_absolute"
            (onTop &&& bit 0) ==> absolute
            let inUseNamed = wireBit "own_in_use"
            mux onTop (bit 1) (bit Instructions.ownInUseBit) ==> inUseNamed
            let place = wire "own_place" cellBits
            mux onTop (slice (cellBits - 1) 0 top) (pad cellBits (slice (Instructions.ownPlaceWidth - 1) 0 fetched)) ==> place
            let cellAt = wire "cell_at" cellBits
            let ownBlockAt = cat thread (slice (blockBits - 1) 0 place)

            mux
                absolute
                (slice (cellBits - 1) 0 top)
                (mux inUseNamed (inUse + place) (if threadBits + blockBits = cellBits then ownBlockAt else pad cellBits ownBlockAt))
            ==> cellAt

            let cellRead = readOf build.cells cells "cell_read" cellWidth cellAt
            let cellAsked = regBit "cell_asked"
            let cellWaits = wireBit "cell_waits"
            (turn &&& isOwn &&& bnot ownWrites &&& bnot cellAsked) ==> cellWaits
            memWrite cells cellAt (mux onTop next top) (completes &&& ownWrites)

            ifElse
                [ completes ||| bnot running, (fun () -> 0UL ==> cellAsked)
                  cellWaits, (fun () -> 1UL ==> cellAsked) ]

            // Waits, wakes and threads made: each thread's two marks, that
            // it is waiting to be woken and that it was woken while it was
            // not waiting.
            let isHold = isExternal &&& named (indexOf Hold)
            let isRelease = isExternal &&& named (indexOf Release)
            let isWait = wireBit "is_wait"
            (isExternal &&& named (indexOf Wait)) ==> isWait
            let isWake = wireBit "is_wake"
            (isExternal &&& named (indexOf Wake)) ==> isWake
            let isYield = wireBit "is_yield"
            (isExternal &&& named (indexOf Yield)) ==> isYield
            let isMake = wireBit "is_make"
            (isExternal &&& named (indexOf MakeThread)) ==> isMake
            let isUse = isExternal &&& named (indexOf UseBlock)

            for operation in [ Hold; Release; Wait; Wake; Yield; MakeThread; UseBlock ] do
                known.Add(named (indexOf operation))

            let marks = distributedMem "thread_marks" threadBits 2
            let wakeNamed = wire "wake_named" threadBits
            slice (threadBits - 1) 0 top ==> wakeNamed
            let newNumber = wire "number_new" threadBits
            let marksAt = wire "marks_at" threadBits
            mux isWake wakeNamed (mux isMake newNumber thread) ==> marksAt
            let marked = wire "marks" 2
            memRead marks marksAt ==> marked
            let wasWoken = slice 1 1 marked
            let isWaiting = slice 0 0 marked
            let waitLeaves = wireBit "wait_leaves"
            (completes &&& isWait &&& bnot wasWoken) ==> waitLeaves
            let wakeWakes = wireBit "wake_wakes"
            (completes &&& isWake &&& isWaiting) ==> wakeWakes
            let numberThere = wireBit "number_there"
            let makeWaits = wireBit "make_waits"
            (turn &&& isMake &&& bnot numberThere) ==> makeWaits
            let makes = wireBit "makes"
            (completes &&& isMake) ==> makes
            let starts = wireBit "starts"
            let marksWritten = wireBit "marks_written"
            ((completes &&& (isWait ||| isWake)) ||| makes ||| starts) ==> marksWritten

            memWrite
                marks
                (mux starts newNumber marksAt)
                (mux (completes &&& isWait) (mux wasWoken (lit 0UL 2) (lit 1UL 2)) (mux (completes &&& isWake &&& bnot isWaiting) (lit 2UL 2) (lit 0UL 2)))
                marksWritten

            ifElse
                [ completes &&& isHold, (fun () -> 1UL ==> holdsCore)
                  (completes &&& (isRelease ||| isWait)) ||| bnot running, (fun () -> 0UL ==> holdsCore) ]

            let inUseNext = wire "in_use_next" cellBits
            mux (completes &&& isUse) (slice (cellBits - 1) 0 top) inUse ==> inUseNext

            answers.Add(named (indexOf MakeThread), pad cellWidth newNumber)
            answers.Add(named (indexOf OwnName), pad cellWidth thread)
            known.Add(named (indexOf OwnName))
            answers.Add(named (indexOf OwnCore), zero)
            known.Add(named (indexOf OwnCore))
            let isEnd = isExternal &&& named (indexOf EndThread)
            known.Add(named (indexOf EndThread))

            let answer = wire "answer" cellWidth
            (answers |> Seq.fold (fun otherwise (chosen, cell) -> mux chosen cell otherwise) zero) ==> answer
            let portWaiting = wireBit "port_waiting"
            (waits |> Seq.fold (|||) (lit 0UL 1)) ==> portWaiting
            let waiting = wireBit "waiting"
            (portWaiting ||| cellWaits ||| makeWaits) ==> waiting
            let canPark = wireBit "can_park"
            (parkable |> Seq.fold (|||) (lit 0UL 1)) ==> canPark
            let unsupported = wireBit "unsupported"
            (isExternal &&& bnot (known |> Seq.reduce (|||))) ==> unsupported

            let overruns = wireBit "overruns"

            ((eq dataMove 1UL &&& eq dataPointer (uint64 kind.depths.data))
             ||| (eq dataMove 3UL &&& eq dataPointer 0UL)
             ||| (eq returnMove 1UL &&& eq returnPointer (uint64 kind.depths.returns))
             ||| (eq returnMove 3UL &&& eq returnPointer 0UL &&& bnot returns))
            ==> overruns

            let faults = wireBit "faults"
            (turn &&& bnot waiting &&& (unsupported ||| overruns)) ==> faults
            (turn &&& bnot waiting &&& bnot unsupported &&& bnot overruns) ==> completes

            // ---- what the instruction leaves ----
            let newTop = wire "new_top" cellWidth

            mux
                isLiteral
                (pad cellWidth (slice (literalWidth - 1) 0 fetched))
                (mux isBranch next (mux isCompute computed (mux isExternal (mux (bit 10) answer (mux (eq dataMove 3UL) next top)) (mux isOwn (mux ownWrites next cellRead) top))))
            ==> newTop

            let pcNext = wire "pc_next" addressWidth

            mux
                (isJump ||| isCall ||| (isBranch &&& eq top 0UL))
                target
                (mux returns (slice (addressWidth - 1) 0 returnTop) (pc + 1UL))
            ==> pcNext

            let writesNext = wireBit "writes_next"
            (isLiteral ||| (isCompute &&& bit 10) ||| ((isExternal ||| isOwn) &&& eq dataMove 1UL)) ==> writesNext
            let writesReturn = wireBit "writes_return"
            (isCall ||| (isCompute &&& bit 9)) ==> writesReturn
            let returnWritten = wire "return_written" cellWidth
            mux isCall (pad cellWidth (pc + 1UL)) top ==> returnWritten

            memWrite dataStack (cat thread dataPointerNext) top (completes &&& writesNext)
            memWrite returnStack (cat thread returnPointerNext) returnWritten (completes &&& writesReturn)

            // ---- the thread that runs next, read ahead ----
            let record (pc: Expr) (top: Expr) (dataPointer: Expr) (returnPointer: Expr) (inUse: Expr) = cat inUse (cat returnPointer (cat dataPointer (cat top pc)))
            let stagedValid = regBit "staged_valid"
            let stagedThread = reg "staged_thread" threadBits
            let stagedRecord = reg "staged_record" recordWidth
            let stagedPc = wire "staged_pc" addressWidth
            slice (addressWidth - 1) 0 stagedRecord ==> stagedPc
            let stagedTop = slice (addressWidth + cellWidth - 1) addressWidth stagedRecord
            let stagedDataPointer = slice (addressWidth + cellWidth + dataBits - 1) (addressWidth + cellWidth) stagedRecord
            let stagedReturnPointer = slice (addressWidth + cellWidth + dataBits + returnBits - 1) (addressWidth + cellWidth + dataBits) stagedRecord
            let stagedInUse = slice (recordWidth - 1) (recordWidth - cellBits) stagedRecord

            let sliceBits = bitsToHold (max 1 build.slice)
            let sliceLeft = reg "slice_left" sliceBits
            let sliceSpent = if build.slice > 0 then eq sliceLeft 0UL else lit 0UL 1

            let ends = wireBit "ends"
            (completes &&& (isEnd ||| (returns &&& eq returnPointer 0UL))) ==> ends
            // A thread a port has woken comes before the run queue, and the
            // thread running gives way to it at once: it was parked so as
            // to let the core be used while it waited, and it should not
            // wait again for every other thread's slice.
            let stagedWoken = regBit "staged_woken"
            let wokenCount = reg "woken_count" (threadBits + 1)
            let wokenWaiting = wireBit "woken_waiting"
            (stagedWoken ||| bnot (eq wokenCount 0UL)) ==> wokenWaiting
            let givesWay = wireBit "gives_way"
            (completes &&& bnot ends &&& stagedValid &&& bnot holdsCore &&& bnot isMake &&& bnot isWait &&& (sliceSpent ||| wokenWaiting ||| isYield)) ==> givesWay

            let patienceBits = bitsToHold (build.patience + 1)
            let waited = reg "waited" patienceBits
            let outOfPatience = if build.patience > 0 then eq waited (uint64 build.patience) else lit 0UL 1
            let leavesWaiting = wireBit "leaves_waiting"
            (turn &&& portWaiting &&& bnot holdsCore &&& outOfPatience &&& stagedValid) ==> leavesWaiting
            (leavesWaiting &&& canPark) ==> parks
            let stepsAside = wireBit "steps_aside"
            (leavesWaiting &&& bnot canPark) ==> stepsAside
            let leaves = wireBit "leaves"
            (ends ||| givesWay ||| faults ||| parks ||| stepsAside ||| waitLeaves) ==> leaves
            let enters = wireBit "enters"
            (stagedValid &&& (bnot running ||| leaves)) ==> enters

            let fetchFrom = wire "fetch_from" addressWidth
            mux enters stagedPc (mux completes pcNext pc) ==> fetchFrom
            slice (fetchBits - 1) 0 fetchFrom ==> fetchAddress
            mux enters (cat stagedThread stagedDataPointer) (cat thread (mux completes dataPointerNext dataPointer)) ==> nextAt
            mux enters (cat stagedThread stagedReturnPointer) (cat thread (mux completes returnPointerNext returnPointer)) ==> returnTopAt

            ifElse
                [ enters,
                  (fun () ->
                      stagedThread ==> thread
                      stagedPc ==> pc
                      stagedTop ==> top
                      stagedDataPointer ==> dataPointer
                      stagedReturnPointer ==> returnPointer
                      stagedInUse ==> inUse
                      0UL ==> nextKept
                      0UL ==> returnTopKept
                      lit (uint64 (max 1 build.slice - 1)) sliceBits ==> sliceLeft)
                  completes,
                  (fun () ->
                      pcNext ==> pc
                      newTop ==> top
                      dataPointerNext ==> dataPointer
                      returnPointerNext ==> returnPointer
                      inUseNext ==> inUse
                      writesNext ==> nextKept
                      top ==> nextKeptCell
                      writesReturn ==> returnTopKept
                      returnWritten ==> returnTopKeptCell
                      mux (eq sliceLeft 0UL) sliceLeft (sliceLeft - 1UL) ==> sliceLeft) ]

            ifElse
                [ enters, (fun () -> 1UL ==> running)
                  leaves, (fun () -> 0UL ==> running) ]

            ifElse
                [ enters ||| completes, (fun () -> 0UL ==> waited)
                  turn &&& portWaiting &&& bnot outOfPatience, (fun () -> (waited + 1UL) ==> waited) ]

            // ---- threads ready, threads' numbers, and a thread made ----
            let queue = distributedMem "run_ring" threadBits threadBits
            let queueHead = reg "run_head" threadBits
            let queueTail = reg "run_tail" threadBits
            let queueCount = reg "run_count" (threadBits + 1)
            let woken = distributedMem "woken_ring" threadBits threadBits
            let wokenHead = reg "woken_head" threadBits
            let wokenTail = reg "woken_tail" threadBits
            let fetching = regBit "staged_fetching"
            let free = wireBit "stage_free"
            (bnot stagedValid &&& bnot fetching) ==> free
            let wokenPops = wireBit "woken_pops"
            (free &&& bnot (eq wokenCount 0UL)) ==> wokenPops
            let pops = wireBit "run_pops"
            (free &&& bnot wokenPops &&& bnot (eq queueCount 0UL)) ==> pops
            let headThread = wire "run_head_thread" threadBits
            mux wokenPops (memRead woken wokenHead) (memRead queue queueHead) ==> headThread
            let recordRead = readOf build.table table "record_read" recordWidth headThread

            ifElse
                [ pops ||| wokenPops,
                  (fun () ->
                      1UL ==> fetching
                      wokenPops ==> stagedWoken
                      headThread ==> stagedThread)
                  fetching,
                  (fun () ->
                      0UL ==> fetching
                      recordRead ==> stagedRecord)
                  enters, (fun () -> 0UL ==> stagedWoken) ]

            ifElse
                [ enters, (fun () -> 0UL ==> stagedValid)
                  fetching, (fun () -> 1UL ==> stagedValid) ]

            let fresh = reg "number_fresh" (threadBits + 1)
            let freshThere = wireBit "number_fresh_there"
            bnot (eq fresh (uint64 build.threads)) ==> freshThere
            let freeRing = distributedMem "number_ring" threadBits threadBits
            let freeHead = reg "number_head" threadBits
            let freeTail = reg "number_tail" threadBits
            let freeCount = reg "number_count" (threadBits + 1)
            (freshThere ||| bnot (eq freeCount 0UL)) ==> numberThere
            mux freshThere (slice (threadBits - 1) 0 fresh) (memRead freeRing freeHead) ==> newNumber

            // A thread that leaves to come back is written to the table: as
            // its instruction left it when it gave way, as it was when it
            // was parked or stepped aside, to run the instruction again.
            let writesRecord = wireBit "writes_record"
            (givesWay ||| parks ||| stepsAside ||| waitLeaves) ==> writesRecord
            let leavePush = wireBit "leave_pushes"
            (givesWay ||| stepsAside) ==> leavePush

            // One thread a cycle goes on the run queue, one leaving or else
            // one made; and one a port has woken on the queue of those, the
            // first port first.
            let wakePush = wireBit "wake_pushes"
            let wakeThread = wire "wake_thread" threadBits

            let _, wakeChoice =
                ((wakeWakes, wakeNamed), wakes)
                ||> Seq.fold (fun (blocked, choice) (waking, owner, woken) ->
                    (waking &&& bnot blocked) ==> woken
                    blocked ||| waking, mux woken owner choice)

            wakeChoice ==> wakeThread
            (wakes |> Seq.fold (fun any (_, _, woken) -> any ||| woken) wakeWakes) ==> wakePush

            let start = streamSource io.start
            let startReady = wireBit "start_open"
            (numberThere &&& bnot writesRecord &&& bnot leavePush &&& bnot (completes &&& (isWait ||| isWake ||| isMake))) ==> startReady
            startReady ==> start.ready
            (start.valid &&& startReady) ==> starts
            let entry = List.head (io.start.layout.pack start.payload)

            let leaving = wire "leaving_record" recordWidth
            mux (givesWay ||| waitLeaves) (record pcNext newTop dataPointerNext returnPointerNext inUseNext) (record pc top dataPointer returnPointer inUse) ==> leaving
            let made = wire "made_entry" addressWidth
            mux makes (slice (addressWidth - 1) 0 top) entry ==> made

            memWrite
                table
                (mux writesRecord thread newNumber)
                (mux writesRecord leaving (record made zero (lit 0UL dataBits) (lit 0UL returnBits) (lit 0UL cellBits)))
                (writesRecord ||| starts ||| makes)

            let born = wireBit "born"
            (starts ||| makes) ==> born
            let pushes = wireBit "run_pushes"
            (leavePush ||| born) ==> pushes
            memWrite queue queueTail (mux leavePush thread newNumber) pushes
            memWrite woken wokenTail wakeThread wakePush
            If wakePush (fun () -> (wokenTail + 1UL) ==> wokenTail)
            If wokenPops (fun () -> (wokenHead + 1UL) ==> wokenHead)
            (wokenCount + pad (threadBits + 1) wakePush - pad (threadBits + 1) wokenPops) ==> wokenCount
            If pushes (fun () -> (queueTail + 1UL) ==> queueTail)
            If pops (fun () -> (queueHead + 1UL) ==> queueHead)
            (queueCount + pad (threadBits + 1) pushes - pad (threadBits + 1) pops) ==> queueCount

            let takesFree = wireBit "number_takes_free"
            (born &&& bnot freshThere) ==> takesFree
            If (born &&& freshThere) (fun () -> (fresh + 1UL) ==> fresh)
            memWrite freeRing freeTail thread ends
            If ends (fun () -> (freeTail + 1UL) ==> freeTail)
            If takesFree (fun () -> (freeHead + 1UL) ==> freeHead)
            (freeCount + pad (threadBits + 1) ends - pad (threadBits + 1) takesFree) ==> freeCount

            let faulted = regBit "fault_held"
            If faults (fun () -> 1UL ==> faulted)
            faulted ==> io.fault
            let anyHeld = helds |> Seq.fold (|||) (lit 0UL 1)
            (bnot running &&& bnot stagedValid &&& bnot fetching &&& eq queueCount 0UL &&& eq wokenCount 0UL &&& bnot anyHeld) ==> io.idle)
