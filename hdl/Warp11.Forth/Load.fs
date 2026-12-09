/// The message network under load: cores on a grid, every core holding
/// threads that send without pause and threads that receive, and what the
/// network carried and where it was held.
module Warp11.Forth.Load

open Warp11
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer

/// Where a core's sending threads send: the next core, and one half the
/// cores away.
type LoadPorts = { near: Input; far: Input }

/// One arrangement to measure.
type Load =
    { /// Routers across the grid.
      columns: int
      /// Nodes to a router.
      perRouter: int
      cores: int
      /// Threads on each core that only receive.
      sinks: int
      /// Threads on each core that send to the next core.
      toNear: int
      /// Threads on each core that send to the core half the cores away.
      toFar: int
      /// Beats each core takes off the network ahead of its mailboxes.
      incoming: int }

let private slots = 16
let private build = ForthBuild.allBlock slots

let private kindWith (incoming: int) =
    forthKind "ForthLoad" 16 { data = 8; returns = 8; mailbox = 15; message = 4; outgoing = 128; incoming = incoming } (fun k ->
        { near = k.destination "near"
          far = k.destination "far" })

/// Every core runs this. Its first thread starts the others and is then a
/// receiver itself, so the receivers are in the first slots and a sender
/// can name one on another core without being told.
let private source (load: Load) =
    let names = build.names 16
    let creatorBit = 1 <<< (names.generationBits + names.slotBits)

    let senders =
        [ for sender in 0 .. load.toNear + load.toFar - 1 ->
              let word = if sender < load.toNear then "to-near" else "to-far"
              $"  with %d{(sender % load.sinks) <<< names.generationBits} this-core spawn {word}" ]

    String.concat
        "\n"
        ([ $"%d{creatorBit} constant creator-bit"
           ": sink ( -- ) begin receive ( a b ) 2drop again ;"
           ": to-near ( slot -- ) near creator-bit xor + >r begin with 1 2 r@ send again ;"
           ": to-far ( slot -- ) far creator-bit xor + >r begin with 1 2 r@ send again ;"
           ": main" ]
         @ List.replicate (load.sinks - 1) "  with this-core spawn sink"
         @ senders
         @ [ "  sink ;" ])

/// The cores and a tap on a grid, with counts of what the network did.
let loadInParent (load: Load) =
    let kind = kindWith load.incoming
    let program = compile kind.kind (source load)

    defModule
        "ForthLoadInParent"
        (fun p ->
            (streamInputPortsAs p "send" (messageLayout 16),
             streamOutputPortsAs p "receive" (messageLayout 16),
             p.outPort "delivered" 32,
             p.outPort "held_leaving" 32,
             p.outPort "held_arriving" 32,
             p.outPort "fault" 1,
             p.outPort "undelivered" 1))
        (fun (send, receive, delivered, heldLeaving, heldArriving, fault, undelivered) ->
            let network, tapSend, tapReceive, _ = LayerChecks.farmTap build.nodeBits |> instanceNamed "tap"
            streamSource send |> streamToInputPorts tapSend
            streamOfOutputPorts tapReceive |> streamSink receive
            let cores = [ for at in 0 .. load.cores - 1 -> forthCore build kind program |> instanceNamed $"core_%d{at}" ]

            for at, core in List.indexed cores do
                cores[(at + 1) % load.cores].address ==> core.ports.near
                cores[(at + load.cores / 2) % load.cores].address ==> core.ports.far

            let grid = messageGrid "grid" load.columns load.perRouter (network :: [ for core in cores -> core.messages ])

            let counted (name: string) (events: Expr list) (out: Expr) =
                let count = reg name 32
                (count + (events |> List.map (pad 32) |> List.reduce (+))) ==> count
                count ==> out

            counted
                "delivered_count"
                [ for core in cores ->
                      core.messages.arriving.valid
                      &&& core.messages.arriving.ready
                      &&& (core.messages.arriving.layout.pack core.messages.arriving.payload)[1] ]
                delivered

            counted "held_leaving_count" [ for core in cores -> core.messages.leaving.valid &&& bnot core.messages.leaving.ready ] heldLeaving
            counted "held_arriving_count" [ for core in cores -> core.messages.arriving.valid &&& bnot core.messages.arriving.ready ] heldArriving
            (cores |> List.map (fun core -> core.fault) |> List.reduce (|||)) ==> fault
            (cores |> List.fold (fun any core -> any ||| core.undelivered) grid.undelivered) ==> undelivered)

/// What one arrangement did over `cycles` cycles, after `settle` to start.
type LoadResult =
    { /// Messages delivered to cores, a cycle.
      delivered: float
      /// The share of core-cycles a core had a beat to send and the
      /// network did not take it.
      heldLeaving: float
      /// The share of core-cycles the network had a beat for a core and the
      /// core did not take it.
      heldArriving: float
      wrong: string option }

let measure (load: Load) (settle: int) (cycles: int) : LoadResult =
    let sim = Sim((loadInParent load).def, checkAsserts = true)
    sim.Reset()
    sim.Poke("receive_ready", 1UL)
    let names = build.names 16

    let starts =
        [ for core in 0 .. load.cores - 1 do
              yield nameCell names { node = core + 1; creator = true; slot = 0; generation = 0 }, 0UL
              yield 0UL, 1UL ]

    let rec inject (beats: (uint64 * uint64) list) (limit: int) =
        match beats with
        | [] -> true
        | _ when limit = 0 -> false
        | (cell, last) :: rest ->
            sim.Poke("send_valid", 1UL)
            sim.Poke("send_cell", cell)
            sim.Poke("send_last", last)
            let taken = sim.Peek "send_ready" = 1UL
            sim.Tick()
            inject (if taken then rest else beats) (limit - 1)

    if not (inject starts 5000) then
        { delivered = 0.0; heldLeaving = 0.0; heldArriving = 0.0; wrong = Some "the cores were never all started" }
    else
        sim.Poke("send_valid", 0UL)

        for _ in 1..settle do
            sim.Tick()

        let read () = sim.Peek "delivered", sim.Peek "held_leaving", sim.Peek "held_arriving"
        let delivered0, leaving0, arriving0 = read ()

        for _ in 1..cycles do
            sim.Tick()

        let delivered1, leaving1, arriving1 = read ()
        let coreCycles = float (cycles * load.cores)

        { delivered = float (delivered1 - delivered0) / float cycles
          heldLeaving = float (leaving1 - leaving0) / coreCycles
          heldArriving = float (arriving1 - arriving0) / coreCycles
          wrong =
            if sim.ViolationCount > 0 then Some "the design's own claims failed"
            elif sim.Peek "fault" = 1UL then Some "the fault is up"
            elif sim.Peek "undelivered" = 1UL then Some "undelivered is up"
            else None }

let report () =
    let arrangements =
        [ for incoming in [ 2; 128 ] do
            for sinks, senders in [ 4, 4 ] do
              for far in [ false; true ] do
                  for columns, perRouter, cores in [ 4, 1, 15; 2, 2, 15; 2, 4, 15 ] do
                      yield
                          { incoming = incoming
                            columns = columns
                            perRouter = perRouter
                            cores = cores
                            sinks = sinks
                            toNear = (if far then 0 else senders)
                            toFar = (if far then senders else 0) } ]

    printfn "  cores  routers    queue in  receivers senders to    messages a cycle   a core   held leaving  held arriving"

    for load in arrangements do
        let routers = (load.cores + load.perRouter) / load.perRouter
        let rows = (routers + load.columns - 1) / load.columns
        let result = measure load 2000 6000
        let senders = load.toNear + load.toFar
        let target = if load.toFar > 0 then "far " else "near"
        let wrong = result.wrong |> Option.map (fun problem -> $"  ({problem})") |> Option.defaultValue ""

        printfn
            $"  %5d{load.cores}  %d{rows}x%d{load.columns} of %d{load.perRouter}  %8d{load.incoming}  %9d{load.sinks} %7d{senders} {target}  %16.3f{result.delivered} %8.4f{result.delivered / float load.cores} %13.3f{result.heldLeaving} %14.3f{result.heldArriving}{wrong}"
