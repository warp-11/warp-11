/// The layer and the core it feeds. A thread — its program counter, the top
/// of its data stack, its two stacks — lives in a slot of the layer's
/// memories; the core keeps nothing and runs one instruction for whichever
/// thread it is handed, in a turn of three registered steps. Written from
/// `notes/FORTH_ARCHITECTURE.md` and `notes/FORTH_INSTRUCTIONS.md`, never
/// from `Twin.fs`.
module Warp11.Forth.Layer

open Warp11
open Warp11.Forth.Instructions
open Warp11.Forth.Ports

/// The most cells each of a thread's stacks may hold. Stated, not derived:
/// code that arrives after the build may need more than the built program.
type StackDepths =
    { data: int
      returns: int
      /// The most cells of messages that wait for one thread.
      mailbox: int
      /// The most cells in one message a thread sends, its destination not
      /// counted.
      message: int
      /// The most beats of finished messages that wait to leave the core.
      outgoing: int
      /// The most messages that have arrived whole, their cells already in
      /// the mailboxes' pool, and wait to be joined to a thread's mailbox.
      incoming: int }

/// A port as the layer sees it, whatever its pins are typed as.
type LayerPort =
    /// Operands out, one result back: a socket, or a window's read side.
    | Asked of SocketPorts<Expr list, Expr list>
    /// A stream the core takes beats from.
    | Taken of StreamInputPorts<Expr list>
    /// A stream the core offers beats on.
    | Offered of StreamOutputPorts<Expr list>
    /// A window's write side: index and word out.
    | Written of StreamOutputPorts<Expr list>
    /// A destination's address, wired by the parent.
    | Bound of Expr

let private erasedOut (ports: StreamOutputPorts<'p>) : StreamOutputPorts<Expr list> =
    { targets = ports.targets
      valid = ports.valid
      ready = ports.ready
      layout = layoutOfList ports.layout.fields }

let private erasedIn (ports: StreamInputPorts<'p>) : StreamInputPorts<Expr list> =
    { payload = ports.layout.pack ports.payload
      valid = ports.valid
      ready = ports.ready
      layout = layoutOfList ports.layout.fields }

let private erasedSocket (socket: SocketPorts<'a, 'r>) : SocketPorts<Expr list, Expr list> =
    { request = erasedOut socket.request
      response = erasedIn socket.response }

/// A memory window on a core's boundary: `{name}@` reads through `read`,
/// `{name}!` writes through `write`. A side the kind did not ask for is
/// not there.
type ForthWindow =
    { read: SocketPorts<Expr, Expr> option
      write: StreamOutputPorts<Expr * Expr> option }

/// At the instance: the parent's memory behind a core's window.
let serveWindow (window: ForthWindow) (read: ReadWindow) (write: WriteWindow) =
    window.read |> Option.iter (fun socket -> serveSocket socket read.read)
    window.write |> Option.iter (fun ports -> streamOfOutputPorts ports |> write.write)

/// At the instance: a window the kind only reads.
let serveReadWindow (window: ForthWindow) (read: ReadWindow) =
    window.read |> Option.iter (fun socket -> serveSocket socket read.read)

/// At the instance: a window the kind only writes.
let serveWriteWindow (window: ForthWindow) (write: WriteWindow) =
    window.write |> Option.iter (fun ports -> streamOfOutputPorts ports |> write.write)

/// What a kind's port function declares with.
type KindPorts(p: Ports, cellWidth: int, noted: ForthPort -> LayerPort list -> unit) =
    let socketNoted (portName: string) (socket: SocketPorts<'a, 'r>) =
        match socket.response.layout.fields with
        | [ result ] -> noted (Socket(portName, socket.request.layout.fields, result)) [ Asked(erasedSocket socket) ]
        | fields -> failwith $"socket '{portName}' hands back %d{fields.Length} fields; an instruction takes one result"

        socket

    /// An operation the core needs and the parent serves, by its fields.
    member _.socket (portName: string) (operands: (string * NumberFormat) list) (result: string * NumberFormat) : SocketPorts<Expr list, Expr list> =
        socketNoted portName (socketPorts p portName (layoutOfList operands) (layoutOfList [ result ]))

    /// An operation the core needs, at the pins of the unit that will serve
    /// it, so the parent serves it with that unit as it is.
    member _.socketFor (portName: string) (unit: Fu.Fu<'a, 'r>) : SocketPorts<'a, 'r> =
        socketNoted portName (socketPorts p portName unit.operands unit.results)

    /// A stream the core takes beats from, `{name} in` in a program.
    member _.streamIn (portName: string) (fields: (string * NumberFormat) list) : StreamInputPorts<Expr list> =
        let ports = streamInputPortsAs p portName (layoutOfList fields)
        noted (StreamIn(portName, fields)) [ Taken ports ]
        ports

    /// A stream the core offers beats on, `{name} out` in a program.
    member _.streamOut (portName: string) (fields: (string * NumberFormat) list) : StreamOutputPorts<Expr list> =
        let ports = streamOutputPortsAs p portName (layoutOfList fields)
        noted (StreamOut(portName, fields)) [ Offered ports ]
        ports

    /// Memory the parent connects that takes a run of words at a place in
    /// one write, `{name} store` in a program: the place, how many words,
    /// and room for the longest run.
    member _.runs (portName: string) (words: int) (word: NumberFormat) (most: int) : StreamOutputPorts<Expr list> =
        let ports = streamOutputPortsAs p portName (layoutOfList (runFields words word most))
        noted (Runs(portName, words, word, most)) [ Offered ports ]
        ports

    /// Somewhere to send messages that the parent decides: the word
    /// `{name}` in a program pushes the address the parent wires here.
    member _.destination(portName: string) : Input =
        let address = p.inPort portName cellWidth
        noted (Destination portName) [ Bound address ]
        address

    /// Memory the parent connects, addressed by index.
    member _.window (portName: string) (words: int) (word: NumberFormat) (access: WindowAccess) : ForthWindow =
        let index = unsignedInt (indexWidthOf words)

        let read =
            if access = WriteOnly then
                None
            else
                Some(socketPorts p $"{portName}_read" (pins1 ("index", index)) (pins1 ("word", word)))

        let write =
            if access = ReadOnly then
                None
            else
                Some(streamOutputPortsAs p $"{portName}_write" (pins2 ("index", index) ("word", word)))

        noted
            (Window(portName, words, word, access))
            [ yield! read |> Option.map (erasedSocket >> Asked) |> Option.toList
              yield! write |> Option.map (erasedOut >> Written) |> Option.toList ]

        { read = read; write = write }

/// A core kind whose ports are a record of the application's own: its
/// cell, its stacks' depths, and what it can reach.
type ForthKind<'ports> =
    { kind: Warp11.Forth.Ports.ForthKind
      depths: StackDepths
      declare: Ports -> (ForthPort -> LayerPort list -> unit) -> 'ports }

/// A core kind, its ports declared by `ports` as fields of a record.
let forthKind (name: string) (cellWidth: int) (depths: StackDepths) (ports: KindPorts -> 'ports) : ForthKind<'ports> =
    let found = ResizeArray<ForthPort>()
    defModule $"{name}Ports" (fun p -> ports (KindPorts(p, cellWidth, fun port _ -> found.Add port))) ignore |> ignore
    let kind = { name = name; cellWidth = cellWidth; ports = List.ofSeq found }
    externalOperations kind |> ignore

    if depths.data < 1 || depths.returns < 1 then
        failwith $"core kind '{name}': a stack holds one cell at least"

    if depths.mailbox < 1 || depths.message < 1 || depths.outgoing < 2 || depths.incoming < 2 then
        failwith $"core kind '{name}': a mailbox and a message hold one cell at least, and two beats wait to leave and two to arrive"

    { kind = kind
      depths = depths
      declare = fun p noted -> ports (KindPorts(p, cellWidth, noted)) }

/// A kind from a list of ports, for whatever reaches a core's pins by
/// name rather than through a record.
let forthKindOf (kind: Warp11.Forth.Ports.ForthKind) (depths: StackDepths) : ForthKind<unit> =
    forthKind kind.name kind.cellWidth depths (fun k ->
        for port in kind.ports do
            match port with
            | Socket(portName, operands, result) -> k.socket portName operands result |> ignore
            | StreamIn(portName, fields) -> k.streamIn portName fields |> ignore
            | StreamOut(portName, fields) -> k.streamOut portName fields |> ignore
            | Window(portName, words, word, access) -> k.window portName words word access |> ignore
            | Runs(portName, words, word, most) -> k.runs portName words word most |> ignore
            | Destination portName -> k.destination portName |> ignore
            | OwnCells _
            | OwnWindow _ -> failwith $"core kind '{kind.name}' holds actors, which the core does not build yet")

/// Where one of the layer's memories lives. Either is read in the cycle
/// after it is addressed, so a program and the turn cannot tell.
type MemoryStorage =
    | InBlock
    | InLutMemory

/// How a core and its layer are built. The application states it.
type ForthBuild =
    { /// Threads the layer can hold at once.
      slots: int
      records: MemoryStorage
      dataStack: MemoryStorage
      returnStack: MemoryStorage
      answers: MemoryStorage
      code: MemoryStorage
      /// The ring of runnable slots and the ring of free ones.
      ring: MemoryStorage
      /// The mailboxes, their pointers and the slots' generation counts.
      mailboxes: MemoryStorage
      /// Cells of messages that wait on the whole core, for all its
      /// threads together: the pool every mailbox is drawn from. A kind's
      /// `mailbox` depth is the most of it one thread may hold.
      mailPool: int
      /// Bits of a name that say the node.
      nodeBits: int
      /// Bits of a name that count how often its slot has been reused.
      generationBits: int
      /// How many reports may wait to be sent: a core with any sends one
      /// to whatever the parent wires to `reports` when a thread starts,
      /// ends or faults, and when a message is undelivered. None when
      /// zero.
      reports: int
      /// Whether the core has the debug port: messages that write its code,
      /// start, stop and resume a thread and read one that is stopped.
      debug: bool
      /// Instructions the code memory holds when it can be written, a
      /// power of two; the program's own size otherwise.
      codeWords: int
      /// Cycles a thread may keep the core while another waits its turn. A
      /// thread runs an instruction a cycle for that long, and for as long
      /// after as nothing waits; it gives way at once to a thread that is
      /// woken or being made, and leaves on its own when it must wait or
      /// ends. Zero is one instruction a turn, every thread in the ring
      /// after every instruction.
      slice: int }

    /// `slots` threads, every memory in block RAM, among sixteen nodes.
    static member allBlock(slots: int) : ForthBuild =
        { slots = slots
          records = InBlock
          dataStack = InBlock
          returnStack = InBlock
          answers = InBlock
          code = InBlock
          ring = InBlock
          mailboxes = InBlock
          mailPool = 8 * slots
          nodeBits = 4
          generationBits = 4
          reports = 0
          debug = false
          codeWords = 0
          slice = 256 }

    /// How this build lays a thread's name in a cell of `cellWidth` bits.
    member this.names(cellWidth: int) : NameLayout =
        { cellWidth = cellWidth
          generationBits = this.generationBits
          slotBits = bitsToHold this.slots
          nodeBits = this.nodeBits }

/// A core's boundary: the kind's own ports, its messages, its address,
/// and the two signs that something went wrong.
type ForthCore<'ports> =
    { ports: 'ports
      /// Messages for this core's threads and its thread creator, those its
      /// threads send to other nodes, and its number.
      messages: MessagePorts
      /// This core's thread creator as a destination: what a parent wires
      /// to a destination of whichever core starts threads here.
      address: Expr
      /// A thread overran a stack and was stopped. Stays up.
      fault: Expr
      /// A message was for a thread that is not there. Stays up.
      undelivered: Expr
      /// Where this core's reports go, when its build asks for them.
      reports: Input option
      /// The debug port's messages, when the build has it.
      debug: MessagePorts option
      /// With the debug port: up for the cycle a thread of this core runs
      /// a break.
      breaking: Expr option
      /// With the debug port: a cycle of this, while the core's freeze
      /// setting is on, stops its ring being popped until the host lets
      /// it go. A parent wires every core's `breaking` to every `freeze`.
      freeze: Input option }

let private memoryOf (storage: MemoryStorage) (name: string) (addressBits: int) (wordBits: int) =
    match storage with
    | InBlock -> blockMem name addressBits wordBits
    | InLutMemory -> distributedMem name addressBits wordBits

/// The word at `address`, a cycle later, as a wire called `name`.
let private readOf (storage: MemoryStorage) (memory: Mem) (name: string) (wordBits: int) (address: Expr) : Expr =
    let word = wire name wordBits

    match storage with
    | InBlock -> (memReadPort memory address).data ==> word
    | InLutMemory ->
        let held = reg $"{name}_held" wordBits
        memRead memory address ==> held
        held ==> word

    word

/// A core of `kind` running `program`, built as `build` says.
let forthCore (build: ForthBuild) (kind: ForthKind<'ports>) (program: ForthProgram) : TypedModule<ForthCore<'ports>> =
    let name = kind.kind.name
    let cellWidth = kind.kind.cellWidth
    let slots = build.slots
    let slotBits = bitsToHold slots
    let countBits = bitsToHold (slots + 1)
    let dataBits = bitsToHold (kind.depths.data + 1)
    let returnBits = bitsToHold (kind.depths.returns + 1)
    let generationBits = build.generationBits
    let recordWidth = addressWidth + cellWidth + dataBits + returnBits + 1 + generationBits
    let operations = externalOperations kind.kind
    let names = build.names cellWidth

    if build.mailPool < kind.depths.mailbox then
        failwith $"core kind '{name}': a thread may hold %d{kind.depths.mailbox} cells of messages and the core's pool is %d{build.mailPool}"

    if generationBits < 1 || build.nodeBits < 1 then
        failwith $"core kind '{name}': a name has one bit of generation count and one of node at least"

    if names.width > cellWidth then
        failwith $"core kind '{name}': a name is %d{names.width} bits (node, slot, generation count) and a cell is %d{cellWidth}"

    if build.reports <> 0 && build.reports < 4 then
        failwith $"core kind '{name}': %d{build.reports} reports may wait; a core that reports keeps room for four at least"

    if program.messageCells > kind.depths.message then
        failwith $"core kind '{name}': the program sends a message of %d{program.messageCells} cells and the kind states %d{kind.depths.message}"

    if slots < 2 || slots <> (1 <<< slotBits) then
        failwith $"core kind '{name}': %d{slots} slots; the ring wraps by overflow, so the count is a power of two, two at least"

    if program.instructions.Length > (1 <<< addressWidth) then
        failwith $"core kind '{name}': %d{program.instructions.Length} instructions; a core holds %d{1 <<< addressWidth}"

    if program.dataDepth > kind.depths.data then
        failwith $"core kind '{name}': the program's data stack reaches %d{program.dataDepth} cells and the kind states %d{kind.depths.data}"

    if program.returnDepth > kind.depths.returns then
        failwith $"core kind '{name}': the program's return stack reaches %d{program.returnDepth} cells and the kind states %d{kind.depths.returns}"

    let words =
        let encoded = program.instructions |> Array.map (encode >> uint64)
        let size = if build.debug then build.codeWords else 1 <<< max 1 (ceilLog2 encoded.Length)

        if size < encoded.Length || size <> (1 <<< ceilLog2 size) then
            failwith $"core kind '{name}': a code memory of %d{size} instructions; it is a power of two that holds the program's %d{encoded.Length}"

        Array.append encoded (Array.create (size - encoded.Length) (uint64 (encode (Jump 0))))

    let fetchBits = ceilLog2 words.Length
    let reached = ResizeArray<ForthPort * LayerPort list>()

    let answerCells =
        kind.kind.ports
        |> List.map (function
            | StreamIn(_, fields) -> fields.Length
            | _ -> 1)
        |> List.fold max 1

    let answerWidth = answerCells * cellWidth + 1

    defModule
        name
        (fun p ->
            reached.Clear()

            { ports = kind.declare p (fun port pins -> reached.Add(port, pins))
              messages = messagePorts p "messages" cellWidth build.nodeBits
              address = p.outPort "address" cellWidth
              fault = p.outPort "fault" 1
              undelivered = p.outPort "undelivered" 1
              reports = if build.reports > 0 then Some(p.inPort "reports" cellWidth) else None
              debug = if build.debug then Some(messagePorts p "debug" cellWidth build.nodeBits) else None
              breaking = if build.debug then Some(p.outPort "breaking" 1) else None
              freeze = if build.debug then Some(p.inPort "freeze" 1) else None })
        (fun io ->
            let pack (pc: Expr) (top: Expr) (dataPointer: Expr) (returnPointer: Expr) (awaiting: Expr) (generation: Expr) =
                cat generation (cat awaiting (cat returnPointer (cat dataPointer (cat top pc))))

            let records = memoryOf build.records "records" slotBits recordWidth
            let dataStack = memoryOf build.dataStack "data_stack" (slotBits + dataBits) cellWidth
            let returnStack = memoryOf build.returnStack "return_stack" (slotBits + returnBits) cellWidth
            let answers = memoryOf build.answers "answers" slotBits answerWidth
            let ring = memoryOf build.ring "ring" slotBits slotBits
            let freeRing = memoryOf build.ring "free_ring" slotBits slotBits
            let poolBits = bitsToHold build.mailPool
            let poolCountBits = bitsToHold (build.mailPool + 1)
            let mailbox = memoryOf build.mailboxes "mailbox" poolBits (cellWidth + 1)
            let mailLinks = memoryOf build.mailboxes "mail_links" poolBits poolBits
            let mailFree = memoryOf build.mailboxes "mail_free" poolBits poolBits
            let pointersWidth = 2 * poolBits + poolCountBits + 1
            let mailPointers = memoryOf build.mailboxes "mail_pointers" slotBits pointersWidth
            let generations = memoryOf build.mailboxes "generations" slotBits (generationBits + 1)

            let code =
                match build.debug, build.code with
                | true, InBlock -> preloadedBlockMem "code" fetchBits instructionWidth words
                | true, InLutMemory -> preloadedDistributedMem "code" fetchBits instructionWidth words
                | false, InBlock -> blockRom "code" instructionWidth words
                | false, InLutMemory -> distributedRom "code" instructionWidth words

            let wakeValid = wireBit "wake_valid"
            let wakeSlot = wire "wake_slot" slotBits
            let wakeAnswer = wire "wake_answer" answerWidth

            let turn = wireBit "turn"
            let stays = wireBit "stays"
            let canTake = wireBit "can_take"
            let debugWants = wireBit "debug_wants"
            let starts = wireBit "starts"
            let ends = wireBit "ends"
            let slot3 = reg "slot_3" slotBits

            // Free slots: those never used, counted, and those threads have
            // left, in a ring read one ahead.
            let fresh = reg "free_fresh" countBits
            let freeHead = reg "free_head" slotBits
            let freeTail = reg "free_tail" slotBits
            let freeCount = reg "free_count" countBits
            let freeNext = reg "free_next" slotBits
            let freeNextValid = regBit "free_next_valid"
            let freeFetching = regBit "free_fetching"
            let freeRead = readOf build.ring freeRing "free_read" slotBits freeHead
            memWrite freeRing freeTail slot3 ends
            If ends (fun () -> (freeTail + 1UL) ==> freeTail)
            let freeFetch = wireBit "free_fetch"
            (bnot freeNextValid &&& bnot freeFetching &&& bnot (eq freeCount 0UL)) ==> freeFetch
            freeFetch ==> freeFetching

            let freeUsed = wireBit "free_used"

            ifElse
                [ freeFetching,
                  (fun () ->
                      freeRead ==> freeNext
                      1UL ==> freeNextValid
                      (freeHead + 1UL) ==> freeHead)
                  freeUsed, (fun () -> 0UL ==> freeNextValid) ]

            ifElse
                [ ends &&& bnot freeFetching, (fun () -> (freeCount + 1UL) ==> freeCount)
                  freeFetching &&& bnot ends, (fun () -> (freeCount - 1UL) ==> freeCount) ]

            let freeSlot = wire "free_slot" slotBits
            mux freeNextValid freeNext (slice (slotBits - 1) 0 fresh) ==> freeSlot
            let freeThere = wireBit "free_there"
            (freeNextValid ||| bnot (eq fresh (uint64 slots))) ==> freeThere

            // Messages in: those from the network and those this core's
            // own threads send to it, a message at a time. A message's
            // first beat is its destination, which is kept for its cells.
            let node = io.messages.node
            let localReady = wireBit "send_local_ready"
            registerStreamReady localReady

            let localMessages: Stream<Expr list> =
                { payload = [ wire "send_local_cell" cellWidth; wireBit "send_local_last" ]
                  valid = wireBit "send_local_valid"
                  ready = localReady
                  layout = messageLayout cellWidth }

            // Two beats between the network and the core: what keeps the
            // network's wires from running on into the pool's.
            let arriving = streamSource io.messages.arriving |> streamFifo "arrive_queue" 2
            let debugStart: Stream<Expr list> option =
                if build.debug then
                    let ready = wireBit "debug_start_ready"
                    registerStreamReady ready

                    Some
                        { payload = [ wire "debug_start_cell" cellWidth; wireBit "debug_start_last" ]
                          valid = wireBit "debug_start_valid"
                          ready = ready
                          layout = messageLayout cellWidth }
                else
                    None

            let accepted = messageMerge "inbox" ([ arriving; localMessages ] @ Option.toList debugStart)
            let acceptInside = regBit "accept_inside"
            let beatValid = wireBit "accept_valid"
            (accepted.valid &&& acceptInside) ==> beatValid
            let beatDestination = reg "accept_destination" cellWidth
            let beatCell = wire "accept_cell" cellWidth
            accepted.payload[0] ==> beatCell
            let beatLast = wireBit "accept_last"
            accepted.payload[1] ==> beatLast
            let toGeneration = wire "accept_generation" generationBits
            slice (generationBits - 1) 0 beatDestination ==> toGeneration
            let toSlot = wire "accept_slot" slotBits
            slice (generationBits + slotBits - 1) generationBits beatDestination ==> toSlot
            let toCreator = wireBit "accept_creator"
            slice (generationBits + slotBits) (generationBits + slotBits) beatDestination ==> toCreator
            let toNode = wire "accept_node" build.nodeBits
            slice (cellWidth - 1) (cellWidth - build.nodeBits) beatDestination ==> toNode
            let elsewhere = wireBit "accept_elsewhere"
            bnot (eq toNode node) ==> elsewhere
            let acceptTake = wireBit "accept_take"
            let acceptHead = wireBit "accept_head"
            (accepted.valid &&& bnot acceptInside) ==> acceptHead
            (acceptTake ||| acceptHead) ==> accepted.ready

            ifElse
                [ acceptHead,
                  (fun () ->
                      beatCell ==> beatDestination
                      bnot beatLast ==> acceptInside)
                  acceptTake, (fun () -> bnot beatLast ==> acceptInside) ]

            // The mailboxes: one event at a time. A thread asking for a
            // cell, a beat for a thread, or a slot being made new.
            let mailState = reg "mail_state" 2
            let mailKind = reg "mail_kind" 2
            let mailSlot = reg "mail_slot" slotBits
            let mailCell = reg "mail_cell" (cellWidth + 1)
            let mailIdle = wireBit "mail_idle"
            let mailReclaiming = wireBit "mail_reclaiming"
            (eq mailState 0UL &&& bnot mailReclaiming) ==> mailIdle
            let mailLooks = wireBit "mail_looks"
            eq mailState 1UL ==> mailLooks
            let mailStalled = regBit "mail_stalled"
            let receiveAsks = wireBit "receive_asks"

            // The thread creator: a message to this core makes a thread at
            // the address in its first cell and pushes each cell after it.
            let buildActive = regBit "build_active"
            let buildSlot = reg "build_slot" slotBits
            let buildWait = reg "build_wait" 2
            let buildWanted = wireBit "build_wanted"
            (beatValid &&& bnot elsewhere &&& toCreator) ==> buildWanted
            let buildTake = wireBit "build_take"

            let reportsRoomy = wireBit "reports_roomy"
            let reportsFull = wireBit "reports_full"

            let buildWants = wireBit "build_wants"

            (buildWanted &&& eq buildWait 0UL &&& (buildActive ||| (freeThere &&& mailIdle)) &&& (bnot beatLast ||| reportsRoomy))
            ==> buildWants

            (buildWants &&& bnot wakeValid &&& canTake) ==> buildTake

            let buildFirst = wireBit "build_first"
            (buildTake &&& bnot buildActive) ==> buildFirst
            let buildInto = wire "build_into" slotBits
            mux buildActive buildSlot freeSlot ==> buildInto

            ifElse
                [ buildTake, (fun () -> 3UL ==> buildWait)
                  bnot (eq buildWait 0UL), (fun () -> (buildWait - 1UL) ==> buildWait) ]

            If buildTake (fun () ->
                bnot beatLast ==> buildActive
                buildInto ==> buildSlot)

            (buildFirst &&& freeNextValid) ==> freeUsed
            If (buildFirst &&& bnot freeNextValid) (fun () -> (fresh + 1UL) ==> fresh)

            // The debug port: one command at a time, each a message. It
            // writes an instruction, starts a thread, resumes a stopped
            // one at an address, or reads a stopped one, borrowing a
            // turn for the last two. A thread that runs a break is told
            // of to whoever sent the last command.
            let debugTake = wireBit "debug_take"
            let debugSlot = wire "debug_slot" slotBits
            let debugKind = wire "debug_kind" 2
            let debugIndex = wire "debug_index" dataBits
            let debugReturnIndex = wire "debug_return_index" returnBits
            let stopHeld = wireBit "debug_stop_held"
            let stepped = wireBit "debug_stepped"
            let substitutes = wireBit "debug_substitutes"
            let substitute = wire "debug_substitute" instructionWidth
            let frozen = wireBit "debug_frozen"
            let turnSlot = wire "debug_turn_slot" slotBits
            let turnSlotNext = wire "debug_turn_slot_next" slotBits
            let turnNext = wireBit "debug_turn_next"
            let debugAlive = wireBit "debug_alive"
            let turnThere = wireBit "debug_turn_there"
            let turnDone = wireBit "debug_turn_done"
            let debugAddress = wire "debug_address" addressWidth
            let debugDone = wireBit "debug_done"
            let breakHit = wireBit "break_hit"
            let breakFree = wireBit "break_free"
            let debugName = wire "debug_name" cellWidth
            let debugCore = wire "debug_core" cellWidth
            let seen = [ for part in [ "pc"; "top"; "pointer"; "next"; "return_pointer"; "return_top"; "state" ] -> wire $"debug_seen_{part}" cellWidth ]

            match io.debug, debugStart with
            | Some ports, Some start ->
                let commands = streamSource ports.arriving
                let state = reg "debug_state" 2
                let at = reg "debug_at" 3
                let replyTo = reg "debug_reply_to" cellWidth
                let operation = reg "debug_operation" cellWidth
                let first = reg "debug_first" cellWidth
                let second = reg "debug_second" cellWidth
                let outCells = [ for index in 0..7 -> reg $"debug_out_%d{index}" cellWidth ]
                let outCount = reg "debug_out_count" 4
                let outAt = reg "debug_out_at" 4
                let stops = memoryOf build.mailboxes "debug_stops" slotBits 1
                let dropped = memoryOf build.mailboxes "debug_dropped" slotBits 2
                let settle = reg "debug_settle" 3
                let stepArmed = regBit "debug_step_armed"
                let stepSlot = reg "debug_step_slot" slotBits
                let subArmed = regBit "debug_sub_armed"
                let subSlot = reg "debug_sub_slot" slotBits
                let subWord = reg "debug_sub_word" instructionWidth
                let freezing = regBit "debug_freezing"
                let froze = regBit "debug_froze"
                let startAt = regBit "debug_start_at"
                let broke = regBit "debug_broke"
                let brokeName = reg "debug_broke_name" cellWidth
                let brokePc = reg "debug_broke_pc" cellWidth
                let parsing = wireBit "debug_parsing"
                eq state 0UL ==> parsing
                parsing ==> commands.ready
                let acting = wireBit "debug_acting"
                eq state 1UL ==> acting
                let is (code: uint64) = eq operation code
                let borrows = wireBit "debug_borrows"
                slice (slotBits - 1) 0 first ==> debugSlot
                // A stop bit a slot, and beside the dropped bit whether the
                // slot holds a thread, in memory. A resume
                // or a step first clears the stop or arms the step, then
                // waits out the turns already under way before it reads
                // whether the thread fell out of the ring and must rejoin.
                let slotState = readOf build.mailboxes dropped "debug_slot_state" 2 debugSlot
                let wasDropped = wireBit "debug_was_dropped"
                slice 0 0 slotState ==> wasDropped
                slice 1 1 slotState ==> debugAlive
                let stopWrites = wireBit "debug_stop_writes"
                let unsettled = wireBit "debug_unsettled"
                eq settle 0UL ==> unsettled
                (acting &&& (is 5UL ||| (is 6UL &&& unsettled)) &&& bnot starts) ==> stopWrites
                memWrite stops (mux starts slot3 debugSlot) (mux starts (lit 0UL 1) (is 5UL)) (starts ||| stopWrites)
                let stepArms = wireBit "debug_step_arms"
                (acting &&& is 7UL &&& unsettled) ==> stepArms
                let settled = wireBit "debug_settled"
                (acting &&& (is 6UL ||| is 7UL) &&& eq settle 4UL) ==> settled
                let rejoins = wireBit "debug_rejoins"
                (settled &&& wasDropped) ==> rejoins
                let rejoining = wireBit "debug_rejoining"
                (eq state 2UL &&& (is 6UL ||| is 7UL)) ==> rejoining
                memWrite dropped turnSlot (cat (bnot ends) stopHeld) (stopHeld ||| starts ||| ends ||| (debugDone &&& rejoining))

                If (acting &&& (is 6UL ||| is 7UL) &&& bnot (eq settle 4UL)) (fun () ->
                    If (bnot unsettled ||| stopWrites ||| stepArms) (fun () -> (settle + 1UL) ==> settle))

                ((acting &&& (is 3UL ||| is 4UL ||| is 8UL)) ||| rejoins) ==> borrows
                borrows ==> debugWants
                (borrows &&& bnot wakeValid &&& bnot buildTake &&& canTake) ==> debugTake
                mux (is 4UL) (lit 3UL 2) (mux (is 3UL) (lit 2UL 2) (mux (is 8UL) (lit 1UL 2) (lit 0UL 2))) ==> debugKind
                slice (dataBits - 1) 0 second ==> debugIndex
                slice (returnBits - 1) 0 second ==> debugReturnIndex
                let heldBit = readOf build.mailboxes stops "debug_held_bit" 1 turnSlotNext
                let passes = wireBit "debug_passes"
                (stepArmed &&& eq stepSlot turnSlot) ==> passes
                (turnThere &&& heldBit &&& bnot passes) ==> stopHeld
                (turnThere &&& passes) ==> stepped
                let subHit = regBit "debug_sub_hit"
                (turnNext &&& subArmed &&& eq subSlot turnSlotNext) ==> subHit
                subHit ==> substitutes
                subWord ==> substitute
                froze ==> frozen
                If (turnDone &&& stepped) (fun () -> 0UL ==> stepArmed)

                ifElse
                    [ acting &&& is 8UL, (fun () ->
                          1UL ==> subArmed
                          debugSlot ==> subSlot
                          slice (instructionWidth - 1) 0 second ==> subWord)
                      turnDone &&& substitutes, (fun () -> 0UL ==> subArmed) ]

                If stepArms (fun () ->
                    1UL ==> stepArmed
                    debugSlot ==> stepSlot)

                let freezeIn = io.freeze |> Option.defaultValue (lit 0UL 1)

                ifElse
                    [ acting &&& is 10UL, (fun () -> 0UL ==> froze)
                      freezeIn &&& freezing, (fun () -> 1UL ==> froze) ]

                If (acting &&& is 9UL) (fun () -> slice 0 0 first ==> freezing)
                io.breaking |> Option.iter (fun out -> breakHit ==> out)
                slice (addressWidth - 1) 0 second ==> debugAddress
                memWrite code (slice (fetchBits - 1) 0 first) (slice (instructionWidth - 1) 0 second) (acting &&& is 1UL)
                (acting &&& is 2UL) ==> start.valid
                mux startAt (slice (cellWidth - 1) 0 first) debugCore ==> start.payload[0]
                startAt ==> start.payload[1]
                let startMoves = wireBit "debug_start_moves"
                (acting &&& is 2UL &&& start.ready) ==> startMoves
                If startMoves (fun () -> bnot startAt ==> startAt)
                let outLast = wireBit "debug_out_last"
                eq (outAt + 1UL) outCount ==> outLast
                let outLastBit = wire "debug_out_last_bit" 1
                outLast ==> outLastBit
                let outCell = wire "debug_out_cell" cellWidth
                selectIndexed outAt outCells ==> outCell
                streamDrive ports.leaving (eq state 3UL) [ outCell; outLastBit ]
                let outMoves = wireBit "debug_out_moves"
                (eq state 3UL &&& ports.leaving.ready) ==> outMoves
                let tells = wireBit "debug_tells"
                (parsing &&& bnot commands.valid &&& eq at 0UL &&& broke) ==> tells
                bnot broke ==> breakFree

                let load (cells: Expr list) =
                    for cell, value in List.zip outCells (cells @ List.replicate (8 - cells.Length) (lit 0UL cellWidth)) do
                        value ==> cell

                    uint64 cells.Length ==> outCount
                    0UL ==> outAt
                    3UL ==> state


                ifElse
                    [ breakHit,
                      (fun () ->
                          1UL ==> broke
                          debugName ==> brokeName
                          seen[0] ==> brokePc)
                      tells, (fun () -> 0UL ==> broke) ]

                ifElse
                    [ parsing &&& commands.valid,
                      (fun () ->
                          (at + 1UL) ==> at
                          If (eq at 1UL) (fun () -> commands.payload[0] ==> replyTo)
                          If (eq at 2UL) (fun () -> commands.payload[0] ==> operation)
                          If (eq at 3UL) (fun () -> commands.payload[0] ==> first)
                          If (eq at 4UL) (fun () -> commands.payload[0] ==> second)

                          If commands.payload[1] (fun () ->
                              0UL ==> at
                              0UL ==> settle
                              1UL ==> state))
                      tells, (fun () -> load [ replyTo; lit 0xBUL cellWidth; brokeName; brokePc ])
                      acting &&& (is 1UL ||| (startMoves &&& startAt)), (fun () -> 0UL ==> state)
                      debugTake, (fun () -> 2UL ==> state)
                      (acting &&& is 5UL &&& stopWrites) ||| (settled &&& bnot wasDropped), (fun () -> 0UL ==> state)
                      acting &&& bnot (is 2UL ||| is 3UL ||| is 4UL ||| is 5UL ||| is 6UL ||| is 7UL ||| is 8UL), (fun () -> 0UL ==> state)
                      eq state 2UL &&& debugDone,
                      (fun () ->
                          ifElse
                              [ is 4UL, (fun () -> load (replyTo :: seen))
                                otherwise, (fun () -> 0UL ==> state) ])
                      outMoves,
                      (fun () ->
                          (outAt + 1UL) ==> outAt
                          If outLast (fun () -> 0UL ==> state)) ]
            | _ ->
                lit 0UL 1 ==> debugTake
                lit 0UL 1 ==> debugWants
                lit 0UL slotBits ==> debugSlot
                lit 0UL 2 ==> debugKind
                lit 0UL dataBits ==> debugIndex
                lit 0UL returnBits ==> debugReturnIndex
                lit 0UL 1 ==> stopHeld
                lit 0UL 1 ==> stepped
                lit 0UL 1 ==> substitutes
                lit 0UL instructionWidth ==> substitute
                lit 0UL 1 ==> frozen
                lit 0UL addressWidth ==> debugAddress
                lit 0UL 1 ==> breakFree
                lit 0UL 1 ==> debugAlive

            let head = reg "ring_head" slotBits
            let tail = reg "ring_tail" slotBits
            let waiting = reg "ring_waiting" countBits
            let ringHolds = bnot (eq waiting 0UL)
            let pop = wireBit "ring_pop"
            let ringGoes = wireBit "ring_goes"
            (ringHolds &&& bnot frozen &&& canTake) ==> ringGoes
            (bnot wakeValid &&& bnot buildTake &&& bnot debugTake &&& ringGoes) ==> pop
            let headNext = wire "ring_head_next" slotBits
            mux pop (head + 1UL) head ==> headNext
            headNext ==> head
            let ringRead = readOf build.ring ring "ring_read" slotBits headNext
            let push = wireBit "ring_push"
            let pushed = wire "ring_pushed" slotBits
            let bypass = regBit "ring_bypass"
            let bypassed = reg "ring_bypassed" slotBits
            (push &&& eq tail headNext) ==> bypass
            pushed ==> bypassed
            let headSlot = wire "ring_head_slot" slotBits
            mux bypass bypassed ringRead ==> headSlot
            memWrite ring tail pushed push
            If push (fun () -> (tail + 1UL) ==> tail)

            ifElse
                [ push &&& bnot pop, (fun () -> (waiting + 1UL) ==> waiting)
                  pop &&& bnot push, (fun () -> (waiting - 1UL) ==> waiting) ]

            // Three stages. The first takes a thread: one a port has woken,
            // one being made, one the debug port asks for, or the next in
            // the ring. The second holds it while its record is read, and
            // there it waits, staged, for as long as the third keeps the
            // thread it has. The third runs an instruction, and may keep
            // its thread and run the next.
            let take = wireBit "take"
            (wakeValid ||| buildTake ||| debugTake ||| ringGoes) ==> take
            let valid2 = regBit "valid_2"
            let slot2 = reg "slot_2" slotBits
            let building2 = regBit "building_2"
            let first2 = regBit "building_first_2"
            let last2 = regBit "building_last_2"
            let cell2 = reg "building_cell_2" cellWidth
            let debugging2 = regBit "debugging_2"
            let debugging3 = regBit "debugging_3"
            let debugRead2 = regBit "debug_read_2"
            let woke2 = regBit "woke_2"
            let hold2 = wireBit "stage_2_held"
            bnot hold2 ==> canTake
            let slot1 = wire "slot_1" slotBits
            mux hold2 slot2 (mux wakeValid wakeSlot (mux buildTake buildInto (mux debugTake debugSlot headSlot))) ==> slot1

            If canTake (fun () ->
                take ==> valid2
                slot1 ==> slot2
                buildTake ==> building2
                buildFirst ==> first2
                beatLast ==> last2
                beatCell ==> cell2
                debugTake ==> debugging2
                (debugTake &&& eq debugKind 3UL) ==> debugRead2
                wakeValid ==> woke2)

            mux stays slot3 slot2 ==> turnSlotNext
            (bnot stays &&& valid2 &&& bnot building2 &&& bnot debugging2) ==> turnNext

            memWrite answers wakeSlot wakeAnswer wakeValid
            let recordRead = readOf build.records records "record_read" recordWidth slot1

            let field (source: Expr) (low: int) (bits: int) = slice (low + bits - 1) low source
            let pcOf (source: Expr) = field source 0 addressWidth
            let topOf (source: Expr) = field source addressWidth cellWidth
            let dataPointerOf (source: Expr) = field source (addressWidth + cellWidth) dataBits
            let returnPointerOf (source: Expr) = field source (addressWidth + cellWidth + dataBits) returnBits
            let awaitingOf (source: Expr) = field source (addressWidth + cellWidth + dataBits + returnBits) 1
            let generationOf (source: Expr) = field source (recordWidth - generationBits) generationBits

            let valid3 = regBit "valid_3"
            let building3 = regBit "building_3"
            let first3 = regBit "building_first_3"
            let last3 = regBit "building_last_3"
            let cell3 = reg "building_cell_3" cellWidth
            let held = reg "record_held" recordWidth
            let advances = wireBit "stage_2_advances"
            (valid2 &&& bnot hold2) ==> advances
            (stays ||| advances) ==> valid3
            (advances &&& building2) ==> building3
            (advances &&& debugging2) ==> debugging3

            If (bnot stays) (fun () ->
                slot2 ==> slot3
                first2 ==> first3
                last2 ==> last3
                cell2 ==> cell3)

            // What the third stage reads: for a thread arriving, where its
            // record says; for the thread it keeps, where the instruction
            // it has just run leaves things.
            let fetch = wire "fetch_address" fetchBits
            let fetched = readOf build.code code "fetched" instructionWidth fetch
            let instruction = wire "instruction" instructionWidth
            mux substitutes substitute fetched ==> instruction
            let nextAt = wire "next_at" (slotBits + dataBits)
            let nextRead = readOf build.dataStack dataStack "next_read" cellWidth nextAt
            let returnTopAt = wire "return_top_at" (slotBits + returnBits)
            let returnTopRead = readOf build.returnStack returnStack "return_top_read" cellWidth returnTopAt
            let answerAt = wire "answer_at" slotBits
            mux stays slot3 slot2 ==> answerAt
            let answer = readOf build.answers answers "answer" answerWidth answerAt
            // A cell the kept thread wrote this cycle is not yet in the
            // memory its next instruction reads, so it is handed on.
            let nextKept = regBit "next_kept"
            let nextCell = reg "next_kept_cell" cellWidth
            let next = wire "next" cellWidth
            mux nextKept nextCell nextRead ==> next
            let returnKept = regBit "return_top_kept"
            let returnKeptCell = reg "return_top_kept_cell" cellWidth
            let returnTop = wire "return_top" cellWidth
            mux returnKept returnKeptCell returnTopRead ==> returnTop

            let pc = wire "pc" addressWidth
            pcOf held ==> pc
            let top = wire "top" cellWidth
            topOf held ==> top
            let dataPointer = wire "data_pointer" dataBits
            dataPointerOf held ==> dataPointer
            let returnPointer = wire "return_pointer" returnBits
            returnPointerOf held ==> returnPointer
            let awaiting = wireBit "awaiting"
            awaitingOf held ==> awaiting
            let generation = wire "generation" generationBits
            generationOf held ==> generation

            let flag position = slice position position instruction
            let group = slice 14 13 instruction
            let isLiteral = flag 15
            let plain = bnot isLiteral
            let isJump = plain &&& eq group 0UL
            let isBranch = plain &&& eq group 1UL
            let isCall = plain &&& eq group 2UL
            let isCompute = plain &&& eq group 3UL &&& bnot (flag 12)
            let isExternal = plain &&& eq group 3UL &&& flag 12
            let returns = (isCompute ||| isExternal) &&& flag 11
            let target = slice (addressWidth - 1) 0 instruction
            let externalIndex = slice (externalIndexWidth - 1) 0 instruction
            let takesResult = flag 10

            slot3 ==> turnSlot
            (valid3 &&& bnot building3 &&& bnot debugging3) ==> turnThere
            (turnThere &&& bnot stopHeld) ==> turn
            (valid3 &&& debugging3) ==> debugDone
            let resumed = wireBit "debug_resumed"
            (debugDone &&& (eq debugKind 1UL ||| eq debugKind 2UL)) ==> resumed
            let rejoined = wireBit "debug_rejoined"
            (debugDone &&& bnot (eq debugKind 3UL)) ==> rejoined
            (valid3 &&& building3 &&& first3) ==> starts
            let pushes = wireBit "pushes"
            (valid3 &&& building3 &&& bnot first3) ==> pushes

            let indexed = List.indexed operations
            let indexOf (wanted: ExternalOperation) = indexed |> List.find (snd >> (=) wanted) |> fst
            let named (index: int) = eq externalIndex (uint64 index)
            let anyOf (indices: int list) = indices |> List.fold (fun any index -> any ||| named index) (lit 0UL 1)

            let laterTakes =
                [ for index, operation in indexed do
                      match operation with
                      | TakeField(_, field, _) when field > 0 -> yield index, field
                      | _ -> () ]

            let puts =
                [ for index, operation in indexed do
                      match operation with
                      | PutField _
                      | SendTo
                      | SendCell _ -> yield index
                      | _ -> () ]

            let isOwnName = wireBit "is_own_name"
            named (indexOf OwnName) ==> isOwnName
            let isOwnCore = wireBit "is_own_core"
            named (indexOf OwnCore) ==> isOwnCore
            let isEnd = wireBit "is_end"
            named (indexOf EndThread) ==> isEnd
            let isReceive = wireBit "is_receive"
            named (indexOf Receive) ==> isReceive
            let bound =
                [ for port, pins in reached do
                      for pin in pins do
                          match pin with
                          | Bound address -> yield named (indexOf (PushDestination(portName port))), address
                          | _ -> () ]

            let isBound = wireBit "is_destination"
            bound |> List.fold (fun any (is, _) -> any ||| is) (lit 0UL 1) ==> isBound
            let isImmediate = wireBit "is_immediate"
            (isOwnName ||| isOwnCore ||| isEnd ||| isBound) ==> isImmediate
            let sendSpills = wireBit "send_spills"

            let isPut = wireBit "is_put"
            anyOf puts ==> isPut
            let isLaterTake = wireBit "is_later_take"
            anyOf (List.map fst laterTakes) ==> isLaterTake
            let putOpen = wireBit "put_open"
            let asks = wireBit "asks"
            (turn &&& isExternal &&& bnot isPut &&& bnot isLaterTake &&& bnot isImmediate &&& bnot awaiting) ==> asks
            let runs = wireBit "runs"
            let would = wireBit "would_run"

            (turn &&& (bnot isExternal ||| isLaterTake ||| isImmediate ||| (isPut &&& putOpen) ||| (bnot isPut &&& awaiting)))
            ==> would

            let leavesThread = wireBit "leaves_thread"
            let endWaits = wireBit "end_waits"
            (would &&& leavesThread &&& reportsFull) ==> endWaits
            (would &&& bnot endWaits) ==> runs
            let acceptDrops = wireBit "accept_dropped"
            let droppedFor = wire "accept_dropped_for" cellWidth
            let reportStarted = wireBit "report_started"
            let reportFaulted = wireBit "report_faulted"
            let reportName = wire "report_name" cellWidth

            // Reports: what happened, about which thread, and where; each
            // a message of three cells to wherever the parent says. A
            // start and an end are never lost: a thread's last beat and
            // its end wait for room. A fault and an undelivered message
            // are reported when there is room.
            let reportMessages: Stream<Expr list> option =
                match io.reports with
                | None ->
                    lit 1UL 1 ==> reportsRoomy
                    lit 0UL 1 ==> reportsFull
                    None
                | Some address ->
                    let depth = uint64 build.reports
                    let held = reg "reports_held" (bitsToHold (build.reports + 1))
                    let event = wireBit "report_event"
                    (reportStarted ||| ends ||| reportFaulted) ==> event
                    let code = wire "report_code" cellWidth

                    mux reportStarted (lit 1UL cellWidth) (mux ends (lit 2UL cellWidth) (mux reportFaulted (lit 3UL cellWidth) (lit 4UL cellWidth)))
                    ==> code

                    let about = wire "report_about" cellWidth
                    mux event reportName droppedFor ==> about
                    let detail = wire "report_detail" cellWidth
                    mux reportFaulted (pad cellWidth pc) (lit 0UL cellWidth) ==> detail
                    let pushing = wireBit "report_pushing"
                    ((event ||| acceptDrops) &&& bnot (eq held depth)) ==> pushing
                    let inReady = wireBit "report_in_ready"
                    registerStreamReady inReady
                    let cell = unsignedInt cellWidth

                    let waiting: Stream<Expr list> =
                        { payload = [ code; about; detail ]
                          valid = pushing
                          ready = inReady
                          layout = layoutOfList [ "code", cell; "about", cell; "detail", cell ] }

                    let queued = waiting |> streamFifo "reports_queue" build.reports
                    let at = reg "report_at" 2
                    let outReady = wireBit "report_out_ready"
                    registerStreamReady outReady
                    let beat = wire "report_cell" cellWidth
                    selectIndexed at (address :: queued.payload) ==> beat
                    let last = wireBit "report_last"
                    eq at 3UL ==> last
                    let moves = wireBit "report_moves"
                    (queued.valid &&& outReady) ==> moves
                    If moves (fun () -> (at + 1UL) ==> at)
                    let pops = wireBit "report_pops"
                    (moves &&& last) ==> pops
                    pops ==> queued.ready

                    ifElse
                        [ pushing &&& bnot pops, (fun () -> (held + 1UL) ==> held)
                          pops &&& bnot pushing, (fun () -> (held - 1UL) ==> held) ]

                    eq held depth ==> reportsFull
                    lt held (lit (depth - 2UL) (width held)) ==> reportsRoomy

                    Some
                        { payload = [ beat; last ]
                          valid = queued.valid
                          ready = outReady
                          layout = messageLayout cellWidth }

            (asks &&& isReceive) ==> receiveAsks

            let completes = wireBit "completes"

            let narrowed (wireName: string) (format: NumberFormat) (cell: Expr) =
                let bits = if format.totalWidth = cellWidth then cell else slice (format.totalWidth - 1) 0 cell
                let narrow = wire wireName (if format.signed then SInt format.totalWidth else UInt format.totalWidth)
                (if format.signed then asSInt bits else bits) ==> narrow
                narrow

            let widened (narrow: Expr) = asUInt (pad cellWidth narrow)
            let noAnswer = lit 0UL answerWidth
            let asAnswer (cells: Expr) = cat (lit 0UL (answerWidth - width cells)) cells

            // Each port hands back: its park, whether it is ready to wake
            // its thread, the wire that says it may, the thread, the
            // answer, and (a stream out) whether a put may go ahead.
            let devices =
                [ for port, pins in reached do
                      for pin in pins do
                          let portName = portName port

                          match pin with
                          | Asked socket ->
                              let pinsName = if port.IsWindow then $"{portName}_read" else portName
                              let index, operands =
                                  indexed
                                  |> List.pick (fun (index, operation) ->
                                      match operation with
                                      | Exchange(name, operands) when name = portName -> Some(index, operands)
                                      | _ -> None)

                              let busy = regBit $"{pinsName}_busy"
                              let requesting = regBit $"{pinsName}_requesting"
                              let asker = reg $"{pinsName}_asker" slotBits
                              let formats = socket.request.layout.fields
                              let cells = [ for fieldName, _ in formats -> reg $"{pinsName}_{fieldName}_cell" cellWidth ]
                              let parks = wireBit $"{pinsName}_parks"
                              (asks &&& named index &&& bnot busy) ==> parks
                              let sent = [ for (fieldName, format), cell in List.zip formats cells -> narrowed $"{pinsName}_{fieldName}_sent" format cell ]
                              streamDrive socket.request requesting sent
                              let response = streamSource socket.response
                              let landed = wireBit $"{pinsName}_landed"
                              landed ==> response.ready
                              let result = wire $"{pinsName}_result" cellWidth
                              widened (List.head (socket.response.layout.pack response.payload)) ==> result

                              ifElse
                                  [ parks,
                                    (fun () ->
                                        1UL ==> busy
                                        1UL ==> requesting
                                        slot3 ==> asker

                                        for cell, value in List.zip cells (if operands = 2 then [ next; top ] else [ top ]) do
                                            value ==> cell)
                                    landed,
                                    (fun () ->
                                        0UL ==> busy
                                        0UL ==> requesting)
                                    requesting &&& socket.request.ready, (fun () -> 0UL ==> requesting) ]

                              yield parks, busy &&& response.valid, landed, asker, asAnswer result, None
                          | Taken ports ->
                              let fields = ports.layout.fields
                              let index = indexOf (TakeField(portName, 0, fields.Length = 1))
                              let busy = regBit $"{portName}_busy"
                              let asker = reg $"{portName}_asker" slotBits
                              let parks = wireBit $"{portName}_parks"
                              (asks &&& named index &&& bnot busy) ==> parks
                              let source = streamSource ports
                              let landed = wireBit $"{portName}_landed"
                              landed ==> source.ready
                              let beat = wire $"{portName}_beat" (fields.Length * cellWidth)

                              ports.layout.pack source.payload
                              |> List.map widened
                              |> List.reduce (fun low high -> cat high low)
                              ==> beat

                              ifElse
                                  [ parks,
                                    (fun () ->
                                        1UL ==> busy
                                        slot3 ==> asker)
                                    landed, (fun () -> 0UL ==> busy) ]

                              yield parks, busy &&& source.valid, landed, asker, asAnswer beat, None
                          | Offered ports ->
                              let fields = ports.layout.fields
                              let offer = indexOf (Offer portName)
                              let claimed = regBit $"{portName}_claimed"
                              let claimant = reg $"{portName}_claimant" slotBits
                              let offering = regBit $"{portName}_offering"
                              let gone = regBit $"{portName}_gone"
                              let cells = [ for fieldName, _ in fields -> reg $"{portName}_{fieldName}_cell" cellWidth ]
                              let free = wireBit $"{portName}_free"
                              (bnot claimed ||| eq claimant slot3) ==> free
                              let parks = wireBit $"{portName}_parks"
                              (asks &&& named offer &&& free) ==> parks
                              let landed = wireBit $"{portName}_landed"
                              streamDrive ports offering [ for (fieldName, format), cell in List.zip fields cells -> narrowed $"{portName}_{fieldName}_sent" format cell ]

                              ifElse
                                  [ yield
                                        parks,
                                        (fun () ->
                                            1UL ==> claimed
                                            slot3 ==> claimant
                                            1UL ==> offering
                                            top ==> cells[0])
                                    yield
                                        offering &&& ports.ready,
                                        (fun () ->
                                            0UL ==> offering
                                            1UL ==> gone)
                                    yield
                                        landed,
                                        (fun () ->
                                            0UL ==> gone
                                            0UL ==> claimed)
                                    for field in 1 .. fields.Length - 1 do
                                        yield
                                            completes &&& isExternal &&& named (indexOf (PutField(portName, field))),
                                            (fun () ->
                                                1UL ==> claimed
                                                slot3 ==> claimant
                                                top ==> cells[field]) ]

                              let mine = [ for field in 1 .. fields.Length - 1 -> indexOf (PutField(portName, field)) ]
                              yield parks, gone, landed, claimant, noAnswer, Some(anyOf mine &&& free)
                          | Written ports ->
                              let index = indexOf (WriteWord portName)
                              let pinsName = $"{portName}_write"
                              let busy = regBit $"{pinsName}_busy"
                              let requesting = regBit $"{pinsName}_requesting"
                              let gone = regBit $"{pinsName}_gone"
                              let asker = reg $"{pinsName}_asker" slotBits
                              let indexCell = reg $"{pinsName}_index_cell" cellWidth
                              let wordCell = reg $"{pinsName}_word_cell" cellWidth
                              let parks = wireBit $"{pinsName}_parks"
                              (asks &&& named index &&& bnot busy) ==> parks
                              let landed = wireBit $"{pinsName}_landed"
                              let fields = ports.layout.fields

                              streamDrive
                                  ports
                                  requesting
                                  [ narrowed $"{pinsName}_index_sent" (snd fields[0]) indexCell
                                    narrowed $"{pinsName}_word_sent" (snd fields[1]) wordCell ]

                              ifElse
                                  [ parks,
                                    (fun () ->
                                        1UL ==> busy
                                        1UL ==> requesting
                                        slot3 ==> asker
                                        top ==> indexCell
                                        next ==> wordCell)
                                    requesting &&& ports.ready,
                                    (fun () ->
                                        0UL ==> requesting
                                        1UL ==> gone)
                                    landed,
                                    (fun () ->
                                        0UL ==> gone
                                        0UL ==> busy) ]

                              yield parks, gone, landed, asker, noAnswer, None
                          | Bound _ -> ()

                  // A break: the thread stops as a parked thread does, with
                  // nothing to wake it but the debug port.
                  let breaks = wireBit "break_parks"
                  (asks &&& named (indexOf Break) &&& breakFree) ==> breaks
                  breaks ==> breakHit
                  yield breaks, lit 0UL 1, wireBit "break_landed", slot3, noAnswer, None

                  // Sending: one thread holds the message being made from
                  // its destination to its first cell, which lets it go.
                  // It is filled as a stack and emptied from the bottom,
                  // so its cells leave in the order they were written.
                  let claimed = regBit "send_claimed"
                  let claimant = reg "send_claimant" slotBits
                  let destination = reg "send_destination" cellWidth
                  let countBits = bitsToHold (kind.depths.message + 1)
                  let count = reg "send_count" countBits
                  let made = [ for index in 0 .. kind.depths.message - 1 -> reg $"send_made_%d{index}" cellWidth ]
                  let leaving = regBit "send_leaving"
                  let heading = regBit "send_heading"
                  let at = reg "send_at" countBits
                  let isCell = wireBit "send_is_cell"
                  (named (indexOf (SendCell false)) ||| named (indexOf (SendCell true))) ==> isCell
                  let mine = wireBit "send_mine"
                  (claimed &&& eq claimant slot3 &&& bnot leaving) ==> mine
                  let adds = wireBit "send_adds"
                  (completes &&& isExternal &&& isCell) ==> adds
                  (adds &&& eq count (uint64 kind.depths.message)) ==> sendSpills
                  let outReady = wireBit "send_out_ready"
                  registerStreamReady outReady
                  let outCell = wire "send_out_cell" cellWidth
                  mux heading destination (selectIndexed at made) ==> outCell
                  let outLast = wireBit "send_out_last"
                  mux heading (eq count 0UL) (eq at 0UL) ==> outLast
                  let moves = wireBit "send_moves"
                  (leaving &&& outReady) ==> moves

                  ifElse
                      [ completes &&& isExternal &&& named (indexOf SendTo),
                        (fun () ->
                            1UL ==> claimed
                            slot3 ==> claimant
                            top ==> destination
                            0UL ==> count)
                        adds &&& bnot sendSpills,
                        (fun () ->
                            for index, cell in List.indexed made do
                                If (eq count (uint64 index)) (fun () -> top ==> cell)

                            (count + 1UL) ==> count

                            If (named (indexOf (SendCell true))) (fun () ->
                                1UL ==> leaving
                                1UL ==> heading
                                count ==> at))
                        moves &&& heading, (fun () -> 0UL ==> heading)
                        moves &&& eq at 0UL,
                        (fun () ->
                            0UL ==> leaving
                            0UL ==> claimed)
                        moves, (fun () -> (at - 1UL) ==> at) ]

                  let outgoing: Stream<Expr list> =
                      { payload = [ outCell; outLast ]
                        valid = leaving
                        ready = outReady
                        layout = messageLayout cellWidth }

                  let toHere (cell: Expr) =
                      let head = wire "send_head" cellWidth
                      cell ==> head
                      mux (eq (slice (cellWidth - 1) (cellWidth - build.nodeBits) head) node) (lit 0UL 1) (lit 1UL 1)

                  let leavingMessages =
                      match reportMessages with
                      | Some reports -> messageMerge "send_merge" [ outgoing; reports ]
                      | None -> outgoing

                  match leavingMessages |> streamFifo "send_queue" kind.depths.outgoing |> messageRoute "send_route" 2 toHere with
                  | [ here; away ] ->
                      here.payload[0] ==> localMessages.payload[0]
                      here.payload[1] ==> localMessages.payload[1]
                      here.valid ==> localMessages.valid
                      localMessages.ready ==> here.ready
                      away |> streamSink io.messages.leaving
                  | _ -> ()

                  let landed = wireBit "send_landed"
                  yield lit 0UL 1, lit 0UL 1, landed, claimant, noAnswer, Some((named (indexOf SendTo) &&& bnot claimed) ||| (isCell &&& mine))

                  // Receiving. A core's mailboxes are chains of cells in one
                  // pool. A cell that arrives for a thread is written to a
                  // free cell of the pool at once and linked after the one
                  // before it, so a message leaves the network a beat a
                  // cycle; whole, it waits as a record to be filed, and
                  // filing joins it to its thread's chain with one link. A
                  // `receive` hands a cell over as an answer, its last mark
                  // above it, and gives the cell back.
                  let parks = wireBit "receive_parks"
                  let resetting = wireBit "mail_resetting"
                  buildFirst ==> resetting
                  let landed = wireBit "receive_landed"
                  let one = lit 1UL 1
                  let none = lit 0UL 1

                  // Free cells: those never used, counted out, and those
                  // given back, in a ring read one ahead.
                  let poolFresh = reg "mail_pool_fresh" poolCountBits
                  let ringHead = reg "mail_free_head" poolBits
                  let ringTail = reg "mail_free_tail" poolBits
                  let ringCount = reg "mail_pool_free_count" poolCountBits
                  let fetched = regBit "mail_free_fetched"
                  let freshLeft = wireBit "mail_pool_fresh_left"
                  bnot (eq poolFresh (uint64 build.mailPool)) ==> freshLeft
                  let pops = wireBit "mail_free_pops"
                  let pushes = wireBit "mail_free_pushes"
                  let pushed = wire "mail_free_pushed" poolBits
                  let ringAt = wire "mail_free_at" poolBits
                  mux pops (ringHead + 1UL) ringHead ==> ringAt
                  let ringRead = readOf build.mailboxes mailFree "mail_free_read" poolBits ringAt
                  memWrite mailFree ringTail pushed pushes
                  If pushes (fun () -> (ringTail + 1UL) ==> ringTail)
                  If pops (fun () -> (ringHead + 1UL) ==> ringHead)

                  ifElse
                      [ pushes &&& bnot pops, (fun () -> (ringCount + 1UL) ==> ringCount)
                        pops &&& bnot pushes, (fun () -> (ringCount - 1UL) ==> ringCount) ]

                  ifElse
                      [ pops, (fun () -> bnot (lt ringCount (lit 2UL poolCountBits)) ==> fetched)
                        bnot fetched, (fun () -> bnot (eq ringCount 0UL) ==> fetched) ]

                  let cellReady = wireBit "mail_cell_ready"
                  (freshLeft ||| fetched) ==> cellReady
                  let taken = wire "mail_pool_taken" poolBits
                  mux freshLeft (slice (poolBits - 1) 0 poolFresh) ringRead ==> taken

                  // Landing: a cell a cycle into the pool, and a record of
                  // the message when its last cell is in.
                  let landHead = reg "land_head" poolBits
                  let landTail = reg "land_tail" poolBits
                  let landCount = reg "land_count" poolCountBits
                  let landsFirst = wireBit "land_first"
                  eq landCount 0UL ==> landsFirst
                  let recordReady = wireBit "land_record_ready"
                  registerStreamReady recordReady
                  let landTakes = wireBit "land_takes"

                  (beatValid &&& bnot elsewhere &&& bnot toCreator &&& cellReady &&& (bnot beatLast ||| recordReady))
                  ==> landTakes

                  let landLinks = wireBit "land_links"
                  (landTakes &&& bnot landsFirst) ==> landLinks
                  (landTakes &&& bnot freshLeft) ==> pops
                  If (landTakes &&& freshLeft) (fun () -> (poolFresh + 1UL) ==> poolFresh)
                  memWrite mailbox taken (cat beatLast beatCell) landTakes

                  If landTakes (fun () ->
                      taken ==> landTail
                      If landsFirst (fun () -> taken ==> landHead)
                      mux beatLast (lit 0UL poolCountBits) (landCount + 1UL) ==> landCount)

                  let landing: Stream<Expr list> =
                      { payload = [ beatDestination :> Expr; mux landsFirst taken landHead; taken :> Expr; landCount + 1UL ]
                        valid = landTakes &&& beatLast
                        ready = recordReady
                        layout =
                          layoutOfList
                              [ "destination", unsignedInt cellWidth
                                "head", unsignedInt poolBits
                                "tail", unsignedInt poolBits
                                "count", unsignedInt poolCountBits ] }

                  let unfiled = landing |> streamFifo "unfiled" kind.depths.incoming
                  let recordFor = wire "file_for" cellWidth
                  unfiled.payload[0] ==> recordFor
                  let recordHead = wire "file_head" poolBits
                  unfiled.payload[1] ==> recordHead
                  let recordTail = wire "file_tail" poolBits
                  unfiled.payload[2] ==> recordTail
                  let recordCount = wire "file_count" poolCountBits
                  unfiled.payload[3] ==> recordCount
                  let recordSlot = wire "file_slot" slotBits
                  slice (generationBits + slotBits - 1) generationBits recordFor ==> recordSlot
                  let recordGeneration = wire "file_generation" generationBits
                  slice (generationBits - 1) 0 recordFor ==> recordGeneration

                  // A message waiting to be filed: its thread's generation
                  // count is read and compared.
                  let alive = readOf build.mailboxes generations "generation_read" (generationBits + 1) recordSlot
                  let aliveGeneration = wire "accept_alive_generation" generationBits
                  slice (generationBits - 1) 0 alive ==> aliveGeneration
                  let aliveBit = wireBit "accept_alive"
                  slice generationBits generationBits alive ==> aliveBit
                  let known = wireBit "accept_known"
                  (aliveBit &&& eq aliveGeneration recordGeneration) ==> known

                  // The mailbox machine's events: a slot made new, a thread
                  // asking, a message to file.
                  (receiveAsks &&& mailIdle &&& bnot resetting) ==> parks
                  let filing = wireBit "mail_files"
                  (unfiled.valid &&& mailIdle &&& bnot resetting &&& bnot receiveAsks &&& bnot mailStalled) ==> filing
                  let pointersAt = wire "mail_pointers_at" slotBits
                  mux mailLooks mailSlot (mux resetting buildInto (mux parks slot3 recordSlot)) ==> pointersAt
                  let pointers = readOf build.mailboxes mailPointers "mail_pointers_read" pointersWidth pointersAt
                  let mailHead = wire "mail_head" poolBits
                  slice (poolBits - 1) 0 pointers ==> mailHead
                  let mailTail = wire "mail_tail" poolBits
                  slice (2 * poolBits - 1) poolBits pointers ==> mailTail
                  let mailCount = wire "mail_count" poolCountBits
                  slice (2 * poolBits + poolCountBits - 1) (2 * poolBits) pointers ==> mailCount
                  let mailWaiting = wireBit "mail_waiting"
                  slice (2 * poolBits + poolCountBits) (2 * poolBits + poolCountBits) pointers ==> mailWaiting
                  let holds = wireBit "mail_holds"
                  bnot (eq mailCount 0UL) ==> holds
                  let after = wire "mail_count_after" (poolCountBits + 1)
                  (pad (poolCountBits + 1) mailCount + pad (poolCountBits + 1) recordCount) ==> after
                  let fits = wireBit "mail_fits"
                  (bnot holds ||| bnot (lt (lit (uint64 kind.depths.mailbox) (poolCountBits + 1)) after)) ==> fits

                  let isReceiveKind = eq mailKind 0UL
                  let isFileKind = eq mailKind 1UL
                  let isResetKind = eq mailKind 2UL
                  let gives = wireBit "mail_gives"
                  (mailLooks &&& isReceiveKind &&& holds) ==> gives
                  let waits = wireBit "mail_waits"
                  (mailLooks &&& isReceiveKind &&& bnot holds) ==> waits
                  let resets = wireBit "mail_resets"
                  (mailLooks &&& isResetKind) ==> resets
                  let dropsDead = wireBit "mail_drops"
                  (mailLooks &&& isFileKind &&& bnot known) ==> dropsDead
                  let refuses = wireBit "mail_refuses"
                  (mailLooks &&& isFileKind &&& known &&& bnot fits) ==> refuses
                  // A message for a thread that is waiting: its first cell
                  // is handed straight over and given back, and the rest
                  // are the thread's mailbox.
                  let hands = wireBit "mail_hands"
                  (mailLooks &&& isFileKind &&& known &&& mailWaiting) ==> hands
                  // A link is written a cycle: a cell landing goes first,
                  // and a message joining a chain waits its turn.
                  let joinWaits = wireBit "mail_join_waits"
                  (mailLooks &&& isFileKind &&& known &&& bnot mailWaiting &&& fits &&& holds &&& landLinks) ==> joinWaits
                  let joins = wireBit "mail_joins"
                  (mailLooks &&& isFileKind &&& known &&& bnot mailWaiting &&& fits &&& bnot joinWaits) ==> joins
                  let frees = wireBit "mail_frees"
                  eq mailState 2UL ==> frees
                  (joins ||| dropsDead ||| hands) ==> unfiled.ready
                  let mailFiling = wireBit "mail_filing"
                  (bnot (eq mailState 0UL) &&& isFileKind) ==> mailFiling

                  let heldHead = reg "mail_held_head" poolBits
                  let heldTail = reg "mail_held_tail" poolBits
                  let heldCount = reg "mail_held_count" poolCountBits

                  // Cells given back, one a cycle: the cell a thread has
                  // just taken, or the next of a chain nobody will take,
                  // which is walked a link at a time.
                  let reclaimLeft = reg "mail_reclaim_left" poolCountBits
                  let reclaimAt = reg "mail_reclaim_at" poolBits
                  let reclaimStep = regBit "mail_reclaim_step"
                  bnot (eq reclaimLeft 0UL) ==> mailReclaiming
                  let reclaims = wireBit "mail_reclaims"
                  (mailReclaiming &&& bnot reclaimStep) ==> reclaims
                  (frees ||| reclaims ||| hands) ==> pushes
                  mux frees heldHead (mux hands recordHead reclaimAt) ==> pushed
                  // A thread's first cell and its link are read as it is
                  // looked at; a message's are read as it comes to be
                  // filed, for the hand-over.
                  let firstAt = wire "mail_first_at" poolBits
                  mux mailLooks mailHead recordHead ==> firstAt
                  let linkAt = wire "mail_link_at" poolBits
                  mux mailReclaiming reclaimAt firstAt ==> linkAt
                  let link = readOf build.mailboxes mailLinks "mail_link_read" poolBits linkAt
                  let stored = readOf build.mailboxes mailbox "mail_stored" (cellWidth + 1) firstAt

                  ifElse
                      [ dropsDead,
                        (fun () ->
                            recordHead ==> reclaimAt
                            recordCount ==> reclaimLeft
                            0UL ==> reclaimStep)
                        resets &&& holds,
                        (fun () ->
                            mailHead ==> reclaimAt
                            mailCount ==> reclaimLeft
                            0UL ==> reclaimStep)
                        reclaims, (fun () -> 1UL ==> reclaimStep)
                        mailReclaiming,
                        (fun () ->
                            link ==> reclaimAt
                            (reclaimLeft - 1UL) ==> reclaimLeft
                            0UL ==> reclaimStep) ]

                  memWrite mailLinks (mux landLinks landTail mailTail) (mux landLinks taken recordHead) (landLinks ||| (joins &&& holds))

                  memWrite
                      mailPointers
                      mailSlot
                      (mux
                          frees
                          (cat none (cat (heldCount - 1UL) (cat heldTail link)))
                          (mux
                              resets
                              (lit 0UL pointersWidth)
                              (mux
                                  hands
                                  (cat none (cat (recordCount - 1UL) (cat recordTail link)))
                                  (mux
                                      joins
                                      (cat none (cat (slice (poolCountBits - 1) 0 after) (cat recordTail (mux holds mailHead recordHead))))
                                      (cat (mux waits one mailWaiting) (cat mailCount (cat mailTail mailHead)))))))
                      (frees ||| (mailLooks &&& bnot gives))

                  If mailLooks (fun () ->
                      mailHead ==> heldHead
                      mailTail ==> heldTail
                      mailCount ==> heldCount)

                  ifElse
                      [ resetting,
                        (fun () ->
                            1UL ==> mailState
                            2UL ==> mailKind
                            buildInto ==> mailSlot)
                        parks,
                        (fun () ->
                            1UL ==> mailState
                            0UL ==> mailKind
                            slot3 ==> mailSlot
                            0UL ==> mailStalled)
                        filing,
                        (fun () ->
                            1UL ==> mailState
                            1UL ==> mailKind
                            recordSlot ==> mailSlot)
                        mailStalled &&& mailIdle &&& unfiled.valid &&& bnot known, (fun () -> 0UL ==> mailStalled)
                        gives, (fun () -> 2UL ==> mailState)
                        hands,
                        (fun () ->
                            stored ==> mailCell
                            3UL ==> mailState)
                        mailLooks,
                        (fun () ->
                            If (bnot joinWaits) (fun () -> 0UL ==> mailState)
                            If refuses (fun () -> 1UL ==> mailStalled))
                        eq mailState 2UL,
                        (fun () ->
                            stored ==> mailCell
                            3UL ==> mailState)
                        landed, (fun () -> 0UL ==> mailState) ]

                  // A beat is dropped when it is for another node, and a
                  // message when the thread it is for is not there.
                  let dropsElsewhere = wireBit "accept_drops_elsewhere"
                  (beatValid &&& elsewhere) ==> dropsElsewhere
                  let drops = wireBit "accept_drops"
                  (dropsElsewhere ||| dropsDead) ==> drops
                  drops ==> acceptDrops
                  mux dropsDead recordFor beatDestination ==> droppedFor
                  (dropsElsewhere ||| buildTake ||| landTakes) ==> acceptTake

                  let undelivered = regBit "undelivered_held"
                  If drops (fun () -> 1UL ==> undelivered)
                  undelivered ==> io.undelivered

                  let received = wire "receive_answer" answerWidth

                  (if answerWidth = cellWidth + 1 then
                       mailCell :> Expr
                   else
                       cat (slice cellWidth cellWidth mailCell) (cat (lit 0UL (answerWidth - cellWidth - 1)) (slice (cellWidth - 1) 0 mailCell)))
                  ==> received

                  yield parks, eq mailState 3UL, landed, mailSlot, received, None ]

            let parks = wireBit "parks"
            (completes ||| parks) ==> turnDone
            devices |> List.fold (fun any (park, _, _, _, _, _) -> any ||| park) (lit 0UL 1) ==> parks

            devices
            |> List.fold (fun any (_, _, _, _, _, put) -> match put with Some may -> any ||| may | None -> any) (lit 0UL 1)
            ==> putOpen

            let retries = wireBit "retries"
            ((asks &&& bnot parks) ||| (turn &&& isExternal &&& isPut &&& bnot putOpen) ||| endWaits) ==> retries

            (lit 0UL 1, devices)
            ||> List.fold (fun earlier (_, wants, landed, _, _, _) ->
                (wants &&& bnot earlier &&& canTake) ==> landed
                earlier ||| landed)
            ==> wakeValid

            devices
            |> List.fold (fun chosen (_, _, landed, asker, _, _) -> mux landed asker chosen) (lit 0UL slotBits)
            ==> wakeSlot

            devices
            |> List.fold (fun chosen (_, _, landed, _, answered, _) -> mux landed answered chosen) noAnswer
            ==> wakeAnswer

            let answerCell = wire "answer_taken" cellWidth

            laterTakes
            |> List.fold
                (fun chosen (index, field) -> mux (named index) (slice ((field + 1) * cellWidth - 1) (field * cellWidth) answer) chosen)
                (slice (cellWidth - 1) 0 answer)
            ==> answerCell

            let more = wireBit "receive_more"
            (isExternal &&& isReceive &&& bnot (slice (answerWidth - 1) (answerWidth - 1) answer)) ==> more

            let nameOf (creator: bool) (slot: Expr) (count: Expr) =
                messageAddress cellWidth node (cat (lit (if creator then 1UL else 0UL) 1) (cat slot count))

            let ownName = wire "own_name" cellWidth
            nameOf false slot3 generation ==> ownName
            let ownCore = wire "own_core" cellWidth
            nameOf true (lit 0UL slotBits) (lit 0UL generationBits) ==> ownCore
            ownCore ==> io.address
            ownName ==> reportName
            ownName ==> debugName
            ownCore ==> debugCore
            pad cellWidth pc ==> seen[0]
            top ==> seen[1]
            pad cellWidth dataPointer ==> seen[2]
            next ==> seen[3]
            pad cellWidth returnPointer ==> seen[4]
            returnTop ==> seen[5]
            pad cellWidth (cat debugAlive awaiting) ==> seen[6]
            let boundTo = wire "destination_address" cellWidth
            bound |> List.fold (fun chosen (is, address) -> mux is address chosen) (lit 0UL cellWidth) ==> boundTo

            let flagOf condition = mux condition (lit (cellMask cellWidth) cellWidth) (lit 0UL cellWidth)
            let high = cellWidth - 1

            let difference = wire "difference" (cellWidth + 1)
            (cat (lit 0UL 1) next - cat (lit 0UL 1) top) ==> difference
            let borrow = slice cellWidth cellWidth difference
            let signsDiffer = slice high high next ^^^ slice high high top

            let chosen =
                [ top
                  next
                  returnTop
                  next + top
                  slice high 0 difference
                  next &&& top
                  next ||| top
                  next ^^^ top
                  bnot top
                  flagOf (eq (slice high 0 difference) 0UL)
                  flagOf (mux signsDiffer (slice high high next) borrow)
                  flagOf borrow
                  flagOf (eq top 0UL)
                  cat (slice (high - 1) 0 top) (lit 0UL 1)
                  cat (slice high high top) (slice high 1 top)
                  cat (lit 0UL 1) (slice high 1 top)
                  (cat (slice (high - literalWidth) 0 next) (lit 0UL literalWidth)) ||| top ]

            let operation = wire "operation" 5
            mux isCompute (slice 4 0 instruction) (mux (isBranch ||| isExternal) (lit 1UL 5) (lit 0UL 5)) ==> operation

            let computed =
                let bits = [ for position in 0..4 -> slice position position operation ]
                let padded = chosen @ List.replicate (32 - chosen.Length) (List.last chosen)

                (padded, bits)
                ||> List.fold (fun level bit ->
                    level
                    |> List.chunkBySize 2
                    |> List.map (fun pair -> if pair[0] = pair[1] then pair[0] else mux bit pair[1] pair[0]))
                |> List.exactlyOne

            let newTop = wire "new_top" cellWidth

            mux
                isLiteral
                (cat (lit 0UL (cellWidth - literalWidth)) (slice (literalWidth - 1) 0 instruction))
                (mux
                    (isExternal &&& isOwnName)
                    ownName
                    (mux (isExternal &&& isOwnCore) ownCore (mux (isExternal &&& isBound) boundTo (mux (isExternal &&& takesResult) answerCell computed))))
            ==> newTop

            let dataMove = wire "data_move" 2

            mux isLiteral (lit 1UL 2) (mux isBranch (lit 3UL 2) (mux isCompute (slice 8 7 instruction) (mux isExternal (slice 9 8 instruction) (lit 0UL 2))))
            ==> dataMove

            let returnMove = wire "return_move" 2

            mux isCall (lit 1UL 2) (mux isCompute (slice 6 5 instruction) (mux (isExternal &&& returns &&& bnot more) (lit 3UL 2) (lit 0UL 2)))
            ==> returnMove

            ((returns &&& bnot more &&& eq returnPointer 0UL) ||| (isExternal &&& isEnd)) ==> leavesThread

            let movedBy (move: Expr) (pointer: Expr) =
                mux (eq move 1UL) (pointer + 1UL) (mux (eq move 3UL) (pointer - 1UL) pointer)

            let dataPointerNext = wire "data_pointer_next" dataBits
            movedBy dataMove dataPointer ==> dataPointerNext
            let returnPointerNext = wire "return_pointer_next" returnBits
            movedBy returnMove returnPointer ==> returnPointerNext

            let leaves (move: Expr) (pointer: Expr) (depth: int) =
                (eq move 1UL &&& eq pointer (uint64 depth)) ||| (eq move 3UL &&& eq pointer 0UL)

            let overruns = wireBit "overruns"

            (runs &&& bnot leavesThread &&& (leaves dataMove dataPointer kind.depths.data ||| leaves returnMove returnPointer kind.depths.returns))
            ==> overruns

            (runs &&& bnot overruns) ==> completes
            (completes &&& leavesThread) ==> ends
            let stacks = wireBit "build_stacks"
            (pushes &&& bnot (eq dataPointer (uint64 kind.depths.data))) ==> stacks

            let fault = regBit "fault_held"
            If (overruns ||| (pushes &&& bnot stacks) ||| sendSpills) (fun () -> 1UL ==> fault)
            overruns ==> reportFaulted
            ((starts ||| stacks) &&& last3) ==> reportStarted
            fault ==> io.fault

            let following = wire "following" addressWidth
            (pc + 1UL) ==> following
            let nextPc = wire "next_pc" addressWidth

            mux
                (isJump ||| isCall ||| (isBranch &&& eq top 0UL))
                target
                (mux more pc (mux returns (slice (addressWidth - 1) 0 returnTop) following))
            ==> nextPc

            // Whether the thread keeps the third stage. It goes on when it
            // has run an instruction and has another to run; it gives way
            // to a thread staged behind it once its slice is spent, and at
            // once to one a port has woken, one being made, a debug turn,
            // or a frozen core.
            let sliceBits = bitsToHold (max 1 build.slice)
            let sliceLeft = reg "slice_left" sliceBits
            let spent = wireBit "slice_spent"
            eq sliceLeft 0UL ==> spent
            let wakeWants = wireBit "wake_wants"
            devices |> List.fold (fun any (_, wants, _, _, _, _) -> any ||| wants) (lit 0UL 1) ==> wakeWants
            let givesWay = wireBit "gives_way"

            ((valid2 &&& (spent ||| building2 ||| debugging2 ||| woke2)) ||| wakeWants ||| buildWants ||| debugWants ||| frozen)
            ==> givesWay

            (if build.slice = 0 then lit 0UL 1 else completes &&& bnot ends &&& bnot givesWay) ==> stays
            // A debug turn for the very thread the third stage is running
            // waits a cycle, for that thread's record to be written.
            (valid2 &&& (stays ||| (debugging2 &&& turnThere &&& eq slot2 slot3))) ==> hold2

            ifElse
                [ advances, (fun () -> lit (uint64 (max 1 build.slice - 1)) sliceBits ==> sliceLeft)
                  stays &&& bnot spent, (fun () -> (sliceLeft - 1UL) ==> sliceLeft) ]

            let writesNext = isLiteral ||| (isCompute &&& flag 10) ||| (isExternal &&& eq dataMove 1UL)
            let pushedPointer = wire "build_pointer" dataBits
            (dataPointer + 1UL) ==> pushedPointer
            memWrite dataStack (cat slot3 (mux stacks pushedPointer dataPointerNext)) top ((completes &&& writesNext) ||| stacks)

            let returnCell = wire "return_cell" cellWidth
            mux isCall (pad cellWidth following) top ==> returnCell
            memWrite returnStack (cat slot3 returnPointerNext) returnCell (completes &&& (isCall ||| (isCompute &&& flag 9)))

            let zero (bits: int) = lit 0UL bits
            let writesReturn = isCall ||| (isCompute &&& flag 9)
            (stays &&& writesNext) ==> nextKept
            top ==> nextCell
            (stays &&& writesReturn) ==> returnKept
            returnCell ==> returnKeptCell
            mux stays (cat slot3 dataPointerNext) (cat slot2 (mux debugRead2 debugIndex (dataPointerOf recordRead))) ==> nextAt
            mux stays (cat slot3 returnPointerNext) (cat slot2 (mux debugRead2 debugReturnIndex (returnPointerOf recordRead))) ==> returnTopAt
            mux stays (slice (fetchBits - 1) 0 nextPc) (slice (fetchBits - 1) 0 recordRead) ==> fetch
            let advanced = pack nextPc newTop dataPointerNext returnPointerNext (zero 1) generation
            mux stays advanced recordRead ==> held

            let builtPc = wire "build_address" addressWidth
            slice (addressWidth - 1) 0 cell3 ==> builtPc

            memWrite
                records
                slot3
                (mux
                    resumed
                    (pack (mux (eq debugKind 2UL) debugAddress pc) top dataPointer returnPointer (zero 1) generation)
                 <| mux
                    starts
                    (pack builtPc (zero cellWidth) (zero dataBits) (zero returnBits) (zero 1) generation)
                    (mux
                        stacks
                        (pack pc cell3 pushedPointer returnPointer (zero 1) generation)
                        (mux
                            completes
                            (pack nextPc newTop dataPointerNext returnPointerNext (zero 1) (mux ends (generation + 1UL) generation))
                            (pack pc top dataPointer returnPointer (lit 1UL 1) generation))))
                (resumed ||| starts ||| stacks ||| completes ||| parks)

            // A thread a fault stops is no longer there to be sent to: its
            // slot is kept, for whoever looks into the fault, and marked.
            memWrite
                generations
                slot3
                (mux ends (cat (lit 0UL 1) (generation + 1UL)) (mux overruns (cat (lit 0UL 1) generation) (cat (lit 1UL 1) generation)))
                (starts ||| ends ||| overruns)

            (rejoined ||| (starts &&& last3) ||| (stacks &&& last3) ||| (completes &&& bnot ends &&& bnot stays) ||| retries) ==> push
            slot3 ==> pushed)
