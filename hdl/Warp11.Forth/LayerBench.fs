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
            | Destination _
            | OwnCells _
            | OwnWindow _ -> ()

    let arriving = ResizeArray<uint64 * uint64 list>()
    let mutable bindings: (string * uint64) list = []
    let mutable holding: int option = None
    let own = System.Collections.Generic.Dictionary<int, uint64[]>()

    let ownWords =
        kind.ports
        |> List.tryPick (function
            | OwnCells(words, _) -> Some(1 <<< indexWidthOf words)
            | _ -> None)
        |> Option.defaultValue 0

    /// How many of the core's rows hold an actor: every row unless said.
    member _.Hold(rows: int) = holding <- Some rows

    member _.Held: int option = holding

    /// The own cells of the actor in `row`, as the twin has left them.
    member _.Own(row: int) : uint64[] =
        if not (own.ContainsKey row) then
            own[row] <- Array.zeroCreate ownWords

        own[row]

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
      /// Handlers that ran to their end.
      handled: int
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
    let generations: int[] = Array.zeroCreate build.slots
    let mail = Array.init build.slots (fun _ -> System.Collections.Generic.Queue<uint64 * bool>())
    let fromPort = System.Collections.Generic.Queue<uint64 * bool>()
    let atPort = System.Collections.Generic.Queue<uint64 * bool>()
    let fromThreads = System.Collections.Generic.Queue<uint64 * bool>()
    let toOthers = System.Collections.Generic.Queue<uint64 * bool>()
    let mutable accepting: (uint64 * bool) option = None
    let leavingNow = ResizeArray<uint64>()

    let enqueue (queue: System.Collections.Generic.Queue<uint64 * bool>) (message: uint64 list) =
        for position, cell in List.indexed message do
            queue.Enqueue((cell, (position = message.Length - 1)))

    // The twin of a core's actors: the messages filed for each row and not
    // yet started, in order; which row each slot runs a handler for; each
    // row's handler; the rows a fault has stopped.
    let holdsActors = holdsActors kind.kind
    let rowsHeld = outside.Held |> Option.defaultValue build.rows
    let waitingFor = Array.init (max 1 build.rows) (fun _ -> System.Collections.Generic.Queue<bool * uint64 list>())
    let assembling = ResizeArray<uint64>()
    let runningFor = System.Collections.Generic.Dictionary<int, int>()
    let stopped = System.Collections.Generic.HashSet<int>()
    let defaults = Array.create (max 1 build.rows) (program.defaultHandler |> Option.map (fun handler -> handler.address) |> Option.defaultValue 0)
    let mutable handledCount = 0
    let mutable startingAt: uint64 option = None
    let mutable building: int option = None
    let mutable startsWhole = false
    let mutable lost = false
    let mutable endedCount = 0

    for address in starts do
        enqueue fromPort [ coreName; uint64 address ]
        enqueue atPort [ coreName; uint64 address ]

    let mutable started = 0
    let mutable arrivingSent = starts.IsEmpty

    if starts.IsEmpty then
        for destination, cells in outside.Arriving do
            enqueue fromPort (destination :: cells)
            enqueue atPort (destination :: cells)

    let threads = System.Collections.Generic.Dictionary<int, TwinState>()
    let answered = System.Collections.Generic.Dictionary<int, uint64>()
    let beats = System.Collections.Generic.Dictionary<int * string, uint64 list>()
    let asker = System.Collections.Generic.Dictionary<string, int>()
    let expected = System.Collections.Generic.Dictionary<string, uint64 list>()
    let held = System.Collections.Generic.Dictionary<string, Held>()

    let differs (what: string) (wanted: uint64) (actual: uint64) =
        if wanted = actual then None else Some $"{what}: the twin has 0x%x{wanted} and the layer 0x%x{actual}"

    let trace = System.Collections.Generic.Queue<string>()

    let turnInner () : string option =
        let slot = int (sim.Peek "slot_3")
        let show (name: string) = $"{name}=%d{sim.Peek name}"
        trace.Enqueue(String.concat " " (List.map show [ "valid_3"; "slot_3"; "pc"; "completes"; "stays"; "parks"; "retries"; "take"; "valid_2"; "slot_2"; "woke_2"; "wake_valid"; "stage_2_advances"; "ring_push"; "ring_pop"; "gives_way" ]))
        if trace.Count > 14 then trace.Dequeue() |> ignore

        if up "completes" || up "overruns" then
            match threads.TryGetValue slot with
            | false, _ -> Some $"the layer runs slot %d{slot}, which holds no thread"
            | true, state ->
                let before =
                    [ differs "pc" (uint64 state.pc) (sim.Peek "pc"); differs "top" state.top (sim.Peek "top") ] |> List.tryPick id

                let answer =
                    match program.instructions[state.pc] with
                    | External e ->
                        match twin.operations[e.index] with
                        | Exchange(port, _) when port = ownCells ->
                            match drive twin state with
                            | Asking(_, [ index ], _) -> { quietAnswer with accepted = true; result = (outside.Own runningFor[slot])[int index] }
                            | _ -> quietAnswer
                        | Exchange _ -> { quietAnswer with accepted = true; result = answered[slot] }
                        | TakeField(port, field, _) -> { quietAnswer with result = beats[(slot, port)][field] }
                        | Receive when mail[slot].Count > 0 ->
                            let cell, last = mail[slot].Dequeue()
                            { quietAnswer with result = cell; more = not last }
                        | Receive -> { quietAnswer with complete = false }
                        | PushDestination port -> { quietAnswer with result = outside.Bound port }
                        | _ -> quietAnswer
                    | _ -> quietAnswer

                let stepped =
                    try
                        Ok(step twin state answer)
                    with StackFault message ->
                        Error message

                // What the instruction did to its actor: a cell written, or
                // the handler replaced.
                let toActor (after: TwinState) =
                    match program.instructions[state.pc] with
                    | External e ->
                        match twin.operations[e.index], drive twin state with
                        | WriteWord port, Writing(_, index, word) when port = ownCells -> (outside.Own runningFor[slot])[int index] <- word
                        | _ -> ()
                    | _ -> ()

                    after.became |> Option.iter (fun (address, _) -> defaults[runningFor[slot]] <- int address)

                match before, stepped with
                | Some difference, _ -> Some $"slot %d{slot}, pc %d{state.pc}: {difference}"
                | None, Error message ->
                    if up "overruns" then
                        match runningFor.TryGetValue slot with
                        | true, row -> stopped.Add row |> ignore
                        | _ -> ()

                        None
                    else
                        Some $"slot %d{slot}, pc %d{state.pc}: the twin faults ({message}) and the layer completes"
                | None, Ok _ when up "overruns" -> Some $"slot %d{slot}, pc %d{state.pc}: the layer overruns and the twin does not"
                | None, Ok after when not answer.complete -> Some $"slot %d{slot}, pc %d{state.pc}: the layer hands over a cell of a message nobody sent"
                | None, Ok after when after.ended <> up "ends" ->
                    let says = if after.ended then "ends" else "goes on"
                    Some $"slot %d{slot}, pc %d{state.pc}: the twin says the thread {says} and the layer does not"
                | None, Ok after when after.ended ->
                    for message in after.sent do
                        enqueue (if (nameOfCell layout message.Head).node = benchNode then fromThreads else toOthers) message

                    threads.Remove slot |> ignore
                    mail[slot].Clear()

                    if runningFor.ContainsKey slot then
                        toActor after
                        runningFor.Remove slot |> ignore
                        handledCount <- handledCount + 1
                    else
                        generations[slot] <- (generations[slot] + 1) % (1 <<< layout.generationBits)
                        endedCount <- endedCount + 1

                    None
                | None, Ok after ->
                    for message in after.sent do
                        enqueue (if (nameOfCell layout message.Head).node = benchNode then fromThreads else toOthers) message

                    if runningFor.ContainsKey slot then toActor after
                    let after = { after with sent = []; became = None }
                    threads[slot] <- after

                    [ differs "next pc" (uint64 after.pc) (sim.Peek "next_pc")
                      differs "new top" after.top (sim.Peek "new_top")
                      differs "the data stack pointer" (uint64 after.dataPointer) (sim.Peek "data_pointer_next")
                      differs "the return stack pointer" (uint64 after.returnPointer) (sim.Peek "return_pointer_next") ]
                    |> List.tryPick id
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
              handled = handledCount
              alive = threads.Count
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

                  // A plain message fits when its cells are as many as
                  // the handler its actor has takes.
                  let fits (row: int) (named: bool, cells: uint64 list) =
                      named
                      || program.handlers |> List.exists (fun handler -> handler.address = defaults[row] && handler.cells = cells.Length)

                  if holdsActors && up "start_drops" then
                      let row = int (sim.Peek "start_row")

                      if waitingFor[row].Count = 0 then
                          yield $"the layer throws away a message for the actor in row %d{row} and none waits for it"
                      elif fits row (waitingFor[row].Peek()) then
                          yield $"the layer throws away a message for the actor in row %d{row} whose cells are as many as its handler takes"
                      else
                          waitingFor[row].Dequeue() |> ignore
                          lost <- true

                  if holdsActors && up "starts_handler" then
                      let slot = int (sim.Peek "slot_3")
                      let row = int (sim.Peek "start_row")

                      if runningFor.Values |> Seq.contains row then
                          yield $"the layer starts a handler for the actor in row %d{row} while another runs for it"
                      elif waitingFor[row].Count = 0 then
                          yield $"the layer starts a handler for the actor in row %d{row} and no message waits for it"
                      elif not (fits row (waitingFor[row].Peek())) then
                          yield $"the layer starts a handler for the actor in row %d{row} with a message whose cells are not as many as it takes"
                      else
                          let named, cells = waitingFor[row].Dequeue()
                          let address, handed = if named then int cells.Head, cells.Tail else defaults[row], cells

                          threads[slot] <-
                              { startAt twin address handed with
                                  core = coreName
                                  name = actorCell layout { node = benchNode; row = row; generation = 0 }
                                  named = namedBit layout }

                          runningFor[slot] <- row
                  elif up "starts" then
                      match startingAt with
                      | None -> yield "the layer starts a thread and no message asked for one"
                      | Some address ->
                          let slot = int (sim.Peek "slot_3")

                          threads[slot] <-
                              { start twin with
                                  pc = int address
                                  core = coreName
                                  name = nameCell layout { node = benchNode; creator = false; slot = slot; generation = generations[slot] }
                                  named = if holdsActors then namedBit layout else 0UL }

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
                          elif isActorCell layout destination then
                              assembling.Add cell

                              if last then
                                  let actor = actorOfCell layout destination

                                  if actor.row < rowsHeld && actor.generation = 0 && not (stopped.Contains actor.row) then
                                      waitingFor[actor.row].Enqueue(isNamedCell layout destination, List.ofSeq assembling)
                                  else
                                      lost <- true

                                  assembling.Clear()
                          elif name.creator then
                              match building with
                              | Some slot ->
                                  threads[slot] <- pushCell threads[slot] cell
                                  if last then building <- None
                              | None ->
                                  startingAt <- Some cell
                                  startsWhole <- last
                          elif threads.ContainsKey name.slot && generations[name.slot] = name.generation then
                              mail[name.slot].Enqueue(cell, last)
                          else
                              lost <- true ]

            let taken = offering && up "messages_arriving_ready"
            if taken then atPort.Dequeue() |> ignore
            let completes = up "completes"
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
    if holdsActors then poke "actors" (uint64 rowsHeld)

    for port in kind.kind.ports do
        match port with
        | Destination name -> poke name (outside.Bound name)
        | _ -> ()
    go false 0 0 0
