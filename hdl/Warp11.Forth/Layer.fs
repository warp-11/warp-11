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
type StackDepths = { data: int; returns: int }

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
type KindPorts(p: Ports, noted: ForthPort -> LayerPort list -> unit) =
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
    defModule $"{name}Ports" (fun p -> ports (KindPorts(p, fun port _ -> found.Add port))) ignore |> ignore
    let kind = { name = name; cellWidth = cellWidth; ports = List.ofSeq found }
    externalOperations kind |> ignore

    if depths.data < 1 || depths.returns < 1 then
        failwith $"core kind '{name}': a stack holds one cell at least"

    { kind = kind
      depths = depths
      declare = fun p noted -> ports (KindPorts(p, noted)) }

/// A kind from a list of ports, for whatever reaches a core's pins by
/// name rather than through a record.
let forthKindOf (kind: Warp11.Forth.Ports.ForthKind) (depths: StackDepths) : ForthKind<unit> =
    forthKind kind.name kind.cellWidth depths (fun k ->
        for port in kind.ports do
            match port with
            | Socket(portName, operands, result) -> k.socket portName operands result |> ignore
            | StreamIn(portName, fields) -> k.streamIn portName fields |> ignore
            | StreamOut(portName, fields) -> k.streamOut portName fields |> ignore
            | Window(portName, words, word, access) -> k.window portName words word access |> ignore)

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
      ring: MemoryStorage }

    /// `slots` threads, every memory in block RAM.
    static member allBlock(slots: int) : ForthBuild =
        { slots = slots
          records = InBlock
          dataStack = InBlock
          returnStack = InBlock
          answers = InBlock
          code = InBlock
          ring = InBlock }

/// A core's boundary: the kind's own ports, the stream threads arrive on,
/// and the fault.
type ForthCore<'ports> =
    { ports: 'ports
      /// A beat starts a thread at its address, in a free slot.
      spawn: StreamInputPorts<Expr list>
      /// A thread overran a stack and was stopped. Stays up.
      fault: Expr }

/// The one field of a spawn.
let spawnLayout = layoutOfList [ "address", unsignedInt addressWidth ]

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
    let recordWidth = addressWidth + cellWidth + dataBits + returnBits + 1
    let operations = externalOperations kind.kind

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
        let size = 1 <<< max 1 (ceilLog2 encoded.Length)
        Array.append encoded (Array.create (size - encoded.Length) (uint64 (encode (Jump 0))))

    let fetchBits = ceilLog2 words.Length
    let reached = ResizeArray<ForthPort * LayerPort list>()

    let answerCells =
        kind.kind.ports
        |> List.map (function
            | StreamIn(_, fields) -> fields.Length
            | _ -> 1)
        |> List.fold max 1

    let answerWidth = answerCells * cellWidth

    defModule
        name
        (fun p ->
            reached.Clear()

            { ports = kind.declare p (fun port pins -> reached.Add(port, pins))
              spawn = streamInputPortsAs p "spawn" spawnLayout
              fault = p.outPort "fault" 1 })
        (fun io ->
            let pack (pc: Expr) (top: Expr) (dataPointer: Expr) (returnPointer: Expr) (awaiting: Expr) =
                cat awaiting (cat returnPointer (cat dataPointer (cat top pc)))

            let records = memoryOf build.records "records" slotBits recordWidth
            let dataStack = memoryOf build.dataStack "data_stack" (slotBits + dataBits) cellWidth
            let returnStack = memoryOf build.returnStack "return_stack" (slotBits + returnBits) cellWidth
            let answers = memoryOf build.answers "answers" slotBits answerWidth
            let ring = memoryOf build.ring "ring" slotBits slotBits

            let code =
                match build.code with
                | InBlock -> blockRom "code" instructionWidth words
                | InLutMemory -> distributedRom "code" instructionWidth words

            let wakeValid = wireBit "wake_valid"
            let wakeSlot = wire "wake_slot" slotBits
            let wakeAnswer = wire "wake_answer" answerWidth

            let spawned = reg "spawned" countBits
            let spawnedSlot = wire "spawned_slot" slotBits
            slice (slotBits - 1) 0 spawned ==> spawnedSlot
            let spawn = streamSource io.spawn
            let spawnOpen = wireBit "spawn_open"
            (bnot wakeValid &&& bnot (eq spawned (uint64 slots))) ==> spawnOpen
            spawnOpen ==> spawn.ready
            let spawnTake = wireBit "spawn_take"
            (spawn.valid &&& spawnOpen) ==> spawnTake
            If spawnTake (fun () -> (spawned + 1UL) ==> spawned)

            let head = reg "ring_head" slotBits
            let tail = reg "ring_tail" slotBits
            let waiting = reg "ring_waiting" countBits
            let ringHolds = bnot (eq waiting 0UL)
            let pop = wireBit "ring_pop"
            (bnot wakeValid &&& bnot spawnTake &&& ringHolds) ==> pop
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

            let take = wireBit "take"
            (wakeValid ||| spawnTake ||| ringHolds) ==> take
            let slot1 = wire "slot_1" slotBits
            mux wakeValid wakeSlot (mux spawnTake spawnedSlot headSlot) ==> slot1

            let valid2 = regBit "valid_2"
            let slot2 = reg "slot_2" slotBits
            let spawning2 = regBit "spawning_2"
            let address2 = reg "address_2" addressWidth
            take ==> valid2
            slot1 ==> slot2
            spawnTake ==> spawning2
            List.head (io.spawn.layout.pack spawn.payload) ==> address2

            memWrite answers wakeSlot wakeAnswer wakeValid
            let recordRead = readOf build.records records "record_read" recordWidth slot1

            let field (source: Expr) (low: int) (bits: int) = slice (low + bits - 1) low source
            let pcOf (source: Expr) = field source 0 addressWidth
            let topOf (source: Expr) = field source addressWidth cellWidth
            let dataPointerOf (source: Expr) = field source (addressWidth + cellWidth) dataBits
            let returnPointerOf (source: Expr) = field source (addressWidth + cellWidth + dataBits) returnBits
            let awaitingOf (source: Expr) = field source (recordWidth - 1) 1

            let valid3 = regBit "valid_3"
            let slot3 = reg "slot_3" slotBits
            let spawning3 = regBit "spawning_3"
            let address3 = reg "address_3" addressWidth
            let held = reg "record_held" recordWidth
            valid2 ==> valid3
            slot2 ==> slot3
            spawning2 ==> spawning3
            address2 ==> address3
            recordRead ==> held

            let fetch = wire "fetch_address" fetchBits
            slice (fetchBits - 1) 0 recordRead ==> fetch
            let instruction = readOf build.code code "instruction" instructionWidth fetch
            let next = readOf build.dataStack dataStack "next" cellWidth (cat slot2 (dataPointerOf recordRead))
            let returnTop = readOf build.returnStack returnStack "return_top" cellWidth (cat slot2 (returnPointerOf recordRead))
            let answer = readOf build.answers answers "answer" answerWidth slot2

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

            let turn = wireBit "turn"
            (valid3 &&& bnot spawning3) ==> turn
            let starts = wireBit "starts"
            (valid3 &&& spawning3) ==> starts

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
                      | PutField _ -> yield index
                      | _ -> () ]

            let isPut = wireBit "is_put"
            anyOf puts ==> isPut
            let isLaterTake = wireBit "is_later_take"
            anyOf (List.map fst laterTakes) ==> isLaterTake
            let putOpen = wireBit "put_open"
            let asks = wireBit "asks"
            (turn &&& isExternal &&& bnot isPut &&& bnot isLaterTake &&& bnot awaiting) ==> asks
            let runs = wireBit "runs"

            (turn &&& (bnot isExternal ||| isLaterTake ||| (isPut &&& putOpen) ||| (bnot isPut &&& awaiting)))
            ==> runs

            let completes = wireBit "completes"

            let narrowed (wireName: string) (format: NumberFormat) (cell: Expr) =
                let bits = if format.totalWidth = cellWidth then cell else slice (format.totalWidth - 1) 0 cell
                let narrow = wire wireName (if format.signed then SInt format.totalWidth else UInt format.totalWidth)
                (if format.signed then asSInt bits else bits) ==> narrow
                narrow

            let widened (narrow: Expr) = asUInt (pad cellWidth narrow)
            let noAnswer = lit 0UL answerWidth
            let asAnswer (cells: Expr) = if width cells = answerWidth then cells else cat (lit 0UL (answerWidth - width cells)) cells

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

                              yield parks, gone, landed, asker, noAnswer, None ]

            let parks = wireBit "parks"
            devices |> List.fold (fun any (park, _, _, _, _, _) -> any ||| park) (lit 0UL 1) ==> parks

            devices
            |> List.fold (fun any (_, _, _, _, _, put) -> match put with Some may -> any ||| may | None -> any) (lit 0UL 1)
            ==> putOpen

            let retries = wireBit "retries"
            ((asks &&& bnot parks) ||| (turn &&& isPut &&& bnot putOpen)) ==> retries

            (lit 0UL 1, devices)
            ||> List.fold (fun earlier (_, wants, landed, _, _, _) ->
                (wants &&& bnot earlier) ==> landed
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
                (mux (isExternal &&& takesResult) answerCell computed)
            ==> newTop

            let dataMove = wire "data_move" 2

            mux isLiteral (lit 1UL 2) (mux isBranch (lit 3UL 2) (mux isCompute (slice 8 7 instruction) (mux isExternal (slice 9 8 instruction) (lit 0UL 2))))
            ==> dataMove

            let returnMove = wire "return_move" 2

            mux isCall (lit 1UL 2) (mux isCompute (slice 6 5 instruction) (mux (isExternal &&& returns) (lit 3UL 2) (lit 0UL 2)))
            ==> returnMove

            let movedBy (move: Expr) (pointer: Expr) =
                mux (eq move 1UL) (pointer + 1UL) (mux (eq move 3UL) (pointer - 1UL) pointer)

            let dataPointerNext = wire "data_pointer_next" dataBits
            movedBy dataMove dataPointer ==> dataPointerNext
            let returnPointerNext = wire "return_pointer_next" returnBits
            movedBy returnMove returnPointer ==> returnPointerNext

            let leaves (move: Expr) (pointer: Expr) (depth: int) =
                (eq move 1UL &&& eq pointer (uint64 depth)) ||| (eq move 3UL &&& eq pointer 0UL)

            let overruns = wireBit "overruns"
            (runs &&& (leaves dataMove dataPointer kind.depths.data ||| leaves returnMove returnPointer kind.depths.returns)) ==> overruns
            (runs &&& bnot overruns) ==> completes

            let fault = regBit "fault_held"
            If overruns (fun () -> 1UL ==> fault)
            fault ==> io.fault

            let following = wire "following" addressWidth
            (pc + 1UL) ==> following
            let nextPc = wire "next_pc" addressWidth

            mux
                (isJump ||| isCall ||| (isBranch &&& eq top 0UL))
                target
                (mux returns (slice (addressWidth - 1) 0 returnTop) following)
            ==> nextPc

            let writesNext = isLiteral ||| (isCompute &&& flag 10) ||| (isExternal &&& eq dataMove 1UL)
            memWrite dataStack (cat slot3 dataPointerNext) top (completes &&& writesNext)

            let returnCell = wire "return_cell" cellWidth
            mux isCall (pad cellWidth following) top ==> returnCell
            memWrite returnStack (cat slot3 returnPointerNext) returnCell (completes &&& (isCall ||| (isCompute &&& flag 9)))

            let zero (bits: int) = lit 0UL bits

            memWrite
                records
                slot3
                (mux
                    starts
                    (pack address3 (zero cellWidth) (zero dataBits) (zero returnBits) (zero 1))
                    (mux
                        completes
                        (pack nextPc newTop dataPointerNext returnPointerNext (zero 1))
                        (pack pc top dataPointer returnPointer (lit 1UL 1))))
                (starts ||| completes ||| parks)

            (starts ||| completes ||| retries) ==> push
            slot3 ==> pushed)
