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
type Outside(kind: ForthKind, feeds: (string * uint64 list list) list, served: (string * Served) list) =
    let queues = System.Collections.Generic.Dictionary<string, uint64 list list>()
    let collected = System.Collections.Generic.Dictionary<string, ResizeArray<uint64 list>>()
    let memories = System.Collections.Generic.Dictionary<string, uint64[]>()

    do
        for port in kind.ports do
            match port with
            | StreamIn(name, _) -> queues[name] <- feeds |> List.tryFind (fst >> (=) name) |> Option.map snd |> Option.defaultValue []
            | StreamOut(name, _) -> collected[name] <- ResizeArray()
            | Window(name, words, _, _) -> memories[name] <- Array.zeroCreate words
            | Socket _ -> ()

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
              | Window(name, _, _, access) when access <> ReadOnly -> yield name, $"{name}_write", [ "index"; "word" ], true
              | _ -> () ]

    let threads = System.Collections.Generic.Dictionary<int, TwinState>()
    let answered = System.Collections.Generic.Dictionary<int, uint64>()
    let beats = System.Collections.Generic.Dictionary<int * string, uint64 list>()
    let asker = System.Collections.Generic.Dictionary<string, int>()
    let expected = System.Collections.Generic.Dictionary<string, uint64 list>()
    let held = System.Collections.Generic.Dictionary<string, Held>()

    let differs (what: string) (wanted: uint64) (actual: uint64) =
        if wanted = actual then None else Some $"{what}: the twin has 0x%x{wanted} and the layer 0x%x{actual}"

    let turn () : string option =
        let slot = int (sim.Peek "slot_3")

        if up "completes" || up "overruns" then
            match threads.TryGetValue slot with
            | false, _ -> Some $"the layer runs slot %d{slot}, which no spawn filled"
            | true, state ->
                let before =
                    [ differs "pc" (uint64 state.pc) (sim.Peek "pc"); differs "top" state.top (sim.Peek "top") ] |> List.tryPick id

                let answer =
                    match program.instructions[state.pc] with
                    | External e ->
                        match twin.operations[e.index] with
                        | Exchange _ -> { complete = true; accepted = true; result = answered[slot] }
                        | TakeField(port, field, _) -> { complete = true; accepted = false; result = beats[(slot, port)][field] }
                        | _ -> quietAnswer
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
                | None, Ok after ->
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
                | Quiet -> Some $"slot %d{slot}, pc %d{state.pc}: the layer parks a thread the twin has nothing to wait for"
            | false, _ -> Some $"the layer parks slot %d{slot}, which no spawn filled"
        else
            None

    let rec go (pending: int list) (spawned: int) (cycle: int) (completed: int) (retried: int) =
        let ended (divergence: string option) =
            let violation = if sim.ViolationCount > 0 then Some $"the layer's own claims failed: %A{sim.Violations}" else None

            { cycles = cycle
              completed = completed
              retried = retried
              faulted = up "fault"
              divergence = divergence |> Option.orElse violation }

        if finished () || cycle >= limit then
            ended None
        else
            let offering = not pending.IsEmpty && chance ()
            pokeFlag "spawn_valid" offering
            if offering then poke "spawn_address" (uint64 pending.Head)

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

            let taken = offering && up "spawn_ready"

            if taken then
                threads[spawned] <- { start twin with pc = pending.Head }

            let completes = up "completes"
            let retries = up "retries"

            match List.tryHead wrong |> Option.orElse (turn ()) with
            | Some difference -> ended (Some $"cycle %d{cycle}: {difference}")
            | None ->
                sim.Tick()

                go
                    (if taken then pending.Tail else pending)
                    (if taken then spawned + 1 else spawned)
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

    pokeFlag "spawn_valid" false
    go starts 0 0 0 0
