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
            | Destination portName -> k.destination portName |> ignore)

/// Where one of the layer's memories lives. Each is read in the cycle
/// after it is addressed, so a program and the turn cannot tell.
type MemoryStorage =
    | InBlock
    | InLutMemory
    /// UltraRAM, on a part that has it: a block is 288 Kb, so it is for a
    /// core's large memories. It cannot be built holding anything, so not
    /// for the program.
    | InUltra

/// A machine beside the core that has a parked thread's data stack: while
/// it `holds`, the stack of the thread in `slot` is read at `at`, the word
/// reaching `read` a cycle later, and written there with `cell` when it
/// `writes`.
type private StackLease =
    { holds: Expr
      slot: Expr
      at: Expr
      cell: Expr
      writes: Expr
      read: Expr }

/// The memory of blocks as two machines beside the core have it, between
/// the turn's uses of it. A read is asked with `readWants` at `readAt`, and
/// `read` has the cell the cycle after one in which `readGranted` was up.
/// A write is asked with `writeWants`, and is made in any cycle in which
/// `writeBusy` is down.
type private BlockLease =
    { readWants: Expr
      readAt: Expr
      readGranted: Expr
      read: Expr
      writeWants: Expr
      writeAt: Expr
      writeCell: Expr
      writeBusy: Expr }

/// What the sender keeps of a message that has a run of a block, and the
/// states it passes through for one.
type private RunSender =
    { /// The message in hand has a run.
      now: Expr
      /// Cells of the run still to send, the step from one to the next, and
      /// the next one's place in the block.
      left: Expr
      step: Expr
      rel: Expr
      /// A cell read and not yet taken.
      cell: Expr
      /// The run is not one that may be sent.
      bad: Expr
      aimsCount: Expr
      takesCount: Expr
      takesStep: Expr
      takesPlace: Expr
      checks: Expr
      asks: Expr
      gets: Expr
      holds: Expr
      /// The check has ended and found the run bad, this cycle.
      refuses: Expr }

/// How a core and its layer are built. The application states it.
type ForthBuild =
    { /// Threads the layer can have at work at once: each slot is a record
      /// and two stacks, memories of its own.
      slots: int
      /// Threads the core can hold, each known by its number in a table and
      /// not by the slot it is in: a power of two, the slots at least.
      threads: int
      /// Cells a core has for the stacks of threads that are put away, in a
      /// store of its own.
      store: int
      /// Cycles a thread has had its slot before it may be put away, though
      /// it is not asleep, for one that waits.
      stay: int
      records: MemoryStorage
      dataStack: MemoryStorage
      returnStack: MemoryStorage
      /// The memory the program's allocators give blocks of, where it
      /// declares any.
      blocks: MemoryStorage
      answers: MemoryStorage
      code: MemoryStorage
      /// The ring of runnable slots and the ring of free ones.
      ring: MemoryStorage
      /// The mailboxes' pool: its cells, their links and the ring of free
      /// ones.
      mailboxes: MemoryStorage
      /// The tables that hold a word a thread or a word a slot: a mailbox's
      /// pointers, the generation counts, where a thread is and what was
      /// saved of it, and the debug port's marks.
      tables: MemoryStorage
      /// The store of the stacks that are put away.
      stackStore: MemoryStorage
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
      /// Whether a thread may send a run of a block's cells as a message and
      /// receive one into a block (`send-run`, `receive-head`,
      /// `receive-run`): the sender and the mailbox machine then reach the
      /// memory of blocks, between the turn's own uses of it.
      runs: bool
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
          threads = max 2 (1 <<< ceilLog2 slots)
          store = max 128 (16 * slots)
          stay = 1024
          records = InBlock
          dataStack = InBlock
          returnStack = InBlock
          blocks = InBlock
          answers = InBlock
          code = InBlock
          ring = InBlock
          mailboxes = InBlock
          tables = InBlock
          stackStore = InBlock
          mailPool = 8 * slots
          nodeBits = 4
          generationBits = 4
          reports = 0
          debug = false
          codeWords = 0
          runs = false
          slice = 256 }

    /// How this build lays a thread's name in a cell of `cellWidth` bits.
    /// The slot of a name is the thread's number.
    member this.names(cellWidth: int) : NameLayout =
        { cellWidth = cellWidth
          generationBits = this.generationBits
          slotBits = bitsToHold this.threads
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

/// A core's thread table: what it has beside its slots.
type private ThreadTable =
    { /// Bits of a thread's number.
      bits: int
      /// The number of the thread in the third stage.
      number: Expr
      /// The number and the generation count the thread being made has.
      madeNumber: Expr
      madeGeneration: Expr
      /// A number is free, and which, its generation count above it.
      free: Expr
      next: Expr
      /// A number and the generation count it will have next, given back.
      given: Expr
      /// Whether a thread is in a slot, and which.
      place: Mem
      /// Each slot's stacks, memories of their own.
      dataBuffers: Mem list
      returnBuffers: Mem list
      /// A slot is given back, by its thread's end or by the controller
      /// that has put its thread away; and a free slot is taken, for a
      /// thread being made or one being brought back.
      released: Expr
      releasedSlot: Expr
      claimed: Expr
      /// The controller: the slot and the thread it is working on, and the
      /// thread's record as it is put away or brought back.
      slot: Expr
      thread: Expr
      record: Expr
      /// The controller has the slot's stacks: where it reads or writes,
      /// the cell, which stack it writes, and what it reads.
      owns: Expr
      stackAt: Expr
      cell: Expr
      writesData: Expr
      writesReturn: Expr
      dataRead: Expr
      returnRead: Expr
      /// Asked of the mailbox machine: mark the thread away (only if it is
      /// asleep with no mail, unless forced), or mark it back.
      leaveAsks: Expr
      leaveForced: Expr
      backAsks: Expr
      left: Expr
      stayed: Expr
      backed: Expr
      /// The thread `thread` is being brought into `slot`: its block, if it
      /// has one, is the slot's from here.
      arrives: Expr
      /// A thread that is away has a reason to run: its number for the
      /// ring of those ready.
      readyPush: Expr
      readyPushed: Expr
      /// A thread went to sleep in a slot, or one asleep was woken.
      sleeps: Expr
      wakes: Expr
      wakesSlot: Expr }

/// A thread's own cells in the third stage, where the program has any.
type private OwnPath =
    { /// The instruction reads or writes an own cell.
      is: Expr
      reads: Expr
      writes: Expr
      /// Where the cell is in the memory of blocks.
      at: Expr
      /// The place is the top of the stack, not in the instruction.
      onTop: Expr
      /// The first of a read's two cycles: the memory is addressed and
      /// nothing else happens.
      aims: Expr
      /// Set for the second of them.
      aimed: Expr
      /// The memory was addressed last cycle for a read by the thread in
      /// `askedSlot` of the cell at `askedPlace`.
      asked: Expr
      askedSlot: Expr
      askedPlace: Expr
      /// The thread has no block, or the place is outside it.
      faults: Expr
      memory: Mem
      /// The cell read.
      cell: Expr }

/// A core with the debug port has two that borrow a turn: the controller
/// that puts threads away, and the debugger. Each has wires of its own,
/// and what the turn sees is made of the two.
type private Borrowers =
    { debuggerTake: Expr
      debuggerWants: Expr
      debuggerSlot: Expr
      debuggerKind: Expr
      debuggerHeld: Expr
      debuggerDone: Expr
      /// The debugger is acting on a command; the controller starts
      /// nothing meanwhile.
      debuggerBusy: Expr
      awayTake: Expr
      awayWants: Expr
      awaySlot: Expr
      awayKind: Expr
      awayHeld: Expr
      awayDone: Expr
      awayResumed: Expr
      /// The controller is doing nothing; the debugger acts only then.
      awayIdle: Expr
      /// The turn borrowed last was the controller's.
      byAway: Expr
      /// The debugger's slot holds a thread.
      occupiedThere: Expr
      /// A thread is stopped by the debugger: a stop asked for the
      /// debugger's slot, or the thread held as it comes to its turn. And
      /// a stop taken away, in the debugger's slot.
      stopAsked: Expr
      stopTurn: Expr
      stopLifted: Expr
      /// A thread is at a break: it ran one at its turn. And it is no
      /// longer: resumed at an address, in the debugger's slot, or at its
      /// turn it has run the instruction given it in the break's place.
      breakTurn: Expr
      breakLeft: Expr
      breakLeftTurn: Expr }

let internal memoryOf (storage: MemoryStorage) (name: string) (addressBits: int) (wordBits: int) =
    match storage with
    | InBlock -> blockMem name addressBits wordBits
    | InLutMemory -> distributedMem name addressBits wordBits
    | InUltra -> ultraMem name addressBits wordBits

/// The word at `address`, a cycle later, as a wire called `name`.
let internal readOf (storage: MemoryStorage) (memory: Mem) (name: string) (wordBits: int) (address: Expr) : Expr =
    let word = wire name wordBits

    match storage with
    | InBlock
    | InUltra -> (memReadPort memory address).data ==> word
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
    let baseWidth = addressWidth + cellWidth + dataBits + returnBits + 1 + generationBits
    let operations = externalOperations kind.kind
    let names = build.names cellWidth
    let numberBits = names.slotBits
    // A slot's record says above the rest which thread it holds.
    let recordWidth = baseWidth + numberBits

    if build.threads < slots || build.threads <> (1 <<< bitsToHold build.threads) then
        failwith $"core kind '{name}': a table of %d{build.threads} threads on %d{slots} slots; the count is a power of two, the slots at least"

    if build.store < kind.depths.data + kind.depths.returns then
        failwith $"core kind '{name}': a store of %d{build.store} cells for the stacks put away; it holds one thread's two stacks at least, %d{kind.depths.data + kind.depths.returns} cells"

    if build.stay < 1 then
        failwith $"core kind '{name}': a thread table needs `stay`, the cycles a thread has its slot before it may be put away"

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
            let answers = memoryOf build.answers "answers" slotBits answerWidth
            let ring = memoryOf build.ring "ring" slotBits slotBits
            let freeRing = memoryOf build.ring "free_ring" slotBits slotBits
            let poolBits = bitsToHold build.mailPool
            let poolCountBits = bitsToHold (build.mailPool + 1)
            let mailbox = memoryOf build.mailboxes "mailbox" poolBits (cellWidth + 1)
            let mailLinks = memoryOf build.mailboxes "mail_links" poolBits poolBits
            let mailFree = memoryOf build.mailboxes "mail_free" poolBits poolBits
            // A mailbox's word has two marks above the rest: the thread is
            // away, and it is in the ring of those ready to be brought back.
            let pointersWidth = 2 * poolBits + poolCountBits + 1 + 2
            let mailPointers = memoryOf build.tables "mail_pointers" numberBits pointersWidth
            let generations = memoryOf build.tables "generations" numberBits (generationBits + 1)

            let threads =
                { bits = numberBits
                  number = wire "thread_number" numberBits
                  madeNumber = reg "build_number" numberBits
                  madeGeneration = reg "build_generation" generationBits
                  free = wireBit "number_there"
                  next = wire "number_next" (generationBits + numberBits)
                  given = wire "number_given" (generationBits + numberBits)
                  place = memoryOf build.tables "thread_place" numberBits (slotBits + 1)
                  dataBuffers = [ for slot in 0 .. slots - 1 -> memoryOf build.dataStack $"data_buffer_%d{slot}" dataBits cellWidth ]
                  returnBuffers = [ for slot in 0 .. slots - 1 -> memoryOf build.returnStack $"return_buffer_%d{slot}" returnBits cellWidth ]
                  released = wireBit "slot_released"
                  releasedSlot = wire "slot_released_which" slotBits
                  claimed = wireBit "slot_claimed"
                  slot = reg "away_slot" slotBits
                  thread = reg "away_thread" numberBits
                  record = reg "away_record" baseWidth
                  owns = wireBit "away_owns"
                  stackAt = wire "away_stack_at" (max dataBits returnBits)
                  cell = wire "away_cell" cellWidth
                  writesData = wireBit "away_writes_data"
                  writesReturn = wireBit "away_writes_return"
                  dataRead = wire "away_data_read" cellWidth
                  returnRead = wire "away_return_read" cellWidth
                  leaveAsks = wireBit "away_leave_asks"
                  leaveForced = regBit "away_leave_forced"
                  backAsks = wireBit "away_back_asks"
                  left = wireBit "away_left"
                  stayed = wireBit "away_stayed"
                  backed = wireBit "away_backed"
                  arrives = wireBit "away_arrives"
                  readyPush = wireBit "ready_push"
                  readyPushed = wire "ready_pushed" numberBits
                  sleeps = wireBit "slot_sleeps"
                  wakes = wireBit "slot_wakes"
                  wakesSlot = wire "slot_wakes_which" slotBits }

            let code =
                match build.debug, build.code with
                | true, InBlock -> preloadedBlockMem "code" fetchBits instructionWidth words
                | true, InLutMemory -> preloadedDistributedMem "code" fetchBits instructionWidth words
                | false, InBlock -> blockRom "code" instructionWidth words
                | false, InLutMemory -> distributedRom "code" instructionWidth words
                | _, InUltra -> failwith $"core kind '{name}': the program is built into its memory, and UltraRAM cannot be built holding anything"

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
            // A slot is also given back when its thread is put away, and
            // taken when one is brought back.
            memWrite freeRing freeTail threads.releasedSlot threads.released
            If threads.released (fun () -> (freeTail + 1UL) ==> freeTail)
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
                [ threads.released &&& bnot freeFetching, (fun () -> (freeCount + 1UL) ==> freeCount)
                  freeFetching &&& bnot threads.released, (fun () -> (freeCount - 1UL) ==> freeCount) ]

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
            slice (generationBits + numberBits) (generationBits + numberBits) beatDestination ==> toCreator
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
            let mailKind = reg "mail_kind" 3
            let mailSlot = reg "mail_slot" slotBits
            let mailCell = reg "mail_cell" (cellWidth + 1)
            let mailIdle = wireBit "mail_idle"
            let mailReclaiming = wireBit "mail_reclaiming"
            (eq mailState 0UL &&& bnot mailReclaiming) ==> mailIdle
            let mailLooks = wireBit "mail_looks"
            eq mailState 1UL ==> mailLooks
            let mailStalled = regBit "mail_stalled"
            let receiveAsks = wireBit "receive_asks"
            let receiveParks = wireBit "receive_parks"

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

            (buildWanted &&& eq buildWait 0UL &&& (buildActive ||| (freeThere &&& threads.free &&& mailIdle)) &&& (bnot beatLast ||| reportsRoomy))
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

            (threads.claimed &&& freeNextValid) ==> freeUsed
            If (threads.claimed &&& bnot freeNextValid) (fun () -> (fresh + 1UL) ==> fresh)

            // Free numbers: those never used, counted, and those threads
            // have left, each with the generation count its next thread
            // will have, in a ring read one ahead. A number never used goes
            // before one given back, and the ring gives back the longest
            // gone first, so a name is as old as it can be before its
            // number has a new thread.
            let wordBits = generationBits + numberBits
            let ringOf = memoryOf build.ring "number_ring" numberBits wordBits
            let numberCountBits = bitsToHold (build.threads + 1)
            let unused = reg "number_fresh" numberCountBits
            let numberHead = reg "number_head" numberBits
            let numberTail = reg "number_tail" numberBits
            let numberCount = reg "number_count" numberCountBits
            let held = reg "number_held" wordBits
            let heldValid = regBit "number_held_valid"
            let fetching = regBit "number_fetching"
            let read = readOf build.ring ringOf "number_read" wordBits numberHead
            memWrite ringOf numberTail threads.given ends
            If ends (fun () -> (numberTail + 1UL) ==> numberTail)
            let unusedLeft = wireBit "number_unused_left"
            bnot (eq unused (uint64 build.threads)) ==> unusedLeft
            let fetch = wireBit "number_fetch"
            (bnot heldValid &&& bnot fetching &&& bnot (eq numberCount 0UL)) ==> fetch
            fetch ==> fetching

            ifElse
                [ fetching,
                  (fun () ->
                      read ==> held
                      1UL ==> heldValid
                      (numberHead + 1UL) ==> numberHead)
                  buildFirst &&& bnot unusedLeft, (fun () -> 0UL ==> heldValid) ]

            ifElse
                [ ends &&& bnot fetching, (fun () -> (numberCount + 1UL) ==> numberCount)
                  fetching &&& bnot ends, (fun () -> (numberCount - 1UL) ==> numberCount) ]

            If (buildFirst &&& unusedLeft) (fun () -> (unused + 1UL) ==> unused)
            mux unusedLeft (cat (lit 0UL generationBits) (slice (numberBits - 1) 0 unused)) held ==> threads.next
            (unusedLeft ||| heldValid) ==> threads.free

            If buildFirst (fun () ->
                slice (numberBits - 1) 0 threads.next ==> threads.madeNumber
                slice (wordBits - 1) numberBits threads.next ==> threads.madeGeneration)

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
            // A read whose index has its top bit up asks for a cell of the
            // thread's own block and not of its data stack.
            let debugOwn = wireBit "debug_index_own"
            let debugOwnPlace = wire "debug_own_place" cellWidth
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

            let borrowers =
                if build.debug then
                    Some
                        { debuggerTake = wireBit "debugger_take"
                          debuggerWants = wireBit "debugger_wants"
                          debuggerSlot = wire "debugger_slot" slotBits
                          debuggerKind = wire "debugger_kind" 2
                          debuggerHeld = wireBit "debugger_held"
                          debuggerDone = wireBit "debugger_done"
                          debuggerBusy = wireBit "debugger_busy"
                          awayTake = wireBit "away_borrow_take"
                          awayWants = wireBit "away_borrow_wants"
                          awaySlot = wire "away_borrow_slot" slotBits
                          awayKind = wire "away_borrow_kind" 2
                          awayHeld = wireBit "away_borrow_held"
                          awayDone = wireBit "away_borrow_done"
                          awayResumed = wireBit "away_borrow_resumed"
                          awayIdle = wireBit "away_is_idle"
                          byAway = regBit "borrowed_by_away"
                          occupiedThere = wireBit "debugger_slot_occupied"
                          stopAsked = wireBit "debugger_stop_asked"
                          stopTurn = wireBit "debugger_stop_turn"
                          stopLifted = wireBit "debugger_stop_lifted"
                          breakTurn = wireBit "debugger_break_turn"
                          breakLeft = wireBit "debugger_break_left"
                          breakLeftTurn = wireBit "debugger_break_left_turn" }
                else
                    None

            match io.debug, debugStart, borrowers with
            | Some ports, Some start, Some b ->
                // The debugger's own side of the borrowed turn.
                let debugSlot, debugWants, debugTake, debugKind, stopHeld, debugDone =
                    b.debuggerSlot, b.debuggerWants, b.debuggerTake, b.debuggerKind, b.debuggerHeld, b.debuggerDone

                let freshThere = starts ||| b.awayResumed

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
                let stops = memoryOf build.tables "debug_stops" slotBits 1
                let dropped = memoryOf build.tables "debug_dropped" slotBits 2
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

                // A command that touches a slot waits for the controller to
                // be doing nothing, and holds it off meanwhile. One that
                // starts a thread does neither: it may need the controller
                // to make room.
                let ofSlot = wireBit "debug_of_slot"
                (eq operation 3UL ||| eq operation 4UL ||| eq operation 5UL ||| eq operation 6UL ||| eq operation 7UL ||| eq operation 8UL) ==> ofSlot
                (eq state 1UL &&& (b.awayIdle ||| bnot ofSlot)) ==> acting
                let is (code: uint64) = eq operation code
                let borrows = wireBit "debug_borrows"
                slice (slotBits - 1) 0 first ==> debugSlot
                // A stop bit a slot, and beside the dropped bit whether the
                // slot holds a thread, in memory. A resume
                // or a step first clears the stop or arms the step, then
                // waits out the turns already under way before it reads
                // whether the thread fell out of the ring and must rejoin.
                let slotState = readOf build.tables dropped "debug_slot_state" 2 debugSlot
                let wasDropped = wireBit "debug_was_dropped"
                slice 0 0 slotState ==> wasDropped
                b.occupiedThere ==> debugAlive
                let stopWrites = wireBit "debug_stop_writes"
                let unsettled = wireBit "debug_unsettled"
                eq settle 0UL ==> unsettled
                (acting &&& (is 5UL ||| (is 6UL &&& unsettled)) &&& bnot starts) ==> stopWrites
                memWrite stops (mux freshThere slot3 debugSlot) (mux freshThere (lit 0UL 1) (is 5UL)) (freshThere ||| stopWrites)
                let stepArms = wireBit "debug_step_arms"
                (acting &&& is 7UL &&& unsettled) ==> stepArms
                let settled = wireBit "debug_settled"
                (acting &&& (is 6UL ||| is 7UL) &&& eq settle 4UL) ==> settled
                let rejoins = wireBit "debug_rejoins"
                (settled &&& wasDropped) ==> rejoins
                let rejoining = wireBit "debug_rejoining"
                (eq state 2UL &&& (is 6UL ||| is 7UL)) ==> rejoining
                memWrite dropped turnSlot (cat (bnot ends) stopHeld) (stopHeld ||| freshThere ||| ends ||| (debugDone &&& rejoining))

                ((eq state 1UL &&& ofSlot) ||| eq state 2UL) ==> b.debuggerBusy
                (stopWrites &&& is 5UL) ==> b.stopAsked
                stopHeld ==> b.stopTurn
                (stopWrites &&& is 6UL) ==> b.stopLifted
                breakHit ==> b.breakTurn
                (debugDone &&& is 3UL) ==> b.breakLeft
                // A thread continued from a break keeps its slot until it
                // has run the instruction given it in the break's place:
                // that instruction waits on the slot, not the thread.
                (turnDone &&& substitutes) ==> b.breakLeftTurn

                If (acting &&& (is 6UL ||| is 7UL) &&& bnot (eq settle 4UL)) (fun () ->
                    If (bnot unsettled ||| stopWrites ||| stepArms) (fun () -> (settle + 1UL) ==> settle))

                ((acting &&& (is 3UL ||| is 4UL ||| is 8UL)) ||| rejoins) ==> borrows
                borrows ==> debugWants
                (borrows &&& bnot wakeValid &&& bnot buildTake &&& canTake) ==> debugTake
                mux (is 4UL) (lit 3UL 2) (mux (is 3UL) (lit 2UL 2) (mux (is 8UL) (lit 1UL 2) (lit 0UL 2))) ==> debugKind
                slice (dataBits - 1) 0 second ==> debugIndex
                slice (returnBits - 1) 0 second ==> debugReturnIndex
                slice (cellWidth - 1) (cellWidth - 1) second ==> debugOwn
                second ==> debugOwnPlace
                let heldBit = readOf build.tables stops "debug_held_bit" 1 turnSlotNext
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
                // The turn the debug port would borrow is the controller's:
                // to look at a thread it puts away and to set one it brings
                // back going.
                lit 0UL dataBits ==> debugIndex
                lit 0UL returnBits ==> debugReturnIndex
                lit 0UL 1 ==> debugOwn
                lit 0UL cellWidth ==> debugOwnPlace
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
            let debugOwn2 = regBit "debug_own_2"
            let debugOwn3 = regBit "debug_own_3"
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
                (debugTake &&& eq debugKind 3UL &&& debugOwn) ==> debugOwn2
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
            let generationOf (source: Expr) = field source (baseWidth - generationBits) generationBits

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
            (advances &&& debugging2 &&& debugOwn2) ==> debugOwn3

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
            // Each slot's stack is a memory of its own: every one is read
            // at the place, and the slot's is taken. A slot's stacks are
            // the controller's while it copies them, a machine's while it
            // has the data stack of the thread parked there, and the
            // core's otherwise.
            let sending =
                { holds = wireBit "send_holds"
                  slot = reg "send_slot" slotBits
                  at = wire "send_stack_at" dataBits
                  cell = lit 0UL cellWidth
                  writes = lit 0UL 1
                  read = wire "send_read" cellWidth }

            let delivering =
                let writes = wireBit "deliver_writes"

                { holds = writes
                  slot = wire "deliver_slot" slotBits
                  at = wire "deliver_at" dataBits
                  cell = wire "deliver_cell" cellWidth
                  writes = writes
                  read = lit 0UL cellWidth }

            let readApart (storage: MemoryStorage) (buffers: Mem list) (name: string) (bits: int) (address: Expr) (toController: Expr) (leases: StackLease list) =
                let reads =
                    [ for slot, memory in List.indexed buffers ->
                          let theirs = threads.owns &&& eq threads.slot (uint64 slot)

                          (mux theirs (slice (bits - 1) 0 threads.stackAt) (slice (bits - 1) 0 address), leases)
                          ||> List.fold (fun rest lease -> mux (lease.holds &&& eq lease.slot (uint64 slot)) lease.at rest)
                          |> readOf storage memory $"{name}_%d{slot}" cellWidth ]

                let chosen = reg $"{name}_slot" slotBits
                slice (slotBits + bits - 1) bits address ==> chosen
                let word = wire name cellWidth
                selectIndexed chosen reads ==> word
                selectIndexed threads.slot reads ==> toController

                for lease in leases do
                    selectIndexed lease.slot reads ==> lease.read

                word

            let writeApart (name: string) (buffers: Mem list) (bits: int) (target: Expr) (cell: Expr) (enable: Expr) (controllerWrites: Expr) (leases: StackLease list) =
                let address = wire $"{name}_write_at" (slotBits + bits)
                target ==> address

                for slot, memory in List.indexed buffers do
                    let theirs = threads.owns &&& eq threads.slot (uint64 slot)
                    let held (lease: StackLease) = lease.holds &&& eq lease.slot (uint64 slot)

                    memWrite
                        memory
                        ((mux theirs (slice (bits - 1) 0 threads.stackAt) (slice (bits - 1) 0 address), leases)
                         ||> List.fold (fun rest lease -> mux (held lease) lease.at rest))
                        ((mux theirs threads.cell cell, leases) ||> List.fold (fun rest lease -> mux (held lease) lease.cell rest))
                        ((mux theirs controllerWrites (enable &&& eq (slice (slotBits + bits - 1) bits address) (uint64 slot)), leases)
                         ||> List.fold (fun rest lease -> mux (held lease) lease.writes rest))

            let nextRead = readApart build.dataStack threads.dataBuffers "next_read" dataBits nextAt threads.dataRead [ sending ]
            let returnTopAt = wire "return_top_at" (slotBits + returnBits)
            let returnTopRead = readApart build.returnStack threads.returnBuffers "return_top_read" returnBits returnTopAt threads.returnRead []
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
            field held baseWidth numberBits ==> threads.number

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
                      | PutField _ -> yield index
                      | _ -> () ]

            // A message sent from the stack: how many cells its instruction
            // says, whether it makes a thread, and how far the stack drops.
            let messages =
                [ for index, operation in indexed do
                      match operation with
                      | SendCells cells -> yield index, cells, false
                      | SpawnCells cells -> yield index, cells, true
                      | _ -> () ]

            // A message with a run of a block after its cells from the
            // stack: three cells more to drop, the run's place, step and
            // count.
            let usesRuns =
                program.instructions
                |> Array.exists (fun instruction ->
                    match instruction with
                    | External e ->
                        match operations[e.index] with
                        | SendRun _
                        | ReceiveHead _
                        | ReceiveRun -> true
                        | _ -> false
                    | _ -> false)

            if usesRuns && not build.runs then
                failwith $"core kind '{name}': the program sends or receives a run of a block, and the build does not have `runs`"

            if build.runs && program.allocators.IsEmpty then
                failwith $"core kind '{name}': a build with `runs` needs a program with an allocator, for the block a run is of"

            let sendRuns =
                [ if build.runs then
                      for index, operation in indexed do
                          match operation with
                          | SendRun cells -> yield index, cells
                          | _ -> () ]

            let messageCountBits = bitsToHold (messageCellsMost + 1)
            let isMessage = wireBit "is_message"
            anyOf ([ for index, _, _ in messages -> index ] @ List.map fst sendRuns) ==> isMessage
            let isSpawn = wireBit "is_spawn"
            anyOf [ for index, _, spawns in messages do if spawns then yield index ] ==> isSpawn
            let messageCount = wire "message_cells" messageCountBits

            (lit 0UL messageCountBits, [ for index, cells, _ in messages -> index, cells ] @ sendRuns)
            ||> List.fold (fun rest (index, cells) -> mux (named index) (lit (uint64 cells) messageCountBits) rest)
            ==> messageCount
            // A message drops its cells and its destination, and a thread
            // made drops its address as well. One that asks for more cells
            // than its stack holds is not sent: it overruns.
            let dropBits = bitsToHold (messageCellsMost + 2)
            let messageDrop = wire "message_drop" dropBits

            (lit 0UL dropBits, [ for index, cells, spawns in messages -> index, cells + (if spawns then 2 else 1) ] @ [ for index, cells in sendRuns -> index, cells + 4 ])
            ||> List.fold (fun rest (index, drop) -> mux (named index) (lit (uint64 drop) dropBits) rest)
            ==> messageDrop
            let dropsMessage = wireBit "drops_message"
            (isExternal &&& isMessage) ==> dropsMessage
            let pointerWide = wire "message_pointer" (max dataBits dropBits + 1)
            pad (max dataBits dropBits + 1) dataPointer ==> pointerWide
            let messageShort = wireBit "message_short"
            (dropsMessage &&& lt pointerWide (pad (max dataBits dropBits + 1) messageDrop)) ==> messageShort

            let isOwnName = wireBit "is_own_name"
            named (indexOf OwnName) ==> isOwnName
            let isOwnCore = wireBit "is_own_core"
            named (indexOf OwnCore) ==> isOwnCore
            let isEnd = wireBit "is_end"
            named (indexOf EndThread) ==> isEnd
            let receiveHeads =
                [ if build.runs then
                      for index, operation in indexed do
                          match operation with
                          | ReceiveHead cells -> yield index, cells
                          | _ -> () ]

            let receives =
                [ for index, operation in indexed do
                      match operation with
                      | ReceiveCells cells -> yield index, cells
                      | _ -> () ]
                @ receiveHeads

            let isReceive = wireBit "is_receive"
            anyOf (List.map fst receives) ==> isReceive
            let receiveCount = wire "receive_cells" messageCountBits

            (lit 0UL messageCountBits, receives)
            ||> List.fold (fun rest (index, cells) -> mux (named index) (lit (uint64 cells) messageCountBits) rest)
            ==> receiveCount
            let takesMessage = wireBit "takes_message"
            (isExternal &&& isReceive) ==> takesMessage
            let pointerTaken = wire "message_pointer_taken" (max dataBits dropBits + 1)
            (pointerWide + pad (max dataBits dropBits + 1) receiveCount) ==> pointerTaken
            // What a thread parked in `receive` waits with: where its
            // stack is, and how many cells it says the message has.
            let parkedPointers = [ for slot in 0 .. slots - 1 -> reg $"receive_pointer_%d{slot}" dataBits ]
            let parkedCounts = [ for slot in 0 .. slots - 1 -> reg $"receive_count_%d{slot}" messageCountBits ]

            // With runs: whether the message is sent from a block, whether a
            // `receive` takes only a message's first cells, and whether it
            // takes the rest into a block.
            let runSends, headReceives, runReceives =
                if build.runs then
                    let runSends = wireBit "is_send_run"
                    anyOf (List.map fst sendRuns) ==> runSends
                    let headReceives = wireBit "is_receive_head"
                    anyOf (List.map fst receiveHeads) ==> headReceives
                    let runReceives = wireBit "is_receive_run"
                    named (indexOf ReceiveRun) ==> runReceives
                    Some(runSends :> Expr), Some(headReceives :> Expr), Some(runReceives :> Expr)
                else
                    None, None, None

            let parkedHeads = [ if build.runs then for slot in 0 .. slots - 1 -> regBit $"receive_head_%d{slot}" ]

            for slot in 0 .. slots - 1 do
                If (receiveParks &&& eq slot3 (uint64 slot)) (fun () ->
                    dataPointer ==> parkedPointers[slot]
                    receiveCount ==> parkedCounts[slot]
                    headReceives |> Option.iter (fun heads -> heads ==> parkedHeads[slot]))
            let bound =
                [ for port, pins in reached do
                      for pin in pins do
                          match pin with
                          | Bound address -> yield named (indexOf (PushDestination(portName port))), address
                          | _ -> () ]

            let isBound = wireBit "is_destination"
            bound |> List.fold (fun any (is, _) -> any ||| is) (lit 0UL 1) ==> isBound
            // An own cell is an external instruction with bit 7 set, which
            // no port's operation has. The place is its low bits, or the
            // top of the stack when bit 6 says so; a read takes a result
            // and a write does not.
            // The allocators' blocks: one memory, each allocator a range
            // of it. A slot's thread has one block at most as its own;
            // where it starts and which allocator it is from are in
            // registers of the slot, and in a table by the thread's number
            // for a thread that is put away.
            let allocators = program.allocators
            let blockCells = allocators |> List.sumBy (fun allocator -> allocator.cells * allocator.blocks)
            let blockBits = max 1 (bitsToHold blockCells)
            let allocatorBits = max 1 (bitsToHold allocators.Length)
            let blockAts = [ for slot in 0 .. slots - 1 -> reg $"block_at_%d{slot}" blockBits ]
            let blockHases = [ for slot in 0 .. slots - 1 -> regBit $"block_has_%d{slot}" ]
            let blockOfs = [ for slot in 0 .. slots - 1 -> reg $"block_of_%d{slot}" allocatorBits ]
            let blockAt = wire "block_at" blockBits
            selectIndexed slot3 [ for at in blockAts -> at :> Expr ] ==> blockAt
            let blockHas = wireBit "block_has"
            selectIndexed slot3 [ for has in blockHases -> has :> Expr ] ==> blockHas
            let blockOf = wire "block_of" allocatorBits
            selectIndexed slot3 [ for from in blockOfs -> from :> Expr ] ==> blockOf
            // The block a slot's thread has in use, kept the same way.
            let useAts = [ for slot in 0 .. slots - 1 -> reg $"use_at_%d{slot}" blockBits ]
            let useHases = [ for slot in 0 .. slots - 1 -> regBit $"use_has_%d{slot}" ]
            let useOfs = [ for slot in 0 .. slots - 1 -> reg $"use_of_%d{slot}" allocatorBits ]
            let useAt = wire "use_at" blockBits
            selectIndexed slot3 [ for at in useAts -> at :> Expr ] ==> useAt
            let useHas = wireBit "use_has"
            selectIndexed slot3 [ for has in useHases -> has :> Expr ] ==> useHas
            let useOf = wire "use_of" allocatorBits
            selectIndexed slot3 [ for from in useOfs -> from :> Expr ] ==> useOf
            let isUse = wireBit "is_use"
            let useTakes = wireBit "use_takes"
            let isOwnBlock = wireBit "is_own_block"
            let isAllocate = wireBit "is_allocate"
            let isFree = wireBit "is_free"
            let isBlockPlace = wireBit "is_block_place"
            let ownBlockTakes = wireBit "own_block_takes"
            let blockTakes = wireBit "block_takes"
            let freeDoes = wireBit "block_free_does"
            let blockFaults = wireBit "block_faults"
            // A block's handle: this core's number at the top of a cell, a
            // mark under it, and where the block starts in the low bits.
            // A cell's address is a handle with a place added.
            let handleMark = cellWidth - build.nodeBits - 1

            if not allocators.IsEmpty && blockBits > handleMark then
                failwith $"core kind '{name}': the program's blocks are %d{blockCells} cells, and a cell of %d{cellWidth} bits has %d{handleMark} under a node's number and a handle's mark to say where one starts"

            let handleOf (at: Expr) = cat node (cat (lit 1UL 1) (pad handleMark at))

            let handleGood (cell: Expr) =
                eq (slice (cellWidth - 1) (cellWidth - build.nodeBits) cell) node
                &&& slice handleMark handleMark cell
                &&& lt (slice (handleMark - 1) 0 cell) (lit (uint64 blockCells) handleMark)

            let allocatorAt (at: Expr) =
                (lit 0UL allocatorBits, List.indexed allocators |> List.rev)
                ||> List.fold (fun chosen (index, _) ->
                    let ends' = allocators |> List.take (index + 1) |> List.sumBy (fun earlier -> earlier.cells * earlier.blocks)
                    mux (lt at (lit (uint64 ends') (blockBits + 1))) (lit (uint64 index) allocatorBits) chosen)

            let cellsOf (which: Expr) =
                selectIndexed which ([ for allocator in allocators -> lit (uint64 allocator.cells) cellWidth ] @ List.replicate ((1 <<< allocatorBits) - allocators.Length) (lit 0UL cellWidth))

            let topAt = wire "block_top_at" blockBits
            slice (blockBits - 1) 0 top ==> topAt
            let ownBlockNow = wireBit "own_block_now"
            let ownBlockFaults = wireBit "own_block_faults"
            let blockTaken = wire "own_block_taken" blockBits
            let blockFrom = wire "own_block_from" allocatorBits

            let ownMemory =
                if allocators.IsEmpty then
                    lit 0UL 1 ==> isOwnBlock
                    lit 0UL 1 ==> isAllocate
                    lit 0UL 1 ==> isFree
                    lit 0UL 1 ==> isBlockPlace
                    lit 0UL 1 ==> isUse
                    lit 0UL 1 ==> blockFaults
                    lit 0UL 1 ==> ownBlockNow
                    lit 0UL 1 ==> ownBlockFaults
                    lit 0UL blockBits ==> blockTaken
                    lit 0UL allocatorBits ==> blockFrom
                    None
                else
                    let named' = [ for index in 0 .. allocators.Length - 1 -> named (indexOf (OwnBlock index)) ||| named (indexOf (Allocate index)) ]
                    (isExternal &&& anyOf [ for index in 0 .. allocators.Length - 1 -> indexOf (OwnBlock index) ]) ==> isOwnBlock
                    (isExternal &&& anyOf [ for index in 0 .. allocators.Length - 1 -> indexOf (Allocate index) ]) ==> isAllocate
                    (isExternal &&& named (indexOf Free)) ==> isFree
                    (isExternal &&& named (indexOf BlockPlace)) ==> isBlockPlace
                    (isExternal &&& named (indexOf UseBlock)) ==> isUse
                    named' |> List.indexed |> List.fold (fun chosen (index, is) -> mux is (lit (uint64 index) allocatorBits) chosen) (lit 0UL allocatorBits) ==> blockFrom
                    let freed = wire "block_freed_of" allocatorBits
                    allocatorAt (pad (blockBits + 1) topAt) ==> freed

                    // Each allocator's free blocks: those never used, counted
                    // out, and those given back, in a ring read one ahead.
                    let states =
                        [ for index, allocator in List.indexed allocators ->
                              let start = allocators |> List.take index |> List.sumBy (fun earlier -> earlier.cells * earlier.blocks)
                              let ringBits = max 1 (bitsToHold allocator.blocks)
                              let countBits = bitsToHold (allocator.blocks + 1)
                              let fresh = reg $"block_fresh_%d{index}" countBits
                              let freshAt = reg $"block_fresh_at_%d{index}" blockBits
                              let head = reg $"block_free_head_%d{index}" ringBits
                              let tail = reg $"block_free_tail_%d{index}" ringBits
                              let count = reg $"block_free_count_%d{index}" countBits
                              let fetched = regBit $"block_free_fetched_%d{index}"
                              let ring = memoryOf build.ring $"block_free_%d{index}" ringBits blockBits
                              let freshLeft = wireBit $"block_fresh_left_%d{index}"
                              bnot (eq fresh (uint64 allocator.blocks)) ==> freshLeft
                              let takes = wireBit $"block_takes_%d{index}"
                              (blockTakes &&& eq blockFrom (uint64 index)) ==> takes
                              let pops = wireBit $"block_free_pops_%d{index}"
                              (takes &&& bnot freshLeft) ==> pops
                              let pushes = wireBit $"block_free_pushes_%d{index}"
                              ((ends &&& blockHas &&& eq blockOf (uint64 index)) ||| (freeDoes &&& eq freed (uint64 index))) ==> pushes
                              let read = readOf build.ring ring $"block_free_read_%d{index}" blockBits (mux pops (head + 1UL) head)
                              memWrite ring tail (mux freeDoes topAt blockAt) pushes
                              If pushes (fun () -> (tail + 1UL) ==> tail)
                              If pops (fun () -> (head + 1UL) ==> head)

                              If (takes &&& freshLeft) (fun () ->
                                  (fresh + 1UL) ==> fresh
                                  (freshAt + lit (uint64 allocator.cells) blockBits) ==> freshAt)

                              ifElse
                                  [ pushes &&& bnot pops, (fun () -> (count + 1UL) ==> count)
                                    pops &&& bnot pushes, (fun () -> (count - 1UL) ==> count) ]

                              ifElse
                                  [ pops, (fun () -> bnot (lt count (lit 2UL countBits)) ==> fetched)
                                    bnot fetched, (fun () -> bnot (eq count 0UL) ==> fetched) ]

                              let ready = freshLeft ||| fetched
                              let none = bnot freshLeft &&& eq count 0UL
                              let taken = mux freshLeft (lit (uint64 start) blockBits + freshAt) read
                              ready, none, taken ]

                    let pick (of': Expr * Expr * Expr -> Expr) = selectIndexed blockFrom ([ for state in states -> of' state ] @ List.replicate ((1 <<< allocatorBits) - states.Length) (of' states.Head))
                    let ready = wireBit "own_block_ready"
                    pick (fun (ready, _, _) -> ready) ==> ready
                    let none = wireBit "own_block_none"
                    pick (fun (_, none, _) -> none) ==> none
                    pick (fun (_, _, taken) -> taken) ==> blockTaken
                    // A thread has one block; taking one with none left,
                    // or a second, stops it.
                    ((isOwnBlock &&& (none ||| blockHas)) ||| (isAllocate &&& none)) ==> ownBlockFaults
                    // A handle given back must be this core's; a place
                    // must be inside its handle's block.
                    let nextAt = wire "block_next_at" blockBits
                    slice (blockBits - 1) 0 next ==> nextAt

                    (((isFree ||| isUse) &&& bnot (handleGood top))
                     ||| (isBlockPlace &&& bnot (handleGood next &&& lt top (cellsOf (allocatorAt (pad (blockBits + 1) nextAt))))))
                    ==> blockFaults

                    (((isOwnBlock ||| isAllocate) &&& (ready ||| none)) ||| (isOwnBlock &&& blockHas) ||| isFree ||| isBlockPlace ||| isUse) ==> ownBlockNow
                    Some(memoryOf build.blocks "own_cells" blockBits cellWidth)

            // An own cell: a cell of the thread's block, read or written by
            // an instruction of its own. The place is the instruction's low
            // bits, or the top of the stack when bit 6 says so; a read takes
            // a result and a write does not. The memory answers a cycle
            // after it is addressed. A read whose place is in the
            // instruction is asked for while the instruction before it
            // runs, and takes one cycle; where that was not done, and for
            // a place on the stack, the read's first cycle addresses the
            // memory and its second has the cell. A place outside the
            // block, or a thread with no block, is the thread's fault.
            let own =
                match ownMemory with
                | None -> None
                | Some memory ->
                    let isOwn = wireBit "is_own_cell"
                    (isExternal &&& flag 7) ==> isOwn
                    let reads = wireBit "own_reads"
                    (isOwn &&& takesResult) ==> reads
                    let writes = wireBit "own_writes"
                    (isOwn &&& bnot takesResult) ==> writes
                    let place = wire "own_place" cellWidth
                    mux (flag ownOnTopBit) top (pad cellWidth (slice (ownPlaceWidth - 1) 0 instruction)) ==> place
                    // The block: the thread's own, or the one it has in
                    // use.
                    let inUse = wireBit "own_in_use"
                    mux (flag ownOnTopBit) (flag 1) (flag ownInUseBit) ==> inUse
                    let has = wireBit "own_block_there"
                    mux inUse useHas blockHas ==> has
                    let starts' = wire "own_block_start" blockBits
                    mux inUse useAt blockAt ==> starts'
                    let limit = wire "own_limit" cellWidth
                    cellsOf (mux inUse useOf blockOf) ==> limit

                    // With the place on the stack and the instruction's
                    // lowest bit up, the top is a cell's address as a
                    // handle and a place make it.
                    let absolute = wireBit "own_absolute"
                    (isOwn &&& flag ownOnTopBit &&& flag 0) ==> absolute
                    let faults = wireBit "own_faults"
                    (isOwn &&& mux absolute (bnot (handleGood top)) (bnot has ||| bnot (lt place limit))) ==> faults
                    let at = wire "own_at" blockBits
                    mux absolute topAt (starts' + (if cellWidth >= blockBits then slice (blockBits - 1) 0 place else pad blockBits place)) ==> at
                    let aims = wireBit "own_aims"
                    let aimed = regBit "own_aimed"
                    let asked = regBit "own_asked"
                    let askedSlot = reg "own_asked_slot" slotBits
                    let askedPlace = reg "own_asked_place" (ownPlaceWidth + 1)
                    let askedHit = wireBit "own_asked_hit"
                    (asked &&& eq askedSlot slot3 &&& eq askedPlace (slice ownPlaceWidth 0 instruction) &&& bnot (flag ownOnTopBit)) ==> askedHit
                    (reads &&& bnot aimed &&& bnot askedHit &&& bnot faults) ==> aims

                    Some
                        { is = isOwn
                          reads = reads
                          writes = writes
                          at = at
                          onTop = flag ownOnTopBit
                          aims = aims
                          aimed = aimed
                          asked = asked
                          askedSlot = askedSlot
                          askedPlace = askedPlace
                          faults = faults
                          memory = memory
                          cell = wire "own_cell" cellWidth }

            let withOwn (pick: OwnPath -> Expr) (rest: Expr) =
                match own with
                | Some path -> pick path ||| rest
                | None -> rest

            let blockLease =
                if build.runs then
                    Some
                        { readWants = wireBit "run_read_wants"
                          readAt = wire "run_read_at" blockBits
                          readGranted = wireBit "run_read_granted"
                          read = wire "run_read" cellWidth
                          writeWants = wireBit "run_write_wants"
                          writeAt = wire "run_write_at" blockBits
                          writeCell = wire "run_write_cell" cellWidth
                          writeBusy = wireBit "run_write_busy" }
                else
                    None

            /// A value as so many bits: its low bits, or zeros above it.
            let fitted (bits: int) (value: Expr) = if width value >= bits then slice (bits - 1) 0 value else pad bits value

            /// Whether a cell has anything above its low `bits`.
            let above (bits: int) (cell: Expr) = if width cell > bits then bnot (eq (slice (width cell - 1) bits cell) 0UL) else lit 0UL 1

            let runBits = bitsToHold (kind.depths.message + 1)

            let isImmediate = wireBit "is_immediate"
            withOwn (fun path -> path.is) (isOwnName ||| isOwnCore ||| isEnd ||| isBound ||| ownBlockNow) ==> isImmediate
            let isPut = wireBit "is_put"
            anyOf puts ==> isPut
            let isLaterTake = wireBit "is_later_take"
            anyOf (List.map fst laterTakes) ==> isLaterTake
            let putOpen = wireBit "put_open"
            let asks = wireBit "asks"
            (turn &&& isExternal &&& bnot isPut &&& bnot isLaterTake &&& bnot isImmediate &&& bnot awaiting &&& bnot messageShort) ==> asks
            let runs = wireBit "runs"
            let would = wireBit "would_run"

            (turn &&& (bnot isExternal ||| isLaterTake ||| isImmediate ||| (isPut &&& putOpen) ||| (bnot isPut &&& awaiting) ||| messageShort))
            ==> would

            let leavesThread = wireBit "leaves_thread"
            let endWaits = wireBit "end_waits"
            // A thread's end is also when its mailbox is given back, which
            // waits for the mailbox machine.
            (would &&& leavesThread &&& (reportsFull ||| bnot mailIdle)) ==> endWaits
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

            (asks
             &&& (match runReceives with
                  | Some runs -> isReceive ||| runs
                  | None -> isReceive))
            ==> receiveAsks

            let completes = wireBit "completes"

            let narrowed (wireName: string) (format: NumberFormat) (cell: Expr) =
                let bits = if format.totalWidth = cellWidth then cell else slice (format.totalWidth - 1) 0 cell
                let narrow = wire wireName (if format.signed then SInt format.totalWidth else UInt format.totalWidth)
                (if format.signed then asSInt bits else bits) ==> narrow
                narrow

            let widened (narrow: Expr) = asUInt (pad cellWidth narrow)
            let noAnswer = lit 0UL answerWidth
            let asAnswer (cells: Expr) = cat (lit 0UL (answerWidth - width cells)) cells

            // What the thread in the third stage has claimed and not let go:
            // a stream out whose fields it has put, or the message it is
            // making. A claim is kept by slot, so a thread is not put away
            // while it holds one.
            let claims = ResizeArray<Expr>()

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
                              claims.Add(claimed &&& eq claimant slot3)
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

                  // Sending. A thread that sends parks with its message on
                  // its stack, and its slot waits in a ring. The sender
                  // has the data stack of the slot at the ring's head while
                  // it puts the destination and then the cells in the
                  // order they were written, a beat a cycle; the cell under
                  // the message is read last and wakes the thread as its
                  // new top. A thread being made has its address on top
                  // and its maker under it: they leave in the other order.
                  // A slot is in the ring once at most, so the ring never
                  // fills. Its word is read a cycle after its head is
                  // settled, which the sender waits out.
                  let sendParks = wireBit "send_parks"
                  (asks &&& isMessage) ==> sendParks
                  let ringBits = bitsToHold slots
                  let parkedWidth = (if build.runs then 1 else 0) + 1 + messageCountBits + dataBits + cellWidth + slotBits
                  let ring = memoryOf build.ring "send_ring" ringBits parkedWidth
                  let ringHead = reg "send_ring_head" ringBits
                  let ringTail = reg "send_ring_tail" ringBits
                  let ringCount = reg "send_ring_count" (ringBits + 1)
                  let parkedWord = cat isSpawn (cat messageCount (cat dataPointer (cat top slot3)))

                  memWrite
                      ring
                      ringTail
                      (match runSends with
                       | Some runs -> cat runs parkedWord
                       | None -> parkedWord)
                      sendParks
                  If sendParks (fun () -> (ringTail + 1UL) ==> ringTail)
                  let parked = readOf build.ring ring "send_ring_read" parkedWidth ringHead
                  let stateBits = if build.runs then 4 else 3
                  let state = reg "send_state" stateBits
                  let is (code: uint64) = eq state code
                  let idle, aimsMaker, heads, addresses, carries, wakes, fetches = is 0UL, is 1UL, is 2UL, is 3UL, is 4UL, is 5UL, is 6UL

                  ifElse
                      [ sendParks &&& bnot fetches, (fun () -> (ringCount + 1UL) ==> ringCount)
                        fetches &&& bnot sendParks, (fun () -> (ringCount - 1UL) ==> ringCount) ]

                  If fetches (fun () -> (ringHead + 1UL) ==> ringHead)
                  let sentTop = reg "send_top" cellWidth
                  let pointer = reg "send_pointer" dataBits
                  let at = reg "send_at" dataBits
                  let under = reg "send_under" dataBits
                  let left = reg "send_left" messageCountBits
                  let spawns = regBit "send_spawns"

                  // A message with a run: the run's count, step and place
                  // are read from the stack under the destination, the run
                  // is held to its block, and then each of its cells is
                  // read from the block and offered after the stack's.
                  let run =
                      match blockLease with
                      | Some _ ->
                          Some
                              { now = regBit "send_run"
                                left = reg "send_run_left" runBits
                                step = reg "send_run_step" blockBits
                                rel = reg "send_run_place" blockBits
                                cell = reg "send_run_cell" cellWidth
                                bad = regBit "send_run_bad"
                                aimsCount = is 7UL
                                takesCount = is 8UL
                                takesStep = is 9UL
                                takesPlace = is 10UL
                                checks = is 11UL
                                asks = is 12UL
                                gets = is 13UL
                                holds = is 14UL
                                refuses = wireBit "send_run_refuses" }
                      | None -> None

                  bnot (idle ||| fetches) ==> sending.holds
                  let outReady = wireBit "send_out_ready"
                  registerStreamReady outReady
                  let moves = wireBit "send_moves"

                  ((match run with
                    | Some run -> heads ||| addresses ||| carries ||| run.gets ||| run.holds
                    | None -> heads ||| addresses ||| carries)
                   &&& outReady)
                  ==> moves

                  let outCell = wire "send_out_cell" cellWidth

                  mux
                      heads
                      (mux spawns sending.read sentTop)
                      (mux
                          addresses
                          sentTop
                          (match run, blockLease with
                           | Some run, Some lease -> mux run.gets lease.read (mux run.holds run.cell sending.read)
                           | _ -> sending.read))
                  ==> outCell

                  let outLast = wireBit "send_out_last"

                  (match run with
                   | Some run -> (addresses &&& eq left 0UL) ||| (carries &&& eq left 1UL &&& bnot run.now) ||| ((run.gets ||| run.holds) &&& eq run.left 1UL)
                   | None -> (addresses &&& eq left 0UL) ||| (carries &&& eq left 1UL))
                  ==> outLast

                  let stackAt =
                      mux
                          (aimsMaker ||| (heads &&& spawns))
                          pointer
                          (mux (wakes ||| (moves &&& outLast)) under (mux (carries &&& moves) (at + 1UL) at))

                  (match run with
                   | Some run ->
                       mux
                           run.aimsCount
                           pointer
                           (mux run.takesCount (pointer - 1UL) (mux run.takesStep (pointer - 2UL) (mux (run.asks ||| run.gets ||| run.holds ||| run.refuses) under stackAt)))
                   | None -> stackAt)
                  ==> sending.at

                  let taken = wire "send_taken_pointer" dataBits
                  slice (slotBits + cellWidth + dataBits - 1) (slotBits + cellWidth) parked ==> taken
                  let takenCount = wire "send_taken_count" messageCountBits
                  slice (slotBits + cellWidth + dataBits + messageCountBits - 1) (slotBits + cellWidth + dataBits) parked ==> takenCount
                  let takenCells = wire "send_taken_cells" dataBits
                  (if dataBits >= messageCountBits then pad dataBits takenCount else slice (dataBits - 1) 0 takenCount) ==> takenCells
                  let takenSpawns = wireBit "send_taken_spawns"
                  slice (messageCountBits + dataBits + cellWidth + slotBits) (messageCountBits + dataBits + cellWidth + slotBits) parked ==> takenSpawns
                  let landed = wireBit "send_landed"

                  match run, blockLease with
                  | Some run, Some lease ->
                      let takenRun = wireBit "send_taken_run"
                      slice (parkedWidth - 1) (parkedWidth - 1) parked ==> takenRun
                      // Under a run's destination are its count, its step
                      // and its place, and the stack's cells are under those.
                      let takenUnder = wire "send_taken_under" dataBits
                      mux takenRun (taken - 3UL) taken ==> takenUnder
                      let usedAt = wire "send_run_block" blockBits
                      selectIndexed sending.slot [ for at in useAts -> at :> Expr ] ==> usedAt
                      let usedHas = wireBit "send_run_block_there"
                      selectIndexed sending.slot [ for has in useHases -> has :> Expr ] ==> usedHas
                      let width' = blockBits + runBits + 1
                      let limit = wire "send_run_limit" width'
                      let usedCells = wire "send_run_cells" cellWidth
                      cellsOf (selectIndexed sending.slot [ for from in useOfs -> from :> Expr ]) ==> usedCells
                      fitted width' usedCells ==> limit
                      // The last place of the run, worked out a bit of its
                      // count a cycle.
                      let reach = reg "send_run_reach" width'
                      let doubled = reg "send_run_doubled" width'
                      let counted = reg "send_run_counted" runBits
                      let ended = wireBit "send_run_checked"
                      eq counted 0UL ==> ended
                      (run.checks &&& ended &&& (run.bad ||| bnot (lt reach limit))) ==> run.refuses
                      let most = lit (uint64 kind.depths.message) cellWidth
                      let lasts = wireBit "send_run_last"
                      eq run.left 1UL ==> lasts
                      run.asks ==> lease.readWants
                      (usedAt + run.rel) ==> lease.readAt

                      let moved () =
                          ifElse
                              [ lasts, (fun () -> 5UL ==> state)
                                lit 1UL 1,
                                (fun () ->
                                    (run.left - 1UL) ==> run.left
                                    (run.rel + run.step) ==> run.rel
                                    12UL ==> state) ]

                      ifElse
                          [ idle &&& bnot (eq ringCount 0UL), (fun () -> 6UL ==> state)
                            fetches,
                            (fun () ->
                                slice (slotBits - 1) 0 parked ==> sending.slot
                                slice (slotBits + cellWidth - 1) slotBits parked ==> sentTop
                                taken ==> pointer
                                takenCount ==> left
                                takenSpawns ==> spawns
                                takenRun ==> run.now
                                0UL ==> run.bad
                                mux takenSpawns (takenUnder - takenCells) (takenUnder - takenCells + 1UL) ==> at
                                mux takenSpawns (takenUnder - takenCells - 1UL) (takenUnder - takenCells) ==> under
                                mux takenRun (lit 7UL stateBits) (mux takenSpawns (lit 1UL stateBits) (lit 2UL stateBits)) ==> state)
                            aimsMaker, (fun () -> 2UL ==> state)
                            run.aimsCount, (fun () -> 8UL ==> state)
                            run.takesCount,
                            (fun () ->
                                fitted runBits sending.read ==> run.left
                                (eq sending.read 0UL ||| lt most sending.read ||| lt most (sending.read + pad cellWidth left)) ==> run.bad
                                9UL ==> state)
                            run.takesStep,
                            (fun () ->
                                fitted blockBits sending.read ==> run.step
                                If (above blockBits sending.read) (fun () -> 1UL ==> run.bad)
                                10UL ==> state)
                            run.takesPlace,
                            (fun () ->
                                fitted blockBits sending.read ==> run.rel
                                fitted width' (fitted blockBits sending.read) ==> reach
                                pad width' run.step ==> doubled
                                (run.left - 1UL) ==> counted
                                If (above blockBits sending.read ||| bnot usedHas) (fun () -> 1UL ==> run.bad)
                                11UL ==> state)
                            run.checks &&& bnot ended,
                            (fun () ->
                                If (slice 0 0 counted) (fun () -> (reach + doubled) ==> reach)
                                cat (slice (width' - 2) 0 doubled) (lit 0UL 1) ==> doubled
                                cat (lit 0UL 1) (slice (runBits - 1) 1 counted) ==> counted)
                            run.refuses,
                            (fun () ->
                                1UL ==> run.bad
                                5UL ==> state)
                            run.checks, (fun () -> 2UL ==> state)
                            heads &&& moves, (fun () -> mux spawns (lit 3UL stateBits) (mux (run.now &&& eq left 0UL) (lit 12UL stateBits) (lit 4UL stateBits)) ==> state)
                            addresses &&& moves, (fun () -> mux outLast (lit 5UL stateBits) (lit 4UL stateBits) ==> state)
                            carries &&& moves,
                            (fun () ->
                                (at + 1UL) ==> at
                                (left - 1UL) ==> left

                                ifElse
                                    [ outLast, (fun () -> 5UL ==> state)
                                      run.now &&& eq left 1UL, (fun () -> 12UL ==> state) ])
                            run.asks &&& lease.readGranted, (fun () -> 13UL ==> state)
                            run.gets &&& moves, moved
                            run.gets,
                            (fun () ->
                                lease.read ==> run.cell
                                14UL ==> state)
                            run.holds &&& moves, moved
                            wakes &&& landed, (fun () -> 0UL ==> state) ]
                  | _ ->
                      ifElse
                          [ idle &&& bnot (eq ringCount 0UL), (fun () -> 6UL ==> state)
                            fetches,
                            (fun () ->
                                slice (slotBits - 1) 0 parked ==> sending.slot
                                slice (slotBits + cellWidth - 1) slotBits parked ==> sentTop
                                taken ==> pointer
                                takenCount ==> left
                                takenSpawns ==> spawns
                                mux takenSpawns (taken - takenCells) (taken - takenCells + 1UL) ==> at
                                mux takenSpawns (taken - takenCells - 1UL) (taken - takenCells) ==> under
                                mux takenSpawns (lit 1UL 3) (lit 2UL 3) ==> state)
                            aimsMaker, (fun () -> 2UL ==> state)
                            heads &&& moves, (fun () -> mux spawns (lit 3UL 3) (lit 4UL 3) ==> state)
                            addresses &&& moves, (fun () -> mux outLast (lit 5UL 3) (lit 4UL 3) ==> state)
                            carries &&& moves,
                            (fun () ->
                                (at + 1UL) ==> at
                                (left - 1UL) ==> left
                                If outLast (fun () -> 5UL ==> state))
                            wakes &&& landed, (fun () -> 0UL ==> state) ]

                  let outgoing: Stream<Expr list> =
                      { payload = [ outCell; outLast ]
                        valid =
                          (match run with
                           | Some run -> heads ||| addresses ||| carries ||| run.gets ||| run.holds
                           | None -> heads ||| addresses ||| carries)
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

                  // The answer's bit above its cell says a run was not sent.
                  let sentAnswer =
                      match run with
                      | Some run when answerWidth = cellWidth + 1 -> cat run.bad sending.read
                      | Some run -> cat run.bad (cat (lit 0UL (answerWidth - cellWidth - 1)) sending.read)
                      | None -> asAnswer sending.read

                  yield sendParks, wakes, landed, sending.slot, sentAnswer, None

                  // Receiving. A core's mailboxes are chains of cells in one
                  // pool. A cell that arrives for a thread is written to a
                  // free cell of the pool at once and linked after the one
                  // before it, so a message leaves the network a beat a
                  // cycle; whole, it waits as a record to be filed, and
                  // filing joins it to its thread's chain with one link. A
                  // `receive` hands a cell over as an answer, its last mark
                  // above it, and gives the cell back.
                  let parks = receiveParks
                  let resetting = wireBit "mail_resetting"

                  // A number may wait long for its next thread, so a
                  // thread's mailbox is given back as the thread ends.
                  ends ==> resetting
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
                  // A name's slot is a thread's number, which is what its
                  // mailbox and its generation count are kept by; where the
                  // thread is, is read beside them.
                  let recordNumber = wire "file_number" numberBits
                  slice (generationBits + numberBits - 1) generationBits recordFor ==> recordNumber
                  let mailNumber = reg "mail_number" numberBits
                  let placed = readOf build.tables threads.place "thread_place_read" (slotBits + 1) recordNumber
                  let alive = readOf build.tables generations "generation_read" (generationBits + 1) recordNumber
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

                  // The controller asks two things of the machine, ahead of
                  // filing: mark a thread away, and mark it back.
                  let controllerAsks = threads.leaveAsks ||| threads.backAsks
                  let marking = wireBit "mail_marks"
                  (controllerAsks &&& mailIdle &&& bnot resetting &&& bnot receiveAsks) ==> marking
                  (unfiled.valid &&& mailIdle &&& bnot resetting &&& bnot receiveAsks &&& bnot mailStalled &&& bnot controllerAsks) ==> filing

                  let pointersAt = wire "mail_pointers_at" numberBits

                  mux mailLooks mailNumber (mux (resetting ||| parks) threads.number (mux (threads.leaveAsks ||| threads.backAsks) threads.thread recordNumber))
                  ==> pointersAt
                  let pointers = readOf build.tables mailPointers "mail_pointers_read" pointersWidth pointersAt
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
                  // With runs: a `receive-run` under way, which writes a
                  // message's cells to a block and not to the stack, and
                  // what it was asked with.
                  let runWalk =
                      match blockLease with
                      | Some _ -> Some(regBit "mail_run")
                      | None -> None

                  let waits = wireBit "mail_waits"

                  (match runWalk with
                   | Some run -> mailLooks &&& isReceiveKind &&& bnot holds &&& bnot run
                   | None -> mailLooks &&& isReceiveKind &&& bnot holds)
                  ==> waits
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
                  // A cell of a run is written when the turn is not writing
                  // the memory of blocks, and the walk waits a cycle when
                  // it is.
                  let runWaits =
                      match runWalk, blockLease with
                      | Some run, Some lease ->
                          let waits = wireBit "mail_run_waits"
                          (eq mailState 2UL &&& run &&& lease.writeBusy) ==> waits
                          Some waits
                      | _ -> None

                  let frees = wireBit "mail_frees"

                  (match runWaits with
                   | Some waits -> eq mailState 2UL &&& bnot waits
                   | None -> eq mailState 2UL)
                  ==> frees
                  (joins ||| dropsDead ||| hands) ==> unfiled.ready
                  let mailFiling = wireBit "mail_filing"
                  (bnot (eq mailState 0UL) &&& isFileKind) ==> mailFiling

                  // A message is handed over whole. The machine walks its
                  // cells a cycle each, from the thread's chain or, for a
                  // thread that was waiting, from the message as it is
                  // filed: each cell but the last is written onto the
                  // parked thread's stack and given back, and the last is
                  // the answer that wakes the thread.
                  let walkAt = reg "mail_walk_at" poolBits
                  let heldTail = reg "mail_held_tail" poolBits
                  let heldCount = reg "mail_held_count" poolCountBits
                  let place = reg "deliver_place" dataBits
                  let got = reg "deliver_got" messageCountBits
                  let wanted = reg "deliver_wanted" messageCountBits
                  let handsSlot = wire "mail_hands_slot" slotBits
                  slice (slotBits - 1) 0 placed ==> handsSlot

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
                  mux frees walkAt (mux hands recordHead reclaimAt) ==> pushed
                  // A thread's first cell and its link are read as it is
                  // looked at; a message's are read as it comes to be
                  // filed, for the hand-over.
                  let firstAt = wire "mail_first_at" poolBits
                  let linkAt = wire "mail_link_at" poolBits
                  mux mailReclaiming reclaimAt firstAt ==> linkAt
                  let link = readOf build.mailboxes mailLinks "mail_link_read" poolBits linkAt
                  let stored = readOf build.mailboxes mailbox "mail_stored" (cellWidth + 1) firstAt
                  let storedLast = wireBit "mail_stored_last"
                  slice cellWidth cellWidth stored ==> storedLast
                  let handsOn = wireBit "mail_hands_on"

                  // Where the hand-over ends: at a message's last cell, or,
                  // for a `receive-head`, when it has the cells it asked
                  // for, which must leave some of the message behind them.
                  let reachedNow = eq (mux hands (lit 1UL messageCountBits) (got + 1UL)) (mux hands (selectIndexed handsSlot parkedCounts) wanted)

                  let headWalk =
                      match blockLease with
                      | Some _ -> Some(regBit "mail_takes_head")
                      | None -> None

                  let stops, whole =
                      match headWalk with
                      | Some head ->
                          let reached = wireBit "deliver_reached"
                          reachedNow ==> reached
                          let heads = wireBit "deliver_heads"
                          mux hands (selectIndexed handsSlot [ for parked in parkedHeads -> parked :> Expr ]) head ==> heads
                          let stops = wireBit "deliver_stops"
                          (storedLast ||| (heads &&& reached)) ==> stops
                          let whole = wireBit "deliver_whole"
                          (reached &&& bnot (heads &&& storedLast)) ==> whole
                          stops :> Expr, whole
                      | None ->
                          storedLast :> Expr, wireBit "deliver_whole"

                  (hands &&& bnot stops) ==> handsOn
                  // The cell after the one in hand is read as that one is
                  // dealt with.
                  (match runWaits with
                   | Some waits -> mux waits walkAt (mux (frees ||| handsOn) link (mux mailLooks mailHead recordHead))
                   | None -> mux (frees ||| handsOn) link (mux mailLooks mailHead recordHead))
                  ==> firstAt

                  (match runWalk with
                   | Some run -> (frees ||| hands) &&& bnot stops &&& bnot run
                   | None -> (frees ||| hands) &&& bnot stops)
                  ==> delivering.writes

                  mux hands handsSlot mailSlot ==> delivering.slot
                  mux hands (selectIndexed handsSlot parkedPointers + 2UL) place ==> delivering.at
                  slice (cellWidth - 1) 0 stored ==> delivering.cell

                  if headWalk.IsNone then
                      reachedNow ==> whole

                  // The answer's bit above its cell says the message had
                  // as many cells as the thread's `receive` says; for a
                  // run, that every cell was written inside its block,
                  // and the cell is how many there were.
                  let handed =
                      match runWalk, blockLease with
                      | Some run, Some lease ->
                          let width' = blockBits + 1
                          let rel = reg "mail_run_place" width'
                          let step = reg "mail_run_step" blockBits
                          let start = reg "mail_run_block" blockBits
                          let limit = reg "mail_run_limit" width'
                          let bad = regBit "mail_run_bad"
                          let count = reg "mail_run_count" poolCountBits
                          let inside = wireBit "mail_run_inside"
                          (bnot bad &&& lt rel limit) ==> inside
                          (eq mailState 2UL &&& run &&& inside) ==> lease.writeWants
                          (start + slice (blockBits - 1) 0 rel) ==> lease.writeAt
                          let usedCells = wire "mail_run_cells" cellWidth
                          cellsOf useOf ==> usedCells
                          let counted = wire "mail_run_counted" poolCountBits
                          (count + 1UL) ==> counted
                          slice (cellWidth - 1) 0 stored ==> lease.writeCell

                          ifElse
                              [ parks,
                                (fun () ->
                                    (match runReceives with
                                     | Some runs -> runs
                                     | None -> lit 0UL 1)
                                    ==> run

                                    fitted width' (fitted blockBits next) ==> rel
                                    fitted blockBits top ==> step
                                    useAt ==> start
                                    fitted width' usedCells ==> limit
                                    (bnot useHas ||| above blockBits next ||| above blockBits top) ==> bad
                                    0UL ==> count)
                                frees &&& run,
                                (fun () ->
                                    (rel + pad width' step) ==> rel
                                    (count + 1UL) ==> count
                                    If (bnot inside) (fun () -> 1UL ==> bad))
                                landed, (fun () -> 0UL ==> run) ]

                          mux run (cat inside (fitted cellWidth counted)) (cat whole (slice (cellWidth - 1) 0 stored))
                      | _ -> cat whole (slice (cellWidth - 1) 0 stored)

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

                  let afterGive = cat none (cat (heldCount - 1UL) (cat heldTail link))
                  let afterHand = cat none (cat (recordCount - 1UL) (cat recordTail link))
                  let afterJoin = cat none (cat (slice (poolCountBits - 1) 0 after) (cat recordTail (mux holds mailHead recordHead)))
                  let asItIs = cat (mux waits one mailWaiting) (cat mailCount (cat mailTail mailHead))

                  // The marks of a thread table: a message that joins the
                  // mailbox of a thread that is away puts it in the ring of
                  // those ready, once.
                  let away = slice (pointersWidth - 2) (pointersWidth - 2) pointers
                  let queued = slice (pointersWidth - 1) (pointersWidth - 1) pointers
                  let isLeaveKind = eq mailKind 3UL
                  let isBackKind = eq mailKind 4UL
                  let leaves = wireBit "mail_leaves"
                  (mailLooks &&& isLeaveKind &&& (threads.leaveForced ||| (mailWaiting &&& bnot holds))) ==> leaves
                  leaves ==> threads.left
                  (mailLooks &&& isLeaveKind &&& bnot leaves) ==> threads.stayed
                  let backs = wireBit "mail_backs"
                  (mailLooks &&& isBackKind) ==> backs
                  backs ==> threads.backed
                  ((joins &&& away &&& bnot queued) ||| (leaves &&& threads.leaveForced)) ==> threads.readyPush

                  let marked (inRing: Expr) (isAway: Expr) (rest: Expr) = cat inRing (cat isAway rest)
                  let unmarked = marked none none
                  let quiet = cat none (cat mailCount (cat mailTail mailHead))

                  memWrite
                      mailPointers
                      mailNumber
                      (mux
                          frees
                          (unmarked afterGive)
                          (mux
                              resets
                              (lit 0UL pointersWidth)
                              (mux
                                  hands
                                  (unmarked afterHand)
                                  (mux
                                      joins
                                      (marked (queued ||| away) away afterJoin)
                                      (mux leaves (marked threads.leaveForced one quiet) (mux backs (unmarked quiet) (marked queued away asItIs)))))))
                      (frees ||| (mailLooks &&& bnot gives))

                  headWalk
                  |> Option.iter (fun head ->
                      ifElse
                          [ handsOn, (fun () -> selectIndexed handsSlot [ for parked in parkedHeads -> parked :> Expr ] ==> head)
                            mailLooks, (fun () -> selectIndexed mailSlot [ for parked in parkedHeads -> parked :> Expr ] ==> head) ])

                  ifElse
                      [ handsOn,
                        (fun () ->
                            link ==> walkAt
                            recordTail ==> heldTail
                            (recordCount - 1UL) ==> heldCount
                            (selectIndexed handsSlot parkedPointers + 3UL) ==> place
                            1UL ==> got
                            selectIndexed handsSlot parkedCounts ==> wanted)
                        mailLooks,
                        (fun () ->
                            mailHead ==> walkAt
                            mailTail ==> heldTail
                            mailCount ==> heldCount
                            (selectIndexed mailSlot parkedPointers + 2UL) ==> place
                            0UL ==> got
                            selectIndexed mailSlot parkedCounts ==> wanted)
                        frees &&& bnot stops,
                        (fun () ->
                            link ==> walkAt
                            (heldCount - 1UL) ==> heldCount
                            (place + 1UL) ==> place
                            (got + 1UL) ==> got) ]

                  ifElse
                      [ yield
                            resetting,
                            (fun () ->
                                1UL ==> mailState
                                2UL ==> mailKind
                                buildInto ==> mailSlot
                                threads.number ==> mailNumber)
                        yield
                            parks,
                            (fun () ->
                                1UL ==> mailState
                                0UL ==> mailKind
                                slot3 ==> mailSlot
                                0UL ==> mailStalled
                                threads.number ==> mailNumber)
                        yield
                            marking,
                            (fun () ->
                                1UL ==> mailState
                                mux threads.backAsks (lit 4UL 3) (lit 3UL 3) ==> mailKind
                                threads.thread ==> mailNumber)
                        yield
                            filing,
                            (fun () ->
                                1UL ==> mailState
                                1UL ==> mailKind
                                recordSlot ==> mailSlot
                                recordNumber ==> mailNumber)
                        yield mailStalled &&& mailIdle &&& unfiled.valid &&& bnot known, (fun () -> 0UL ==> mailStalled)
                        yield gives, (fun () -> 2UL ==> mailState)

                        // A `receive-run` with no cell waiting is answered
                        // at once, with nothing taken, and stops its thread.
                        match runWalk with
                        | Some run ->
                            yield
                                mailLooks &&& isReceiveKind &&& bnot holds &&& run,
                                (fun () ->
                                    lit 0UL (cellWidth + 1) ==> mailCell
                                    3UL ==> mailState)
                        | None -> ()

                        yield
                            hands,
                            (fun () ->
                                handed ==> mailCell
                                mux stops (lit 3UL 2) (lit 2UL 2) ==> mailState
                                // The thread to wake is in the slot its number
                                // is placed in.
                                handsSlot ==> mailSlot)
                        yield
                            mailLooks,
                            (fun () ->
                                If (bnot joinWaits) (fun () -> 0UL ==> mailState)
                                If refuses (fun () -> 1UL ==> mailStalled))
                        yield
                            frees &&& stops,
                            (fun () ->
                                handed ==> mailCell
                                3UL ==> mailState)
                        yield landed, (fun () -> 0UL ==> mailState) ]

                  // A thread that went to sleep in its slot, and one woken
                  // there, for the controller's choice of whom to put away.
                  waits ==> threads.sleeps
                  hands ==> threads.wakes
                  handsSlot ==> threads.wakesSlot
                  mailNumber ==> threads.readyPushed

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
            withOwn (fun path -> path.aims) (lit 0UL 1) ==> more

            let nameOf (creator: bool) (slot: Expr) (count: Expr) =
                messageAddress cellWidth node (cat (lit (if creator then 1UL else 0UL) 1) (cat slot count))

            let ownName = wire "own_name" cellWidth
            nameOf false threads.number generation ==> ownName

            let ownCore = wire "own_core" cellWidth
            nameOf true (lit 0UL numberBits) (lit 0UL generationBits) ==> ownCore
            ownCore ==> io.address
            ownName ==> reportName
            ownName ==> debugName
            ownCore ==> debugCore
            pad cellWidth pc ==> seen[0]
            top ==> seen[1]
            pad cellWidth dataPointer ==> seen[2]
            (match own with
             | Some path -> mux debugOwn3 path.cell next
             | None -> next)
            ==> seen[3]
            pad cellWidth returnPointer ==> seen[4]
            returnTop ==> seen[5]
            // A read says, above the two bits, which thread the slot holds.
            (match borrowers with
             | Some _ -> cat blockHas (pad (cellWidth - 1) (cat threads.number (cat debugAlive awaiting)))
             | None -> cat blockHas (pad (cellWidth - 1) (cat debugAlive awaiting)))
            ==> seen[6]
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

            let ownOr (pick: OwnPath -> Expr -> Expr) (rest: Expr) =
                match own with
                | Some path -> pick path rest
                | None -> rest

            mux
                isLiteral
                (cat (lit 0UL (cellWidth - literalWidth)) (slice (literalWidth - 1) 0 instruction))
                (mux
                    (isExternal &&& isOwnName)
                    ownName
                    (mux (isExternal &&& isOwnCore) ownCore (mux (isExternal &&& isBound) boundTo (mux (isExternal &&& takesResult) answerCell computed))))
            |> ownOr (fun path rest -> mux path.reads (mux path.aims top path.cell) rest)
            |> fun rest ->
                mux
                    isOwnBlock
                    top
                    (mux
                        isAllocate
                        (handleOf blockTaken)
                        (mux (isFree ||| isUse) next (mux isBlockPlace (cat (slice (cellWidth - 1) blockBits next) (slice (blockBits - 1) 0 next + topAt)) rest)))
            ==> newTop

            let dataMove = wire "data_move" 2

            mux isLiteral (lit 1UL 2) (mux isBranch (lit 3UL 2) (mux isCompute (slice 8 7 instruction) (mux isExternal (slice 9 8 instruction) (lit 0UL 2))))
            |> ownOr (fun path rest -> mux path.aims (lit 0UL 2) rest)
            ==> dataMove

            let returnMove = wire "return_move" 2

            mux isCall (lit 1UL 2) (mux isCompute (slice 6 5 instruction) (mux (isExternal &&& returns &&& bnot more) (lit 3UL 2) (lit 0UL 2)))
            ==> returnMove

            ((returns &&& bnot more &&& eq returnPointer 0UL) ||| (isExternal &&& isEnd)) ==> leavesThread

            let movedBy (move: Expr) (pointer: Expr) =
                mux (eq move 1UL) (pointer + 1UL) (mux (eq move 3UL) (pointer - 1UL) pointer)

            let dataPointerNext = wire "data_pointer_next" dataBits
            let pointerDropped = wire "message_pointer_dropped" (max dataBits dropBits + 1)
            (pointerWide - pad (max dataBits dropBits + 1) messageDrop) ==> pointerDropped
            mux dropsMessage (slice (dataBits - 1) 0 pointerDropped) (mux takesMessage (slice (dataBits - 1) 0 pointerTaken) (movedBy dataMove dataPointer))
            ==> dataPointerNext
            let returnPointerNext = wire "return_pointer_next" returnBits
            movedBy returnMove returnPointer ==> returnPointerNext

            let leaves (move: Expr) (pointer: Expr) (depth: int) =
                (eq move 1UL &&& eq pointer (uint64 depth)) ||| (eq move 3UL &&& eq pointer 0UL)

            let overruns = wireBit "overruns"

            (runs
             &&& bnot leavesThread
             &&& (mux
                      dropsMessage
                      messageShort
                      (mux
                          takesMessage
                          (lt (lit (uint64 kind.depths.data) (max dataBits dropBits + 1)) pointerTaken ||| bnot (slice (answerWidth - 1) (answerWidth - 1) answer))
                          (leaves dataMove dataPointer kind.depths.data))
                  ||| leaves returnMove returnPointer kind.depths.returns
                  ||| (match runSends, runReceives with
                       | Some sends, Some receives ->
                           // The answer's top bit: up for a run that was not
                           // sent, down for one that did not go into its
                           // block.
                           (isExternal &&& awaiting &&& sends &&& slice (answerWidth - 1) (answerWidth - 1) answer)
                           ||| (isExternal &&& awaiting &&& receives &&& bnot (slice (answerWidth - 1) (answerWidth - 1) answer))
                           ||| withOwn (fun path -> path.faults) (ownBlockFaults ||| blockFaults)
                       | _ -> withOwn (fun path -> path.faults) (ownBlockFaults ||| blockFaults))))
            ==> overruns

            (runs &&& bnot overruns) ==> completes
            (completes &&& leavesThread) ==> ends
            let stacks = wireBit "build_stacks"
            (pushes &&& bnot (eq dataPointer (uint64 kind.depths.data))) ==> stacks

            let fault = regBit "fault_held"
            If (overruns ||| (pushes &&& bnot stacks)) (fun () -> 1UL ==> fault)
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

            // A thread that has aimed the stack's read at an own cell keeps
            // the stage for the cycle that takes it, whoever waits: what
            // waits goes by `can_take`, which a kept stage holds off.
            (if build.slice = 0 then lit 0UL 1 else completes &&& bnot ends &&& bnot givesWay)
            |> withOwn (fun path -> completes &&& path.aims)
            ==> stays

            own |> Option.iter (fun path -> (completes &&& path.aims) ==> path.aimed)
            // A debug turn for the very thread the third stage is running
            // waits a cycle, for that thread's record to be written.
            (valid2 &&& (stays ||| (debugging2 &&& turnThere &&& eq slot2 slot3))) ==> hold2

            ifElse
                [ advances, (fun () -> lit (uint64 (max 1 build.slice - 1)) sliceBits ==> sliceLeft)
                  stays &&& bnot spent, (fun () -> (sliceLeft - 1UL) ==> sliceLeft) ]

            let writesNext = isLiteral ||| (isCompute &&& flag 10) ||| (isExternal &&& eq dataMove 1UL)
            let pushedPointer = wire "build_pointer" dataBits
            (dataPointer + 1UL) ==> pushedPointer
            // An own cell is written through the stack's one write, which
            // an instruction that drops a cell leaves free: the top, or the
            // cell under it when the place is the top. While a thread is
            // being made the instruction read is not one it is running,
            // and the write is the thread creator's.
            // A thread that parks in `receive` puts its top where a push
            // would, and the mailbox machine writes the message above it.
            let dataWriteAt = mux (stacks ||| receiveParks) pushedPointer dataPointerNext
            let dataWrites = (completes &&& writesNext) ||| stacks ||| receiveParks

            writeApart "data" threads.dataBuffers dataBits (cat slot3 dataWriteAt) top dataWrites threads.writesData [ delivering ]

            // An own cell is read a cycle after its first cycle addresses
            // it, and written in the cycle its instruction completes: the
            // top, or the cell under it when the place is the top.
            own
            |> Option.iter (fun path ->
                // A debug read that waits in the second stage has the
                // memory's read whenever the third is not addressing it;
                // a thread that addresses it keeps the third stage, so
                // the read is the debug port's the cycle before it moves
                // up.
                let debugAt = selectIndexed slot2 [ for at in blockAts -> at :> Expr ] + slice (blockBits - 1) 0 debugOwnPlace
                let debugHas = wireBit "own_debug_has"
                (valid2 &&& debugOwn2 &&& bnot path.aims) ==> debugHas

                // The instruction after the one that runs, as the code
                // has it. When it reads a named own cell and the thread
                // keeps the stage, the memory is addressed for it now.
                let ahead = readOf build.code code "fetched_ahead" instructionWidth (fetch + 1UL)
                let aheadReads = wireBit "own_ahead_reads"

                (bnot (slice 15 15 ahead) &&& eq (slice 14 13 ahead) 3UL &&& slice 12 12 ahead &&& slice 7 7 ahead &&& slice 10 10 ahead &&& bnot (slice ownOnTopBit ownOnTopBit ahead))
                ==> aheadReads

                let aheadInUse = slice ownInUseBit ownInUseBit ahead
                let aheadAt = wire "own_ahead_at" blockBits

                (mux aheadInUse useAt blockAt + (if blockBits >= ownPlaceWidth then pad blockBits (slice (ownPlaceWidth - 1) 0 ahead) else slice (blockBits - 1) 0 ahead))
                ==> aheadAt

                let asking = wireBit "own_asking"

                (completes &&& stays &&& aheadReads &&& mux aheadInUse useHas blockHas &&& bnot path.aims &&& bnot debugHas &&& bnot ownBlockTakes &&& bnot useTakes)
                ==> asking

                asking ==> path.asked

                If asking (fun () ->
                    slot3 ==> path.askedSlot
                    slice ownPlaceWidth 0 ahead ==> path.askedPlace)

                // A cell written in the cycle it is asked for is handed
                // over as written: the memory would bring what it held.
                let written = wire "own_written" cellWidth
                mux path.onTop next top ==> written
                let handed = regBit "own_handed"
                let handedCell = reg "own_handed_cell" cellWidth
                (asking &&& path.writes &&& eq path.at aheadAt) ==> handed
                written ==> handedCell
                match blockLease with
                | Some lease ->
                    // The turn's reads and writes go first; a machine
                    // beside the core has the memory in any other cycle.
                    let aiming = wireBit "own_aiming"
                    (turn &&& path.aims) ==> aiming
                    (lease.readWants &&& bnot aiming &&& bnot debugHas &&& bnot asking) ==> lease.readGranted

                    let read =
                        readOf build.blocks path.memory "own_read" cellWidth (mux aiming path.at (mux debugHas debugAt (mux asking aheadAt (mux lease.readWants lease.readAt path.at))))

                    read ==> lease.read
                    mux handed handedCell read ==> path.cell
                    let writing = wireBit "own_writing"
                    (turn &&& path.writes) ==> writing
                    writing ==> lease.writeBusy
                    memWrite path.memory (mux writing path.at lease.writeAt) (mux writing written lease.writeCell) ((completes &&& path.writes) ||| (lease.writeWants &&& bnot writing))
                | None ->
                    let read = readOf build.blocks path.memory "own_read" cellWidth (mux path.aims path.at (mux debugHas debugAt (mux asking aheadAt path.at)))
                    mux handed handedCell read ==> path.cell
                    memWrite path.memory path.at written (completes &&& path.writes))

            // A block taken is the slot's thread's own; a thread made
            // has none; a thread that ends gives its block back.
            (completes &&& isOwnBlock) ==> ownBlockTakes
            (completes &&& (isOwnBlock ||| isAllocate)) ==> blockTakes
            (completes &&& isFree) ==> freeDoes
            (completes &&& isUse) ==> useTakes
            let partWidth = 1 + allocatorBits + blockBits
            let blockTable = memoryOf build.tables "thread_block" numberBits (2 * partWidth)
            let usedOf = wire "use_taken_of" allocatorBits
            allocatorAt (pad (blockBits + 1) topAt) ==> usedOf
            let ownPart = mux ownBlockTakes (cat (lit 1UL 1) (cat blockFrom blockTaken)) (cat blockHas (cat blockOf blockAt))
            let usePart = mux useTakes (cat (lit 1UL 1) (cat usedOf topAt)) (cat useHas (cat useOf useAt))

            memWrite
                blockTable
                (mux starts threads.madeNumber threads.number)
                (mux starts (lit 0UL (2 * partWidth)) (cat usePart ownPart))
                (starts ||| ownBlockTakes ||| useTakes)

            let blockOfThread = readOf build.tables blockTable "thread_block_read" (2 * partWidth) threads.thread

            for slot in 0 .. slots - 1 do
                let here = eq slot3 (uint64 slot)
                let arrives = threads.arrives &&& eq threads.slot (uint64 slot)

                ifElse
                    [ ownBlockTakes &&& here,
                      (fun () ->
                          blockTaken ==> blockAts[slot]
                          blockFrom ==> blockOfs[slot]
                          1UL ==> blockHases[slot])
                      (starts ||| ends) &&& here, (fun () -> 0UL ==> blockHases[slot])
                      arrives,
                      (fun () ->
                          slice (blockBits - 1) 0 blockOfThread ==> blockAts[slot]
                          slice (allocatorBits + blockBits - 1) blockBits blockOfThread ==> blockOfs[slot]
                          slice (partWidth - 1) (partWidth - 1) blockOfThread ==> blockHases[slot]) ]

                ifElse
                    [ useTakes &&& here,
                      (fun () ->
                          topAt ==> useAts[slot]
                          usedOf ==> useOfs[slot]
                          1UL ==> useHases[slot])
                      (starts ||| ends) &&& here, (fun () -> 0UL ==> useHases[slot])
                      arrives,
                      (fun () ->
                          slice (partWidth + blockBits - 1) partWidth blockOfThread ==> useAts[slot]
                          slice (partWidth + allocatorBits + blockBits - 1) (partWidth + blockBits) blockOfThread ==> useOfs[slot]
                          slice (2 * partWidth - 1) (2 * partWidth - 1) blockOfThread ==> useHases[slot]) ]

            let returnCell = wire "return_cell" cellWidth
            mux isCall (pad cellWidth following) top ==> returnCell
            writeApart "return" threads.returnBuffers returnBits (cat slot3 returnPointerNext) returnCell (completes &&& (isCall ||| (isCompute &&& flag 9))) threads.writesReturn []

            let zero (bits: int) = lit 0UL bits
            let writesReturn = isCall ||| (isCompute &&& flag 9)
            (stays &&& writesNext) ==> nextKept
            top ==> nextCell
            (stays &&& writesReturn) ==> returnKept
            returnCell ==> returnKeptCell
            mux stays (cat slot3 dataPointerNext) (cat slot2 (mux debugRead2 debugIndex (dataPointerOf recordRead))) ==> nextAt
            mux stays (cat slot3 returnPointerNext) (cat slot2 (mux debugRead2 debugReturnIndex (returnPointerOf recordRead))) ==> returnTopAt
            mux stays (slice (fetchBits - 1) 0 nextPc) (slice (fetchBits - 1) 0 recordRead) ==> fetch
            // The part of a record that says which thread its slot holds:
            // as it is, and as a start makes it.
            let kept (record: Expr) = cat threads.number record
            let started (record: Expr) = cat threads.madeNumber record

            // A thread made has the generation count its number came with.
            let startedAt = threads.madeGeneration

            let advanced = kept (pack nextPc newTop dataPointerNext returnPointerNext (zero 1) generation)
            mux stays advanced recordRead ==> held

            let builtPc = wire "build_address" addressWidth
            slice (addressWidth - 1) 0 cell3 ==> builtPc

            memWrite
                records
                slot3
                (mux
                    resumed
                    (match borrowers with
                     | None -> cat threads.thread threads.record
                     | Some b ->
                         mux
                             b.byAway
                             (cat threads.thread threads.record)
                             (kept (pack (mux (eq debugKind 2UL) debugAddress pc) top dataPointer returnPointer (zero 1) generation)))
                 <| mux
                    starts
                    (started (pack builtPc (zero cellWidth) (zero dataBits) (zero returnBits) (zero 1) startedAt))
                    (mux
                        stacks
                        (kept (pack pc cell3 pushedPointer returnPointer (zero 1) generation))
                        (mux
                            completes
                            (kept (pack nextPc newTop dataPointerNext returnPointerNext (zero 1) (mux ends (generation + 1UL) generation)))
                            (kept (pack pc top dataPointer returnPointer (lit 1UL 1) generation)))))
                (resumed ||| starts ||| stacks ||| completes ||| parks)

            // A thread a fault stops is no longer there to be sent to: its
            // slot is kept, for whoever looks into the fault, and marked.
            memWrite
                generations
                (mux starts threads.madeNumber threads.number)
                (mux ends (cat (lit 0UL 1) (generation + 1UL)) (mux overruns (cat (lit 0UL 1) generation) (cat (lit 1UL 1) startedAt)))
                (starts ||| ends ||| overruns)

            // A thread brought back, as distinct from one the debugger
            // sets going where it is.
            let back =
                match borrowers with
                | Some b -> b.awayResumed
                | None -> resumed

            // Where a thread is, written as it is made, as it is brought
            // back and as it ends, and its number given back for another.
            memWrite
                threads.place
                (mux starts threads.madeNumber (mux back threads.thread threads.number))
                (cat (starts ||| back) slot3)
                (starts ||| ends ||| back)

            cat (generation + 1UL) threads.number ==> threads.given

            // With no more threads than slots every thread has a slot of its
            // own for as long as it lives, and nothing below is built: the
            // controller, the store, the saved records and the ring of those
            // ready.
            if build.threads > slots then
                // The controller beside the core. A thread that has no slot and
                // a reason to run waits in a ring. When a slot is free the
                // controller brings the first of them back: its record from the
                // table, its stacks' cells from the store into the slot's own
                // memories, and one borrowed turn to set it going. When none is
                // free it puts a thread away to make one: a thread asleep in
                // `receive` with no mail first, and failing that one that has
                // had its slot for the build's `stay` and is waiting its turn.
                let storeBits = bitsToHold build.store
                let storeCountBits = bitsToHold (build.store + 1)
                let wordBits = storeBits + cellWidth
                let store = memoryOf build.stackStore "stack_store" storeBits wordBits
                let saved = memoryOf build.tables "thread_saved" numberBits (storeBits + baseWidth)
                let readyRing = memoryOf build.ring "ready_ring" numberBits numberBits
                let state = reg "away_state" 4
                let is (code: uint64) = eq state code

                // The ring of threads that are away and ready to run.
                let readyHead = reg "ready_head" numberBits
                let readyTail = reg "ready_tail" numberBits
                let readyCount = reg "ready_count" (bitsToHold (build.threads + 1))
                let readyRead = readOf build.ring readyRing "ready_read" numberBits readyHead
                memWrite readyRing readyTail threads.readyPushed threads.readyPush
                If threads.readyPush (fun () -> (readyTail + 1UL) ==> readyTail)
                let readyPops = wireBit "ready_pops"
                is 1UL ==> readyPops
                If readyPops (fun () -> (readyHead + 1UL) ==> readyHead)

                ifElse
                    [ threads.readyPush &&& bnot readyPops, (fun () -> (readyCount + 1UL) ==> readyCount)
                      readyPops &&& bnot threads.readyPush, (fun () -> (readyCount - 1UL) ==> readyCount) ]

                // What is known of each slot: whether a thread is in it,
                // which, whether it is asleep, whether it has had its stay,
                // and whether a fault has stopped it there.
                let stayBits = bitsToHold (build.stay + 1)
                let stayLeft = reg "stay_left" stayBits
                let expires = wireBit "stay_expires"
                eq stayLeft 0UL ==> expires
                mux expires (lit (uint64 build.stay) stayBits) (stayLeft - 1UL) ==> stayLeft
                let commits = wireBit "away_commits"
                let occupied = [ for slot in 0 .. slots - 1 -> regBit $"slot_%d{slot}_occupied" ]
                let asleep = [ for slot in 0 .. slots - 1 -> regBit $"slot_%d{slot}_asleep" ]
                let ripe = [ for slot in 0 .. slots - 1 -> regBit $"slot_%d{slot}_ripe" ]
                let stuck = [ for slot in 0 .. slots - 1 -> regBit $"slot_%d{slot}_stuck" ]
                let numberIn = [ for slot in 0 .. slots - 1 -> reg $"slot_%d{slot}_number" numberBits ]

                // The controller's own side of the borrowed turn: the shared
                // wires themselves where no debugger shares them.
                let sharedSlot, sharedWants, sharedTake, sharedKind, sharedHeld, sharedDone, sharedResumed =
                    debugSlot, debugWants, debugTake, debugKind, stopHeld, debugDone, resumed

                let debugSlot, debugWants, debugTake, debugKind, stopHeld, debugDone, resumed =
                    match borrowers with
                    | Some b -> b.awaySlot, b.awayWants, b.awayTake, b.awayKind, b.awayHeld, b.awayDone, b.awayResumed
                    | None -> debugSlot, debugWants, debugTake, debugKind, stopHeld, debugDone, resumed

                // A thread the debugger has stopped, or that is at a break,
                // keeps its slot: the controller passes it over.
                let pinned =
                    match borrowers with
                    | None -> []
                    | Some b ->
                        // Two reasons, kept apart: letting a thread go from
                        // a break takes two commands, and the first must not
                        // leave it nobody's while it still waits there.
                        let stoppedThere = [ for slot in 0 .. slots - 1 -> regBit $"slot_%d{slot}_stopped" ]
                        let atBreak = [ for slot in 0 .. slots - 1 -> regBit $"slot_%d{slot}_at_break" ]

                        [ for slot in 0 .. slots - 1 ->
                              let here = eq slot3 (uint64 slot)
                              let asked = eq b.debuggerSlot (uint64 slot)
                              let leaves = ((starts ||| resumed ||| ends) &&& here) ||| (commits &&& eq threads.slot (uint64 slot))

                              ifElse
                                  [ leaves, (fun () -> 0UL ==> stoppedThere[slot])
                                    (b.stopAsked &&& asked) ||| (b.stopTurn &&& here), (fun () -> 1UL ==> stoppedThere[slot])
                                    b.stopLifted &&& asked, (fun () -> 0UL ==> stoppedThere[slot]) ]

                              ifElse
                                  [ leaves, (fun () -> 0UL ==> atBreak[slot])
                                    b.breakTurn &&& here, (fun () -> 1UL ==> atBreak[slot])
                                    (b.breakLeft &&& asked) ||| (b.breakLeftTurn &&& here), (fun () -> 0UL ==> atBreak[slot]) ]

                              let pinned = wireBit $"slot_%d{slot}_pinned"
                              (stoppedThere[slot] ||| atBreak[slot]) ==> pinned
                              pinned ]

                let free (slot: int) (wanted: Expr) =
                    match pinned with
                    | [] -> wanted
                    | _ -> wanted &&& bnot pinned[slot]

                for slot in 0 .. slots - 1 do
                    let here = eq slot3 (uint64 slot)
                    let theirs = eq threads.slot (uint64 slot)

                    ifElse
                        [ (starts ||| resumed) &&& here,
                          (fun () ->
                              1UL ==> occupied[slot]
                              0UL ==> asleep[slot]
                              0UL ==> ripe[slot]
                              mux resumed threads.thread threads.madeNumber ==> numberIn[slot])
                          (ends &&& here) ||| (commits &&& theirs),
                          (fun () ->
                              0UL ==> occupied[slot]
                              0UL ==> asleep[slot]
                              0UL ==> ripe[slot])
                          (threads.left ||| threads.stayed) &&& theirs, (fun () -> 0UL ==> asleep[slot])
                          threads.wakes &&& eq threads.wakesSlot (uint64 slot), (fun () -> 0UL ==> asleep[slot])
                          threads.sleeps &&& eq mailSlot (uint64 slot), (fun () -> 1UL ==> asleep[slot])
                          expires &&& occupied[slot], (fun () -> 1UL ==> ripe[slot]) ]

                    If (overruns &&& here) (fun () -> 1UL ==> stuck[slot])

                // Whom to put away: the lowest slot whose thread is asleep,
                // and failing that the lowest whose thread has had its stay.
                let lowest (wanted: Expr list) =
                    let any = wanted |> List.reduce (|||)

                    let which =
                        List.indexed wanted
                        |> List.rev
                        |> List.fold (fun chosen (slot, wants) -> mux wants (lit (uint64 slot) slotBits) chosen) (lit 0UL slotBits)

                    any, which

                let sleepers = [ for slot in 0 .. slots - 1 -> free slot (asleep[slot] &&& occupied[slot] &&& bnot stuck[slot]) ]
                let stayers = [ for slot in 0 .. slots - 1 -> free slot (ripe[slot] &&& occupied[slot] &&& bnot stuck[slot] &&& bnot asleep[slot]) ]
                let anyAsleep, asleepSlot = lowest sleepers
                let anyRipe, ripeSlot = lowest stayers
                let victim = wire "away_victim" slotBits
                mux anyAsleep asleepSlot ripeSlot ==> victim

                // The store: a cell an entry, each with the place of the cell
                // saved before it, so a stack comes back last cell first.
                // Cells never used are counted out; those given back are a
                // list threaded through the same places.
                let storeFresh = reg "store_fresh" storeCountBits
                let storeFreeHead = reg "store_free_head" storeBits
                let storeFreeCount = reg "store_free_count" storeCountBits
                let chainAt = reg "away_chain_at" storeBits
                let before = reg "away_saved_before" storeBits
                let phase = regBit "away_phase"
                let indexBits = 1 + max dataBits returnBits
                let index = reg "away_index" indexBits
                let dataLeft = reg "away_data_left" dataBits
                let returnLeft = reg "away_return_left" returnBits
                let looking = regBit "away_looking"
                let evicting = regBit "away_evicting"
                let loading = is 4UL
                let savingData = is 12UL
                let savingReturn = is 13UL
                let saving = savingData ||| savingReturn
                let storeAt = wire "store_at" storeBits
                mux loading chainAt storeFreeHead ==> storeAt
                let storeRead = readOf build.stackStore store "store_read" wordBits storeAt
                let storeCell = slice (cellWidth - 1) 0 storeRead
                let storeLink = slice (wordBits - 1) cellWidth storeRead
                let fromFresh = wireBit "store_from_fresh"
                bnot (eq storeFresh (uint64 build.store)) ==> fromFresh
                let taken = wire "store_taken" storeBits
                mux fromFresh (slice (storeBits - 1) 0 storeFresh) storeFreeHead ==> taken
                let need = uint64 (kind.depths.data + kind.depths.returns)
                let roomBits = storeCountBits + 1
                let room = wire "store_room" roomBits
                (lit (uint64 build.store) roomBits - pad roomBits storeFresh + pad roomBits storeFreeCount) ==> room
                let roomy = wireBit "store_roomy"
                bnot (lt room (lit need roomBits)) ==> roomy

                // The record put away, by its fields.
                let recordData = wire "away_record_data" dataBits
                dataPointerOf threads.record ==> recordData
                let recordReturn = wire "away_record_return" returnBits
                returnPointerOf threads.record ==> recordReturn
                let savedRead = readOf build.tables saved "thread_saved_read" (storeBits + baseWidth) threads.thread
                let savedRecord = wire "away_saved_record" baseWidth
                slice (baseWidth - 1) 0 savedRead ==> savedRecord

                // A cell out of a slot's stack and into the store takes two
                // cycles, and so does a cell back.
                let savedData = wireBit "away_saved_data"
                eq index (pad indexBits recordData + 1UL) ==> savedData
                let savedReturn = wireBit "away_saved_return"
                eq index (pad indexBits recordReturn + 1UL) ==> savedReturn
                let savesCell = wireBit "away_saves_cell"
                (phase &&& ((savingData &&& bnot savedData) ||| (savingReturn &&& bnot savedReturn))) ==> savesCell
                let returnsLeft = wireBit "away_returns_left"
                bnot (eq returnLeft 0UL) ==> returnsLeft
                let cellsLeft = wireBit "away_cells_left"
                (returnsLeft ||| bnot (eq dataLeft 0UL)) ==> cellsLeft
                let loadsCell = wireBit "away_loads_cell"
                (loading &&& phase &&& cellsLeft) ==> loadsCell

                memWrite
                    store
                    (mux loading chainAt taken)
                    (mux loading (cat storeFreeHead (lit 0UL cellWidth)) (cat before (mux savingData threads.dataRead threads.returnRead)))
                    (savesCell ||| loadsCell)

                (loading ||| saving) ==> threads.owns
                let stackWidth = max dataBits returnBits
                mux loading (mux returnsLeft (pad stackWidth returnLeft) (pad stackWidth dataLeft)) (slice (stackWidth - 1) 0 index) ==> threads.stackAt
                storeCell ==> threads.cell
                (loadsCell &&& bnot returnsLeft) ==> threads.writesData
                (loadsCell &&& returnsLeft) ==> threads.writesReturn
                memWrite saved threads.thread (cat before threads.record) (is 14UL)

                // The borrowed turn: to look at a thread asleep in its slot
                // before it is put away, and to set one brought back going.
                // A thread that has had its stay is stopped as it comes to
                // its turn, with no instruction half done.
                let borrows = wireBit "away_borrows"
                (is 5UL ||| is 8UL) ==> borrows
                borrows ==> debugWants
                (borrows &&& bnot wakeValid &&& bnot buildTake &&& canTake) ==> debugTake
                threads.slot ==> debugSlot
                mux looking (lit 3UL 2) (lit 1UL 2) ==> debugKind
                let holds = wireBit "away_holds_claim"
                claims |> Seq.fold (|||) (lit 0UL 1) ==> holds
                let stopped = wireBit "away_stopped"
                // Where the debugger holds the same thread at the same turn,
                // the thread is the debugger's.
                (match borrowers with
                 | Some b -> turnThere &&& evicting &&& eq slot3 threads.slot &&& bnot awaiting &&& bnot holds &&& bnot b.debuggerHeld
                 | None -> turnThere &&& evicting &&& eq slot3 threads.slot &&& bnot awaiting &&& bnot holds)
                ==> stopped
                stopped ==> stopHeld

                // A slot given back and a slot taken.
                (is 14UL &&& bnot ends) ==> commits
                (ends ||| commits) ==> threads.released
                mux ends slot3 threads.slot ==> threads.releasedSlot
                let noneFree = wireBit "away_none_free"
                (bnot freeThere &&& eq freeCount 0UL &&& bnot freeFetching) ==> noneFree
                let starved = wireBit "away_maker_starved"
                (buildWanted &&& bnot buildActive &&& threads.free) ==> starved
                let brings = wireBit "away_brings"
                let quiet =
                    match borrowers with
                    | Some b -> is 0UL &&& bnot b.debuggerBusy
                    | None -> is 0UL

                (quiet &&& bnot (eq readyCount 0UL) &&& freeThere &&& bnot buildWants) ==> brings
                (buildFirst ||| brings) ==> threads.claimed
                let evicts = wireBit "away_evicts"
                (quiet &&& bnot brings &&& noneFree &&& (bnot (eq readyCount 0UL) ||| starved) &&& roomy &&& (anyAsleep ||| anyRipe)) ==> evicts
                is 2UL ==> threads.backAsks
                is 3UL ==> threads.arrives
                (is 7UL ||| is 11UL) ==> threads.leaveAsks
                let taking = pack pc top dataPointer returnPointer (zero 1) generation
                let victimOccupied = selectIndexed threads.slot occupied

                // The thread chosen is no longer to be had: it has ended, or
                // the debugger has it.
                let victimGone =
                    match pinned with
                    | [] -> bnot victimOccupied
                    | _ -> bnot victimOccupied ||| selectIndexed threads.slot pinned

                borrowers
                |> Option.iter (fun b ->
                    is 0UL ==> b.awayIdle
                    selectIndexed b.debuggerSlot occupied ==> b.occupiedThere
                    let shared = wireBit "borrow_is_away"

                    ifElse
                        [ b.awayTake, (fun () -> 1UL ==> b.byAway)
                          b.debuggerTake, (fun () -> 0UL ==> b.byAway) ]

                    ((b.awayTake ||| b.byAway) &&& bnot b.debuggerTake) ==> shared
                    (b.awayTake ||| b.debuggerTake) ==> sharedTake
                    (b.awayWants ||| b.debuggerWants) ==> sharedWants
                    mux shared b.awaySlot b.debuggerSlot ==> sharedSlot
                    mux shared b.awayKind b.debuggerKind ==> sharedKind
                    (b.awayHeld ||| b.debuggerHeld) ==> sharedHeld
                    (sharedDone &&& b.byAway) ==> b.awayDone
                    (sharedDone &&& bnot b.byAway) ==> b.debuggerDone
                    (sharedResumed &&& b.byAway) ==> b.awayResumed)
                let victimAsleep = selectIndexed threads.slot asleep

                let startSaving () =
                    1UL ==> index
                    0UL ==> phase
                    12UL ==> state

                ifElse
                    [ // Bringing a thread back.
                      brings,
                      (fun () ->
                          freeSlot ==> threads.slot
                          1UL ==> state)
                      is 1UL,
                      (fun () ->
                          readyRead ==> threads.thread
                          2UL ==> state)
                      is 2UL &&& threads.backed, (fun () -> 3UL ==> state)
                      is 3UL,
                      (fun () ->
                          savedRecord ==> threads.record
                          slice (storeBits + baseWidth - 1) baseWidth savedRead ==> chainAt
                          dataPointerOf savedRecord ==> dataLeft
                          returnPointerOf savedRecord ==> returnLeft
                          0UL ==> phase
                          4UL ==> state)
                      loading &&& bnot cellsLeft, (fun () -> 5UL ==> state)
                      loading &&& bnot phase, (fun () -> 1UL ==> phase)
                      loading,
                      (fun () ->
                          0UL ==> phase
                          storeLink ==> chainAt
                          chainAt ==> storeFreeHead
                          (storeFreeCount + 1UL) ==> storeFreeCount
                          ifElse [ returnsLeft, (fun () -> (returnLeft - 1UL) ==> returnLeft); otherwise, (fun () -> (dataLeft - 1UL) ==> dataLeft) ])
                      is 5UL &&& debugTake, (fun () -> 6UL ==> state)
                      is 6UL &&& resumed, (fun () -> 0UL ==> state)
                      // Putting a thread away.
                      evicts,
                      (fun () ->
                          victim ==> threads.slot
                          selectIndexed victim numberIn ==> threads.thread

                          ifElse
                              [ anyAsleep,
                                (fun () ->
                                    0UL ==> threads.leaveForced
                                    7UL ==> state)
                                otherwise,
                                (fun () ->
                                    1UL ==> evicting
                                    10UL ==> state) ])
                      is 7UL &&& threads.left,
                      (fun () ->
                          1UL ==> looking
                          8UL ==> state)
                      is 7UL &&& threads.stayed, (fun () -> 0UL ==> state)
                      is 8UL &&& debugTake, (fun () -> 9UL ==> state)
                      is 9UL &&& debugDone,
                      (fun () ->
                          taking ==> threads.record
                          0UL ==> looking
                          startSaving ())
                      is 10UL &&& stopped,
                      (fun () ->
                          taking ==> threads.record
                          0UL ==> evicting
                          1UL ==> threads.leaveForced
                          11UL ==> state)
                      is 10UL &&& victimGone,
                      (fun () ->
                          0UL ==> evicting
                          0UL ==> state)
                      is 10UL &&& victimAsleep,
                      (fun () ->
                          0UL ==> evicting
                          0UL ==> threads.leaveForced
                          7UL ==> state)
                      is 11UL &&& threads.left, startSaving
                      savingData &&& savedData,
                      (fun () ->
                          1UL ==> index
                          0UL ==> phase
                          13UL ==> state)
                      savingReturn &&& savedReturn, (fun () -> 14UL ==> state)
                      saving &&& bnot phase, (fun () -> 1UL ==> phase)
                      saving,
                      (fun () ->
                          0UL ==> phase
                          (index + 1UL) ==> index
                          taken ==> before

                          ifElse
                              [ fromFresh, (fun () -> (storeFresh + 1UL) ==> storeFresh)
                                otherwise,
                                (fun () ->
                                    storeLink ==> storeFreeHead
                                    (storeFreeCount - 1UL) ==> storeFreeCount) ])
                      commits, (fun () -> 0UL ==> state) ]
            else
                // No thread is ever put away. The stacks are the turn's and
                // the machines' beside it, a slot is given back only as its
                // thread ends, and a turn is borrowed by the debugger alone.
                lit 0UL 1 ==> threads.owns
                lit 0UL (max dataBits returnBits) ==> threads.stackAt
                lit 0UL cellWidth ==> threads.cell
                lit 0UL 1 ==> threads.writesData
                lit 0UL 1 ==> threads.writesReturn
                ends ==> threads.released
                slot3 ==> threads.releasedSlot
                buildFirst ==> threads.claimed
                lit 0UL 1 ==> threads.backAsks
                lit 0UL 1 ==> threads.arrives
                lit 0UL 1 ==> threads.leaveAsks

                match borrowers with
                | None ->
                    lit 0UL 1 ==> debugWants
                    lit 0UL 1 ==> debugTake
                    lit 0UL slotBits ==> debugSlot
                    lit 0UL 2 ==> debugKind
                    lit 0UL 1 ==> stopHeld
                | Some b ->
                    // Which slots hold a thread, for the debugger.
                    let occupied = [ for slot in 0 .. slots - 1 -> regBit $"slot_%d{slot}_occupied" ]

                    for slot in 0 .. slots - 1 do
                        let here = eq slot3 (uint64 slot)

                        ifElse
                            [ starts &&& here, (fun () -> 1UL ==> occupied[slot])
                              ends &&& here, (fun () -> 0UL ==> occupied[slot]) ]

                    lit 0UL 1 ==> b.awayWants
                    lit 0UL 1 ==> b.awayTake
                    lit 0UL slotBits ==> b.awaySlot
                    lit 0UL 2 ==> b.awayKind
                    lit 0UL 1 ==> b.awayHeld
                    lit 0UL 1 ==> b.awayDone
                    lit 0UL 1 ==> b.awayResumed
                    lit 1UL 1 ==> b.awayIdle
                    selectIndexed b.debuggerSlot occupied ==> b.occupiedThere
                    b.debuggerTake ==> debugTake
                    b.debuggerWants ==> debugWants
                    b.debuggerSlot ==> debugSlot
                    b.debuggerKind ==> debugKind
                    b.debuggerHeld ==> stopHeld
                    debugDone ==> b.debuggerDone

            (rejoined ||| (starts &&& last3) ||| (stacks &&& last3) ||| (completes &&& bnot ends &&& bnot stays) ||| retries) ==> push
            slot3 ==> pushed)
