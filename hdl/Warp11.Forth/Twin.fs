/// One core as a plain function: the state, the instruction at `pc` and
/// what the outside answered, to the next state. Written from
/// `notes/FORTH_INSTRUCTIONS.md` and never from `Core.fs`.
module Warp11.Forth.Twin

open Warp11
open Warp11.Forth.Instructions
open Warp11.Forth.Ports

type TwinState =
    { top: uint64
      dataStack: uint64[]
      dataPointer: int
      returnStack: uint64[]
      returnPointer: int
      pc: int
      /// An exchange's request has been accepted and its result is awaited.
      issued: bool
      /// A stream out's fields put so far, by port and field.
      held: Map<string * int, uint64>
      /// The thread's own name and its core as a destination, which whoever
      /// starts it states.
      name: uint64
      core: uint64
      /// Messages let go and not yet collected by whoever runs the twin:
      /// each its destination and then its cells as written.
      sent: uint64 list list
      /// The thread has ended and runs nothing more.
      ended: bool
      /// The thread's own block, once it has taken one.
      own: uint64[] option }

/// What a core puts on its ports in one cycle.
type Drive =
    | Quiet
    /// Waiting on a stream in; `consumes` is its ready.
    | Taking of port: string * consumes: bool
    /// A stream out, valid, with every field.
    | Offering of port: string * fields: uint64 list
    /// A socket or window read: the operands, whether the request is still
    /// being offered, and a result always welcome.
    | Asking of port: string * operands: uint64 list * requesting: bool
    | Writing of port: string * index: uint64 * word: uint64
    /// Waiting for a cell of a message.
    | Receiving
    /// Waiting off the core while a message is taken from the stack: its
    /// destination and then its cells.
    | Sending of message: uint64 list

/// What the outside did about a `Drive` in the same cycle.
type Answer =
    { /// The operation is done this cycle.
      complete: bool
      /// An exchange's request was accepted this cycle.
      accepted: bool
      /// The field taken, or the exchange's result, as the port's own bits.
      result: uint64
      /// The cells of the message received, in the order they were sent.
      message: uint64 list }

let quietAnswer = { complete = true; accepted = false; result = 0UL; message = [] }

/// A stack fault: something the compiler's derived depths say cannot happen.
exception StackFault of string

type Twin =
    { kind: ForthKind
      operations: ExternalOperation[]
      program: ForthProgram }

let twinOf (kind: ForthKind) (program: ForthProgram) : Twin =
    { kind = kind
      operations = Array.ofList (externalOperations kind)
      program = program }

/// Words in a stack's memory: its depth and the unused slot zero.
let stackWords (depth: int) = 1 <<< bitsToHold (depth + 1)

let start (twin: Twin) : TwinState =
    { top = 0UL
      dataStack = Array.zeroCreate (stackWords twin.program.dataDepth)
      dataPointer = 0
      returnStack = Array.zeroCreate (stackWords twin.program.returnDepth)
      returnPointer = 0
      pc = 0
      issued = false
      held = Map.empty
      name = 0UL
      core = 0UL
      sent = []
      ended = false
      own = None }

/// A thread about to run the word at `address` with `cells` on its stack,
/// the last of them on top: how a thread that a message starts begins.
let startAt (twin: Twin) (address: int) (cells: uint64 list) : TwinState =
    let push (state: TwinState) (cell: uint64) =
        let stack = Array.copy state.dataStack
        stack[state.dataPointer + 1] <- state.top

        { state with
            dataStack = stack
            dataPointer = state.dataPointer + 1
            top = cell }

    cells |> List.fold push { start twin with pc = address }

let private instructionAt (twin: Twin) (state: TwinState) =
    if state.pc >= twin.program.instructions.Length then
        raise (StackFault $"pc %d{state.pc} is past the program's %d{twin.program.instructions.Length} instructions")

    twin.program.instructions[state.pc]

let private operationAt (twin: Twin) (index: int) =
    if index >= twin.operations.Length then
        failwith $"core kind '{twin.kind.name}' has no external operation %d{index}"

    twin.operations[index]

/// The message a `SendCells` takes from the stack: the top is where it
/// goes, and the cells under it follow, the deepest first.
let private sentMessage (state: TwinState) (cells: int) : uint64 list =
    state.top :: [ for place in state.dataPointer - cells + 1 .. state.dataPointer -> state.dataStack[place] ]

/// The message a `SpawnCells` takes: the maker under the top, the address
/// on it, then the cells.
let private spawnMessage (state: TwinState) (cells: int) : uint64 list =
    state.dataStack[state.dataPointer]
    :: state.top
    :: [ for place in state.dataPointer - cells .. state.dataPointer - 1 -> state.dataStack[place] ]

let drive (twin: Twin) (state: TwinState) : Drive =
    let next = state.dataStack[state.dataPointer]

    match instructionAt twin state with
    | External e ->
        match operationAt twin e.index with
        | TakeField(port, _, consumes) -> Taking(port, consumes)
        | PutField _ -> Quiet
        | Offer port ->
            let fields = streamFields twin.kind port

            Offering(
                port,
                [ for field, (_, format) in List.indexed fields ->
                      if field = 0 then
                          fieldOfCell format state.top
                      else
                          state.held |> Map.tryFind (port, field) |> Option.defaultValue 0UL ]
            )
        | Exchange(port, operands) ->
            let formats, _ = exchangeFormats twin.kind port
            let cells = if operands = 2 then [ next; state.top ] else [ state.top ]
            Asking(port, List.map2 fieldOfCell formats cells, not state.issued)
        | WriteWord port ->
            match findPort twin.kind port with
            | Some(Window(_, words, word, _)) ->
                Writing(port, state.top &&& cellMask (indexWidthOf words), fieldOfCell word next)
            | _ -> failwith $"'{port}' is not a window"
        | ReceiveCells _
        | ReceiveHead _
        | ReceiveRun -> Receiving
        // The run's cells are the core's memory, which the twin does not
        // have: what it shows is where the message goes and the cells
        // from the stack.
        | SendRun cells when state.dataPointer >= cells + 4 ->
            Sending(state.top :: [ for place in state.dataPointer - cells - 2 .. state.dataPointer - 3 -> state.dataStack[place] ])
        | SendCells cells when state.dataPointer >= cells + 1 -> Sending(sentMessage state cells)
        | SpawnCells cells when state.dataPointer >= cells + 2 -> Sending(spawnMessage state cells)
        | SendCells _
        | SpawnCells _
        | SendRun _
        | PushDestination _
        | OwnName
        | OwnCore
        | Break
        | OwnBlock _
        | Allocate _
        | Free
        | BlockPlace
        | UseBlock
        | Hold
        | Release
        | Wait
        | Wake
        | Yield
        | MakeThread
        | EndThread -> Quiet
    | _ -> Quiet

/// One cycle.
let step (twin: Twin) (state: TwinState) (answer: Answer) : TwinState =
    let cellWidth = twin.kind.cellWidth
    let next = state.dataStack[state.dataPointer]
    let returnTop = state.returnStack[state.returnPointer]
    let returnAddress = int (returnTop &&& cellMask addressWidth)

    let moved (what: string) (depth: int) (pointer: int) (move: int) =
        let target = pointer + move

        if target < 0 || target > depth then
            raise (StackFault $"the {what} stack moves to %d{target} at pc %d{state.pc}; its depth is %d{depth}")

        target

    let advance newTop dataMove writeNext returnMove (returnWrite: uint64 option) newPc =
        let dataPointer = moved "data" twin.program.dataDepth state.dataPointer dataMove
        let returnPointer = moved "return" twin.program.returnDepth state.returnPointer returnMove

        let dataStack =
            if writeNext then
                let stack = Array.copy state.dataStack
                stack[dataPointer] <- state.top
                stack
            else
                state.dataStack

        let returnStack =
            match returnWrite with
            | Some cell ->
                let stack = Array.copy state.returnStack
                stack[returnPointer] <- cell
                stack
            | None -> state.returnStack

        { state with
            top = newTop &&& cellMask cellWidth
            dataStack = dataStack
            dataPointer = dataPointer
            returnStack = returnStack
            returnPointer = returnPointer
            pc = newPc &&& int (cellMask addressWidth) }

    let returning (returnMove: int) = returnMove = -1 && state.returnPointer = 0

    match instructionAt twin state with
    | _ when state.ended -> state
    | Literal value -> advance (uint64 value) 1 true 0 None (state.pc + 1)
    | Jump address -> advance state.top 0 false 0 None address
    | Branch address -> advance next -1 false 0 None (if state.top = 0UL then address else state.pc + 1)
    | Call address -> advance state.top 0 false 1 (Some(uint64 (state.pc + 1))) address
    | Compute c when c.returns && returning c.returnMove -> { state with ended = true }
    | Compute c ->
        advance
            (evaluate cellWidth c.operation state.top next returnTop)
            c.dataMove
            c.writeNext
            c.returnMove
            (if c.writeReturn then Some state.top else None)
            (if c.returns then returnAddress else state.pc + 1)
    | Own o ->
        let ending = o.returns && state.returnPointer = 0

        let finishing newTop dataMove =
            { advance newTop dataMove (dataMove = 1) (if o.returns && not ending then -1 else 0) None (if o.returns then returnAddress else state.pc + 1) with
                ended = ending }

        // A cell by its address is the core's memory, which whoever runs
        // the twin keeps: it says what is there, and whether the address
        // is one this thread may use.
        if o.absolute then
            if answer.accepted then raise (StackFault $"a cell at pc %d{state.pc} by an address that is not a block's of this core")
            elif o.writes then finishing next -1
            else finishing answer.result 0
        elif o.inUse then
            if answer.accepted then raise (StackFault $"a field at pc %d{state.pc} with no block in use, or outside the block")
            elif o.writes then finishing next -1
            else finishing answer.result (if o.place.IsSome then 1 else 0)
        else

        let block =
            match state.own with
            | Some block -> block
            | None -> raise (StackFault $"an own cell at pc %d{state.pc}, and the thread has taken no block")

        let place =
            match o.place with
            | Some place -> place
            | None -> int (state.top &&& ((1UL <<< twin.kind.cellWidth) - 1UL) &&& 0x7fffffffUL)

        if place >= block.Length then
            raise (StackFault $"own cell %d{place} at pc %d{state.pc}; the thread's block has %d{block.Length} cells")

        let finish newTop dataMove =
            { advance newTop dataMove (dataMove = 1) (if o.returns && not ending then -1 else 0) None (if o.returns then returnAddress else state.pc + 1) with
                ended = ending }

        if o.writes then
            let written = Array.copy block
            written[place] <- (if o.place.IsSome then state.top else next)
            { finish next -1 with own = Some written }
        else
            finish block[place] (if o.place.IsSome then 1 else 0)
    | External e ->
        let ending = e.returns && state.returnPointer = 0

        let finishBy newTop dataMove =
            { advance newTop dataMove (dataMove = 1) (if e.returns && not ending then -1 else 0) None (if e.returns then returnAddress else state.pc + 1) with
                ended = ending }

        let finish newTop = finishBy newTop e.dataMove

        let dropped (under: int) =
            if under < 0 then
                raise (StackFault $"a message at pc %d{state.pc} takes more cells than the data stack holds")

            state.dataStack[under]

        match operationAt twin e.index with
        | TakeField(port, field, _) ->
            if answer.complete then
                let _, format = (streamFields twin.kind port)[field]
                finish (cellOfField cellWidth format answer.result)
            else
                state
        | PutField(port, field) ->
            let _, format = (streamFields twin.kind port)[field]

            { finish next with
                held = state.held |> Map.add (port, field) (fieldOfCell format state.top) }
        | Offer _
        | WriteWord _ -> if answer.complete then finish next else state
        | Exchange(port, _) ->
            if answer.complete then
                let _, result = exchangeFormats twin.kind port
                { finish (cellOfField cellWidth result answer.result) with issued = false }
            else
                { state with issued = state.issued || answer.accepted }
        | OwnName -> finish state.name
        | OwnCore -> finish state.core
        | PushDestination _ -> finish answer.result
        | SendCells cells ->
            let newTop = dropped (state.dataPointer - cells)

            { finishBy newTop -(cells + 1) with
                sent = state.sent @ [ sentMessage state cells ] }
        | SpawnCells cells ->
            let newTop = dropped (state.dataPointer - cells - 1)

            { finishBy newTop -(cells + 2) with
                sent = state.sent @ [ spawnMessage state cells ] }
        | SendRun _ when answer.accepted ->
            raise (StackFault $"`send-run` at pc %d{state.pc} of a run that is empty, longer than a message may be, or not inside the block in use")
        | ReceiveRun when answer.complete && answer.accepted ->
            raise (StackFault $"`receive-run` at pc %d{state.pc} with no message waiting, or of cells that do not fit the block in use")
        | ReceiveHead _ when answer.complete && answer.accepted ->
            raise (StackFault $"`receive-head` at pc %d{state.pc} of a message with no cell after the ones it takes")
        | SendRun cells ->
            let newTop = dropped (state.dataPointer - cells - 3)

            { finishBy newTop -(cells + 4) with
                sent = state.sent @ [ state.top :: [ for place in state.dataPointer - cells - 2 .. state.dataPointer - 3 -> state.dataStack[place] ] ] }
        // How many cells the run had is the answer of whoever keeps the
        // core's memory.
        | ReceiveRun -> if answer.complete then finishBy answer.result -1 else state
        | ReceiveCells cells
        | ReceiveHead cells ->
            if not answer.complete then
                state
            elif answer.message.Length <> cells then
                raise (StackFault $"a message of %d{answer.message.Length} cells at pc %d{state.pc}, where `receive` says %d{cells}")
            else
                let pointer = moved "data" twin.program.dataDepth state.dataPointer cells
                let stack = Array.copy state.dataStack

                for place, cell in List.indexed (state.top :: List.take (cells - 1) answer.message) do
                    stack[state.dataPointer + 1 + place] <- cell

                { finishBy (List.last answer.message) 0 with
                    dataStack = stack
                    dataPointer = pointer }
        | EndThread -> { state with ended = true }
        | OwnBlock _ when answer.accepted -> raise (StackFault $"`own-block` at pc %d{state.pc}, and the allocator has no block")
        | OwnBlock _ when state.own.IsSome -> raise (StackFault $"`own-block` at pc %d{state.pc}, and the thread has a block")
        | OwnBlock allocator -> { finishBy state.top 0 with own = Some(Array.zeroCreate twin.program.allocators[allocator].cells) }
        | Allocate _ when answer.accepted -> raise (StackFault $"`allocate` at pc %d{state.pc}, and the allocator has no block")
        | Allocate _ -> finishBy answer.result 1
        | Free when answer.accepted -> raise (StackFault $"`free` at pc %d{state.pc} of what is not a block's handle on this core")
        | Free -> finishBy next -1
        | BlockPlace when answer.accepted -> raise (StackFault $"a place at pc %d{state.pc} outside its block, or in a block that is not this core's")
        | BlockPlace -> finishBy ((next + state.top) &&& cellMask cellWidth) -1
        | UseBlock when answer.accepted -> raise (StackFault $"`use` at pc %d{state.pc} of what is not a block's handle on this core")
        | UseBlock -> finishBy next -1
        | Hold
        | Release
        | Wait
        | Wake
        | Yield
        | MakeThread -> raise (StackFault $"an instruction of the core with one slot at pc %d{state.pc}, which the twin does not run")
        | Break -> state
