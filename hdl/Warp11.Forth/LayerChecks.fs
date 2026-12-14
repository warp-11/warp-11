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
          messageCells = 0
          recursive = false
          kernels = []
          handlers = []
          defaultHandler = None
          owned = [] }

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

/// Threads sharing one stream in and one memory that takes runs: every
/// run that comes out is whole, a place and two words from one pair in a
/// memory whose runs may be three.
let private runsKind =
    { name = "ForthRuns"
      cellWidth = 16
      ports =
        [ StreamIn("pair", [ "a", unsignedInt 16; "b", unsignedInt 16 ])
          Runs("area", 64, unsignedInt 16, 3) ] }

let private runsSource =
    """
: main
  begin pair in with over over dup 1 + area store 2drop again ;
"""

let private runs (build: ForthBuild) (threads: int) (manner: Manner) () : string option =
    let generator = System.Random 29
    let pairs = [ for _ in 1 .. 20 * threads -> [ uint64 (generator.Next 65536); uint64 (generator.Next 65536) ] ]
    let kind = forthKindOf runsKind depths
    let program = compile runsKind runsSource
    let outside = Outside(runsKind, [ "pair", pairs ], [])
    let finished () = (outside.Delivered "area").Length >= pairs.Length
    let run = runLayer build kind program (List.replicate threads 0) outside manner 400000 finished
    let place (cell: uint64) = cell &&& ((1UL <<< indexWidthOf 64) - 1UL)
    let wanted = [ for pair in pairs -> [ place pair[0]; 2UL; pair[1]; (pair[1] + 1UL) &&& 0xFFFFUL; 0UL ] ] |> List.sort
    let got = outside.Delivered "area" |> List.sort

    match run.divergence with
    | Some difference -> Some difference
    | None when got.Length < wanted.Length -> Some $"%d{got.Length} of %d{wanted.Length} runs came out in %d{run.cycles} cycles"
    | None when got <> wanted ->
        let stray = got |> List.find (fun beat -> not (List.contains beat wanted))
        Some $"a run no pair makes came out: %A{stray}"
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
          if run.alive <> 1 then Some $"%d{run.alive} threads are left; the one waiting for a message should be" else None
          if run.mailCellsHeld <> 0 then Some $"%d{run.mailCellsHeld} cells of the dropped message were not given back" else None ]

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

/// A core whose threads share a pool of sixteen cells of messages, any
/// one thread holding up to twelve of them.
let private pooled (build: ForthBuild) (source: string) (manner: Manner) (outside: Outside) (reached: unit -> bool) =
    let kind = forthKindOf messageKind { depths with mailbox = 12 }
    runLayer { build with mailPool = 16 } kind (compile messageKind source) [ 0 ] outside manner 400000 (settled reached)

let private sharesSource =
    """
: slow ( parent -- )
  >r with self r> send
  8000 begin 1- dup 0= until drop
  12 begin dup while receive answer out 1- repeat drop ;

: quick ( parent -- )
  >r with self r> send
  40 begin dup while receive answer out 20 begin 1- dup 0= until drop 1- repeat drop ;

: main
  with self this-core spawn slow
  receive
  0 begin dup 12 < while with 2dup swap send 1+ repeat 2drop
  with self this-core spawn quick
  receive
  100 begin dup 140 < while with 2dup swap send 1+ repeat 2drop ;
"""

/// One thread holds twelve cells of the pool's sixteen and does not
/// receive; forty messages for another thread, itself not quick enough to
/// be waiting for each, pass it through the four cells left, taken and
/// given back; then the twelve arrive in order.
let private shares (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = pooled build sharesSource manner outside (fun () -> (outside.Delivered "answer").Length >= 52)
    let got = outside.Delivered "answer" |> List.map List.head

    verdict
        run
        [ if List.truncate 40 got <> [ 100UL .. 139UL ] then Some $"the first forty answers are %A{List.truncate 40 got}" else None
          if List.skip (min 40 got.Length) got <> [ 0UL .. 11UL ] then Some $"the answers after them are %A{List.skip (min 40 got.Length) got}" else None
          if run.alive <> 0 then Some $"%d{run.alive} threads are left" else None
          if run.mailCellsHeld <> 0 then Some $"%d{run.mailCellsHeld} cells of the pool were not given back" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private emptiesSource =
    """
: slow ( parent wait -- )
  >r >r with self r> send
  r> begin 1- dup 0= until drop
  12 begin dup while receive answer out 1- repeat drop ;

: main
  with self 2000 this-core spawn slow
  receive
  with self 3000 this-core spawn slow
  receive
  0 begin dup 12 < while >r
    with over r@ 100 + swap send
    with dup r@ swap send
  r> 1+ repeat drop 2drop ;
"""

/// Twenty-four cells for two threads that are slow to receive, through a
/// pool of sixteen: the sender waits when the pool is empty, nothing is
/// lost, and each thread has its own in the order sent.
let private empties (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = pooled build emptiesSource manner outside (fun () -> (outside.Delivered "answer").Length >= 24)
    let got = outside.Delivered "answer" |> List.map List.head

    verdict
        run
        [ if List.filter (fun cell -> cell >= 100UL) got <> [ 100UL .. 111UL ] then Some $"the first thread's answers are %A{got}" else None
          if List.filter (fun cell -> cell < 100UL) got <> [ 0UL .. 11UL ] then Some $"the second thread's answers are %A{got}" else None
          if run.alive <> 0 then Some $"%d{run.alive} threads are left" else None
          if run.mailCellsHeld <> 0 then Some $"%d{run.mailCellsHeld} cells of the pool were not given back" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private behindSource =
    """
: main
  12 begin dup while
    receive ( a b c ) >r >r answer out r> answer out r> answer out
    5 begin 1- dup 0= until drop
  1- repeat drop ;
"""

/// Twelve messages of three cells, back to back, for a thread that takes
/// them more slowly than they come: a message is joined to its mailbox
/// while cells of a later one are landing and the thread is receiving,
/// and they come out whole and in order.
let private behind (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let main = nameCell (build.names 16) { node = benchNode; creator = false; slot = 0; generation = 0 }

    for message in 0UL .. 11UL do
        outside.Send(main, [ 3UL * message + 1UL; 3UL * message + 2UL; 3UL * message + 3UL ])

    let run = pooled build behindSource manner outside (fun () -> (outside.Delivered "answer").Length >= 36)
    let got = outside.Delivered "answer" |> List.map List.head

    verdict
        run
        [ if got <> [ 1UL .. 36UL ] then Some $"the answers are %A{got}" else None
          if run.mailCellsHeld <> 0 then Some $"%d{run.mailCellsHeld} cells of the pool were not given back" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private returnsSource =
    """
: deaf ( parent -- )
  >r with self r> send
  300 begin 1- dup 0= until drop ;

: hearing ( parent -- )
  >r with self r> send
  receive answer out ;

: round ( -- )
  with self this-core spawn deaf
  receive
  6 begin dup while with over over swap send 1- repeat 2drop
  600 begin 1- dup 0= until drop ;

: main
  10 begin dup while round 1- repeat drop
  with self this-core spawn hearing
  receive
  with 77 over send drop ;
"""

/// Ten threads in turn are sent six cells each and end without receiving
/// them: sixty cells through a pool of sixteen. A slot made new gives the
/// cells left in its mailbox back, so a message still gets through after.
let private returns (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = pooled build returnsSource manner outside (fun () -> (outside.Delivered "answer").Length >= 1)
    let answered = outside.Delivered "answer"

    verdict
        run
        [ if answered <> [ [ 77UL ] ] then Some $"the answer is %A{answered}" else None
          if run.alive <> 0 then Some $"%d{run.alive} threads are left" else None
          if run.undelivered then Some "a message found no room and was dropped when its thread ended" else None ]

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

/// Every core's first thread starts two workers at once, so the starts
/// reach the placing unit closer together than a report's trip.
let private placedTogetherSource =
    """
: worker ( parent n -- )
  swap >r
  with self over 3 multiplier send
  receive nip
  with dup r> send  drop ;

: main
  with self 5 workers spawn worker
  with self 7 workers spawn worker
  receive receive +
  with dup host send  drop ;
"""

let private placedCores = 3

/// A tap, a placing unit, a multiplier and three cores on a grid. The
/// first core's thread starts four through the placing unit, each asks
/// the multiplier and answers its parent, and the sum reaches the tap.
let placedInParent (build: ForthBuild) (source: string) =
    let build = { build with reports = 8 }
    let program = compile placedKind.kind source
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

let private placedAnswers (build: ForthBuild) (source: string) (started: int) (sum: uint64) (stalls: bool) () : string option =
    let sim = Sim((placedInParent build source).def, checkAsserts = true)
    sim.Reset()
    let random = System.Random 9

    let mutable toSend =
        [ for core in 0 .. started - 1 do
              yield nameCell (build.names 16) { node = 3 + core; creator = true; slot = 0; generation = 0 }, 0UL
              yield 0UL, 1UL ]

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

        if got.Length >= 2 * started then settle <- settle + 1
        sim.Tick()
        cycles <- cycles + 1

    if sim.ViolationCount > 0 then Some $"the design's own claims failed: %A{sim.Violations}"
    elif got <> List.concat (List.replicate started [ 0UL, 0UL; sum, 1UL ]) then Some $"the tap received %A{got} in %d{cycles} cycles"
    elif sim.Peek "fault" = 1UL then Some "the fault is up"
    elif sim.Peek "undelivered" = 1UL then Some "undelivered is up"
    elif alive () <> List.replicate placedCores 0 then Some $"every thread has ended and the placing unit counts %A{alive ()} alive"
    elif Array.exists ((=) 0) most then Some $"a core was given no thread: the most alive on each was %A{most}"
    elif Array.max most > 3 then Some $"the threads were not spread: the most alive on each core was %A{most}"
    else None

let private reportingKind = forthKind "ForthReporting" 16 depths (fun _ -> ())

/// One core whose reports go to a tap, room for four to wait.
let reportingInParent (build: ForthBuild) (source: string) =
    let build = { build with reports = 4 }
    let program = compile reportingKind.kind source

    defModule
        "ForthReportingInParent"
        (fun p -> (streamInputPortsAs p "send" (messageLayout 16), streamOutputPortsAs p "receive" (messageLayout 16)))
        (fun (send, receive) ->
            let network, tapSend, tapReceive, host = farmTap build.nodeBits |> instanceNamed "tap"
            streamSource send |> streamToInputPorts tapSend
            streamOfOutputPorts tapReceive |> streamSink receive
            let core = forthCore build reportingKind program |> instanceNamed "core"
            core.reports |> Option.iter (fun reports -> host ==> reports)
            messageGrid "grid" 2 1 [ network; core.messages ] |> ignore)

/// The reports a core sends while `source` runs, each its code, the
/// name it is about and its detail; the tap takes nothing for the first
/// `deaf` cycles.
let private reportsOf (build: ForthBuild) (source: string) (deaf: int) (cycles: int) : (uint64 * uint64 * uint64) list =
    let sim = Sim((reportingInParent build source).def, checkAsserts = true)
    sim.Reset()
    let mutable toSend = [ nameCell (build.names 16) { node = 1; creator = true; slot = 0; generation = 0 }, 0UL; 0UL, 1UL ]
    let mutable cells: uint64 list = []
    let mutable reports: (uint64 * uint64 * uint64) list = []
    let tracing = System.Environment.GetEnvironmentVariable "FORTH_TRACE" = "1"
    let lines = System.Collections.Generic.Queue<string>()
    let mutable faulted = false

    for cycle in 0 .. cycles - 1 do
        let ready = cycle >= deaf
        sim.Poke("receive_ready", (if ready then 1UL else 0UL))
        sim.Poke("send_valid", (if toSend.IsEmpty then 0UL else 1UL))

        match toSend with
        | (cell, last) :: _ ->
            sim.Poke("send_cell", cell)
            sim.Poke("send_last", last)
        | [] -> ()

        if not toSend.IsEmpty && sim.Peek "send_ready" = 1UL then toSend <- toSend.Tail

        if ready && sim.Peek "receive_valid" = 1UL then
            cells <- cells @ [ sim.Peek "receive_cell" ]

            if sim.Peek "receive_last" = 1UL then
                match cells with
                | [ _; code; about; detail ] -> reports <- reports @ [ code, about, detail ]
                | other -> reports <- reports @ [ 99UL, uint64 other.Length, 0UL ]

                cells <- []

        if tracing && not faulted then
            let show (name: string) = name.Substring 5 + "=" + string (sim.Peek name)
            lines.Enqueue(String.concat " " (List.map show [ "core_valid_3"; "core_slot_3"; "core_pc"; "core_instruction"; "core_completes"; "core_stays"; "core_parks"; "core_retries"; "core_overruns"; "core_send_spills"; "core_pushes"; "core_ends"; "core_data_pointer"; "core_return_pointer"; "core_report_event"; "core_report_pushing" ]))
            if lines.Count > 16 then lines.Dequeue() |> ignore

            if sim.Peek "core_fault_held" = 1UL then
                faulted <- true
                for line in lines do eprintfn "TRACE %d %s" cycle line

        sim.Tick()

    reports

let private troubleSource =
    """
: leaky ( parent -- ) >r with self r> send  begin receive drop again ;

: main
  with self this-core spawn leaky
  receive >r
  with 7 self 1 + send
  20 begin dup while with 1 2 r@ send 1- repeat drop
  r> drop ;
"""

/// A thread handed two cells where it takes one overruns its stack, and
/// a message goes to a name that is one generation old: both are
/// reported, with the thread, where it was, and the name refused.
let private troubleIsReported (build: ForthBuild) () : string option =
    let names = build.names 16
    let name (slot: int) (generation: int) = nameCell names { node = 1; creator = false; slot = slot; generation = generation }
    let reports = reportsOf build troubleSource 0 6000
    let program = compile reportingKind.kind troubleSource
    let has (code: uint64) (about: uint64) = reports |> List.exists (fun (c, a, _) -> c = code && a = about)

    if not (has 1UL (name 0 0)) || not (has 1UL (name 1 0)) then Some $"the two starts are not both reported: %A{reports}"
    elif not (has 4UL (name 0 1)) then Some $"the message to the old name is not reported: %A{reports}"
    else
        match reports |> List.tryFind (fun (code, _, _) -> code = 3UL) with
        | None -> Some $"the fault is not reported: %A{reports}"
        | Some(_, about, _) when about <> name 1 0 -> Some $"the fault is reported about 0x%x{about}, not the thread that overran"
        | Some(_, _, at) when int at >= program.instructions.Length -> Some $"the fault is reported at %d{at}, past the program"
        | Some _ -> None

let private briefSource =
    "\n: brief ( -- ) ;\n: main\n"
    + String.replicate 10 "  with this-core spawn brief\n"
    + ";\n"

/// Eleven threads start and end while nobody takes the reports and four
/// may wait: every start and every end is reported once the tap listens.
let private noReportIsLost (build: ForthBuild) () : string option =
    let reports = reportsOf build briefSource 1500 6000
    let count (code: uint64) = reports |> List.filter (fun (c, _, _) -> c = code) |> List.length

    if count 1UL <> 11 || count 2UL <> 11 then
        Some $"%d{count 1UL} starts and %d{count 2UL} ends are reported; eleven threads ran: %A{reports}"
    elif reports.Length <> 22 then
        Some $"there are %d{reports.Length} reports, some neither a start nor an end: %A{reports}"
    else
        None

let private replKind = forthKind "ForthRepl" 16 depths (fun _ -> ())
let private replSource =
    """
: count ( -- ) 0 begin 1 + again ;
: trap ( -- ) 5 break drop ;
: inner ( n -- n ) 1 + ;
: outer ( -- ) 0 begin inner again ;
: main ;
"""
let private replBuild (build: ForthBuild) = { build with debug = true; codeWords = 256 }

/// A core with the debug port behind a host's registers, wired straight
/// to it: the host is node zero and the core node one.
let replInParent (build: ForthBuild) =
    let build = replBuild build
    let program = compile replKind.kind replSource

    defModuleClocked
        axiClock
        "ForthReplInParent"
        (fun p -> (axiLiteSlavePorts p messageBridgeMap.apertureAddrWidth, p.outPort "fault" 1))
        (fun (slave, fault) ->
            let regs = regMapSlave slave messageBridgeMap
            let core = forthCore build replKind program |> instanceNamed "core"
            core.fault ==> fault
            lit 0UL build.nodeBits ==> core.messages.node
            lit 0UL 1 ==> core.messages.arriving.valid
            lit 0UL 16 ==> (core.messages.arriving.layout.pack core.messages.arriving.payload)[0]
            lit 0UL 1 ==> (core.messages.arriving.layout.pack core.messages.arriving.payload)[1]
            lit 1UL 1 ==> (streamOfOutputPorts core.messages.leaving).ready

            match core.breaking, core.freeze with
            | Some breaking, Some freeze -> breaking ==> freeze
            | _ -> ()

            match core.debug with
            | Some debug ->
                lit 1UL build.nodeBits ==> debug.node
                streamOfOutputPorts debug.leaving |> messageBridge regs messageBridgeRegs 16 |> streamToInputPorts debug.arriving
            | None -> ())

/// Two cores with the debug port, and a host's registers, on a grid of
/// their own: the host is node zero there and the cores one and two. The
/// cores' messages go straight to each other, and a break on either can
/// freeze both.
let replGridInParent (build: ForthBuild) =
    let build = replBuild build
    let program = compile replKind.kind replSource

    defModuleClocked
        axiClock
        "ForthReplGridInParent"
        (fun p -> (axiLiteSlavePorts p messageBridgeMap.apertureAddrWidth, p.outPort "fault" 1))
        (fun (slave, fault) ->
            let regs = regMapSlave slave messageBridgeMap
            let cores = [ for name in [ "first"; "second" ] -> forthCore build replKind program |> instanceNamed name ]
            (cores[0].fault ||| cores[1].fault) ==> fault
            messagePair cores[0].messages cores[1].messages
            let network, tapSend, tapReceive, _ = farmTap build.nodeBits |> instanceNamed "tap"
            streamOfOutputPorts tapReceive |> messageBridge regs messageBridgeRegs 16 |> streamToInputPorts tapSend
            messageGrid "debug" 2 1 (network :: (cores |> List.choose (fun core -> core.debug))) |> ignore
            let breaking = cores |> List.choose (fun core -> core.breaking) |> List.reduce (|||)
            for core in cores do core.freeze |> Option.iter (fun freeze -> breaking ==> freeze))

let private debugAddress (build: ForthBuild) (node: int) = uint64 node <<< (16 - build.nodeBits)

/// A session at `replInParent` in the simulator, and its console.
let replSession (build: ForthBuild) : Sim * Repl.Session * Repl.Console =
    let sim = Sim((replInParent build).def, checkAsserts = true)
    sim.Reset()
    let link = Repl.DebugLink(Repl.MessageLink(Warp11.SimAxi.client sim, messageBridgeRegs))
    let session = Repl.Session(link, replKind.kind, replBuild build, replSource, debugAddress build 1, debugAddress build 0, 0)
    sim, session, Repl.Console(link, [ session ])

/// A session at each core of `replGridInParent`, and the console over both.
let replGridSession (build: ForthBuild) : Sim * Repl.Session list * Repl.Console =
    let sim = Sim((replGridInParent build).def, checkAsserts = true)
    sim.Reset()
    let link = Repl.DebugLink(Repl.MessageLink(Warp11.SimAxi.client sim, messageBridgeRegs))

    let sessions =
        [ for core in 0..1 -> Repl.Session(link, replKind.kind, replBuild build, replSource, debugAddress build (core + 1), debugAddress build 0, core) ]

    sim, sessions, Repl.Console(link, sessions)

/// The REPL design as a board top, its bridge behind the registers the
/// build lays, typed at in the simulator: a line, a definition, and a
/// thread started. The KV260's top, whose host path is quick to simulate.
let private boardAnswers () : string option =
    let on = OnBoard.replOn "kv260"
    let sim = Sim((OnBoard.replTop on).top, checkAsserts = true)
    sim.Reset()
    let console = OnBoard.replConsoleOn (Warp11.SimAxi.client sim) on

    try
        let stack = console.Session.Line "1 2 +"
        let defined = console.Session.Line ": twice ( n -- n ) dup + ;"
        let doubled = console.Session.Line "twice"
        let started = console.Run "/start twice"

        if (stack, defined, doubled) <> ([ 3UL ], [ 3UL ], [ 6UL ]) then Some $"the stacks were %A{stack}, %A{defined} and %A{doubled}"
        elif started <> [ "thread 1" ] then Some $"a start printed %A{started}"
        elif sim.ViolationCount > 0 then Some "the design's own claims failed"
        else None
    with
    | Failure message
    | ForthError message -> Some message

let private boardEmits (name: string) () : string option =
    try
        emitDesign (OnBoard.replTop (OnBoard.replOn name)).top |> ignore
        None
    with Failure message -> Some message

/// Forth typed at a running core: each line compiled on the host,
/// appended to the core's code and run on one thread, whose stack is read
/// back after it.
let private replAnswers (build: ForthBuild) () : string option =
    let sim, session, _ = replSession build

    let typed =
        [ "1 2 +", [ 3UL ]
          "dup +", [ 6UL ]
          ": double ( n -- n ) dup + ;", [ 6UL ]
          "double", [ 12UL ]
          "5 over", [ 12UL; 5UL; 12UL ]
          "+ + double", [ 58UL ]
          "drop", [] ]

    typed
    |> List.tryPick (fun (line, wanted) ->
        try
            let stack = session.Line line
            if stack = wanted then None else Some $"after `{line}` the stack is %A{stack}, not %A{wanted}"
        with
        | Failure message
        | ForthError message -> Some $"`{line}`: {message}")
    |> Option.orElse (
        let sizes = [ for _ in 1..3 -> (session.Line "1 drop" |> ignore; session.CodeSize) ]
        if List.distinct sizes = [ sizes.Head ] then None else Some $"the same line typed three times left the code at %A{sizes} instructions"
    )
    |> Option.orElse (if sim.ViolationCount > 0 then Some "the design's own claims failed" else None)
    |> Option.orElse (if sim.Peek "fault" = 1UL then Some "the fault is up" else None)

/// A thread that counts without end is stopped, stepped an instruction
/// at a time, let go, caught at a breakpoint and continued from it, and
/// held by the freeze when another thread breaks.
let private debugs (build: ForthBuild) () : string option =
    let sim, session, _ = replSession build

    let problem =
        try
            let counting = session.Start "count"
            let literal = session.Address "count" + 1

            let atLiteral () =
                let rec go (tries: int) =
                    let seen = session.Read(0, 0)

                    if seen.pc = literal then seen
                    elif tries = 0 then failwith $"three steps did not bring the thread back to %d{literal}; it is at %d{seen.pc}"
                    else
                        session.Step 0
                        go (tries - 1)

                go 3

            session.Stop 0
            let first = session.Read(0, 0)
            let again = session.Read(0, 0)
            let before = atLiteral ()
            session.Step 0
            session.Step 0
            session.Step 0
            let after = session.Read(0, 0)
            session.Resume 0
            session.Stop 0
            let later = atLiteral ()
            session.Resume 0
            let add = literal + 1
            session.SetBreak add
            let slot, where = session.AwaitBreak()
            let caught = session.Read(0, 2)
            session.Continue 0
            let _ = session.AwaitBreak()
            let next = session.Read(0, 2)
            session.ClearBreak add
            session.Continue 0
            session.Freeze true
            let trap = session.Start "trap"
            let trapped, _ = session.AwaitBreak()
            let frozen = session.Read(0, 0)
            let stillFrozen = session.Read(0, 0)
            session.Unfreeze()

            let moved =
                let rec go (tries: int) = tries > 0 && (session.Read(0, 0) <> frozen || go (tries - 1))
                go 20

            if (counting, trap) <> (0, 1) then Some $"the two threads were started in slots %d{counting} and %d{trap}"
            elif first <> again then Some $"a stopped thread changed between two reads: %A{first} then %A{again}"
            elif after.pc <> literal || after.top <> before.top + 1UL then
                Some $"three steps from pc %d{before.pc} with a count of %d{before.top} left pc %d{after.pc} and %d{after.top}"
            elif later.top <= after.top then Some $"let go and stopped again, the count went from %d{after.top} to %d{later.top}"
            elif (slot, where) <> (0, add) then Some $"the break was reported in slot %d{slot} at %d{where}, not slot 0 at %d{add}"
            elif caught.top <> 1UL then Some $"at the break the top is %d{caught.top}, not the 1 about to be added"
            elif next.dataCell <> caught.dataCell + 1UL then
                Some $"continued to the same break, the count went from %d{caught.dataCell} to %d{next.dataCell}"
            elif trapped <> 1 then Some $"the second thread's break was reported in slot %d{trapped}"
            elif frozen <> stillFrozen then Some $"with the core frozen the counting thread moved: %A{frozen} then %A{stillFrozen}"
            elif not moved then Some "let go, the core did not move"
            else None
        with
        | Failure message
        | ForthError message -> Some message

    problem
    |> Option.orElse (if sim.ViolationCount > 0 then Some "the design's own claims failed" else None)
    |> Option.orElse (if sim.Peek "fault" = 1UL then Some "the fault is up" else None)

/// The debugger's commands as typed at the prompt, by what each prints.
let private consoleAnswers (build: ForthBuild) () : string option =
    let sim, session, console = replSession build

    let problem =
        try
            let expect (line: string) (wanted: string list) =
                let got = console.Run line
                if got <> wanted then failwith $"'{line}' printed %A{got}, not %A{wanted}"

            expect "/break inner" [ "break at inner" ]
            expect "/start outer" [ "thread 0" ]
            expect "/wait" [ "thread 0 stopped at inner" ]
            let returnsTo = session.Address "outer" + 2


            let count =
                match console.Run "/read 0" with
                | [ "thread 0 at inner, waiting"; data; returns ] when returns = $"  return stack: %d{returnsTo}" ->
                    int (data.Replace("  data stack: ", ""))
                | other -> failwith $"'/read 0' at the break printed %A{other}; the return stack should be %d{returnsTo}"

            expect "/continue" []
            expect "/wait" [ "thread 0 stopped at inner" ]
            expect "/read 0" [ "thread 0 at inner, waiting"; $"  data stack: %d{count + 1}"; $"  return stack: %d{returnsTo}" ]
            expect "/clear inner" []
            expect "/continue" []
            if session.Line "2 3 +" <> [ 5UL ] then failwith "a line typed beside a running thread did not leave 5"
            expect "/stop 0" []

            match console.Run "/step 0 2" with
            | [ _; _; _ ] -> ()
            | other -> failwith $"a step printed %A{other}"

            expect "/break inner 1" [ "break at inner+1" ]

            let stopped =
                try
                    session.Line "7 inner" |> ignore
                    "the line ran through the break"
                with ForthError message -> message

            if not (stopped.Contains "thread, 1, stopped at the break at inner+1") then failwith $"a line reaching a break said: {stopped}"
            expect "/clear inner 1" []
            expect "/continue 1" []

            let rec finished (tries: int) =
                match console.Events() with
                | [] when tries > 0 -> finished (tries - 1)
                | events -> events

            match finished 50 with
            | [ "thread 1: the typed line finished" ] -> ()
            | other -> failwith $"the line let go at its break ended with %A{other}"

            if session.Stack() <> [ 5UL; 8UL ] then failwith $"the line's stack is %A{session.Stack()}, not 5 8"
            expect "/start trap" [ "thread 2" ]
            expect "/wait" [ "thread 2 stopped at trap+1" ]
            expect "/continue" []

            match finished 20 with
            | [] -> ()
            | other -> failwith $"a thread continued from a break of the program's own then said %A{other}"

            match console.Run "/threads" with
            | [ first; "thread 1, waiting for a typed line" ] when first.StartsWith "thread 0 at " -> ()
            | other -> failwith $"'/threads' printed %A{other}"

            expect "/read 2" [ "thread 2 is not there: the slot is empty" ]
            expect "/wait" [ "no thread reached a break in five seconds" ]

            if (console.Run "/bogus").Length <> 2 then failwith "an unknown command did not list the commands"
            None
        with
        | Failure message
        | ForthError message -> Some message

    problem
    |> Option.orElse (if sim.ViolationCount > 0 then Some "the design's own claims failed" else None)
    |> Option.orElse (if sim.Peek "fault" = 1UL then Some "the fault is up" else None)

/// Two cores behind one prompt: lines and definitions go to the current
/// core only, a break names its core, and a break on one freezes both.
let private consoleOverCores (build: ForthBuild) () : string option =
    let sim, sessions, console = replGridSession build

    let problem =
        try
            let expect (line: string) (wanted: string list) =
                let got = console.Run line
                if got <> wanted then failwith $"'{line}' printed %A{got}, not %A{wanted}"

            let typed (line: string) (wanted: uint64 list) =
                let got = console.Session.Line line
                if got <> wanted then failwith $"after `{line}` the stack is %A{got}, not %A{wanted}"

            typed "1 2 +" [ 3UL ]
            expect "/core 1" []
            typed ": triple ( n -- n ) dup dup + + ;" []
            typed "4 triple" [ 12UL ]
            expect "/core 0" []

            let refused =
                try
                    console.Session.Line "triple" |> ignore
                    false
                with ForthError _ -> true

            if not refused then failwith "a word defined on core 1 ran on core 0"
            typed "10 +" [ 13UL ]
            expect "/start count" [ "core 0 thread 1" ]
            expect "/freeze on" []
            expect "/core 1" []
            expect "/start trap" [ "core 1 thread 1" ]
            expect "/wait" [ "core 1 thread 1 stopped at trap+1" ]
            let frozen = sessions[0].Read(1, 0)
            let still = sessions[0].Read(1, 0)
            if frozen <> still then failwith $"with core 1 at a break, core 0's thread moved: %A{frozen} then %A{still}"
            expect "/release" []

            let moved =
                let rec go (tries: int) = tries > 0 && (sessions[0].Read(1, 0) <> frozen || go (tries - 1))
                go 20

            if not moved then failwith "let go, core 0 did not move"
            expect "/continue" []
            expect "/core 2" [] |> ignore
            None
        with
        | Failure message -> Some message
        | ForthError message -> if message.Contains "2 cores" then None else Some message

    problem
    |> Option.orElse (if sim.ViolationCount > 0 then Some "the design's own claims failed" else None)
    |> Option.orElse (if sim.Peek "fault" = 1UL then Some "the fault is up" else None)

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

/// What the actor checks reach: four cells an actor owns, a stream of
/// single cells and a stream of pairs.
let private actorsKind =
    { name = "ForthActorsLayer"
      cellWidth = 16
      ports =
        [ OwnCells(4, unsignedInt 16)
          StreamOut("answer", [ "cell", unsignedInt 16 ])
          StreamOut("echo", [ "first", unsignedInt 16; "second", unsignedInt 16 ]) ] }

/// Eight rows of actors, on four slots, on two, and on more slots than
/// rows.
let private actorBuilds =
    [ "eight rows on four slots, every memory in block", { ForthBuild.allBlock 4 with rows = 8 }
      "eight rows on four slots, every memory in LUTs", { lutMemory 4 with rows = 8; ownCells = InLutMemory }
      "eight rows on two slots, blocks with the rings in LUTs", { ForthBuild.allBlock 2 with rows = 8; ring = InLutMemory }
      "eight rows on sixteen slots, every memory in block", { ForthBuild.allBlock 16 with rows = 8 } ]

let private actorNamed (build: ForthBuild) (row: int) = actorCell (build.names 16) { node = benchNode; row = row; generation = 0 }

let private actorRun (build: ForthBuild) (program: ForthProgram) (starts: int list) (manner: Manner) (outside: Outside) (reached: unit -> bool) =
    runLayer build (forthKindOf actorsKind depths) program starts outside manner 400000 (settled reached)

/// The second cells of the pairs an actor echoed, in the order it did.
let private echoedBy (outside: Outside) (name: uint64) =
    outside.Delivered "echo" |> List.filter (fun pair -> pair[0] = name) |> List.map (fun pair -> pair[1])

let private talliesSource =
    """
own total

: add ( n -- )
  total own@ + dup total own!
  self swap echo out ;
handler

: main ( -- ) ;
"""

/// Forty messages, five for each of eight actors and theirs mixed
/// together.
let private sendTallies (outside: Outside) (build: ForthBuild) =
    for step in 1UL .. 5UL do
        for row in 0 .. 7 do
            outside.Send(actorNamed build row, [ step * uint64 (row + 1) ])

/// Whether each actor said its own messages' running sum, in the order
/// they were sent.
let private talliesWrong (outside: Outside) (build: ForthBuild) =
    [ 0 .. 7 ]
    |> List.tryPick (fun row ->
        let wanted = [ for sum in [ 1UL; 3UL; 6UL; 10UL; 15UL ] -> sum * uint64 (row + 1) ]
        let got = echoedBy outside (actorNamed build row)
        if got = wanted then None else Some $"the actor in row %d{row} said %A{got}; its running totals are %A{wanted}")

/// Each actor adds what it is sent to a cell of its own and says the
/// total. The totals an actor says are its own messages' running sum in
/// the order sent, which they are only if its messages are taken in
/// order, one handler at a time, and no other actor's cell is touched.
let private tallies (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(actorsKind, [], [])
    sendTallies outside build
    let run = actorRun build (compile actorsKind talliesSource) [] manner outside (fun () -> (outside.Delivered "echo").Length >= 40)

    verdict
        run
        [ talliesWrong outside build
          if run.handled <> 40 then Some $"%d{run.handled} handlers ran to their end; forty messages were sent" else None
          if run.alive <> 0 then Some $"%d{run.alive} slots are still held" else None
          if run.mailCellsHeld <> 0 then Some $"%d{run.mailCellsHeld} cells of the pool were not given back" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private mixesSource =
    """
own total

: add ( n -- )
  total own@ + dup total own!
  self swap echo out ;
handler

: worker ( a b -- ) + answer out ;

: main ( -- )
  0 begin dup 20 < while
    with dup dup this-core spawn worker
    1+
  repeat drop ;
"""

/// Twenty threads are spawned while forty messages arrive for the
/// actors: threads and handlers are made through the same slots, a
/// message at a time, and neither loses one.
let private mixes (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(actorsKind, [], [])
    sendTallies outside build

    let run =
        actorRun build (compile actorsKind mixesSource) [ 0 ] manner outside (fun () ->
            (outside.Delivered "echo").Length >= 40 && (outside.Delivered "answer").Length >= 20)

    let answered = outside.Delivered "answer" |> List.map List.head |> List.sort

    verdict
        run
        [ talliesWrong outside build
          if answered <> [ for index in 0UL .. 19UL -> 2UL * index ] then Some $"the threads answered %A{answered}" else None
          if run.handled <> 40 then Some $"%d{run.handled} handlers ran to their end; forty messages were sent" else None
          if run.ended <> 21 then Some $"%d{run.ended} threads ended; 21 ran" else None
          if run.alive <> 0 then Some $"%d{run.alive} slots are still held" else None
          if run.mailCellsHeld <> 0 then Some $"%d{run.mailCellsHeld} cells of the pool were not given back" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private becomesSource =
    """
own total

: add ( n -- ) total own@ + total own! ;
handler default

: twice ( n -- ) 2* total own@ + total own! ;
handler

: say ( -- ) self total own@ echo out ;
handler

: switch ( -- ) become twice ;
handler

: main ( -- ) ;
"""

/// A message that names its handler, the marked destination and the
/// word's address ahead of its cells.
let private telling (build: ForthBuild) (program: ForthProgram) (row: int) (word: string) (cells: uint64 list) =
    let handler = program.handlers |> List.find (fun handler -> handler.word = word)
    actorNamed build row ||| namedBit (build.names 16), uint64 handler.address :: cells

/// Plain messages run the handler an actor starts with; a message that
/// names its handler runs that one whatever the actor's own is; and an
/// actor that becomes another handler runs it for the plain messages
/// after, while its neighbour goes on as it was.
let private becomes (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(actorsKind, [], [])
    let program = compile actorsKind becomesSource
    let plain (row: int) (cell: uint64) = outside.Send(actorNamed build row, [ cell ])
    let tell (row: int) (word: string) (cells: uint64 list) = outside.Send(telling build program row word cells)
    plain 3 5UL
    plain 4 5UL
    tell 3 "say" []
    tell 3 "switch" []
    plain 3 5UL
    tell 3 "add" [ 1UL ]
    tell 3 "say" []
    plain 4 5UL
    tell 4 "say" []
    let run = actorRun build program [] manner outside (fun () -> (outside.Delivered "echo").Length >= 3)
    let third = echoedBy outside (actorNamed build 3)
    let fourth = echoedBy outside (actorNamed build 4)

    verdict
        run
        [ if third <> [ 5UL; 16UL ] then Some $"the actor that became `twice` said %A{third}; it holds 5, then 5 + 2 * 5 + 1" else None
          if fourth <> [ 10UL ] then Some $"its neighbour said %A{fourth}; it holds 5 + 5" else None
          if run.handled <> 9 then Some $"%d{run.handled} handlers ran to their end; nine messages were sent" else None
          if run.mailCellsHeld <> 0 then Some $"%d{run.mailCellsHeld} cells of the pool were not given back" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private fitsSource =
    """
own total

: add ( n -- ) total own@ + total own! ;
handler default

: pair ( a b -- ) + total own@ + total own! ;
handler

: say ( -- ) self total own@ echo out ;
handler

: widen ( -- ) become pair ;
handler

: main ( -- ) ;
"""

/// A plain message whose cells are not as many as its actor's handler
/// takes is dropped and shown, its cells given back, and the messages
/// after it run; once the actor has become a handler that takes two
/// cells, it is the message of one that is dropped.
let private misfits (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(actorsKind, [], [])
    let program = compile actorsKind fitsSource
    let plain (cells: uint64 list) = outside.Send(actorNamed build 3, cells)
    let tell (word: string) = outside.Send(telling build program 3 word [])
    plain [ 5UL ]
    plain [ 1UL; 2UL ]
    plain [ 1UL; 2UL; 3UL ]
    plain [ 6UL ]
    tell "say"
    tell "widen"
    plain [ 7UL ]
    plain [ 1UL; 2UL ]
    tell "say"
    let run = actorRun build program [] manner outside (fun () -> (outside.Delivered "echo").Length >= 2)
    let said = echoedBy outside (actorNamed build 3)

    verdict
        run
        [ if said <> [ 11UL; 14UL ] then Some $"the actor said %A{said}; it holds 5 + 6, then 3 more" else None
          if not run.undelivered then Some "undelivered is not up" else None
          if run.handled <> 6 then Some $"%d{run.handled} handlers ran; six of the nine messages fit" else None
          if run.mailCellsHeld <> 0 then Some $"%d{run.mailCellsHeld} cells of the dropped messages were not given back" else None ]

/// A message to a row that holds no actor and one to a name whose
/// generation count is not the row's are dropped and shown, their cells
/// given back, and the actor in that row still answers.
let private notThere (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(actorsKind, [], [])
    outside.Hold 6
    let program = compile actorsKind becomesSource
    outside.Send(actorNamed build 7, [ 1UL ])
    outside.Send(actorCell (build.names 16) { node = benchNode; row = 2; generation = 1 }, [ 1UL ])
    outside.Send(actorNamed build 2, [ 4UL ])
    outside.Send(telling build program 2 "say" [])
    let run = actorRun build program [] manner outside (fun () -> (outside.Delivered "echo").Length >= 1)
    let said = echoedBy outside (actorNamed build 2)

    verdict
        run
        [ if not run.undelivered then Some "undelivered is not up" else None
          if said <> [ 4UL ] then Some $"the actor said %A{said}; only the message to its own name reached it" else None
          if run.handled <> 2 then Some $"%d{run.handled} handlers ran; two messages were for an actor that is there" else None
          if run.mailCellsHeld <> 0 then Some $"%d{run.mailCellsHeld} cells of the dropped messages were not given back" else None ]

let private relaysSource =
    """
: reply ( to n -- ) 1+ swap >r with dup r> send drop ;
handler default

: relay ( to n via -- ) >r 10 + with 2dup r> send 2drop ;
handler

: main ( -- )
  receive >r receive >r
  with self 5 r> r> tell relay
  receive answer out ;
"""

/// A thread tells one actor, which sends on to a second, which answers
/// the thread: a thread and actors on one core, by name.
let private relays (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(actorsKind, [], [])
    let main = nameCell (build.names 16) { node = benchNode; creator = false; slot = 0; generation = 0 }
    outside.Send(main, [ actorNamed build 6 ])
    outside.Send(main, [ actorNamed build 1 ])
    let run = actorRun build (compile actorsKind relaysSource) [ 0 ] manner outside (fun () -> (outside.Delivered "answer").Length >= 1)
    let answered = outside.Delivered "answer"

    verdict
        run
        [ if answered <> [ [ 16UL ] ] then Some $"the thread was answered %A{answered}; five, ten added by the first actor and one by the second" else None
          if run.handled <> 2 then Some $"%d{run.handled} handlers ran to their end; two actors were sent to" else None
          if run.alive <> 0 then Some $"%d{run.alive} slots are still held" else None
          if run.mailCellsHeld <> 0 then Some $"%d{run.mailCellsHeld} cells of the pool were not given back" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private sinksSource =
    """
own done

: down ( n -- n ) 1- dup if down then ;

: sink ( n -- ) down drop done own@ 1+ done own! ;
handler default

: say ( -- ) self done own@ echo out ;
handler

: main ( -- )
  receive >r
  with 100 r@ send
  2000 begin 1- dup 0= until drop
  with 1 r> send
  7 answer out ;
"""

/// A handler that goes deeper than its stack is stopped with the fault
/// up: its actor is there no longer, so a later message to it is dropped
/// and shown, and the other actors run on.
let private sinks (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(actorsKind, [], [])
    let compiled = compile actorsKind sinksSource
    let program = { compiled with dataDepth = depths.data; returnDepth = depths.returns }
    let main = nameCell (build.names 16) { node = benchNode; creator = false; slot = 0; generation = 0 }
    outside.Send(main, [ actorNamed build 2 ])
    outside.Send(actorNamed build 1, [ 3UL ])
    outside.Send(telling build program 1 "say" [])

    let run =
        actorRun build program [ 0 ] manner outside (fun () -> (outside.Delivered "answer").Length >= 1 && (outside.Delivered "echo").Length >= 1)

    let said = echoedBy outside (actorNamed build 1)

    run.divergence
    |> Option.orElse (
        List.tryPick
            id
            [ if not run.faulted then Some "the fault is not up" else None
              if not run.undelivered then Some "undelivered is not up for the message to the actor a fault stopped" else None
              if said <> [ 1UL ] then Some $"the other actor said %A{said}; it ran one handler to its end" else None
              if run.alive <> 1 then Some $"%d{run.alive} slots are held; the one the fault stopped should be" else None
              if run.mailCellsHeld <> 0 then Some $"%d{run.mailCellsHeld} cells of the pool were not given back" else None ]
    )

/// A kind whose cores hold actors and reach nothing.
let private reportingActorsKind =
    { name = "ForthActorsReporting"
      cellWidth = 16
      ports = [ OwnCells(2, unsignedInt 16) ] }

let private reportedSource =
    """
: down ( n -- n ) 1- dup if down then ;

: sink ( n -- ) down drop ;
handler

: main ( -- ) ;
"""

/// One core of eight actors whose reports go to a tap, room for four to
/// wait.
let actorsReportingInParent (build: ForthBuild) =
    let build = { build with reports = 4; rows = 8 }
    let program = compile reportingActorsKind reportedSource

    defModule
        "ForthActorsReportingInParent"
        (fun p -> (streamInputPortsAs p "send" (messageLayout 16), streamOutputPortsAs p "receive" (messageLayout 16)))
        (fun (send, receive) ->
            let network, tapSend, tapReceive, host = farmTap build.nodeBits |> instanceNamed "tap"
            streamSource send |> streamToInputPorts tapSend
            streamOfOutputPorts tapReceive |> streamSink receive
            let core = forthCore build (forthKindOf reportingActorsKind depths) program |> instanceNamed "core"
            core.reports |> Option.iter (fun reports -> host ==> reports)
            core.actors |> Option.iter (fun actors -> uint64 build.rows ==> actors)
            messageGrid "grid" 2 1 [ network; core.messages ] |> ignore)

/// A handler's start and its end are not reported, which a thread's are:
/// a core of actors says nothing while handlers run, reports the handler
/// that overruns its stack with its actor's name, reports the message
/// sent to that actor after, and reports a message whose cells are not as
/// many as its handler takes.
let private actorsReport (build: ForthBuild) () : string option =
    let names = { build with rows = 8 }.names 16
    let actor (row: int) = actorCell names { node = 1; row = row; generation = 0 }
    let sim = Sim((actorsReportingInParent build).def, checkAsserts = true)
    sim.Reset()

    let beats (message: uint64 list) =
        [ for position, cell in List.indexed message -> cell, (if position = message.Length - 1 then 1UL else 0UL) ]

    let early = [ [ actor 0; 3UL ]; [ actor 1; 100UL ]; [ actor 2; 4UL ]; [ actor 3; 4UL; 4UL ] ] |> List.collect beats
    let late = [ [ actor 1; 1UL ]; [ actor 0; 2UL ] ] |> List.collect beats

    let rec go (cycle: int) (toSend: (uint64 * uint64) list) (cells: uint64 list) (reports: (uint64 * uint64) list) =
        if cycle = 6000 then
            reports
        else
            let toSend = if cycle = 3000 then toSend @ late else toSend
            sim.Poke("receive_ready", 1UL)
            sim.Poke("send_valid", (if toSend.IsEmpty then 0UL else 1UL))

            toSend
            |> List.tryHead
            |> Option.iter (fun (cell, last) ->
                sim.Poke("send_cell", cell)
                sim.Poke("send_last", last))

            let sent = not toSend.IsEmpty && sim.Peek "send_ready" = 1UL
            let arrives = sim.Peek "receive_valid" = 1UL
            let cells = if arrives then cells @ [ sim.Peek "receive_cell" ] else cells
            let whole = arrives && sim.Peek "receive_last" = 1UL

            let reports =
                match whole, cells with
                | true, [ _; code; about; _ ] -> reports @ [ code, about ]
                | true, other -> reports @ [ 99UL, uint64 other.Length ]
                | false, _ -> reports

            sim.Tick()
            go (cycle + 1) (if sent then toSend.Tail else toSend) (if whole then [] else cells) reports

    let reports = go 0 early [] []

    if sim.ViolationCount > 0 then Some $"the layer's own claims failed: %A{sim.Violations}"
    elif List.sort reports <> [ 3UL, actor 1; 4UL, actor 1; 4UL, actor 3 ] then
        Some
            $"the reports are %A{reports}; there should be three: a fault about the actor in row 1 (0x%x{actor 1}), a message for it undelivered after, and the message of two cells for the actor in row 3 (0x%x{actor 3}) undelivered"
    else
        None

let private actorsEmit (target: Target) (build: ForthBuild) () : string option =
    let design = (forthCore build (forthKindOf actorsKind depths) (compile actorsKind talliesSource)).def

    match checkWidths design with
    | [] ->
        emitDesignFor target design |> ignore
        None
    | problems -> Some(String.concat "; " problems)

let private actorsRefused (kind: Warp11.Forth.Ports.ForthKind) (build: ForthBuild) (source: string) (phrase: string) () : string option =
    try
        forthCore build (forthKindOf kind depths) (compile kind source) |> ignore
        Some "it built"
    with Failure message ->
        if message.Contains phrase then None else Some $"refused for another reason: {message}"

/// The actor checks' core, for a synthesis run to set beside the same
/// kind's core without its actors.
let actorsMeasured (rows: int) (slots: int) =
    (forthCore { ForthBuild.allBlock slots with rows = rows } (forthKindOf actorsKind depths) (compile actorsKind talliesSource)).def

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

      yield "host: the REPL design as a board top, typed at through the registers the build lays", boardAnswers
      for name, _ in OnBoard.replBoards do
          yield $"host: the REPL design emits for the {name}", boardEmits name

      for label, build in [ "every memory in block", ForthBuild.allBlock 4; "every memory in LUTs", lutMemory 4 ] do
          yield $"host: Forth typed at a running core is compiled, appended and run, the stack kept from line to line ({label})", replAnswers build
          yield $"host: a thread is stopped, stepped, let go, caught at a breakpoint and continued, and held by the freeze ({label})", debugs build
          yield $"host: the debugger's commands typed at the prompt, with both stacks read and a line that reaches a break ({label})", consoleAnswers build
          yield $"host: two cores behind one prompt on a debug grid: lines go to the current core, a break names its core and freezes both ({label})", consoleOverCores build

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
                  placedAnswers build placedSource 1 96UL stalls

              yield
                  $"layer: starts that reach a placing unit together are spread before any is reported ({label}, {manner})",
                  placedAnswers build placedTogetherSource 3 36UL stalls

      for label, build in [ "every memory in block", ForthBuild.allBlock 4; "every memory in LUTs", lutMemory 4 ] do
          yield $"layer: a fault and a message to an old name are reported, with the thread and where ({label})", troubleIsReported build
          yield $"layer: no start or end goes unreported while the reports cannot leave ({label})", noReportIsLost build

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
              yield $"layer: a thread holding most of the pool does not stop another's messages ({label}, {describe manner})", shares build manner
              yield $"layer: an empty pool makes its sender wait and loses nothing ({label}, {describe manner})", empties build manner
              yield $"layer: a thread that ends with messages waiting gives their cells back ({label}, {describe manner})", returns build manner
              yield $"layer: messages of several cells for a thread that is behind arrive whole and in order ({label}, {describe manner})", behind build manner

          for manner in manners do
              for threads in [ 1; 2; build.slots ] do
                  yield
                      $"layer: %d{threads} threads share a stream in and a three-field stream out, every beat whole ({label}, {describe manner})",
                      triples build threads manner

                  yield
                      $"layer: %d{threads} threads store runs of two words in a memory that takes three, every run whole ({label}, {describe manner})",
                      runs build threads manner

      for label, build in actorBuilds do
          yield $"actors: a core that holds actors emits ({label})", actorsEmit Target.Xilinx build

      yield "actors: a core that holds actors, every memory in block, emits for iCE40", actorsEmit Target.Ice40 (snd actorBuilds.Head)
      yield "actors: refused: a kind that holds actors on a build that states no rows", actorsRefused actorsKind (ForthBuild.allBlock 4) talliesSource "rows"
      yield "actors: refused: six rows", actorsRefused actorsKind { ForthBuild.allBlock 4 with rows = 6 } talliesSource "power of two"
      yield "actors: refused: rows on a build for a kind that states no own cells", actorsRefused messageKind { ForthBuild.allBlock 4 with rows = 8 } spawnsSource "no own cells"
      yield "actors: refused: a program that marks no handler", actorsRefused actorsKind { ForthBuild.allBlock 4 with rows = 8 } ": main ( -- ) ;" "marks no word"
      yield "actors: refused: the debug port", actorsRefused actorsKind { ForthBuild.allBlock 4 with rows = 8; debug = true; codeWords = 256 } talliesSource "debug port"

      for label, build in actorBuilds do
          for manner in [ Prompt; Stalling 1; Stalling 2; Slow 5 ] do
              yield $"actors: forty messages for eight actors, each actor's in order and one handler at a time ({label}, {describe manner})", tallies build manner
              yield $"actors: a named message, a plain one, and an actor that becomes another handler ({label}, {describe manner})", becomes build manner
              yield $"actors: a message to a row with no actor and one to an old name are dropped and shown ({label}, {describe manner})", notThere build manner
              yield $"actors: a plain message whose cells are not as many as its handler takes is dropped and shown ({label}, {describe manner})", misfits build manner
              yield $"actors: a thread tells an actor, which sends to a second, which answers the thread ({label}, {describe manner})", relays build manner
              yield $"actors: a handler that overruns its stack stops, and its actor is there no longer ({label}, {describe manner})", sinks build manner
              yield $"actors: twenty threads spawned while forty messages arrive for the actors, through the same slots ({label}, {describe manner})", mixes build manner

      for label, build in [ "every memory in block", ForthBuild.allBlock 4; "every memory in LUTs", { lutMemory 4 with ownCells = InLutMemory } ] do
          yield $"actors: a handler's start and end are not reported; its fault, a message to its actor after and a message that does not fit are ({label})", actorsReport build ]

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

    // What a handler costs beside its instructions: one message from its
    // first beat to its answer, and forty for eight actors by slots.
    let tallying = compile actorsKind talliesSource
    let one = Outside(actorsKind, [], [])
    let build = { ForthBuild.allBlock 4 with rows = 8 }
    one.Send(actorNamed build 0, [ 1UL ])
    let single = runLayer build (forthKindOf actorsKind depths) tallying [] one Prompt 4000 (fun () -> (one.Delivered "echo").Length >= 1)
    printfn $"  actors, one message of one cell to an actor that is not busy: answered after %d{single.cycles} cycles, its handler %d{single.completed} instructions"

    for slots in [ 2; 4; 8; 16 ] do
        let build = { ForthBuild.allBlock slots with rows = 8 }
        let outside = Outside(actorsKind, [], [])
        sendTallies outside build
        let run = runLayer build (forthKindOf actorsKind depths) tallying [] outside Prompt 40000 (fun () -> (outside.Delivered "echo").Length >= 40)

        printfn
            $"    forty messages for eight actors on %2d{slots} slots: %d{run.cycles} cycles, %.3f{float run.completed / float run.cycles} instructions a cycle"
