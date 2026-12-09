/// The layer's living checks: programs whose results must hold for any
/// input, run with the twin beside every completed instruction; a thread
/// that overruns; what is refused; and what a build costs in turns.
module Warp11.Forth.LayerChecks

open Warp11
open Warp11.Forth.Instructions
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer
open Warp11.Forth.LayerBench
open Warp11.Forth.Programs
open Warp11.Forth.Cases

/// What the checks' programs reach: a multiply, something to read by
/// index, and something to tell.
type CheckPorts =
    { multiply: SocketPorts<Expr * Expr, Expr>
      sample: SocketPorts<Expr list, Expr list>
      report: SocketPorts<Expr list, Expr list> }

let checkKind (cellWidth: int) : ForthKind<CheckPorts> =
    let cell = unsignedInt cellWidth

    forthKind $"ForthLayer%d{cellWidth}" cellWidth { data = 15; returns = 15; mailbox = 7; message = 4; outgoing = 128; incoming = 2 } (fun k ->
        { multiply = k.socketFor "multiply" (Fu.multiplierWrapping cell)
          sample = k.socket "sample" [ "index", cell ] ("value", cell)
          report = k.socket "report" [ "key", cell; "value", cell ] ("taken", unsignedInt 1) })

let private mask (cellWidth: int) = cellMask cellWidth

/// Each thread asks for a base, then reports `sample k + k*k` for every
/// `k` from it.
let private sumsSource =
    """
: square ( n -- n ) dup * ;

: main
  9999 sample
  begin dup sample over square + over swap report drop 1+ again ;
"""

let private baseStep = 1000UL
let private sampled (cellWidth: int) (index: uint64) = (index * 7UL + 3UL) &&& mask cellWidth

let private builds =
    let lutMemory (slots: int) =
        { ForthBuild.allBlock slots with
            records = InLutMemory
            dataStack = InLutMemory
            returnStack = InLutMemory
            answers = InLutMemory
            code = InLutMemory
            ring = InLutMemory
            mailboxes = InLutMemory }

    [ "every memory in block", ForthBuild.allBlock 16
      "every memory in LUTs", lutMemory 16
      "four slots, blocks with the ring in LUTs", { ForthBuild.allBlock 4 with ring = InLutMemory } ]

let private describe (manner: Manner) =
    match manner with
    | Prompt -> "prompt units"
    | Stalling seed -> $"stalling units, seed %d{seed}"
    | Slow cycles -> $"units %d{cycles} cycles slow"

let private manners = [ Prompt; Stalling 1; Stalling 2; Stalling 3; Slow 5 ]

let private sums (build: ForthBuild) (threads: int) (manner: Manner) () : string option =
    let cellWidth = 16
    let kind = checkKind cellWidth
    let program = compile kind.kind sumsSource
    let reports = ResizeArray<uint64 * uint64>()
    let bases = ref 0UL
    let wanted = 30 * threads

    let served =
        [ "multiply", (fun (operands: uint64 list) -> (operands[0] * operands[1]) &&& mask cellWidth)
          "sample",
          (fun (operands: uint64 list) ->
              if operands[0] = 9999UL then
                  let handed = bases.Value
                  bases.Value <- handed + baseStep
                  handed
              else
                  sampled cellWidth operands[0])
          "report",
          (fun (operands: uint64 list) ->
              reports.Add(operands[0], operands[1])
              0UL) ]

    let outside = Outside(kind.kind, [], served)
    let run = runLayer build kind program (List.replicate threads 0) outside manner 200000 (fun () -> reports.Count >= wanted)
    let held = min threads build.slots

    match run.divergence with
    | Some difference -> Some difference
    | None when reports.Count < wanted -> Some $"%d{reports.Count} of %d{wanted} reports in %d{run.cycles} cycles"
    | None ->
        let wrong = reports |> Seq.tryFind (fun (key, value) -> value <> ((sampled cellWidth key + key * key) &&& mask cellWidth))
        let perThread = reports |> Seq.groupBy (fun (key, _) -> key / baseStep) |> Seq.map (fun (thread, keys) -> thread, keys |> Seq.map fst |> List.ofSeq) |> List.ofSeq

        let outOfOrder =
            perThread |> List.tryFind (fun (thread, keys) -> keys <> [ for step in 0 .. keys.Length - 1 -> thread * baseStep + uint64 step ])

        match wrong, outOfOrder with
        | Some(key, value), _ -> Some $"key %d{key} was reported as %d{value}"
        | _, Some(thread, keys) -> Some $"thread %d{thread} reported keys %A{keys}"
        | _ when perThread.Length <> held -> Some $"%d{perThread.Length} threads reported; %d{held} hold slots"
        | _ -> None

/// `Programs.operationsSource` with the layer's sockets where the core had
/// streams: every operation and library word, one result a report.
let private operationsOnSockets =
    operationsSource.Replace("answer out", "0 swap report drop").Replace("pair in", "0 sample 1 sample")

let private everyOperation (cellWidth: int) (build: ForthBuild) (manner: Manner) () : string option =
    let kind = checkKind cellWidth
    let program = compile kind.kind operationsOnSockets
    let random = System.Random 11
    let cell () = uint64 (random.NextInt64()) &&& mask cellWidth

    let pairs =
        [ 0UL, 0UL; 1UL, mask cellWidth; mask cellWidth, 1UL; 1UL <<< (cellWidth - 1), 5UL; 7UL, 7UL ]
        @ [ for _ in 1..6 -> cell (), cell () ]

    let expected = pairs |> List.collect (fun (a, b) -> operationsExpected cellWidth a b)
    let reports = ResizeArray<uint64>()
    let position = ref 0

    let served =
        [ "multiply", (fun (operands: uint64 list) -> (operands[0] * operands[1]) &&& mask cellWidth)
          "sample",
          (fun (operands: uint64 list) ->
              let a, b = pairs[position.Value % pairs.Length]

              if operands[0] = 0UL then
                  a
              else
                  position.Value <- position.Value + 1
                  b)
          "report",
          (fun (operands: uint64 list) ->
              reports.Add operands[1]
              0UL) ]

    let run = runLayer build kind program [ 0 ] (Outside(kind.kind, [], served)) manner 400000 (fun () -> reports.Count >= expected.Length)

    match run.divergence with
    | Some difference -> Some difference
    | None when reports.Count < expected.Length -> Some $"%d{reports.Count} of %d{expected.Length} reports in %d{run.cycles} cycles"
    | None ->
        List.zip (List.ofSeq reports |> List.take expected.Length) expected
        |> List.indexed
        |> List.tryFind (fun (_, (got, want)) -> got <> want)
        |> Option.map (fun (index, (got, want)) -> $"report %d{index} is 0x%x{got}; it must be 0x%x{want}")

/// One thread pushes without end; another counts. The first is stopped
/// with the fault up and the second runs on.
let private overrunStops (build: ForthBuild) () : string option =
    let kind = checkKind 16

    let program =
        { instructions = [| Literal 1; Jump 0; Literal 5; Compute { compute Add with dataMove = 0 }; Jump 3 |]
          dataDepth = kind.depths.data
          returnDepth = 1
          words = []
          messageCells = 0 }

    let quiet () = Outside(kind.kind, [], [ for name in [ "multiply"; "sample"; "report" ] -> name, (fun (_: uint64 list) -> 0UL) ])
    let before = runLayer build kind program [ 0; 2 ] (quiet ()) Prompt 400 (fun () -> false)
    let after = runLayer build kind program [ 0; 2 ] (quiet ()) Prompt 800 (fun () -> false)

    match before.divergence |> Option.orElse after.divergence with
    | Some difference -> Some difference
    | None when not after.faulted -> Some "the fault is not up"
    | None when after.completed - before.completed < 100 -> Some $"%d{after.completed - before.completed} instructions in 400 cycles after the fault; the other thread should run on"
    | None -> None

let private refusesDeep () : string option =
    let kind = forthKind "ForthShallow" 16 { data = 2; returns = 2; mailbox = 1; message = 1; outgoing = 2; incoming = 2 } (fun k -> k.socket "multiply" [ "a", unsignedInt 16; "b", unsignedInt 16 ] ("product", unsignedInt 16))
    let program = compile kind.kind ": main 1 2 3 4 + + + drop begin again ;"

    try
        forthCore (ForthBuild.allBlock 4) kind program |> ignore
        Some "it built"
    with Failure message ->
        if message.Contains "data stack reaches" then None else Some $"refused for another reason: {message}"

let private emitsFor (target: Target) (build: ForthBuild) () : string option =
    let kind = checkKind 16
    let design = (forthCore build kind (compile kind.kind sumsSource)).def

    match checkWidths design with
    | [] ->
        emitDesignFor target design |> ignore
        None
    | problems -> Some(String.concat "; " problems)

let private depths = { data = 15; returns = 15; mailbox = 7; message = 4; outgoing = 128; incoming = 2 }

/// One of the check programs — streams, a window, a socket, as it
/// declares — on the layer, one thread, against what must come out.
let private computes (case: Case) (build: ForthBuild) (manner: Manner) () : string option =
    let kind = forthKindOf case.kind depths
    let program = compile case.kind case.source
    let outside = Outside(case.kind, case.feeds, case.served)
    let finished () = (outside.Delivered case.output).Length >= case.expected.Length
    let run = runLayer build kind program [ 0 ] outside manner 2_000_000 finished
    run.divergence |> Option.orElse (firstDifference case.expected (outside.Delivered case.output))

/// Threads sharing one stream in and one three-field stream out: every
/// beat out must be whole, its three fields from one pair.
let private triplesKind =
    { name = "ForthTriples"
      cellWidth = 16
      ports =
        [ StreamIn("pair", [ "a", unsignedInt 16; "b", unsignedInt 16 ])
          StreamOut("triple", [ "both", unsignedInt 16; "either", unsignedInt 16; "sum", unsignedInt 16 ]) ] }

let private triplesSource =
    """
: main
  begin pair in 2dup + >r 2dup xor >r and r> r> triple out again ;
"""

let private triples (build: ForthBuild) (threads: int) (manner: Manner) () : string option =
    let generator = System.Random 23
    let pairs = [ for _ in 1 .. 20 * threads -> [ uint64 (generator.Next 65536); uint64 (generator.Next 65536) ] ]
    let kind = forthKindOf triplesKind depths
    let program = compile triplesKind triplesSource
    let outside = Outside(triplesKind, [ "pair", pairs ], [])
    let finished () = (outside.Delivered "triple").Length >= pairs.Length
    let run = runLayer build kind program (List.replicate threads 0) outside manner 400000 finished
    let wanted = [ for pair in pairs -> [ pair[0] &&& pair[1]; pair[0] ^^^ pair[1]; (pair[0] + pair[1]) &&& 0xFFFFUL ] ] |> List.sort
    let got = outside.Delivered "triple" |> List.sort

    match run.divergence with
    | Some difference -> Some difference
    | None when got.Length < wanted.Length -> Some $"%d{got.Length} of %d{wanted.Length} beats came out in %d{run.cycles} cycles"
    | None when got <> wanted ->
        let stray = got |> List.find (fun beat -> not (List.contains beat wanted))
        Some $"a beat no pair makes came out: %A{stray}"
    | None -> None

/// What the message checks reach: a stream of single cells and a stream
/// of pairs.
let private messageKind =
    { name = "ForthMessages"
      cellWidth = 16
      ports =
        [ StreamOut("answer", [ "cell", unsignedInt 16 ])
          StreamOut("echo", [ "first", unsignedInt 16; "second", unsignedInt 16 ]) ] }

/// Whether `reached` has held for 300 askings: long enough for a thread
/// that has said its last to end.
let private settled (reached: unit -> bool) =
    let since = ref 0

    fun () ->
        if reached () then since.Value <- since.Value + 1
        since.Value > 300

let private messageRun (build: ForthBuild) (source: string) (manner: Manner) (outside: Outside) (reached: unit -> bool) =
    let kind = forthKindOf messageKind depths
    runLayer build kind (compile messageKind source) [ 0 ] outside manner 400000 (settled reached)

let private verdict (run: LayerRun) (problems: string option list) =
    run.divergence |> Option.orElse (if run.faulted then Some "the fault is up" else None) |> Option.orElse (List.tryPick id problems)

let private spawnsSource =
    """
: worker ( a b -- ) + answer out ;

: main
  0 begin dup 40 < while
    with dup dup this-core spawn worker
    1+
  repeat drop ;
"""

/// Forty threads through the slots there are, each handed two cells and
/// ending when it has answered: slots are reused, and nothing is left.
let private spawns (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = messageRun build spawnsSource manner outside (fun () -> (outside.Delivered "answer").Length >= 40)
    let got = outside.Delivered "answer" |> List.map List.head |> List.sort

    verdict
        run
        [ if got <> [ for index in 0UL .. 39UL -> 2UL * index ] then Some $"the answers are %A{got}" else None
          if run.ended <> 41 then Some $"%d{run.ended} threads ended; 41 ran" else None
          if run.alive <> 0 then Some $"%d{run.alive} threads are left" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private repliesSource =
    """
: child ( parent n -- )
  swap >r
  with dup dup 2* r> send
  drop ;

: main
  with self 1 this-core spawn child
  with self 2 this-core spawn child
  with self 3 this-core spawn child
  3 begin dup while receive ( n twice ) echo out 1- repeat drop ;
"""

/// Children told their parent's name answer it with two cells each: the
/// cells arrive as written and no message is split by another.
let private replies (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = messageRun build repliesSource manner outside (fun () -> (outside.Delivered "echo").Length >= 3)
    let got = outside.Delivered "echo" |> List.sort

    verdict
        run
        [ if got <> [ [ 1UL; 2UL ]; [ 2UL; 4UL ]; [ 3UL; 6UL ] ] then Some $"the echoes are %A{got}" else None
          if run.alive <> 0 then Some $"%d{run.alive} threads are left" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private staleSource =
    """
: child ( parent -- ) >r with self r> send ;
: sitter ( -- ) receive drop ;

: main
  with self this-core spawn child
  receive
  200 begin 1- dup 0= until drop
  with this-core spawn sitter
  200 begin 1- dup 0= until drop
  with 7 over send
  answer out ;
"""

/// A name outlives its thread, and another thread has its slot: the
/// message to the name is dropped and undelivered goes up, the new
/// thread is not handed it, and the sender goes on.
let private stale (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = messageRun build staleSource manner outside (fun () -> (outside.Delivered "answer").Length >= 1)

    verdict
        run
        [ if not run.undelivered then Some "undelivered is not up" else None
          if run.alive <> 1 then Some $"%d{run.alive} threads are left; the one waiting for a message should be" else None ]

/// A message to another node leaves through the port, cells in the order
/// written, the last marked.
let private leaves (build: ForthBuild) (manner: Manner) () : string option =
    let other = nameCell (build.names 16) { node = benchNode + 1; creator = false; slot = 3; generation = 2 }

    let source =
        $"""
%d{other} constant other
: main with 5 6 7 other send  with 8 other send  1 answer out ;
"""

    let outside = Outside(messageKind, [], [])
    let run = messageRun build source manner outside (fun () -> (outside.Delivered "answer").Length >= 1)
    let wanted = [ [ other; 5UL; 6UL; 7UL ]; [ other; 8UL ] ]

    verdict
        run
        [ if outside.Delivered messagesOut <> wanted then Some $"what left is %A{outside.Delivered messagesOut}" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private fillsSource =
    """
: slow ( parent -- )
  >r with self r> send
  300 begin 1- dup 0= until drop
  20 begin dup while receive answer out 1- repeat drop ;

: main
  with self this-core spawn slow
  receive
  0 begin dup 20 < while with 2dup swap send 1+ repeat 2drop ;
"""

/// Twenty messages for a thread that is slow to receive, through a
/// mailbox that holds seven: the sender waits, nothing is lost, and
/// they arrive in the order sent.
let private fills (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = messageRun build fillsSource manner outside (fun () -> (outside.Delivered "answer").Length >= 20)
    let got = outside.Delivered "answer" |> List.map List.head

    verdict
        run
        [ if got <> [ 0UL .. 19UL ] then Some $"the answers are %A{got}" else None
          if run.alive <> 0 then Some $"%d{run.alive} threads are left" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private arrivesSource =
    """
: main receive ( a b ) echo out  receive answer out ;
"""

/// Messages from outside the core reach a thread's mailbox, and one for
/// a node that is not this one is dropped.
let private arrives (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let main = nameCell (build.names 16) { node = benchNode; creator = false; slot = 0; generation = 0 }
    outside.Send(main, [ 8UL; 9UL ])
    outside.Send(nameCell (build.names 16) { node = benchNode + 1; creator = false; slot = 0; generation = 0 }, [ 1UL ])
    outside.Send(main, [ 4UL ])
    let run = messageRun build arrivesSource manner outside (fun () -> (outside.Delivered "answer").Length >= 1)
    let echoed = outside.Delivered "echo"
    let answered = outside.Delivered "answer"

    verdict
        run
        [ if echoed <> [ [ 8UL; 9UL ] ] then Some $"the echo is %A{echoed}" else None
          if answered <> [ [ 4UL ] ] then Some $"the answer is %A{answered}" else None
          if not run.undelivered then Some "undelivered is not up for the message to another node" else None ]

let private refusedOn (target: Target) (build: ForthBuild) (phrase: string) () : string option =
    let case = List.head cases
    let design = (forthCore build (forthKindOf case.kind depths) (compile case.kind case.source)).def

    try
        emitDesignFor target design |> ignore
        Some "it emitted"
    with Failure message ->
        if message.Contains phrase then None else Some $"refused for another reason: {message}"

/// The checks' core with its multiply served in place and its other two
/// sockets passed up: what a synthesis run is given, to set beside the
/// throwaway's figures.
let measured (build: ForthBuild) =
    let cell = unsignedInt 16
    let kind = checkKind 16
    let program = compile kind.kind sumsSource

    defModule
        "ForthLayerMeasured"
        (fun p ->
            (streamInputPortsAs p "arriving" (messageLayout 16),
             streamOutputPortsAs p "leaving" (messageLayout 16),
             p.inPort "node" build.nodeBits,
             p.outPort "fault" 1,
             p.outPort "undelivered" 1,
             socketPorts p "sample" (layoutOfList [ "index", cell ]) (layoutOfList [ "value", cell ]),
             socketPorts p "report" (layoutOfList [ "key", cell; "value", cell ]) (layoutOfList [ "taken", unsignedInt 1 ])))
        (fun (arriving, leaving, node, fault, undelivered, sample, report) ->
            let core = forthCore build kind program |> instanceNamed "core"
            streamSource arriving |> streamToInputPorts core.messages.arriving
            streamOfOutputPorts core.messages.leaving |> streamSink leaving
            node ==> core.messages.node
            core.fault ==> fault
            core.undelivered ==> undelivered
            serveSocket core.ports.multiply (Fu.inPlace (Fu.multiplierWrapping cell))
            serveSocket core.ports.sample (socketOf sample)
            serveSocket core.ports.report (socketOf report))

let private measuredEmits () : string option =
    let design = (measured (ForthBuild.allBlock 16)).def

    match checkWidths design with
    | [] ->
        emitDesign design |> ignore
        None
    | problems -> Some(String.concat "; " problems)

/// The sum-of-squares kind as an application writes it: a record of
/// ports, the multiply at its unit's pins.
type SquaresPorts =
    { sample: StreamInputPorts<Expr list>
      multiply: SocketPorts<Expr * Expr, Expr>
      data: ForthWindow
      sum: StreamOutputPorts<Expr list> }

let private squaresTyped =
    forthKind "ForthSquaresTyped" 32 depths (fun k ->
        { sample = k.streamIn "sample" [ "value", signedInt 12 ]
          multiply = k.socketFor "multiply" (Fu.multiplierWrapping (signedInt 32))
          data = k.window dataWindow 4 (unsignedInt 32) ReadWrite
          sum = k.streamOut "sum" [ "total", unsignedInt 32; "count", unsignedInt 16 ] })

/// A core in a parent that serves everything it reaches: the multiply in
/// place, the variables from a memory of the parent's own.
let squaresInParent (build: ForthBuild) =
    let program = compile squaresTyped.kind squaresSource
    let sample = layoutOfList [ "value", signedInt 12 ]
    let sum = layoutOfList [ "total", unsignedInt 32; "count", unsignedInt 16 ]

    defModule
        "ForthSquaresInParent"
        (fun p ->
            (streamInputPortsAs p "start" (messageLayout 32),
             streamInputPortsAs p "sample" sample,
             streamOutputPortsAs p "sum" sum,
             p.outPort "fault" 1))
        (fun (start, samples, sums, fault) ->
            let core = forthCore build squaresTyped program |> instanceNamed "squares"
            streamSource start |> streamToInputPorts core.messages.arriving
            lit 1UL 1 ==> (streamOfOutputPorts core.messages.leaving).ready
            lit 0UL build.nodeBits ==> core.messages.node
            streamSource samples |> streamToInputPorts core.ports.sample
            streamOfOutputPorts core.ports.sum |> streamSink sums
            core.fault ==> fault
            serveSocket core.ports.multiply (Fu.inPlace (Fu.multiplierWrapping (signedInt 32)))
            let variables = distributedMem "squares_variables" 2 32
            serveWindow core.ports.data (lutReadWindow variables) (memWriteWindow variables))

/// Where the farm's threads send: two other cores to start threads on,
/// and whoever is to be told the answer.
type FarmPorts =
    { left: Input
      right: Input
      host: Input }

let private farmKind =
    forthKind "ForthFarm" 16 depths (fun k ->
        { left = k.destination "left"
          right = k.destination "right"
          host = k.destination "host" })

let private farmSource =
    """
: worker ( parent n -- ) swap >r  dup 2* +  with dup r> send  drop ;

: main
  with self 5 left spawn worker
  with self 7 right spawn worker
  with self 9 this-core spawn worker
  receive receive receive + +
  with dup host send  drop ;
"""

/// A node that is nothing but its ports, for whatever is outside the
/// fabric to send and receive through.
let farmTap (nodeBits: int) =
    defModule
        "ForthFarmTap"
        (fun p ->
            (messagePorts p "network" 16 nodeBits,
             streamInputPortsAs p "send" (messageLayout 16),
             streamOutputPortsAs p "receive" (messageLayout 16),
             p.outPort "address" 16))
        (fun (network, send, receive, address) ->
            streamSource send |> streamSink network.leaving
            streamSource network.arriving |> streamSink receive
            messageAddress 16 network.node (lit 0UL (16 - nodeBits)) ==> address)

/// Three cores of one kind and a tap on a grid of routers, each core's
/// destinations wired to the others' addresses: a thread on the first
/// starts one on each, and they answer it by message.
let farmInParent (build: ForthBuild) =
    let program = compile farmKind.kind farmSource

    defModule
        "ForthFarmInParent"
        (fun p ->
            (streamInputPortsAs p "send" (messageLayout 16),
             streamOutputPortsAs p "receive" (messageLayout 16),
             p.outPort "fault" 1,
             p.outPort "undelivered" 1))
        (fun (send, receive, fault, undelivered) ->
            let network, tapSend, tapReceive, host = farmTap build.nodeBits |> instanceNamed "tap"
            streamSource send |> streamToInputPorts tapSend
            streamOfOutputPorts tapReceive |> streamSink receive
            let cores = [ for name in [ "first"; "second"; "third" ] -> forthCore build farmKind program |> instanceNamed name ]

            for at, core in List.indexed cores do
                cores[(at + 1) % 3].address ==> core.ports.left
                cores[(at + 2) % 3].address ==> core.ports.right
                host ==> core.ports.host

            let grid = messageGrid "grid" 2 1 (network :: [ for core in cores -> core.messages ])
            (cores |> List.map (fun core -> core.fault) |> List.reduce (|||)) ==> fault
            (cores |> List.fold (fun any core -> any ||| core.undelivered) grid.undelivered) ==> undelivered)

let private farmAnswers (build: ForthBuild) (stalls: bool) () : string option =
    let sim = Sim((farmInParent build).def, checkAsserts = true)
    sim.Reset()
    let random = System.Random 5
    let first = nameCell (build.names 16) { node = 1; creator = true; slot = 0; generation = 0 }
    let mutable toSend = [ first, 0UL; 0UL, 1UL ]
    let mutable got: (uint64 * uint64) list = []
    let mutable cycles = 0

    while got.Length < 2 && cycles < 20000 do
        let ready = not stalls || random.Next 3 <> 0
        sim.Poke("receive_ready", (if ready then 1UL else 0UL))
        sim.Poke("send_valid", (if toSend.IsEmpty then 0UL else 1UL))

        match toSend with
        | (cell, last) :: _ ->
            sim.Poke("send_cell", cell)
            sim.Poke("send_last", last)
        | [] -> ()

        if not toSend.IsEmpty && sim.Peek "send_ready" = 1UL then toSend <- toSend.Tail
        if ready && sim.Peek "receive_valid" = 1UL then got <- got @ [ sim.Peek "receive_cell", sim.Peek "receive_last" ]
        sim.Tick()
        cycles <- cycles + 1

    if sim.ViolationCount > 0 then Some $"the design's own claims failed: %A{sim.Violations}"
    elif got <> [ 0UL, 0UL; 63UL, 1UL ] then Some $"the tap received %A{got} in %d{cycles} cycles"
    elif sim.Peek "fault" = 1UL then Some "the fault is up"
    elif sim.Peek "undelivered" = 1UL then Some "undelivered is up"
    else None

let private farmIsOneModule () : string option =
    let verilog = emitDesign (farmInParent (ForthBuild.allBlock 16)).def
    let copies = System.Text.RegularExpressions.Regex.Matches(verilog, @"^module ForthFarm\b", System.Text.RegularExpressions.RegexOptions.Multiline).Count
    if copies = 1 then None else Some $"the three cores are %d{copies} modules in the Verilog"

/// Plain hardware on the network: it is sent a name to answer and two
/// numbers, and answers that name with their product.
let multiplyNode (nodeBits: int) =
    defModule
        "ForthMultiplyNode"
        (fun p -> (messagePorts p "network" 16 nodeBits, p.outPort "address" 16))
        (fun (network, address) ->
            messageAddress 16 network.node (lit 0UL (16 - nodeBits)) ==> address
            let arriving = streamSource network.arriving
            let at = reg "at" 2
            let answering = regBit "answering"
            let second = regBit "second"
            let replyTo = reg "reply_to" 16
            let a = reg "a" 16
            let b = reg "b" 16
            bnot answering ==> arriving.ready
            let takes = wireBit "takes"
            (arriving.valid &&& bnot answering) ==> takes

            If takes (fun () ->
                (at + 1UL) ==> at
                If (eq at 1UL) (fun () -> arriving.payload[0] ==> replyTo)
                If (eq at 2UL) (fun () -> arriving.payload[0] ==> a)
                If (eq at 3UL) (fun () -> arriving.payload[0] ==> b)

                If arriving.payload[1] (fun () ->
                    0UL ==> at
                    1UL ==> answering
                    0UL ==> second))

            let product = wire "product" 32
            mul a b ==> product
            let cell = wire "answer_cell" 16
            mux second (slice 15 0 product) replyTo ==> cell
            streamDrive network.leaving answering [ cell; second ]

            If (answering &&& network.leaving.ready) (fun () ->
                1UL ==> second
                If second (fun () -> 0UL ==> answering)))

/// Where the placed program's threads send: a placing unit to start
/// threads through, a multiplier, and whoever is to be told the answer.
type PlacedPorts =
    { workers: Input
      multiplier: Input
      host: Input }

let private placedKind =
    forthKind "ForthPlaced" 16 depths (fun k ->
        { workers = k.destination "workers"
          multiplier = k.destination "multiplier"
          host = k.destination "host" })

let private placedSource =
    """
: worker ( parent n -- )
  swap >r
  with self over 3 multiplier send
  receive nip
  with dup r> send  drop ;

: main
  with self 5 workers spawn worker
  with self 7 workers spawn worker
  with self 9 workers spawn worker
  with self 11 workers spawn worker
  receive receive receive receive + + +
  with dup host send  drop ;
"""

let private placedCores = 3

/// A tap, a placing unit, a multiplier and three cores on a grid. The
/// first core's thread starts four through the placing unit, each asks
/// the multiplier and answers its parent, and the sum reaches the tap.
let placedInParent (build: ForthBuild) =
    let build = { build with reports = 8 }
    let program = compile placedKind.kind placedSource
    let aliveBits = bitsToHold (2 * build.slots + 1)

    defModule
        "ForthPlacedInParent"
        (fun p ->
            (streamInputPortsAs p "send" (messageLayout 16),
             streamOutputPortsAs p "receive" (messageLayout 16),
             [ for core in 0 .. placedCores - 1 -> p.outPort $"alive_%d{core}" aliveBits ],
             p.outPort "fault" 1,
             p.outPort "undelivered" 1))
        (fun (send, receive, alive, fault, undelivered) ->
            let network, tapSend, tapReceive, host = farmTap build.nodeBits |> instanceNamed "tap"
            streamSource send |> streamToInputPorts tapSend
            streamOfOutputPorts tapReceive |> streamSink receive
            let placing = Placer.placer 16 build.nodeBits placedCores build.slots |> instanceNamed "placing"
            let multiplying, multiplier = multiplyNode build.nodeBits |> instanceNamed "multiplying"
            let cores = [ for at in 0 .. placedCores - 1 -> forthCore build placedKind program |> instanceNamed $"core_%d{at}" ]

            for core, wired in List.zip cores placing.cores do
                core.address ==> wired
                placing.address ==> core.ports.workers
                multiplier ==> core.ports.multiplier
                host ==> core.ports.host
                core.reports |> Option.iter (fun reports -> placing.reports ==> reports)

            for count, out in List.zip placing.alive alive do
                count ==> out

            let grid = messageGrid "grid" 2 2 (network :: placing.messages :: multiplying :: [ for core in cores -> core.messages ])
            (cores |> List.map (fun core -> core.fault) |> List.reduce (|||)) ==> fault
            (cores |> List.fold (fun any core -> any ||| core.undelivered) grid.undelivered) ==> undelivered)

let private placedAnswers (build: ForthBuild) (stalls: bool) () : string option =
    let sim = Sim((placedInParent build).def, checkAsserts = true)
    sim.Reset()
    let random = System.Random 9
    let first = nameCell (build.names 16) { node = 3; creator = true; slot = 0; generation = 0 }
    let mutable toSend = [ first, 0UL; 0UL, 1UL ]
    let mutable got: (uint64 * uint64) list = []
    let mutable cycles = 0
    let most = Array.zeroCreate placedCores
    let alive () = [ for core in 0 .. placedCores - 1 -> int (sim.Peek $"alive_%d{core}") ]
    let mutable settle = 0

    while settle < 400 && cycles < 40000 do
        let ready = not stalls || random.Next 3 <> 0
        sim.Poke("receive_ready", (if ready then 1UL else 0UL))
        sim.Poke("send_valid", (if toSend.IsEmpty then 0UL else 1UL))

        match toSend with
        | (cell, last) :: _ ->
            sim.Poke("send_cell", cell)
            sim.Poke("send_last", last)
        | [] -> ()

        if not toSend.IsEmpty && sim.Peek "send_ready" = 1UL then toSend <- toSend.Tail
        if ready && sim.Peek "receive_valid" = 1UL then got <- got @ [ sim.Peek "receive_cell", sim.Peek "receive_last" ]

        for core, count in List.indexed (alive ()) do
            most[core] <- max most[core] count

        if got.Length >= 2 then settle <- settle + 1
        sim.Tick()
        cycles <- cycles + 1

    if sim.ViolationCount > 0 then Some $"the design's own claims failed: %A{sim.Violations}"
    elif got <> [ 0UL, 0UL; 96UL, 1UL ] then Some $"the tap received %A{got} in %d{cycles} cycles"
    elif sim.Peek "fault" = 1UL then Some "the fault is up"
    elif sim.Peek "undelivered" = 1UL then Some "undelivered is up"
    elif alive () <> List.replicate placedCores 0 then Some $"every thread has ended and the placing unit counts %A{alive ()} alive"
    elif Array.exists ((=) 0) most then Some $"a core was given no thread: the most alive on each was %A{most}"
    elif Array.max most > 3 then Some $"the threads were not spread: the most alive on each core was %A{most}"
    else None

let private parentComputes (build: ForthBuild) (stallEvery: int) () : string option =
    let sim = Sim((squaresInParent build).def, checkAsserts = true)
    sim.Reset()
    let rec taken (cycles: int) =
        if sim.Peek "start_ready" = 1UL then
            sim.Tick()
            true
        elif cycles = 0 then
            false
        else
            sim.Tick()
            taken (cycles - 1)

    let beat (cell: uint64) (last: uint64) =
        sim.Poke("start_cell", cell)
        sim.Poke("start_last", last)
        sim.Poke("start_valid", 1UL)
        taken 20

    let creator = nameCell (build.names 32) { node = 0; creator = true; slot = 0; generation = 0 }

    if not (beat creator 0UL && beat 0UL 1UL) then
        Some "the start was never taken"
    else
        sim.Poke("start_valid", 0UL)
        let sample = layoutOfList [ "value", signedInt 12 ]
        let sum = layoutOfList [ "total", unsignedInt 32; "count", unsignedInt 16 ]

        let got =
            squaresSamples
            |> streamThroughWith sim (streamPins "sample" sample) (streamPins "sum" sum) stallEvery 2000
            |> List.ofSeq

        firstDifference squaresExpected got

let private lutMemory (slots: int) =
    { ForthBuild.allBlock slots with
        records = InLutMemory
        dataStack = InLutMemory
        returnStack = InLutMemory
        answers = InLutMemory
        code = InLutMemory
        ring = InLutMemory
        mailboxes = InLutMemory }

/// Every check program's core, every memory in block.
let designs () =
    [ for case in cases -> case.kind.name, (forthCore (ForthBuild.allBlock 16) (forthKindOf case.kind depths) (compile case.kind case.source)).def ]

let checks: (string * (unit -> string option)) list =
    [ yield "layer: a program deeper than the kind's stated stacks is refused", refusesDeep
      yield "layer: every memory in block emits for iCE40", emitsFor Target.Ice40 (ForthBuild.allBlock 16)
      yield "layer: refused: memories in LUTs on iCE40", refusedOn Target.Ice40 (lutMemory 16) "iCE40"
      yield "layer: a core in a parent, its multiply served in place, emits", measuredEmits

      for label, build in [ "every memory in block", ForthBuild.allBlock 4; "every memory in LUTs", lutMemory 4 ] do
          for stallEvery in [ 0; 3 ] do
              yield
                  $"sum of squares: a core in a parent that serves its multiply in place and its variables from a memory ({label}, stall every %d{stallEvery})",
                  parentComputes build stallEvery

      yield "layer: three cores of one kind on a grid are one module", farmIsOneModule

      for label, build in [ "every memory in block", ForthBuild.allBlock 4; "every memory in LUTs", lutMemory 4 ] do
          for stalls in [ false; true ] do
              let manner = if stalls then "the outside stalling" else "the outside prompt"

              yield
                  $"layer: threads started on two other cores through a grid answer their parent by message ({label}, {manner})",
                  farmAnswers build stalls

      for label, build in [ "every memory in block", ForthBuild.allBlock 4; "every memory in LUTs", lutMemory 4 ] do
          for stalls in [ false; true ] do
              let manner = if stalls then "the outside stalling" else "the outside prompt"

              yield
                  $"layer: a placing unit spreads threads over three cores from their reports, and a hardware node answers them ({label}, {manner})",
                  placedAnswers build stalls

      for label, build in builds do
          yield $"layer: emits ({label})", emitsFor Target.Xilinx build
          yield $"layer: a thread that overruns is stopped, the fault raised, the rest run on ({label})", overrunStops build

          for manner in manners do
              for threads in [ 1; 3; build.slots; build.slots + 2 ] do
                  yield $"layer: %d{threads} threads report their sums, twin beside every instruction ({label}, {describe manner})", sums build threads manner

          for manner in [ Prompt; Stalling 1; Slow 5 ] do
              for cellWidth in [ 16; 32 ] do
                  yield
                      $"layer: every operation at %d{cellWidth} bits, twin beside every instruction ({label}, {describe manner})",
                      everyOperation cellWidth build manner

          for case in cases do
              for manner in [ Prompt; Stalling 1; Stalling 2; Stalling 3 ] do
                  yield $"{case.label}: layer beside twin, every instruction ({label}, {describe manner})", computes case build manner

          for manner in manners do
              yield $"layer: forty threads through the slots, each handed two cells and ending ({label}, {describe manner})", spawns build manner
              yield $"layer: children answer their parent with two cells, whole and in order ({label}, {describe manner})", replies build manner
              yield $"layer: a message to a thread that has ended is dropped and shown ({label}, {describe manner})", stale build manner
              yield $"layer: a message to another node leaves by the port ({label}, {describe manner})", leaves build manner
              yield $"layer: messages from outside reach a mailbox ({label}, {describe manner})", arrives build manner
              yield $"layer: a full mailbox makes its sender wait and loses nothing ({label}, {describe manner})", fills build manner

          for manner in manners do
              for threads in [ 1; 2; build.slots ] do
                  yield
                      $"layer: %d{threads} threads share a stream in and a three-field stream out, every beat whole ({label}, {describe manner})",
                      triples build threads manner ]

/// Instructions and busy-socket turns a cycle, by threads and by how slow
/// the units are.
let report () =
    let cellWidth = 16
    let kind = checkKind cellWidth
    let program = compile kind.kind sumsSource
    printfn $"  layer, the sums program: %d{program.instructions.Length} instructions, data stack %d{program.dataDepth}, return stack %d{program.returnDepth}"

    for manner in [ Prompt; Slow 8 ] do
        for threads in [ 1; 2; 3; 4; 8; 16 ] do
            let bases = ref 0UL

            let served =
                [ "multiply", (fun (operands: uint64 list) -> (operands[0] * operands[1]) &&& mask cellWidth)
                  "sample",
                  (fun (operands: uint64 list) ->
                      if operands[0] = 9999UL then
                          bases.Value <- bases.Value + baseStep
                          bases.Value
                      else
                          sampled cellWidth operands[0])
                  "report", (fun (_: uint64 list) -> 0UL) ]

            let run = runLayer (ForthBuild.allBlock 16) kind program (List.replicate threads 0) (Outside(kind.kind, [], served)) manner 6000 (fun () -> false)

            printfn
                $"    %2d{threads} threads, {describe manner}: %.3f{float run.completed / float run.cycles} instructions and %.3f{float run.retried / float run.cycles} busy turns a cycle"
