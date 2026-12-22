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
            mailboxes = InLutMemory
            tables = InLutMemory
            stackStore = InLutMemory }

    [ "every memory in block", ForthBuild.allBlock 16
      "every memory in LUTs", lutMemory 16
      "four slots, blocks with the ring in LUTs", { ForthBuild.allBlock 4 with ring = InLutMemory }
      "a table of sixteen threads on sixteen slots, every memory in LUTs", { lutMemory 16 with threads = 16; store = 256; stay = 200 }
      "a table of sixty-four threads on four slots, every memory in block", { ForthBuild.allBlock 4 with threads = 64; store = 512; stay = 200 } ]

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
    // More threads than slots all get their turns.
    let held = min threads build.threads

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
          owned = []
          ownCells = 0
          allocators = []
          variables = []
          widgets = []
          threadBlockBits = 0
          memoryCells = 0 }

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

let private tableRefused (build: ForthBuild) (phrase: string) () : string option =
    let kind = checkKind 16

    try
        forthCore build kind (compile kind.kind sumsSource) |> ignore
        Some "it built"
    with Failure message ->
        if message.Contains phrase then None else Some $"refused for another reason: {message}"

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

/// As `messageRun`, going on for `after` cycles once `reached` holds: for
/// programs whose threads have much to do after they have answered.
let private messageRunOn (after: int) (build: ForthBuild) (source: string) (manner: Manner) (outside: Outside) (reached: unit -> bool) =
    let kind = forthKindOf messageKind depths
    let since = ref 0

    let finished () =
        if reached () then since.Value <- since.Value + 1
        since.Value > after

    runLayer build kind (compile messageKind source) [ 0 ] outside manner 400000 finished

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

let private wrapsSource =
    """
: brief ( -- ) ;
: child ( parent -- ) >r with self r> send receive answer out ;

: main
  70 begin
    with this-core spawn brief
    30 begin 1- dup 0= until drop
  1- dup 0= until drop
  with self this-core spawn child
  receive
  with 9 over send drop ;
"""

/// Seventy threads come and go, more than a table of sixty-four has
/// numbers, and then a child is made: its name carries the count its
/// number or its slot has come to, and a message to that name reaches it.
let private wraps (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = messageRun build wrapsSource manner outside (fun () -> (outside.Delivered "answer").Length >= 1)
    let answered = outside.Delivered "answer"

    verdict
        run
        [ if answered <> [ [ 9UL ] ] then Some $"the answer is %A{answered}" else None
          if run.ended <> 72 then Some $"%d{run.ended} threads ended; 72 ran" else None
          if run.alive <> 0 then Some $"%d{run.alive} threads are left" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private keepersSource =
    """
: relay ( next -- )
  >r 0 begin
    receive ?dup 0= if drop with 0 r@ send r> drop end-thread then
    swap 1 + self over echo out swap
    1 - ?dup 0= if 1 answer out with 0 r@ send receive drop drop r> drop end-thread then
    with dup r@ send drop
  again ;
: node ( first next -- ) swap with self over send drop relay ;

: main
  self 11 begin
    >r with self over this-core spawn node drop receive r> 1 - dup 0=
  until drop
  with 120 over send relay ;
"""

/// A token goes ten times round twelve threads, each of which keeps a
/// count of its visits on its own stack and says it: every thread says
/// one to ten in order, which it does only if its stack is its own
/// whenever it runs. With more threads than slots the threads that wait
/// are put away and brought back.
let private keepers (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = messageRunOn 6000 build keepersSource manner outside (fun () -> (outside.Delivered "answer").Length >= 1)
    let said = outside.Delivered "echo" |> List.groupBy List.head |> List.map (fun (_, pairs) -> pairs |> List.map (fun pair -> pair[1]))
    let wrong = said |> List.tryFind (fun visits -> visits <> [ 1UL .. 10UL ])

    verdict
        run
        [ if said.Length <> 12 then Some $"%d{said.Length} threads said their visits; twelve are in the ring" else None
          wrong |> Option.map (fun visits -> $"a thread said its visits as %A{visits}")
          if run.alive <> 0 then Some $"%d{run.alive} threads are left" else None
          if build.threads > build.slots && run.putAway = 0 then Some "no thread was put away, with twelve threads on fewer slots" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private busySource =
    """
: relay ( next -- )
  >r 0 begin
    receive swap 1 + self over echo out swap
    1 - ?dup 0= if 1 answer out else with dup r@ send drop then
  again ;
: node ( first next -- ) swap with self over send drop relay ;

: main
  self 11 begin
    >r with self over this-core spawn node drop receive r> 1 - dup 0=
  until drop
  with 30 over send  with 30 over send  with 30 over send
  with 30 over send  with 30 over send  with 30 over send
  relay ;
"""

/// Six tokens at once go thirty hops each round twelve threads that keep
/// a count of their visits: every thread's counts run from one with none
/// missed. With more threads than slots, threads are put away while they
/// have work, between one instruction and the next, and no message is
/// left half made.
let private busy (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = messageRunOn 200 build busySource manner outside (fun () -> (outside.Delivered "answer").Length >= 6)
    let said = outside.Delivered "echo" |> List.groupBy List.head |> List.map (fun (_, pairs) -> pairs |> List.map (fun pair -> pair[1]))
    let wrong = said |> List.tryFind (fun visits -> visits <> [ 1UL .. uint64 visits.Length ])
    let visits = said |> List.sumBy List.length
    let ranOut = (outside.Delivered "answer").Length

    verdict
        run
        [ if ranOut < 6 then Some $"%d{ranOut} of six tokens ran out in %d{run.cycles} cycles" else None
          wrong |> Option.map (fun visits -> $"a thread said its visits as %A{visits}")
          if visits <> 180 then Some $"%d{visits} visits were said; six tokens of thirty hops are 180" else None
          if build.threads > build.slots && run.putAway = 0 then Some "no thread was put away, with twelve threads on fewer slots" else None
          if run.undelivered then Some "undelivered is up" else None ]

let private crowdedSource =
    """
: sitter ( parent -- ) >r with self r> send receive drop ;
: worker ( a b -- ) + answer out ;

: main
  with self this-core spawn sitter receive
  with self this-core spawn sitter receive
  with self this-core spawn sitter receive
  with 3 4 this-core spawn worker
  300 begin 1- dup 0= until drop
  with 1 over send drop
  with 1 over send drop
  with 1 over send drop ;
"""

/// Three threads sit asleep and a fourth runs, and a fifth is made: with
/// a table on four slots a sitter is put away to make room, and each
/// sitter is still reached by its name afterwards.
let private crowded (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = messageRunOn 6000 build crowdedSource manner outside (fun () -> (outside.Delivered "answer").Length >= 1)
    let answered = outside.Delivered "answer"

    verdict
        run
        [ if answered <> [ [ 7UL ] ] then Some $"the answer is %A{answered}" else None
          if run.ended <> 5 then Some $"%d{run.ended} threads ended; five ran" else None
          if run.alive <> 0 then Some $"%d{run.alive} threads are left" else None
          if build.threads > build.slots && build.slots = 4 && run.putAway = 0 then Some "no thread was put away to make room" else None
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

/// Two threads on two slots with a table: one sends the other twenty
/// messages. Neither is ever put away, since nothing else wants a slot.
let private unmoved (manner: Manner) () : string option =
    let build = { ForthBuild.allBlock 2 with threads = 16; store = 64; stay = 50 }
    let outside = Outside(messageKind, [], [])
    let run = messageRun build fillsSource manner outside (fun () -> (outside.Delivered "answer").Length >= 20)
    let got = outside.Delivered "answer" |> List.map List.head

    verdict
        run
        [ if got <> [ 0UL .. 19UL ] then Some $"the answers are %A{got}" else None
          if run.putAway <> 0 then Some $"a thread was put away %d{run.putAway} times, with two threads on two slots" else None
          if run.alive <> 0 then Some $"%d{run.alive} threads are left" else None ]

/// Three own cells in a block the thread takes first, written as
/// instructions so that every form is there: two named cells written and
/// read, a third reached at a place that is on the stack, and the first
/// kept as the sum of all three, without end.
/// A second word asks a socket without end, so that threads are woken
/// across the ones that keep cells.
let private ownProgram (kind: ForthKind<CheckPorts>) : ForthProgram =
    let sample = externalOperations kind.kind |> List.findIndex (function Exchange("sample", _) -> true | _ -> false)
    let read (place: int option) = Own { writes = false; place = place; returns = false; absolute = false; inUse = false }
    let write (place: int option) = Own { writes = true; place = place; returns = false; absolute = false; inUse = false }
    let add = Compute { compute Add with dataMove = -1 }
    let drop = Compute { compute TakeNext with dataMove = -1 }
    let block = externalOperations kind.kind |> List.findIndex ((=) (OwnBlock 0))

    { instructions =
        [| External { index = block; returns = false; takesResult = false; dataMove = 0 }
           Literal 7; write (Some 1); Literal 9; write (Some 2)
           read (Some 1); read (Some 2); add
           Literal 3; write None; drop
           Literal 3; read None
           read (Some 1); add; write (Some 1)
           Jump 5
           Literal 1; External { index = sample; returns = false; takesResult = true; dataMove = 0 }; drop; Jump 17 |]
      dataDepth = 8
      returnDepth = 1
      words = []
      messageCells = 0
      recursive = false
      kernels = []
      owned = []
      ownCells = 4
      allocators = [ { name = "cells"; cells = 4; blocks = 16 } ]
      variables = []
      widgets = []
      threadBlockBits = 0
      memoryCells = 0 }

/// Threads that keep own cells and threads that ask a socket, on one
/// core, held to the twin at every instruction; threads are put away
/// with their cells and brought back with them.
let private ownCellsKept (build: ForthBuild) (manner: Manner) () : string option =
    let kind = checkKind 16
    let outside = Outside(kind.kind, [], [ for name in [ "multiply"; "sample"; "report" ] -> name, (fun (_: uint64 list) -> 5UL) ])
    let starts = [ 0; 17; 0; 0; 17; 0 ]
    let run = runLayer build kind (ownProgram kind) starts outside manner 6000 (fun () -> false)

    run.divergence
    |> Option.orElse (if run.faulted then Some "the fault is up" else None)
    |> Option.orElse (if run.completed < 3000 then Some $"%d{run.completed} instructions in %d{run.cycles} cycles" else None)
    |> Option.orElse (if build.threads > build.slots && run.putAway = 0 then Some "no thread was put away" else None)

/// Writers that each take a block, fill it and hand its handle to a
/// reader on the same core, which has the block in use, adds it up by its
/// fields, writes a field and reads it back both ways, says the sum and
/// gives the block back; a writer waits for that before it takes its next.
/// A writer keeps what it knows in a block of its own, by another record.
let private blocksSource =
    """
4 8 allocator small
4 8 allocator mine
record writing
own boss
own base
own left
record four
field first
field second
2 field rest

: fill ( base block -- )
  2dup 0 block!
  over 1 + over 1 block!
  over 2 + over 2 block!
  over 3 + over 3 block!
  2drop ;

: reader ( parent -- )
  with self over send drop
  begin
    receive ( block writer ) >r
    dup use
    first field@  rest 1 + field@ +  first field!
    first field@  second field@ +  rest field@ +  rest 1 + field@ +
    over 3 block@ -
    answer out
    free
    with 0 r> send
  again ;

: writer ( reader base -- )
  mine own-block
  base own!  boss own!  5 left own!
  begin
    small allocate
    base own@ over fill
    with dup self boss own@ send
    drop
    receive ( done ) drop
    base own@ 4 + base own!
    left own@ 1 - dup left own!
  0= until ;

: main
  with self this-core spawn reader
  receive ( reader )
  with dup 100 this-core spawn writer
  with dup 200 this-core spawn writer
  drop ;
"""

/// Blocks taken, written, read by another thread through their handles
/// and given back, ten times over eight blocks, held to the twin and to
/// the bench's own account of the memory at every instruction. Four
/// threads, which is what the smallest core here holds.
let private blocksPassed (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let run = messageRun build blocksSource manner outside (fun () -> (outside.Delivered "answer").Length >= 10)
    let got = outside.Delivered "answer" |> List.map List.head |> List.sort
    let wanted = [ for start in [ 100; 200 ] do for round in 0..4 -> uint64 (4 * (start + 4 * round) + 6) ] |> List.sort

    run.divergence
    |> Option.orElse (if run.faulted then Some "the fault is up" else None)
    |> Option.orElse (if got <> wanted then Some $"the sums said are %A{got}; they must be %A{wanted}" else None)

/// A thread that does one thing a block does not allow, after saying 1:
/// the core's fault stops it, and the twin says so too.
let private blockRefused (build: ForthBuild) (body: string) () : string option =
    let source = $"""
4 2 allocator small
own kept
: main 1 answer out {body} 2 answer out ;
"""
    let outside = Outside(messageKind, [], [])
    let run = messageRun build source Prompt outside (fun () -> (outside.Delivered "answer").Length >= 2)
    let got = outside.Delivered "answer" |> List.map List.head

    run.divergence
    |> Option.orElse (if not run.faulted then Some "the fault is not up" else None)
    |> Option.orElse (if got <> [ 1UL ] then Some $"the thread said %A{got}; it must say 1 and be stopped" else None)

let private blockRefusals =
    [ "a place outside the block", "small allocate 4 block@ drop"
      "a block more than the allocator has", "small allocate small allocate small allocate drop drop drop"
      "a number given back as a block", "5 free"
      "a cell of a block that is not a handle's", "7 3 block@ drop"
      "an own cell before a block is taken", "kept own@ drop"
      "an own cell at a place outside the block", "small own-block 9 own@ drop"
      "a second own block", "small own-block small own-block"
      "a field with no block in use", "kept field@ drop"
      "a field at a place outside the block in use", "small allocate use 6 field@ drop"
      "a number put in use as a block", "5 use" ]

let private ownBuilds =
    let luts (build: ForthBuild) = { build with dataStack = InLutMemory; returnStack = InLutMemory }

    [ "stacks and blocks in block", ForthBuild.allBlock 4
      "stacks in LUTs, blocks in block", luts (ForthBuild.allBlock 4)
      "stacks and blocks in LUTs", { luts (ForthBuild.allBlock 4) with blocks = InLutMemory }
      "an instruction a turn", { ForthBuild.allBlock 4 with slice = 0 }
      "a slice of one", { ForthBuild.allBlock 4 with slice = 1 }
      "a slice of two, blocks in LUTs", { luts (ForthBuild.allBlock 4) with slice = 2; blocks = InLutMemory }
      "a table of 16 on 2 slots", { luts (ForthBuild.allBlock 2) with threads = 16; store = 256; stay = 20 }
      "a table of 16 on 2 slots, blocks in LUTs", { luts (ForthBuild.allBlock 2) with threads = 16; store = 256; stay = 20; blocks = InLutMemory }
      "a table of 16 on 4 slots in block", { ForthBuild.allBlock 4 with threads = 16; store = 256; stay = 30 } ]

let private runsOfBlocksSource =
    """
16 4 allocator rows

: busy ( -- )
  rows allocate use
  0 0 field!
  300 begin 0 field@ 1 + 0 field! 1 - dup 0= until drop ;

: taker ( parent -- )
  with self over send drop
  rows allocate use
  receive-head ( a b ) echo out
  0 1 receive-run answer out
  0 field@ answer out  3 field@ answer out
  receive-head ( x ) answer out
  4 1 receive-run answer out
  4 field@ answer out  14 field@ answer out
  receive ( a b c d ) + + + answer out
  receive ( a b ) + answer out
  receive-head ( x ) drop
  1 5 receive-run answer out
  6 field@ answer out  11 field@ answer out ;

: giver ( taker -- )
  >r
  rows allocate use
  16 begin 1 - dup 100 + over field! dup 0= until drop
  with 7 8 2 3 4 r@ send-run
  with 4 1 12 r@ send-run
  with 9 0 5 3 r@ send-run
  with 1 2 r@ send
  with 0 1 4 r@ send-run
  r> drop ;

: main
  with this-core spawn busy
  with self this-core spawn taker
  receive ( taker )
  with dup this-core spawn giver
  drop ;
"""

/// Runs of a block sent as messages and taken into another block: a run
/// after cells of the stack and a run alone, with a step and without, a
/// message's first cells taken apart from the rest, a run received as an
/// ordinary message, and a third thread reading and writing a block of
/// its own all the while. Held to the twin and to the bench's account of
/// the memory at every instruction.
let private runsOfBlocks (build: ForthBuild) (manner: Manner) () : string option =
    let outside = Outside(messageKind, [], [])
    let kind = forthKindOf messageKind { depths with message = 12; mailbox = 14 }
    let build = { build with runs = true; mailPool = max build.mailPool 16 }
    let run = runLayer build kind (compile messageKind runsOfBlocksSource) [ 0 ] outside manner 400000 (settled (fun () -> (outside.Delivered "answer").Length >= 12))
    let got = outside.Delivered "answer" |> List.map List.head
    let wanted = [ 4UL; 102UL; 111UL; 104UL; 11UL; 105UL; 115UL; 324UL; 3UL; 3UL; 102UL; 103UL ]

    verdict
        run
        [ (if got <> wanted then Some $"the cells said are %A{got}; they must be %A{wanted}" else None)
          (if outside.Delivered "echo" <> [ [ 7UL; 8UL ] ] then Some $"""the first cells said are %A{outside.Delivered "echo"}; they must be 7 and 8""" else None) ]

/// A thread that does one thing a run does not allow, after saying 1: the
/// core's fault stops it, and the twin says so too.
let private runRefused (body: string) () : string option =
    let source = $"""
16 2 allocator rows
: main 1 answer out {body} 2 answer out ;
"""
    let outside = Outside(messageKind, [], [])
    let run = messageRun { ForthBuild.allBlock 4 with runs = true } source Prompt outside (fun () -> (outside.Delivered "answer").Length >= 2)
    let got = outside.Delivered "answer" |> List.map List.head

    run.divergence
    |> Option.orElse (if not run.faulted then Some "the fault is not up" else None)
    |> Option.orElse (if got <> [ 1UL ] then Some $"the thread said %A{got}; it must say 1 and be stopped" else None)

let private runRefusals =
    [ "a run sent with no block in use", "with 0 1 2 self send-run"
      "a run of no cells", "rows allocate use with 0 1 0 self send-run"
      "a run longer than a message may be", "rows allocate use with 0 1 5 self send-run"
      "a run that with the stack's cells is longer than a message may be", "rows allocate use with 7 0 1 4 self send-run"
      "a run that goes past the end of its block", "rows allocate use with 14 1 3 self send-run"
      "a run whose step takes it out of its block", "rows allocate use with 0 8 3 self send-run"
      "a run received with no message waiting", "rows allocate use 0 1 receive-run drop"
      "a run received past the end of its block", "rows allocate use with 9 1 2 3 self send receive-head ( a ) drop 15 1 receive-run drop"
      "a run received with no block in use", "with 9 1 2 self send receive-head ( a ) drop 0 1 receive-run drop"
      "the first cells of a message that has no more", "with 1 2 self send receive-head ( a b ) drop drop"
      "more first cells than a message has", "with 1 self send receive-head ( a b ) drop drop" ]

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
    let aliveBits = bitsToHold (2 * build.threads + 1)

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
            let placing = Placer.placer 16 build.nodeBits placedCores build.threads |> instanceNamed "placing"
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
            lines.Enqueue(String.concat " " (List.map show [ "core_valid_3"; "core_slot_3"; "core_pc"; "core_instruction"; "core_completes"; "core_stays"; "core_parks"; "core_retries"; "core_overruns"; "core_pushes"; "core_ends"; "core_data_pointer"; "core_return_pointer"; "core_report_event"; "core_report_pushing" ]))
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
    let session = Repl.Session(link, replKind.kind, replBuild build, replSource, [], debugAddress build 1, debugAddress build 0, 0)
    sim, session, Repl.Console(link, [ session ])

/// A session at each core of `replGridInParent`, and the console over both.
let replGridSession (build: ForthBuild) : Sim * Repl.Session list * Repl.Console =
    let sim = Sim((replGridInParent build).def, checkAsserts = true)
    sim.Reset()
    let link = Repl.DebugLink(Repl.MessageLink(Warp11.SimAxi.client sim, messageBridgeRegs))

    let sessions =
        [ for core in 0..1 -> Repl.Session(link, replKind.kind, replBuild build, replSource, [], debugAddress build (core + 1), debugAddress build 0, core) ]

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

/// Five threads that never sleep on two slots, with the debug port: they
/// take turns in the slots; two that reach a break keep their slots and
/// nothing else gets one; one of them is stepped where it is; and let go,
/// all five take turns again.
let private debugsCrowded (build: ForthBuild) () : string option =
    let sim, session, console = replSession build

    /// The threads in the slots now, by number.
    let inSlots () =
        [ for slot in 0 .. build.slots - 1 do
              match session.Read(slot, 0) with
              | seen when seen.alive -> yield seen.number
              | _ -> () ]

    /// Every thread seen in a slot over so many looks.
    let seenOver (looks: int) = [ for _ in 1..looks -> inSlots () ] |> List.concat |> List.distinct |> List.sort

    /// The threads seen in a slot, looking until there are `wanted` of
    /// them or `looks` have been had. A look holds the controller off for
    /// its length, and looks one after another fall in step with the
    /// threads' changing places, each finding a slot just emptied; so the
    /// core is let run a different while between one look and the next.
    let seenUntil (wanted: int) (looks: int) =
        let rec go (seen: int list) (left: int) =
            if seen.Length >= wanted || left = 0 then
                List.sort seen
            else
                for _ in 1 .. 3 + 17 * (left % 5) do
                    sim.Tick()

                go (List.distinct (seen @ inSlots ())) (left - 1)

        go [] looks

    let problem =
        try
            for _ in 1..5 do
                session.Start "outer" |> ignore

            let before = seenUntil 5 600
            let inner = session.Address "inner"
            session.SetBreak inner
            let first, _ = session.AwaitBreak()
            let second, _ = session.AwaitBreak()
            let held = inSlots () |> List.sort
            let later = seenOver 40
            let atBreak = [ for slot in [ first; second ] -> (session.Read(slot, 0)).pc ]
            session.Stop first
            session.Continue first
            session.Step first
            let stepped = session.Read(first, 0)
            session.ClearBreak inner
            let continued = (session.Read(second, 0)).number
            session.Continue second

            // The other slot's thread is still the debugger's, so the one
            // continued is the only thread the controller may put away,
            // and three wait for a slot. It has an instruction waiting on
            // its slot in the break's place, and must run it before the
            // slot is another's. The core is left to itself meanwhile,
            // with no command holding the controller off, and whichever
            // thread runs that instruction is noted.
            let ranIt =
                [ for _ in 1..3000 do
                      if sim.Peek "core_debug_substitutes" = 1UL && sim.Peek "core_debug_turn_done" = 1UL then
                          yield (nameOfCell (build.names 16) (sim.Peek "core_debug_name")).slot

                      sim.Tick() ]

            session.Resume first

            for _ in 1..1000 do
                sim.Tick()

            let after = seenUntil 5 600
            let stray = console.Events()

            if before.Length <> 5 then Some $"five threads on two slots: only %A{before} were seen in a slot"
            elif List.sort [ first; second ] <> [ 0 .. build.slots - 1 ] then Some $"the two breaks were reported in slots %d{first} and %d{second}"
            elif atBreak <> [ inner; inner ] then Some $"the two threads at the break are at %A{atBreak}, not %d{inner}"
            elif later <> held then Some $"with both slots' threads at a break, the slots held %A{held} and then %A{later}"
            elif stepped.pc <> inner + 1 || stepped.number <> (held |> List.find (fun number -> number = stepped.number)) then
                Some $"stepped from the break at %d{inner}, the thread is at %d{stepped.pc}"
            elif after.Length <> 5 then Some $"let go, only %A{after} were seen in a slot"
            elif ranIt <> [ continued ] then
                Some $"thread %d{continued} was continued from the break; the instruction given it in the break's place was run by %A{ranIt}"
            elif not stray.IsEmpty then Some $"with the break taken away and every thread let go, the core still said %A{stray}"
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
        mailboxes = InLutMemory
        tables = InLutMemory
        stackStore = InLutMemory }

/// Every check program's core, every memory in block.
let designs () =
    [ for case in cases -> case.kind.name, (forthCore (ForthBuild.allBlock 16) (forthKindOf case.kind depths) (compile case.kind case.source)).def ]

let checks: (string * (unit -> string option)) list =
    [ yield "layer: a program deeper than the kind's stated stacks is refused", refusesDeep
      yield "layer: every memory in block emits for iCE40", emitsFor Target.Ice40 (ForthBuild.allBlock 16)
      yield "layer: refused: memories in LUTs on iCE40", refusedOn Target.Ice40 (lutMemory 16) "iCE40"
      yield "layer: a core in a parent, its multiply served in place, emits", measuredEmits
      yield "layer: refused: a thread table of twelve threads", tableRefused { ForthBuild.allBlock 4 with threads = 12; store = 64; stay = 100 } "power of two"
      yield "layer: refused: a thread table smaller than the slots", tableRefused { ForthBuild.allBlock 16 with threads = 8; store = 64; stay = 100 } "the slots at least"

      for label, build in [ "every memory in block", ForthBuild.allBlock 4; "every memory in LUTs", lutMemory 4 ] do
          for stallEvery in [ 0; 3 ] do
              yield
                  $"sum of squares: a core in a parent that serves its multiply in place and its variables from a memory ({label}, stall every %d{stallEvery})",
                  parentComputes build stallEvery

      yield "layer: three cores of one kind on a grid are one module", farmIsOneModule

      for manner in manners do
          yield $"layer: two threads on two slots with a thread table are never put away ({describe manner})", unmoved manner

      for label, build in ownBuilds do
          for manner in [ Prompt; Stalling 3; Slow 2 ] do
              yield $"layer: threads keep cells of their own in a block each takes ({label}, {describe manner})", ownCellsKept build manner
              yield $"layer: blocks are taken, handed to another thread by their handles and given back ({label}, {describe manner})", blocksPassed build manner

      for what, body in blockRefusals do
          yield $"layer: stopped by the fault: {what}", blockRefused (ForthBuild.allBlock 4) body

      for label, build in ownBuilds do
          for manner in manners do
              yield $"layer: runs of a block are sent as messages and taken into a block ({label}, {describe manner})", runsOfBlocks build manner

      for what, body in runRefusals do
          yield $"layer: stopped by the fault: {what}", runRefused body


      yield "host: the REPL design as a board top, typed at through the registers the build lays", boardAnswers
      for name, _ in OnBoard.replBoards do
          yield $"host: the REPL design emits for the {name}", boardEmits name

      for label, build in
          [ "every memory in block", ForthBuild.allBlock 4
            "every memory in LUTs", lutMemory 4
            "a table of sixteen threads on four slots, every memory in block", { ForthBuild.allBlock 4 with threads = 16; store = 256; stay = 200 }
            "a table of sixteen threads on four slots, every memory in LUTs", { lutMemory 4 with threads = 16; store = 256; stay = 200 } ] do
          yield $"host: Forth typed at a running core is compiled, appended and run, the stack kept from line to line ({label})", replAnswers build
          yield $"host: a thread is stopped, stepped, let go, caught at a breakpoint and continued, and held by the freeze ({label})", debugs build
          yield $"host: the debugger's commands typed at the prompt, with both stacks read and a line that reaches a break ({label})", consoleAnswers build
          yield $"host: two cores behind one prompt on a debug grid: lines go to the current core, a break names its core and freezes both ({label})", consoleOverCores build

      for label, build in
          [ "every memory in block", { ForthBuild.allBlock 2 with threads = 16; store = 256; stay = 60 }
            "every memory in LUTs", { lutMemory 2 with threads = 16; store = 256; stay = 60 } ] do
          yield
              $"host: five threads on two slots with a thread table: two at a break keep their slots, one is stepped there, and let go all five take turns ({label})",
              debugsCrowded build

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
              yield $"layer: seventy threads come and go, and a child made after them is reached by its name ({label}, {describe manner})", wraps build manner
              yield $"layer: a thread is made while three sit asleep, and each sitter is still reached by its name ({label}, {describe manner})", crowded build manner

              if build.threads >= 16 then
                  yield $"layer: twelve threads keep a count on their own stacks while a token goes round them ({label}, {describe manner})", keepers build manner
                  yield $"layer: six tokens at once round twelve threads, none missing a visit ({label}, {describe manner})", busy build manner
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
                      runs build threads manner ]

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
