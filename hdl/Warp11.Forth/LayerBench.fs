/// What stands on a layer's ports while it is checked, and the twin beside
/// it: one twin a thread, stepped whenever the layer completes an
/// instruction for that thread and compared with what the layer writes.
module Warp11.Forth.LayerBench

open Warp11
open Warp11.Forth.Instructions
open Warp11.Forth.Ports
open Warp11.Forth.Twin
open Warp11.Forth.Layer

/// How the outside behaves.
type Manner =
    /// Always ready, answering in the cycle it is asked.
    | Prompt
    /// Ready and answering at random, from this seed.
    | Stalling of seed: int
    /// Always ready, answering this many cycles after it is asked.
    | Slow of cycles: int

/// A unit behind a socket: its result, as the port's own bits.
type Served = uint64 list -> uint64

/// What is outside a core for one run: beats waiting on its streams in,
/// units behind its sockets, memory behind its windows, and what its
/// streams out have delivered.
/// Where `Outside` keeps the messages a core's threads sent to other
/// nodes: each its destination and then its cells.
let messagesOut = "messages out"

/// The node number the bench tells the core it is.
let benchNode = 2

type Outside(kind: ForthKind, feeds: (string * uint64 list list) list, served: (string * Served) list) =
    let queues = System.Collections.Generic.Dictionary<string, uint64 list list>()
    let collected = System.Collections.Generic.Dictionary<string, ResizeArray<uint64 list>>()
    let memories = System.Collections.Generic.Dictionary<string, uint64[]>()

    do
        collected[messagesOut] <- ResizeArray()

        for port in kind.ports do
            match port with
            | StreamIn(name, _) -> queues[name] <- feeds |> List.tryFind (fst >> (=) name) |> Option.map snd |> Option.defaultValue []
            | StreamOut(name, _)
            | Runs(name, _, _, _) -> collected[name] <- ResizeArray()
            | Window(name, words, _, _) -> memories[name] <- Array.zeroCreate words
            | Socket _
            | Destination _ -> ()

    let arriving = ResizeArray<uint64 * uint64 list>()
    let mutable bindings: (string * uint64) list = []

    /// A message for the bench to send into the core after the threads it
    /// starts: a destination and the cells.
    member _.Send(destination: uint64, cells: uint64 list) = arriving.Add(destination, cells)

    member _.Arriving: (uint64 * uint64 list) list = List.ofSeq arriving

    /// The address the bench wires to a declared destination.
    member _.Bound(destination: string) : uint64 = bindings |> List.tryFind (fst >> (=) destination) |> Option.map snd |> Option.defaultValue 0UL

    member _.Bind(destination: string, address: uint64) = bindings <- (destination, address) :: bindings
    member _.Waiting(port: string) = queues[port]
    member _.Took(port: string) = queues[port] <- queues[port].Tail
    member _.Deliver(port: string, beat: uint64 list) = collected[port].Add beat

    /// Every beat a stream out has delivered.
    member _.Delivered(port: string) : uint64 list list = List.ofSeq collected[port]

    member _.Memory(window: string) : uint64[] = memories[window]

    member _.Serve(port: string, operands: uint64 list) : uint64 =
        match memories.TryGetValue port with
        | true, memory -> memory[int operands.Head % memory.Length]
        | _ ->
            match served |> List.tryFind (fst >> (=) port) with
            | Some(_, unit) -> unit operands
            | None -> failwith $"nothing is behind socket '{port}'"

type LayerRun =
    { cycles: int
      /// Instructions completed.
      completed: int
      /// Turns spent finding a port busy.
      retried: int
      /// Whether the fault output is up at the end.
      faulted: bool
      /// Whether the undelivered output is up at the end.
      undelivered: bool
      /// Threads that ended.
      ended: int
      /// Times a thread was put away to give its slot to another.
      putAway: int
      /// Threads alive at the end.
      alive: int
      /// Cells of the mailboxes' pool in use at the end.
      mailCellsHeld: int
      divergence: string option }

type private Held = { result: uint64; wait: int }

/// Run `program` on a layer of `kind`, a thread started at each of
/// `starts` in order, until `finished` or `limit` cycles.
let runLayer
    (build: ForthBuild)
    (kind: ForthKind<'ports>)
    (program: ForthProgram)
    (starts: int list)
    (outside: Outside)
    (manner: Manner)
    (limit: int)
    (finished: unit -> bool)
    : LayerRun =
    let twin = twinOf kind.kind program
    let sim = Sim((forthCore build kind program).def, checkAsserts = true)
    sim.Reset()

    let random =
        match manner with
        | Stalling seed -> Some(System.Random seed)
        | _ -> None

    let chance () = random |> Option.forall (fun r -> r.Next 3 <> 0)

    let delay () =
        match manner with
        | Prompt -> 0
        | Stalling _ -> random.Value.Next 4
        | Slow cycles -> cycles

    let poke (name: string) (value: uint64) = sim.Poke(name, value)
    let pokeFlag (name: string) (value: bool) = poke name (if value then 1UL else 0UL)
    let up (name: string) = sim.Peek name = 1UL

    /// A socket or a window's read side: the port, its pins, its fields.
    let asked =
        [ for port in kind.kind.ports do
              match port with
              | Socket(name, operands, result) -> yield name, name, List.map fst operands, fst result
              | Window(name, _, _, access) when access <> WriteOnly -> yield name, $"{name}_read", [ "index" ], "word"
              | _ -> () ]

    let streamsIn =
        [ for port in kind.kind.ports do
              match port with
              | StreamIn(name, fields) -> yield name, List.map fst fields
              | _ -> () ]

    /// A stream out or a window's write side: the port, its pins, its fields.
    let sent =
        [ for port in kind.kind.ports do
              match port with
              | StreamOut(name, fields) -> yield name, name, List.map fst fields, false
              | Runs(name, words, word, most) -> yield name, name, List.map fst (runFields words word most), false
              | Window(name, _, _, access) when access <> ReadOnly -> yield name, $"{name}_write", [ "index"; "word" ], true
              | _ -> () ]

    let layout = build.names kind.kind.cellWidth
    let coreName = nameCell layout { node = benchNode; creator = true; slot = 0; generation = 0 }
    // A thread is known by its number, which the layer gives it and the
    // twin follows from slot to slot.
    let numbers = max build.slots build.threads
    let generations: int[] = Array.zeroCreate numbers
    let mail = Array.init numbers (fun _ -> System.Collections.Generic.Queue<uint64 * bool>())
    let numberIn = System.Collections.Generic.Dictionary<int, int>()
    let slotOf = System.Collections.Generic.Dictionary<int, int>()
    // Threads that are there, in a slot or put away, and the twins of
    // those put away, by number.
    let there = System.Collections.Generic.HashSet<int>()
    let away = System.Collections.Generic.Dictionary<int, TwinState>()
    let mutable putAwayCount = 0
    let dataBits = bitsToHold (kind.depths.data + 1)
    let returnBits = bitsToHold (kind.depths.returns + 1)

    /// Whether what the layer holds for a thread it moves is the twin's
    /// thread: its record, and with `cells` its stacks in the slot.
    let sameThread (what: string) (number: int) (state: TwinState) (cells: int option) : string option =
        let record = sim.PeekWide "away_record"
        let field (low: int) (bits: int) = uint64 ((record >>> low) &&& ((System.Numerics.BigInteger.One <<< bits) - System.Numerics.BigInteger.One))
        let cellWidth = kind.kind.cellWidth
        let pc = field 0 addressWidth
        let top = field addressWidth cellWidth
        let data = int (field (addressWidth + cellWidth) dataBits)
        let returns = int (field (addressWidth + cellWidth + dataBits) returnBits)

        let stacks (slot: int) =
            [ for index in 1 .. state.dataPointer do
                  let cell = sim.PeekMem($"data_buffer_%d{slot}", index)
                  if cell <> state.dataStack[index] then yield $"cell %d{index} of its data stack is 0x%x{cell} in the slot and 0x%x{state.dataStack[index]} on the twin"
              for index in 1 .. state.returnPointer do
                  let cell = sim.PeekMem($"return_buffer_%d{slot}", index)
                  if cell <> state.returnStack[index] then yield $"cell %d{index} of its return stack is 0x%x{cell} in the slot and 0x%x{state.returnStack[index]} on the twin" ]

        [ if pc <> uint64 state.pc then yield $"its pc is %d{pc} and the twin's %d{state.pc}"
          if top <> state.top then yield $"its top is 0x%x{top} and the twin's 0x%x{state.top}"
          if data <> state.dataPointer then yield $"it has %d{data} data cells and the twin %d{state.dataPointer}"
          if returns <> state.returnPointer then yield $"it has %d{returns} return cells and the twin %d{state.returnPointer}"
          match cells with
          | Some slot when data = state.dataPointer && returns = state.returnPointer -> yield! stacks slot
          | _ -> () ]
        |> List.tryHead
        |> Option.map (fun difference -> $"thread %d{number} {what}: {difference}")
    let fromPort = System.Collections.Generic.Queue<uint64 * bool>()
    let atPort = System.Collections.Generic.Queue<uint64 * bool>()
    let fromThreads = System.Collections.Generic.Queue<uint64 * bool>()
    let toOthers = System.Collections.Generic.Queue<uint64 * bool>()
    let mutable accepting: (uint64 * bool) option = None
    let leavingNow = ResizeArray<uint64>()

    let enqueue (queue: System.Collections.Generic.Queue<uint64 * bool>) (message: uint64 list) =
        for position, cell in List.indexed message do
            queue.Enqueue((cell, (position = message.Length - 1)))
    // The memory of blocks as the bench has it: the cells of blocks taken
    // with `allocate`, which blocks are held, and each thread's own.
    let blockCells = program.allocators |> List.sumBy (fun allocator -> allocator.cells * allocator.blocks)
    let blocks: uint64[] = Array.zeroCreate (max 1 blockCells)
    let blocksHeld = System.Collections.Generic.HashSet<int>()
    let ownAt = System.Collections.Generic.Dictionary<int, int>()
    let handleMark = 1UL <<< (kind.kind.cellWidth - build.nodeBits - 1)
    let handleGood (cell: uint64) =
        cell >>> (kind.kind.cellWidth - build.nodeBits) = uint64 benchNode && cell &&& handleMark <> 0UL && int (cell &&& (handleMark - 1UL)) < blockCells
    let addressOf (cell: uint64) = int (cell &&& (handleMark - 1UL))

    /// The allocator whose range `at` is in, with where the range starts.
    let allocatorAt (at: int) =
        ((0, None), program.allocators)
        ||> List.fold (fun (start, found) allocator ->
            let next = start + allocator.cells * allocator.blocks
            next, (if found.IsNone && at < next then Some(allocator, start) else found))
        |> snd

    /// What is wrong with the block the layer hands out at `at` from the
    /// allocator numbered `index`, if anything.
    let takenWrong (index: int) (at: int) : string option =
        match allocatorAt at with
        | Some(allocator, start) when allocator = program.allocators[index] && (at - start) % allocator.cells = 0 ->
            if blocksHeld.Add at then None else Some $"the layer hands out the block at %d{at}, which is held"
        | _ -> Some $"the layer hands out a block at %d{at}, which is not a block of allocator %d{index}"

    /// Where the block each thread has in use starts, by the thread's number.
    let usingAt = System.Collections.Generic.Dictionary<int, int>()

    /// The cell of the block in use that an instruction is about, if the
    /// thread has a block in use and the place is inside it.
    let fieldAt (slot: int) (state: TwinState) (place: int option) : int option =
        let wanted =
            match place with
            | Some place -> uint64 place
            | None -> state.top

        match usingAt.TryGetValue numberIn[slot] with
        | true, start ->
            match allocatorAt start with
            | Some(allocator, _) when wanted < uint64 allocator.cells -> Some(start + int wanted)
            | _ -> None
        | _ -> None

    /// The run a `send-run` is about, as the places of the bench's memory
    /// it reads, if it is a run that may be sent: a block in use, a cell
    /// at least, no longer with the stack's cells than a message may be,
    /// and inside the block.
    let runOf (slot: int) (state: TwinState) (cells: int) : int list option =
        let count = state.dataStack[state.dataPointer]
        let step = state.dataStack[state.dataPointer - 1]
        let place = state.dataStack[state.dataPointer - 2]

        match usingAt.TryGetValue numberIn[slot] with
        | true, start when count >= 1UL && count + uint64 cells <= uint64 kind.depths.message ->
            match allocatorAt start with
            | Some(allocator, _) when place < uint64 blockCells && step < uint64 blockCells && place + (count - 1UL) * step < uint64 allocator.cells ->
                Some [ for index in 0UL .. count - 1UL -> start + int (place + index * step) ]
            | _ -> None
        | _ -> None

    /// The cells of the message at the head of a thread's mailbox, taken
    /// from it: all of it, or its first `most`. With them, whether the
    /// message ended there.
    let takeMessage (number: int) (most: int option) : uint64 list * bool =
        let waiting = mail[number]

        let rec go (cells: uint64 list) =
            let cell, last = waiting.Dequeue()
            let cells = cell :: cells

            if last || waiting.Count = 0 || most = Some cells.Length then
                List.rev cells, last || waiting.Count = 0
            else
                go cells

        go []

    let mutable startingAt: uint64 option = None
    let mutable building: int option = None
    let mutable startsWhole = false
    let mutable lost = false
    let mutable endedCount = 0

    for address in starts do
        enqueue fromPort [ coreName; uint64 address ]
        enqueue atPort [ coreName; uint64 address ]

    let mutable started = 0
    let mutable arrivingSent = false

    let threads = System.Collections.Generic.Dictionary<int, TwinState>()
    let answered = System.Collections.Generic.Dictionary<int, uint64>()
    let beats = System.Collections.Generic.Dictionary<int * string, uint64 list>()
    let asker = System.Collections.Generic.Dictionary<string, int>()
    let expected = System.Collections.Generic.Dictionary<string, uint64 list>()
    let held = System.Collections.Generic.Dictionary<string, Held>()

    let differs (what: string) (wanted: uint64) (actual: uint64) =
        if wanted = actual then None else Some $"{what}: the twin has 0x%x{wanted} and the layer 0x%x{actual}"

    let trace = System.Collections.Generic.Queue<string>()
    // The first cycle of an own cell's read aims the stack's read and
    // completes nothing the twin can see.
    let aims () = not program.allocators.IsEmpty && up "own_aims"

    let turnInner () : string option =
        let slot = int (sim.Peek "slot_3")
        let show (name: string) = $"{name}=%d{sim.Peek name}"
        trace.Enqueue(String.concat " " (List.map show [ "valid_3"; "slot_3"; "pc"; "completes"; "stays"; "parks"; "retries"; "take"; "valid_2"; "slot_2"; "woke_2"; "wake_valid"; "stage_2_advances"; "ring_push"; "ring_pop"; "gives_way" ]))
        if trace.Count > 14 then trace.Dequeue() |> ignore

        if (up "completes" && not (aims ())) || up "overruns" then
            match threads.TryGetValue slot with
            | false, _ -> Some $"the layer runs slot %d{slot}, which holds no thread"
            | true, state ->
                let before =
                    [ differs "pc" (uint64 state.pc) (sim.Peek "pc"); differs "top" state.top (sim.Peek "top") ] |> List.tryPick id

                let answer =
                    match program.instructions[state.pc] with
                    | External e ->
                        match twin.operations[e.index] with
                        | Exchange _ -> { quietAnswer with accepted = true; result = answered[slot] }
                        | TakeField(port, field, _) -> { quietAnswer with result = beats[(slot, port)][field] }
                        | ReceiveCells _ when mail[numberIn[slot]].Count > 0 -> { quietAnswer with message = fst (takeMessage numberIn[slot] None) }
                        | ReceiveHead cells when mail[numberIn[slot]].Count > 0 ->
                            let taken, ended = takeMessage numberIn[slot] (Some cells)
                            { quietAnswer with message = taken; accepted = ended }
                        | ReceiveCells _
                        | ReceiveHead _ -> { quietAnswer with complete = false }
                        | SendRun cells -> { quietAnswer with accepted = (runOf slot state cells).IsNone }
                        | ReceiveRun when mail[numberIn[slot]].Count > 0 ->
                            // Each cell goes to the block in use, a step
                            // on from the one before, until one falls
                            // outside it.
                            let taken, _ = takeMessage numberIn[slot] None
                            let place = state.dataStack[state.dataPointer]
                            let step = state.top

                            let limit =
                                match usingAt.TryGetValue numberIn[slot] with
                                | true, start when place < uint64 blockCells && step < uint64 blockCells ->
                                    allocatorAt start |> Option.map (fun (allocator, _) -> start, uint64 allocator.cells)
                                | _ -> None

                            let fits =
                                (true, List.indexed taken)
                                ||> List.fold (fun fits (index, cell) ->
                                    match limit with
                                    | Some(start, cells) when fits && place + uint64 index * step < cells ->
                                        blocks[start + int (place + uint64 index * step)] <- cell
                                        true
                                    | _ -> false)

                            { quietAnswer with result = uint64 taken.Length; accepted = not fits }
                        | ReceiveRun -> { quietAnswer with accepted = true }
                        | PushDestination port -> { quietAnswer with result = outside.Bound port }
                        | OwnBlock _ -> { quietAnswer with accepted = up "own_block_none" }
                        | Allocate _ -> { quietAnswer with accepted = up "own_block_none"; result = sim.Peek "new_top" }
                        | Free
                        | UseBlock -> { quietAnswer with accepted = not (handleGood state.top) }
                        | BlockPlace ->
                            let handle = state.dataStack[state.dataPointer]

                            let inside =
                                handleGood handle
                                && (match allocatorAt (addressOf handle) with
                                    | Some(allocator, _) -> state.top < uint64 allocator.cells
                                    | None -> false)

                            { quietAnswer with accepted = not inside }
                        | _ -> quietAnswer
                    | Own o when o.absolute ->
                        if handleGood state.top then { quietAnswer with result = blocks[addressOf state.top] } else { quietAnswer with accepted = true }
                    | Own o when o.inUse ->
                        match fieldAt slot state o.place with
                        | Some at -> { quietAnswer with result = blocks[at] }
                        | None -> { quietAnswer with accepted = true }
                    | _ -> quietAnswer

                let stepped =
                    try
                        Ok(step twin state answer)
                    with StackFault message ->
                        Error message

                match before, stepped with
                | Some difference, _ -> Some $"slot %d{slot}, pc %d{state.pc}: {difference}"
                | None, Error message ->
                    if up "overruns" then
                        None
                    else
                        Some $"slot %d{slot}, pc %d{state.pc}: the twin faults ({message}) and the layer completes"
                | None, Ok _ when up "overruns" -> Some $"slot %d{slot}, pc %d{state.pc}: the layer overruns and the twin does not"
                | None, Ok after when not answer.complete -> Some $"slot %d{slot}, pc %d{state.pc}: the layer hands over a cell of a message nobody sent"
                | None, Ok after when after.ended <> up "ends" ->
                    let says = if after.ended then "ends" else "goes on"
                    Some $"slot %d{slot}, pc %d{state.pc}: the twin says the thread {says} and the layer does not"
                | None, Ok after when after.ended ->
                    let number = numberIn[slot]

                    match ownAt.TryGetValue number with
                    | true, at ->
                        blocksHeld.Remove at |> ignore
                        ownAt.Remove number |> ignore
                    | _ -> ()

                    usingAt.Remove number |> ignore
                    threads.Remove slot |> ignore
                    numberIn.Remove slot |> ignore
                    slotOf.Remove number |> ignore
                    there.Remove number |> ignore
                    generations[number] <- (generations[number] + 1) % (1 <<< layout.generationBits)
                    mail[number].Clear()
                    endedCount <- endedCount + 1
                    None
                | None, Ok after ->
                    // A block is as whoever had it before left it, and
                    // the twin's is given the same.
                    let own =
                        match state.own, after.own with
                        | None, Some block ->
                            let at = int (sim.Peek "own_block_taken")
                            ownAt[numberIn[slot]] <- at
                            Some [| for place in 0 .. block.Length - 1 -> sim.PeekMem("own_cells", at + place) |]
                        | _ -> after.own

                    // What the instruction did to the memory of blocks.
                    let blockWrong =
                        match program.instructions[state.pc] with
                        | External e ->
                            match twin.operations[e.index] with
                            | OwnBlock index -> takenWrong index (int (sim.Peek "own_block_taken"))
                            | Allocate index ->
                                let at = int (sim.Peek "own_block_taken")
                                let wrong = takenWrong index at

                                if wrong.IsNone then
                                    for place in 0 .. program.allocators[index].cells - 1 do
                                        blocks[at + place] <- sim.PeekMem("own_cells", at + place)

                                wrong
                                |> Option.orElse (if handleGood after.top && addressOf after.top = at then None else Some $"the handle 0x%x{after.top} is not this core's for the block at %d{at}")
                            | Free -> if blocksHeld.Remove(addressOf state.top) then None else Some $"the thread frees the block at %d{addressOf state.top}, which is not held"
                            | UseBlock ->
                                usingAt[numberIn[slot]] <- addressOf state.top
                                None
                            | _ -> None
                        | Own o when o.absolute && o.writes ->
                            blocks[addressOf state.top] <- state.dataStack[state.dataPointer]
                            None
                        | Own o when o.inUse && o.writes ->
                            match fieldAt slot state o.place with
                            | Some at ->
                                blocks[at] <- (if o.place.IsSome then state.top else state.dataStack[state.dataPointer])
                                None
                            | None -> Some "the bench has no cell for a field the twin wrote"
                        | _ -> None

                    let after = { after with sent = []; own = own }
                    threads[slot] <- after

                    [ differs "next pc" (uint64 after.pc) (sim.Peek "next_pc")
                      differs "new top" after.top (sim.Peek "new_top")
                      differs "the data stack pointer" (uint64 after.dataPointer) (sim.Peek "data_pointer_next")
                      differs "the return stack pointer" (uint64 after.returnPointer) (sim.Peek "return_pointer_next") ]
                    |> List.tryPick id
                    |> Option.orElse blockWrong
                    |> Option.map (fun difference -> $"slot %d{slot}, pc %d{state.pc} (%A{program.instructions[state.pc]}): {difference}")
        elif up "parks" then
            match threads.TryGetValue slot with
            | true, state ->
                match drive twin state with
                | Asking(port, operands, _) ->
                    asker[port] <- slot
                    expected[port] <- operands
                    None
                | Taking(port, _) ->
                    asker[port] <- slot
                    None
                | Offering(port, fields) ->
                    expected[port] <- fields
                    None
                | Writing(port, index, word) ->
                    expected[$"{port}_write"] <- [ index; word ]
                    None
                | Receiving -> None
                | Sending message ->
                    // A message with a run has the run's cells after the
                    // stack's, as the block has them now; one that may not
                    // be sent is not sent.
                    let whole =
                        match program.instructions[state.pc] with
                        | External e ->
                            match twin.operations[e.index] with
                            | SendRun cells -> runOf slot state cells |> Option.map (fun places -> message @ [ for place in places -> blocks[place] ])
                            | _ -> Some message
                        | _ -> Some message

                    whole |> Option.iter (enqueue (if (nameOfCell layout message.Head).node = benchNode then fromThreads else toOthers))
                    None
                | Quiet -> Some $"slot %d{slot}, pc %d{state.pc}: the layer parks a thread the twin has nothing to wait for"
            | false, _ -> Some $"the layer parks slot %d{slot}, which holds no thread"
        else
            None

    let turn () : string option =
        match turnInner () with
        | Some message when System.Environment.GetEnvironmentVariable "FORTH_TRACE" = "1" ->
            let lines = String.concat "\n          " trace
            Some $"{message}\n          {lines}"
        | other -> other

    let rec go (offered: bool) (cycle: int) (completed: int) (retried: int) =
        let ended (divergence: string option) =
            let violation = if sim.ViolationCount > 0 then Some $"the layer's own claims failed: %A{sim.Violations}" else None

            { cycles = cycle
              completed = completed
              retried = retried
              faulted = up "fault"
              undelivered = up "undelivered"
              ended = endedCount
              putAway = putAwayCount
              alive = threads.Count + away.Count
              mailCellsHeld =
                match sim.TryWidth "mail_pool_fresh" with
                | Some _ -> int (sim.Peek "mail_pool_fresh") - int (sim.Peek "mail_pool_free_count")
                | None -> 0
              divergence =
                divergence
                |> Option.orElse violation
                |> Option.orElse (
                    let shown = up "undelivered"

                    if lost <> shown then
                        Some $"undelivered is %b{shown} and the messages sent say %b{lost}"
                    else
                        None
                ) }

        if finished () || cycle >= limit then
            ended None
        else
            let offering = atPort.Count > 0 && (offered || chance ())
            pokeFlag "messages_arriving_valid" offering

            if offering then
                let cell, last = atPort.Peek()
                poke "messages_arriving_cell" cell
                pokeFlag "messages_arriving_last" last

            let outReady = chance ()
            pokeFlag "messages_leaving_ready" outReady

            let arriving =
                [ for name, fields in streamsIn ->
                      let beat = if chance () then List.tryHead (outside.Waiting name) else None
                      pokeFlag $"{name}_valid" beat.IsSome

                      beat
                      |> Option.iter (fun cells ->
                          for field, cell in List.zip fields cells do
                              poke $"{name}_{field}" cell)

                      name, beat ]

            let leaving =
                [ for name, pins, fields, isWrite in sent ->
                      let ready = chance ()
                      pokeFlag $"{pins}_ready" ready
                      name, pins, fields, isWrite, ready ]

            let asking =
                [ for name, pins, operands, result in asked ->
                      let ready = not (held.ContainsKey pins) && chance ()
                      pokeFlag $"{pins}_request_ready" ready
                      let fires = ready && up $"{pins}_request_valid"
                      let operandsNow () = [ for operand in operands -> sim.Peek $"{pins}_request_{operand}" ]

                      let answer =
                          match held.TryGetValue pins with
                          | true, waiting when waiting.wait = 0 -> Some waiting.result
                          | true, _ -> None
                          | _ when fires && delay () = 0 -> Some(outside.Serve(name, operandsNow ()))
                          | _ -> None

                      pokeFlag $"{pins}_response_valid" answer.IsSome
                      answer |> Option.iter (poke $"{pins}_response_{result}")
                      name, pins, fires, answer, operandsNow ]

            let wrong =
                [ for name, beat in arriving do
                      match beat with
                      | Some cells when up $"{name}_ready" ->
                          beats[(asker[name], name)] <- cells
                          outside.Took name
                      | _ -> ()

                  for name, pins, fields, isWrite, ready in leaving do
                      if ready && up $"{pins}_valid" then
                          let cells = [ for field in fields -> sim.Peek $"{pins}_{field}" ]

                          if cells <> expected[pins] then
                              yield $"'{pins}': the twin sends %A{expected[pins]} and the layer %A{cells}"

                          if isWrite then
                              let memory = outside.Memory name
                              memory[int cells[0] % memory.Length] <- cells[1]
                          else
                              outside.Deliver(name, cells)

                  for name, pins, fires, answer, operandsNow in asking do
                      if fires && operandsNow () <> expected[name] then
                          yield $"socket '{pins}': the twin sends %A{expected[name]} and the layer %A{operandsNow ()}"

                      match answer with
                      | Some result when up $"{pins}_response_ready" ->
                          answered[asker[name]] <- result
                          held.Remove pins |> ignore
                      | Some result -> held[pins] <- { result = result; wait = 0 }
                      | None when fires -> held[pins] <- { result = outside.Serve(name, operandsNow ()); wait = max 0 (delay () - 1) }
                      | None ->
                          match held.TryGetValue pins with
                          | true, waiting when waiting.wait > 0 -> held[pins] <- { waiting with wait = waiting.wait - 1 }
                          | _ -> () ]

            let pushCell (state: TwinState) (cell: uint64) =
                let stack = Array.copy state.dataStack
                stack[state.dataPointer + 1] <- state.top

                { state with
                    dataStack = stack
                    dataPointer = state.dataPointer + 1
                    top = cell }

            let messageWrong =
                [ if outReady && up "messages_leaving_valid" then
                      let beat = sim.Peek "messages_leaving_cell", up "messages_leaving_last"

                      if toOthers.Count = 0 then
                          yield $"the layer sends %A{beat} to another node and no thread sent it"
                      else
                          let wanted = toOthers.Dequeue()
                          if beat <> wanted then yield $"to another node: the twin sends %A{wanted} and the layer %A{beat}"

                      leavingNow.Add(fst beat)

                      if snd beat then
                          outside.Deliver(messagesOut, List.ofSeq leavingNow)
                          leavingNow.Clear()

                  // A thread put away: its slot's twin goes with its number,
                  // and must be the thread the layer has taken. A thread
                  // brought back must be that thread still, cell for cell.
                  if build.threads > build.slots && up "away_commits" then
                      let slot = int (sim.Peek "away_slot")
                      let number = int (sim.Peek "away_thread")

                      match threads.TryGetValue slot with
                      | true, state when numberIn[slot] = number ->
                          yield! sameThread "as it is put away" number state None |> Option.toList
                          away[number] <- state
                          threads.Remove slot |> ignore
                          numberIn.Remove slot |> ignore
                          slotOf.Remove number |> ignore
                          putAwayCount <- putAwayCount + 1
                      | _ -> yield $"the layer puts away thread %d{number} from slot %d{slot}, which does not hold it"

                  if up "debug_resumed" then
                      let slot = int (sim.Peek "slot_3")
                      let number = int (sim.Peek "away_thread")

                      match away.TryGetValue number with
                      | true, state when not (threads.ContainsKey slot) ->
                          yield! sameThread "as it is brought back" number state (Some slot) |> Option.toList
                          threads[slot] <- state
                          numberIn[slot] <- number
                          slotOf[number] <- slot
                          away.Remove number |> ignore
                      | true, _ -> yield $"the layer brings thread %d{number} back into slot %d{slot}, which holds another"
                      | _ -> yield $"the layer brings back thread %d{number}, which is not away"

                  if up "starts" then
                      match startingAt with
                      | None -> yield "the layer starts a thread and no message asked for one"
                      | Some address ->
                          let slot = int (sim.Peek "slot_3")
                          let number = int (sim.Peek "build_number")

                          if there.Contains number then
                              yield $"the layer gives a new thread the number %d{number}, which a thread that is there has"

                          there.Add number |> ignore
                          numberIn[slot] <- number
                          slotOf[number] <- slot

                          threads[slot] <-
                              { start twin with
                                  pc = int address
                                  core = coreName
                                  name = nameCell layout { node = benchNode; creator = false; slot = number; generation = generations[number] } }

                          startingAt <- None
                          building <- if startsWhole then None else Some slot
                          started <- started + 1

                          if started = starts.Length && not arrivingSent then
                              arrivingSent <- true

                              for destination, cells in outside.Arriving do
                                  enqueue fromPort (destination :: cells)
                                  enqueue atPort (destination :: cells)

                  if up "accept_head" then
                      let local = sim.Peek "inbox_grant" = 1UL
                      let queue = if local then fromThreads else fromPort

                      if queue.Count = 0 then
                          yield "the layer takes the first beat of a message that nobody sent"
                      else
                          accepting <- Some(fst (queue.Dequeue()), local)

                  if up "accept_take" then
                      let destination, local = accepting |> Option.defaultValue (0UL, false)
                      let queue = if local then fromThreads else fromPort

                      if accepting.IsNone || queue.Count = 0 then
                          yield "the layer takes a beat of a message that nobody sent"
                      else
                          let cell, last = queue.Dequeue()
                          let name = nameOfCell layout destination

                          if name.node <> benchNode then
                              lost <- true
                          elif name.creator then
                              match building with
                              | Some slot ->
                                  threads[slot] <- pushCell threads[slot] cell
                                  if last then building <- None
                              | None ->
                                  startingAt <- Some cell
                                  startsWhole <- last
                          elif there.Contains name.slot && generations[name.slot] = name.generation then
                              mail[name.slot].Enqueue(cell, last)
                          else
                              lost <- true ]

            let taken = offering && up "messages_arriving_ready"
            if taken then atPort.Dequeue() |> ignore
            let completes = up "completes" && not (aims ())
            let retries = up "retries"

            match List.tryHead wrong |> Option.orElse (List.tryHead messageWrong) |> Option.orElse (turn ()) with
            | Some difference -> ended (Some $"cycle %d{cycle}: {difference}")
            | None ->
                sim.Tick()

                go
                    (offering && not taken)
                    (cycle + 1)
                    (if completes then completed + 1 else completed)
                    (if retries then retried + 1 else retried)

    for _, pins, _, _ in asked do
        pokeFlag $"{pins}_request_ready" false
        pokeFlag $"{pins}_response_valid" false

    for name, _ in streamsIn do
        pokeFlag $"{name}_valid" false

    for _, pins, _, _ in sent do
        pokeFlag $"{pins}_ready" false

    pokeFlag "messages_arriving_valid" false
    pokeFlag "messages_leaving_ready" false
    poke "messages_node" (uint64 benchNode)

    for port in kind.kind.ports do
        match port with
        | Destination name -> poke name (outside.Bound name)
        | _ -> ()
    go false 0 0 0
