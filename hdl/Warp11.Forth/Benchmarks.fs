/// Benchmarks: a program, the core and units it runs on, and how many
/// cycles and instructions it took to give its answer in the simulator.
/// `BENCHMARKS.md` is the log the rows go in.
module Warp11.Forth.Benchmarks

open Warp11
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer

let private cellWidth = 16
let private answerFields = [ "value", unsignedInt cellWidth ]

/// A fixed-point multiply for cells holding a number with twelve bits
/// after the point: the product at the same format, held at the largest or
/// smallest number when it does not fit.
let fractionBits = 12

let fixedMultiplierAs (name: string) : Fu.Fu<Expr * Expr, Expr> =
    let format = signedInt cellWidth
    let top = 2 * cellWidth - 1
    let kept = fractionBits + cellWidth - 1

    Fu.fu "multiply_fixed_saturating" (pins2 ("a", format) ("b", format)) (pins1 ("product", format)) (fun (a, b) ->
        let whole = wire $"{name}_whole" (2 * cellWidth)
        asUInt (mul a b) ==> whole
        let above = slice top kept whole
        let spare = top - kept + 1
        let fits = eq above (lit 0UL spare) ||| eq above (lit ((1UL <<< spare) - 1UL) spare)
        let negative = slice top top whole
        let held = mux negative (lit (1UL <<< (cellWidth - 1)) cellWidth) (lit ((1UL <<< (cellWidth - 1)) - 1UL) cellWidth)
        asSInt (mux fits (slice kept fractionBits whole) held))

/// The same multiply in software.
let fixedMultiply (a: int) (b: int) : int =
    let whole = (int64 a * int64 b) >>> fractionBits
    int (max -32768L (min 32767L whole))

type PlainPorts = { answer: StreamOutputPorts<Expr list> }

type FixedPorts =
    { answer: StreamOutputPorts<Expr list>
      multiply: SocketPorts<Expr * Expr, Expr> }

/// One benchmark: what it is called, its program, and the answer a
/// software model of it gives.
type Benchmark =
    { name: string
      /// What the row in the log should say about the run.
      notes: string
      threads: int
      slots: int
      /// Actors the core holds; none when the program has no handlers.
      rows: int
      depths: StackDepths
      fixedPoint: bool
      source: string
      expected: uint64 }

/// What a run measured.
type Measured =
    { benchmark: Benchmark
      cycles: int
      instructions: int
      answer: uint64
      fault: bool }

let private depthsOf (stack: int) = { data = stack; returns = stack; mailbox = 7; message = 4; outgoing = 128; incoming = 2 }

let private fibWords = ": fib ( n -- f ) dup 2 < if exit then dup 1 - fib swap 2 - fib + ;"

/// A thread of the ring: it passes a count on one lower, says so when the
/// count runs out in its hands, and passes a zero on and ends when one
/// comes, so the ring takes itself down and leaves its slots free.
let private ringWords =
    """
: relay ( next -- )
  >r begin
    receive ?dup 0= if with 0 r@ send r> drop end-thread then
    1 - ?dup 0= if 1 answer out with 0 r@ send receive drop r> drop end-thread then
    with dup r@ send drop
  again ;
: node ( first next -- ) swap with self over send drop relay ;
"""

let private ringBody (threads: int) (hops: int) =
    $"""
  self %d{threads - 1} begin
    >r with self over this-core spawn node drop receive r> 1 - dup 0=
  until drop
  with %d{hops} over send relay ;
"""

let fibonacci (n: int) : Benchmark =
    let rec fib (n: int) = if n < 2 then n else fib (n - 1) + fib (n - 2)

    { name = $"fib %d{n}"
      notes = "recursive, one thread"
      threads = 1
      slots = 4
      depths = depthsOf 31
      fixedPoint = false
      rows = 0
      source =
        $"""
: fib ( n -- f ) dup 2 < if exit then dup 1 - fib swap 2 - fib + ;
: main %d{n} fib answer out ;
"""
      expected = uint64 (fib n) &&& 0xFFFFUL }

/// `threads` threads each work out `fib n` and tell the first, which adds
/// them up.
let fibonacciThreads (threads: int) (n: int) : Benchmark =
    let rec fib (n: int) = if n < 2 then n else fib (n - 1) + fib (n - 2)

    { name = $"fib %d{n}, %d{threads} threads"
      notes = "each thread recursive, answers by message"
      threads = threads + 1
      slots = 16
      depths = depthsOf 31
      fixedPoint = false
      rows = 0
      source =
        $"""
: fib ( n -- f ) dup 2 < if exit then dup 1 - fib swap 2 - fib + ;
: worker ( parent -- ) %d{n} fib swap with over over send 2drop ;
: main
  %d{threads} begin with self this-core spawn worker 1 - dup 0= until drop
  0 %d{threads} begin swap receive + swap 1 - dup 0= until drop
  answer out ;
"""
      expected = uint64 (threads * fib n) &&& 0xFFFFUL }

/// A token passed round `threads` threads `hops` times.
let threadRing (threads: int) (hops: int) : Benchmark =
    { name = $"thread ring, %d{threads} threads, %d{hops} hops"
      notes = "one core, one-cell messages"
      threads = threads
      slots = (if threads <= 16 then 16 else 64)
      depths = depthsOf 15
      fixedPoint = false
      rows = 0
      source = ringWords + ": main" + ringBody threads hops
      expected = 1UL }

/// Where an actor's next in the ring comes from.
type RingNext =
    /// A cell of the actor's own, told to it before the token starts.
    | Kept
    /// Worked out from the actor's own name each time.
    | FromName

/// A token passed round `actors` actors `hops` times: each handler takes
/// one off the count and sends it on, and the one in whose hands it runs
/// out says so. The actors run on four slots.
let actorRing (actors: int) (hops: int) (next: RingNext) : Benchmark =
    let slots = 4
    let names = { ForthBuild.allBlock slots with rows = actors }.names cellWidth
    let named (row: int) = actorCell names { node = 0; row = row; generation = 0 }

    let source =
        match next with
        | Kept ->
            let links = String.concat "\n" [ for row in 0 .. actors - 1 -> $"  with %d{named ((row + 1) % actors)} %d{named row} tell link" ]

            $"""
own next

: pass ( n -- ) 1 - ?dup 0= if 1 answer out exit then with dup next own@ send drop ;
handler default

: link ( to -- ) next own! ;
handler

: main
{links}
  with %d{hops} %d{named 0} send ;
"""
        | FromName ->
            $"""
: pass ( n -- )
  1 - ?dup 0= if 1 answer out exit then
  with dup self %d{named 1 - named 0} + dup %d{named (actors - 1)} > if drop %d{named 0} then send drop ;
handler

: main with %d{hops} %d{named 0} send ;
"""

    { name =
        match next with
        | Kept -> $"actor ring, %d{actors} actors, %d{hops} hops"
        | FromName -> $"actor ring, %d{actors} actors, %d{hops} hops, the next from its own name"
      notes = "one core of four slots, one-cell messages"
      threads = actors
      slots = slots
      rows = actors
      depths = depthsOf 15
      fixedPoint = false
      source = source
      expected = 1UL }

/// `tokens` tokens at once round a ring of sixteen threads, `hops` hops
/// each: what a core gets through when its threads all have mail. A
/// seventeenth thread counts the tokens that have run out and answers.
let threadRingLoaded (tokens: int) (hops: int) : Benchmark =
    let slots = 32
    let collector = nameCell ((ForthBuild.allBlock slots).names cellWidth) { node = 0; creator = false; slot = 1; generation = 0 }
    let injected = String.replicate tokens $"  with %d{hops} over send\n"

    { name = $"thread ring, 16 threads, %d{tokens} tokens of %d{hops} hops"
      notes = "one core, one-cell messages, every token in flight at once"
      threads = 17
      slots = slots
      rows = 0
      depths = { depthsOf 15 with mailbox = 31 }
      fixedPoint = false
      source =
        $"""
: relay ( next -- )
  >r begin
    receive 1 - ?dup 0= if with 1 %d{collector} send else with dup r@ send drop then
  again ;
: node ( first next -- ) swap with self over send drop relay ;
: collector ( -- ) %d{tokens} begin receive drop 1 - dup 0= until drop 1 answer out ;
: main
  with this-core spawn collector
  self 15 begin
    >r with self over this-core spawn node drop receive r> 1 - dup 0=
  until drop
{injected}  relay ;
"""
      expected = 1UL }

/// The same load on sixteen actors that share `slots` slots: the first
/// thread tells each actor its next, starts the tokens and counts those
/// that have run out.
let actorRingLoaded (slots: int) (tokens: int) (hops: int) : Benchmark =
    let actors = 16
    let names = { ForthBuild.allBlock slots with rows = actors }.names cellWidth
    let named (row: int) = actorCell names { node = 0; row = row; generation = 0 }
    let first = nameCell names { node = 0; creator = false; slot = 0; generation = 0 }
    let links = String.concat "\n" [ for row in 0 .. actors - 1 -> $"  with %d{named ((row + 1) % actors)} %d{named row} tell link" ]
    let injected = String.concat "\n" [ for token in 0 .. tokens - 1 -> $"  with %d{hops} %d{named (token % actors)} send" ]

    { name = $"actor ring, 16 actors on %d{slots} slots, %d{tokens} tokens of %d{hops} hops"
      notes = "one core, one-cell messages, every token in flight at once"
      threads = actors
      slots = slots
      rows = actors
      depths = depthsOf 15
      fixedPoint = false
      source =
        $"""
own next

: pass ( n -- ) 1 - ?dup 0= if with 1 %d{first} send exit then with dup next own@ send drop ;
handler default

: link ( to -- ) next own! ;
handler

: main
{links}
{injected}
  %d{tokens} begin receive drop 1 - dup 0= until drop
  1 answer out ;
"""
      expected = 1UL }

let private mandelbrotColumns = 32
let private mandelbrotRows = 24
let private mandelbrotLimit = 32
let private mandelbrotStep = 384
let private mandelbrotLeft = -8192
let private mandelbrotTop = -4608

let private mandelbrotModel () : uint64 =
    let four = 4 <<< fractionBits

    let escape (cx: int) (cy: int) =
        let rec go (n: int) (x: int) (y: int) =
            let nextY = int (int16 (2 * fixedMultiply x y + cy))
            let y2 = fixedMultiply y y
            let x2 = fixedMultiply x x

            if uint16 (x2 + y2) >= uint16 four then n
            elif n + 1 = mandelbrotLimit then n + 1
            else go (n + 1) (int (int16 (x2 - y2 + cx))) nextY

        go 0 0 0

    [ for row in 0 .. mandelbrotRows - 1 do
          for column in 0 .. mandelbrotColumns - 1 -> escape (mandelbrotLeft + column * mandelbrotStep) (mandelbrotTop + row * mandelbrotStep) ]
    |> List.sum
    |> uint64
    |> (&&&) 0xFFFFUL

let private mandelbrotWords =
    $"""
%d{4 <<< fractionBits} constant four
%d{mandelbrotLimit} constant most
%d{mandelbrotStep} constant step
%d{mandelbrotLeft} constant left
%d{mandelbrotLeft + mandelbrotColumns * mandelbrotStep} constant right
%d{mandelbrotTop} constant top
%d{mandelbrotTop + mandelbrotRows * mandelbrotStep} constant bottom

: escape ( cx cy -- n )
  >r >r 0 0 0
  begin
    2dup multiply 2* r> r@ swap >r + >r
    dup multiply swap dup multiply
    2dup + four u< 0= if 2drop r> drop r> drop r> drop exit then
    swap - r> swap r@ + swap
    rot 1+ dup most = if nip nip r> drop r> drop exit then -rot
  again ;

: row ( cy -- sum )
  0 left
  begin
    dup >r rot dup >r escape + r> swap r>
    step + dup right =
  until drop nip ;
"""

/// The escape counts of a small frame added up, one thread.
let mandelbrot () : Benchmark =
    { name = $"mandelbrot %d{mandelbrotColumns}x%d{mandelbrotRows}, %d{mandelbrotLimit} iterations"
      notes = "one thread, fixed point, multiply served in place"
      threads = 1
      slots = 4
      depths = depthsOf 15
      fixedPoint = true
      rows = 0
      source =
        mandelbrotWords
        + """
: main
  0 top begin dup row rot + swap step + dup bottom = until drop
  answer out ;
"""
      expected = mandelbrotModel () }

/// The same frame, a thread a row, each telling the first its row's sum.
let mandelbrotThreads () : Benchmark =
    { name = $"mandelbrot %d{mandelbrotColumns}x%d{mandelbrotRows}, %d{mandelbrotLimit} iterations, a thread a row"
      notes = $"%d{mandelbrotRows} threads share one multiply"
      threads = mandelbrotRows + 1
      slots = 32
      depths = depthsOf 15
      fixedPoint = true
      rows = 0
      source =
        mandelbrotWords
        + $"""
: worker ( parent cy -- ) row swap with over over send 2drop ;
: main
  top begin with self over this-core spawn worker step + dup bottom = until drop
  0 %d{mandelbrotRows} begin swap receive + swap 1 - dup 0= until drop
  answer out ;
"""
      expected = mandelbrotModel () }

/// The core a benchmark runs on, in a parent that serves what it reaches
/// and passes its answer out.
let mutable benchSlice = (ForthBuild.allBlock 4).slice

let inParent (benchmark: Benchmark) =
    let build =
        { ForthBuild.allBlock benchmark.slots with
            slice = benchSlice
            rows = benchmark.rows
            mailPool = if benchmark.rows > 0 then max (8 * benchmark.slots) 64 else 8 * benchmark.slots }
    let answer = layoutOfList answerFields

    let tieOff (core: ForthCore<'ports>) =
        lit 0UL build.nodeBits ==> core.messages.node
        let arriving = core.messages.arriving.layout.pack core.messages.arriving.payload
        // The first thread is started as any is, by a message to the
        // core's thread creator: its address, then where the thread begins.
        let sent = reg "start_sent" 2
        let starting = wireBit "start_valid"
        bnot (eq sent 2UL) ==> starting
        starting ==> core.messages.arriving.valid
        mux (eq sent 0UL) core.address (lit 0UL cellWidth) ==> arriving[0]
        eq sent 1UL ==> arriving[1]
        If (starting &&& core.messages.arriving.ready) (fun () -> (sent + 1UL) ==> sent)
        lit 1UL 1 ==> (streamOfOutputPorts core.messages.leaving).ready

    defModule
        "ForthBenchmark"
        (fun p -> (streamOutputPortsAs p "answer" answer, p.outPort "fault" 1))
        (fun (answers, fault) ->
            if benchmark.rows > 0 then
                let kind =
                    forthKind "ForthBenchActors" cellWidth benchmark.depths (fun k ->
                        k.ownCells 2 (unsignedInt cellWidth)
                        { PlainPorts.answer = k.streamOut "answer" answerFields })

                let core = forthCore build kind (compile kind.kind benchmark.source) |> instanceNamed "core"
                tieOff core
                core.actors |> Option.iter (fun actors -> uint64 benchmark.rows ==> actors)
                core.fault ==> fault
                streamOfOutputPorts core.ports.answer |> streamSink answers
            elif benchmark.fixedPoint then
                let kind =
                    forthKind "ForthBenchFixed" cellWidth benchmark.depths (fun k ->
                        { answer = k.streamOut "answer" answerFields
                          multiply = k.socketFor "multiply" (fixedMultiplierAs "multiply_fixed") })

                let core = forthCore build kind (compile kind.kind benchmark.source) |> instanceNamed "core"
                tieOff core
                core.fault ==> fault
                streamOfOutputPorts core.ports.answer |> streamSink answers
                serveSocket core.ports.multiply (Fu.inPlace (fixedMultiplierAs "multiply_fixed"))
            else
                let kind = forthKind "ForthBenchPlain" cellWidth benchmark.depths (fun k -> { PlainPorts.answer = k.streamOut "answer" answerFields })
                let core = forthCore build kind (compile kind.kind benchmark.source) |> instanceNamed "core"
                tieOff core
                core.fault ==> fault
                streamOfOutputPorts core.ports.answer |> streamSink answers)

/// Run a benchmark in the simulator until it answers.
let measure (limit: int) (benchmark: Benchmark) : Measured =
    let sim = Sim((inParent benchmark).def, checkAsserts = true)
    sim.Reset()
    sim.Poke("answer_ready", 1UL)
    let mutable cycles = 0
    let mutable instructions = 0

    while sim.Peek "answer_valid" = 0UL && sim.Peek "fault" = 0UL && cycles < limit do
        if sim.Peek "core_completes" = 1UL then instructions <- instructions + 1
        sim.Tick()
        cycles <- cycles + 1

    { benchmark = benchmark
      cycles = cycles
      instructions = instructions
      answer = (if sim.Peek "answer_valid" = 1UL then sim.Peek "answer_value" else 0xFFFFFFFFUL)
      fault = sim.Peek "fault" = 1UL || sim.ViolationCount > 0 }

/// The smallest program that answers: what the harness itself costs.
let smallest () : Benchmark =
    { name = "smallest"
      notes = "one literal and the answer"
      threads = 1
      slots = 4
      depths = depthsOf 15
      fixedPoint = false
      rows = 0
      source = ": main 7 answer out ;"
      expected = 7UL }

/// What kinds of instruction a benchmark runs, and how long it goes
/// between one kind and the next: counted as the core completes each.
type Mix =
    { benchmark: Benchmark
      /// Instructions of each kind: literal, jump, branch, call, compute,
      /// external.
      counts: Map<string, int>
      /// Instructions between one external instruction and the next, on
      /// average: how long a thread runs before it reaches outside the core.
      betweenExternals: float
      /// Instructions in a row of one kind, on average.
      sameKindRun: float
      /// Instructions between one call, return or external and the next:
      /// how long a thread runs on a core with no return stack and no ports.
      betweenCallsAndExternals: float
      /// The share of runs between externals that are at least ten
      /// instructions long, by instructions.
      inLongRuns: float }

let instructionMix (limit: int) (benchmark: Benchmark) : Mix =
    let sim = Sim((inParent benchmark).def, checkAsserts = true)
    sim.Reset()
    sim.Poke("answer_ready", 1UL)
    let counts = System.Collections.Generic.Dictionary<string, int>()
    let mutable cycles = 0
    let mutable last = ""
    let mutable runs = 0
    let mutable total = 0
    let mutable externals = 0
    let mutable leaving = 0
    let mutable sinceExternal = 0
    let mutable inLong = 0

    while sim.Peek "answer_valid" = 0UL && sim.Peek "fault" = 0UL && cycles < limit do
        if sim.Peek "core_completes" = 1UL then
            let word = sim.Peek "core_instruction"

            let kind =
                if word &&& 0x8000UL <> 0UL then "literal"
                else
                    match (word >>> 13) &&& 3UL with
                    | 0UL -> "jump"
                    | 1UL -> "branch"
                    | 2UL -> "call"
                    | _ -> if word &&& 0x1000UL <> 0UL then "external" else "compute"

            counts[kind] <- (match counts.TryGetValue kind with | true, n -> n + 1 | _ -> 1)
            total <- total + 1
            if kind = "external" then
                externals <- externals + 1
                if sinceExternal >= 10 then inLong <- inLong + sinceExternal
                sinceExternal <- 0
            else
                sinceExternal <- sinceExternal + 1

            let returns = (kind = "compute" || kind = "external") && word &&& 0x800UL <> 0UL
            if kind = "external" || kind = "call" || returns then leaving <- leaving + 1
            if kind <> last then runs <- runs + 1
            last <- kind

        sim.Tick()
        cycles <- cycles + 1

    { benchmark = benchmark
      counts = counts |> Seq.map (fun pair -> pair.Key, pair.Value) |> Map.ofSeq
      betweenExternals = float total / float (max 1 externals)
      sameKindRun = float total / float (max 1 runs)
      betweenCallsAndExternals = float total / float (max 1 leaving)
      inLongRuns = float (inLong + (if sinceExternal >= 10 then sinceExternal else 0)) / float (max 1 total) }

/// A thread that takes one cell of two-cell messages, until its stack
/// overruns: what the core's fault is for.
let leaky () : Benchmark =
    { smallest () with
        name = "leaky"
        slots = 4
        source =
          """
: leaky ( parent -- ) >r with self r> send begin receive drop again ;
: main
  with self this-core spawn leaky
  receive >r
  20 begin dup while with 1 2 r@ send 1- repeat drop
  r> drop 2000 begin 1 - dup 0= until drop 7 answer out ;
"""
        expected = 7UL }

/// The set that is run and logged.
let all () : Benchmark list =
    [ fibonacci 24
      fibonacciThreads 4 21
      threadRing 16 1000
      actorRing 16 1000 Kept
      actorRing 16 1000 FromName
      threadRingLoaded 16 400
      actorRingLoaded 8 16 400
      mandelbrot ()
      mandelbrotThreads () ]

/// A word that calls itself gives the software's answer, a word that spawns
/// itself is not counted as calling itself, and one deeper than the stacks
/// its core was built with raises the core's fault.
let recursionChecks: (string * (unit -> string option)) list =
    let deep =
        { fibonacci 12 with
            name = "fib 12 on stacks four deep"
            depths = depthsOf 4 }

    let spawning =
        { smallest () with
            name = "a word that spawns itself"
            slots = 8
            source =
              """
: chain ( parent count -- )
  ?dup if 1 - with over over this-core spawn chain 2drop exit then
  with 9 over send drop ;
: main with self 3 this-core spawn chain receive answer out ;
"""
            expected = 9UL }

    let answers (benchmark: Benchmark) () =
        try
            let run = measure 200_000 benchmark

            if run.fault then Some "the fault is up"
            elif run.answer <> benchmark.expected then Some $"it answered %d{run.answer}, not %d{benchmark.expected}"
            else None
        with
        | ForthError message
        | Failure message -> Some message

    let windowed () =
        let kind =
            { name = "ForthWindowed"
              cellWidth = 16
              ports = [ Window("flags", 16, unsignedInt 1, ReadWrite) ] }

        try
            compile kind ": seen ( index -- flag ) flags@ ; : mark ( index -- ) 1 swap flags! ; : main begin 3 mark 3 seen drop again ;" |> ignore
            None
        with ForthError message -> Some message

    [ "language: reading a named window leaves the word read, writing one takes the word and the index", windowed
      "language: a word that calls itself gives the software's answer (fib 12)", answers (fibonacci 12)
      "language: a word that spawns itself is not calling itself", answers spawning
      "language: a word that calls itself deeper than its core's stacks raises the fault",
      (fun () ->
          try
              if (measure 200_000 deep).fault then None else Some "fib 12 on stacks four deep ran without a fault"
          with
          | ForthError message
          | Failure message -> Some message) ]

/// Run the set and print a row each, as the log's table has them. The
/// seconds are the cycles at `clockHz`.
let report (clockHz: float) (only: string) (limit: int) =
    for benchmark in smallest () :: leaky () :: all () |> List.filter (fun b -> b.name.Contains only) do
        let watch = System.Diagnostics.Stopwatch.StartNew()

        try
            let run = measure limit benchmark

            let verdict =
                if run.fault then "FAULT"
                elif run.answer <> benchmark.expected then $"WRONG: %d{run.answer}, not %d{benchmark.expected}"
                else "right"

            printfn
                $"| {benchmark.name} | %d{benchmark.threads} | %d{run.cycles} | %.3f{float run.cycles / clockHz * 1000.0} ms | %d{run.instructions} | %.3f{float run.instructions / float run.cycles} | {verdict} | {benchmark.notes} | (simulated in %.1f{watch.Elapsed.TotalSeconds} s)"
        with
        | ForthError message
        | Failure message -> printfn $"| {benchmark.name} | does not build: {message}"

// ---- the benchmarks on a board ---------------------------------------------

/// Cells on the board are 32 bits, so the problems others publish fit: the
/// 34th Fibonacci number, a picture 16,000 across, a ring of 503 threads.
let boardCellWidth = 32

/// Cores on the board, and threads each holds.
let boardCores = 16
let boardSlots = 32

/// The board's build: node numbers of five bits, for the cores, the
/// placing unit and the host's tap; reports, which the placing unit
/// spreads threads by; the small memories in LUTs, the block RAM left for
/// the stacks, the code and the mailboxes.
let boardBuild =
    { ForthBuild.allBlock boardSlots with
        nodeBits = 5
        reports = 8
        records = InLutMemory
        answers = InLutMemory
        ring = InLutMemory }

/// Bits after the point in a board cell's fixed-point number.
let boardFractionBits = 28

/// The fixed-point multiply at the board's cell: the product at the same
/// format, held at the largest or smallest number when it does not fit.
let boardMultiplierAs (name: string) : Fu.Fu<Expr * Expr, Expr> =
    let format = signedInt boardCellWidth
    let top = 2 * boardCellWidth - 1
    let kept = boardFractionBits + boardCellWidth - 1

    Fu.fu "multiply_fixed_saturating_32" (pins2 ("a", format) ("b", format)) (pins1 ("product", format)) (fun (a, b) ->
        let whole = wire $"{name}_whole" (2 * boardCellWidth)
        asUInt (mul a b) ==> whole
        let above = slice top kept whole
        let spare = top - kept + 1
        let fits = eq above (lit 0UL spare) ||| eq above (lit ((1UL <<< spare) - 1UL) spare)
        let negative = slice top top whole
        let held = mux negative (lit (1UL <<< (boardCellWidth - 1)) boardCellWidth) (lit ((1UL <<< (boardCellWidth - 1)) - 1UL) boardCellWidth)
        asSInt (mux fits (slice kept boardFractionBits whole) held))

/// The same multiply in software.
let boardMultiply (a: int32) (b: int32) : int32 =
    let whole = (int64 a * int64 b) >>> boardFractionBits
    int32 (max (int64 System.Int32.MinValue) (min (int64 System.Int32.MaxValue) whole))

/// The BYTE sieve's flags: 8,190 of them.
let sieveSize = 8190

/// A picture to work out: where it is, how fine, and the most iterations a
/// point may take.
type Picture =
    { columns: int
      rows: int
      /// The distance between points, as the board's fixed-point number.
      step: int32
      left: int32
      top: int32
      limit: int }

/// The small picture the simulator can finish.
let smallPicture =
    { columns = 32
      rows = 24
      step = 384 <<< 16
      left = -8192 <<< 16
      top = -4608 <<< 16
      limit = 32 }

/// The Benchmarks Game's picture: 16,000 square over -1.5 to 0.5 and -1 to
/// 1, fifty iterations. The step is the nearest the fixed point has to
/// two sixteen-thousandths.
let gamePicture =
    { columns = 16000
      rows = 16000
      step = int32 ((2L <<< boardFractionBits) / 16000L)
      left = int32 (-3L <<< (boardFractionBits - 1))
      top = int32 (-1L <<< boardFractionBits)
      limit = 50 }

/// A point's escape count in software, as the cores and the hardware
/// work it out: `limit` when the point never left.
let escapeCount (limit: int) (cx: int32) (cy: int32) : int =
    let four = uint32 (4L <<< boardFractionBits)
    let mutable n = 0
    let mutable x = 0
    let mutable y = 0
    let mutable going = true

    while going do
        let nextY = 2 * boardMultiply x y + cy
        let y2 = boardMultiply y y
        let x2 = boardMultiply x x

        if uint32 (x2 + y2) >= four then
            going <- false
        else
            n <- n + 1

            if n = limit then
                going <- false
            else
                x <- x2 - y2 + cx
                y <- nextY

    n

/// The escape counts of a picture added up, in software, as the cores
/// work them out; the low 32 bits.
let pictureModel (picture: Picture) : uint64 =
    let escape = escapeCount picture.limit

    let rowSums =
        Array.Parallel.init picture.rows (fun row ->
            let cy = picture.top + int32 row * picture.step
            let mutable sum = 0UL

            for column in 0 .. picture.columns - 1 do
                sum <- sum + uint64 (escape (picture.left + int32 column * picture.step) cy)

            sum)

    Array.sum rowSums &&& 0xFFFFFFFFUL

type BoardPorts =
    { answer: StreamOutputPorts<Expr list>
      multiply: SocketPorts<Expr * Expr, Expr>
      /// Where a thread is started to have it placed on whichever core is
      /// least busy.
      workers: Input
      /// The sieve's flags.
      flags: ForthWindow }

let private boardAnswer = [ "value", unsignedInt boardCellWidth ]

let private boardKind =
    forthKind "ForthBenchOnBoard" boardCellWidth { depthsOf 63 with mailbox = 7 } (fun k ->
        { answer = k.streamOut "answer" boardAnswer
          multiply = k.socketFor "multiply" (boardMultiplierAs "multiply_fixed")
          workers = k.destination "workers"
          flags = k.window "flags" (sieveSize + 1) (unsignedInt 1) ReadWrite })

/// The words that work a picture out, each named with `prefix`.
let private pictureWords (prefix: string) (picture: Picture) =
    $"""
%d{picture.limit} constant {prefix}most
%d{picture.step} constant {prefix}step
%d{picture.left} constant {prefix}left
%d{picture.top} constant {prefix}top
%d{picture.columns} constant {prefix}columns

: {prefix}escape ( cx cy -- n )
  >r >r 0 0 0
  begin
    2dup multiply 2* r> r@ swap >r + >r
    dup multiply swap dup multiply
    2dup + four u< 0= if 2drop r> drop r> drop r> drop exit then
    swap - r> swap r@ + swap
    rot 1+ dup {prefix}most = if nip nip r> drop r> drop exit then -rot
  again ;

: {prefix}row ( cy -- sum )
  0 {prefix}left {prefix}columns
  begin >r
    dup >r rot dup >r {prefix}escape + r> swap r>
    {prefix}step +
    r> 1 - dup 0=
  until drop drop nip ;

: {prefix}worker ( parent cy -- ) {prefix}row swap with over over send 2drop ;
"""

/// The BYTE sieve: the primes among the odd numbers its flags stand for,
/// counted ten times over.
let private sieveWords =
    $"""
%d{sieveSize} constant size
: fill-flags ( -- ) 0 begin 1 over flags! 1 + dup size = until drop ;
: strike ( prime k -- ) begin dup size < while 0 over flags! over + repeat 2drop ;
: pass ( -- count )
  fill-flags 0 0
  begin
    dup flags@ if dup dup + 3 + 2dup + strike swap 1 + swap then
    1 + dup size =
  until drop ;
"""

let private sieveModel () : uint64 =
    let flags = Array.create (sieveSize + 1) true
    let mutable count = 0

    for i in 0 .. sieveSize - 1 do
        if flags[i] then
            let prime = i + i + 3
            let mutable k = i + prime

            while k < sieveSize do
                flags[k] <- false
                k <- k + prime

            count <- count + 1

    uint64 count

/// One benchmark on the board: the word a thread is started at, what it
/// is, and the answer software gives.
type BoardEntry =
    { word: string
      what: string
      expected: unit -> uint64 }

let private fibOf (n: int) =
    let rec fib (n: int) : uint64 = if n < 2 then uint64 n else fib (n - 1) + fib (n - 2)
    fib n &&& 0xFFFFFFFFUL

let private ringsCount = 16
let private ringsThreads = 16
let private ringsHops = 3_000_000

let private ringThreads = 503
let private ringHops = 50_000_000
let private fibWorkers = 64
let private gameBatch = 320

/// Every benchmark in one program, each a word the host starts a thread
/// at. Every thread ends when its work is done, so one run leaves the
/// cores as it found them for the next.
let boardEntries: BoardEntry list =
    [ { word = "fib-24"; what = "recursive fib 24, one thread"; expected = fun () -> fibOf 24 }
      { word = "fib-34"; what = "recursive fib 34, one thread"; expected = fun () -> fibOf 34 }
      { word = "fib-four"; what = "fib 21 on each of four threads, one core"; expected = fun () -> 4UL * fibOf 21 }
      { word = "fib-cores"
        what = $"fib 30 on each of %d{fibWorkers} threads placed over the cores"
        expected = fun () -> (uint64 fibWorkers * fibOf 30) &&& 0xFFFFFFFFUL }
      { word = "fib-34x16"
        what = "recursive fib 34 on each of 16 threads, one placed on each core"
        expected = fun () -> (16UL * fibOf 34) &&& 0xFFFFFFFFUL }
      { word = "fib-34x64"
        what = "recursive fib 34 on each of 64 threads, four placed on each core"
        expected = fun () -> (64UL * fibOf 34) &&& 0xFFFFFFFFUL }
      { word = "sieve"; what = "BYTE sieve, 8,190 flags, ten passes, one thread"; expected = sieveModel }
      { word = "sieve-x16"
        what = "BYTE sieve, ten passes, on each of 16 threads, one placed on each core"
        expected = fun () -> 16UL * sieveModel () }
      { word = "ring"; what = "thread ring, 16 threads, 1,000 hops, one core"; expected = fun () -> 1UL }
      { word = "ring-503"
        what = $"thread ring, %d{ringThreads} threads placed over the cores, %d{ringHops} hops"
        expected = fun () -> 1UL }
      { word = "rings-small"; what = "2 rings of 8 threads, 100 hops each"; expected = fun () -> 2UL }
      { word = "rings"
        what = $"%d{ringsCount} rings of %d{ringsThreads} threads, one ring placed on each core, %d{ringsHops} hops each"
        expected = fun () -> uint64 ringsCount }
      { word = "mandel-one"; what = "mandelbrot 32x24, 32 iterations, one thread"; expected = fun () -> pictureModel smallPicture }
      { word = "mandel-rows"; what = "mandelbrot 32x24, 32 iterations, a thread a row, one core"; expected = fun () -> pictureModel smallPicture }
      { word = "mandel-cores"
        what = "mandelbrot 32x24, 32 iterations, a thread a row placed over the cores"
        expected = fun () -> pictureModel smallPicture }
      { word = "mandel-game"
        what = "mandelbrot 16,000 square, 50 iterations, a thread a row placed over the cores"
        expected = fun () -> pictureModel gamePicture } ]

let private boardRingWords (name: string) (destination: string) (threads: int) (hops: int) =
    $"""
: {name}node ( first next -- ) swap with self over send drop relay ;
: {name}
  self %d{threads - 1} begin
    >r with self over {destination} spawn {name}node drop receive r> 1 - dup 0=
  until drop
  with %d{hops} over send relay ;
"""

/// Several rings at once, each on the core its first thread is placed on:
/// that thread makes the rest of its ring where it is, and the thread whose
/// count runs out tells whoever started the rings.
let private ringsWords (name: string) (rings: int) (threads: int) (hops: int) =
    $"""
: {name}-node ( main next first -- ) with self over send drop relay-to ;
: {name}-master ( main -- )
  self %d{threads - 1} begin
    >r with 2dup self this-core spawn {name}-node drop receive r> 1 - dup 0=
  until drop
  with %d{hops} over send relay-to ;
: {name}
  %d{rings} begin with self workers spawn {name}-master 1 - dup 0= until drop
  0 %d{rings} begin swap receive + swap 1 - dup 0= until drop answer out ;
"""

let private boardSource =
    let collect (count: int) = $"0 %d{count} begin swap receive + swap 1 - dup 0= until drop answer out ;"

    String.concat
        "\n"
        [ $"%d{4L <<< boardFractionBits} constant four"
          fibWords
          ": fib-21 ( parent -- ) 21 fib swap with over over send 2drop ;"
          ": fib-30 ( parent -- ) 30 fib swap with over over send 2drop ;"
          ": fib-34w ( parent -- ) 34 fib swap with over over send 2drop ;"
          ": fib-34x16"
          "  16 begin with self workers spawn fib-34w 1 - dup 0= until drop"
          "  " + collect 16
          ": fib-34x64"
          "  64 begin with self workers spawn fib-34w 1 - dup 0= until drop"
          "  " + collect 64
          ": fib-24 24 fib answer out ;"
          ": fib-34 34 fib answer out ;"
          ": fib-four"
          "  4 begin with self this-core spawn fib-21 1 - dup 0= until drop"
          "  " + collect 4
          ": fib-cores"
          $"  %d{fibWorkers} begin with self workers spawn fib-30 1 - dup 0= until drop"
          "  " + collect fibWorkers
          sieveWords
          ": ten-passes ( -- count ) 0 10 begin swap drop pass swap 1 - dup 0= until drop ;"
          ": sieve ten-passes answer out ;"
          // A core has one set of flags, so a sieve thread a core: the
          // first is run here and the other fifteen are placed, which puts
          // one on each of the other cores.
          ": sieve-worker ( parent -- ) ten-passes swap with over over send 2drop ;"
          ": sieve-x16"
          "  15 begin with self workers spawn sieve-worker 1 - dup 0= until drop"
          "  ten-passes 15 begin swap receive + swap 1 - dup 0= until drop answer out ;"
          """
: relay ( next -- )
  >r begin
    receive ?dup 0= if with 0 r@ send r> drop end-thread then
    1 - ?dup 0= if 1 answer out with 0 r@ send receive drop r> drop end-thread then
    with dup r@ send drop
  again ;
"""
          """
: relay-to ( main next -- )
  >r begin
    receive ?dup 0= if with 0 r@ send r> drop drop end-thread then
    1 - ?dup 0= if with 1 over send with 0 r@ send receive drop r> drop drop end-thread then
    with dup r@ send drop
  again ;
"""
          ringsWords "rings-small" 2 8 100
          ringsWords "rings" ringsCount ringsThreads ringsHops
          boardRingWords "ring" "this-core" 16 1000
          boardRingWords "ring-503" "workers" ringThreads ringHops
          pictureWords "small-" smallPicture
          ": mandel-one 0 small-top 24 begin >r dup small-row rot + swap small-step + r> 1 - dup 0= until drop drop answer out ;"
          ": mandel-rows"
          "  small-top 24 begin >r with self over this-core spawn small-worker small-step + r> 1 - dup 0= until drop drop"
          "  " + collect 24
          ": mandel-cores"
          "  small-top 24 begin >r with self over workers spawn small-worker small-step + r> 1 - dup 0= until drop drop"
          "  " + collect 24
          pictureWords "game-" gamePicture
          // A batch of rows is started, then its sums are taken, so the
          // threads waiting never outnumber the cores' slots.
          ": game-batch ( sum cy -- sum cy )"
          $"  %d{gameBatch} begin >r with self over workers spawn game-worker game-step + r> 1 - dup 0= until drop"
          $"  swap %d{gameBatch} begin >r receive + r> 1 - dup 0= until drop swap ;"
          $": mandel-game 0 game-top %d{gamePicture.rows / gameBatch} begin >r game-batch r> 1 - dup 0= until drop drop answer out ;"
          ": main ;" ]

let private boardProgram =
    lazy (compileWith boardKind.kind boardSource (boardEntries |> List.map (fun entry -> entry.word)))

/// What the host sets and reads.
type BoardIo =
    { /// Where the thread the host starts begins: a benchmark's word.
      entry: Expr
      start: Expr
      cycles: Expr -> unit
      cyclesHigh: Expr -> unit
      answer: Expr -> unit
      finished: Expr -> unit
      fault: Expr -> unit
      undelivered: Expr -> unit }

/// `cores` cores on a grid with a placing unit, started and timed by the
/// host: `start` starts a thread at `entry` on the first core, and the
/// count runs from then until any core answers. One core is the same
/// design small enough to simulate the long runs on.
let boardDesignOf (cores: int) : BoardTop.Design =
    let build = boardBuild
    let program = boardProgram.Value

    BoardTop.design
        (if cores = boardCores then "ForthBench" else $"ForthBench%d{cores}")
        (fun n ->
            { entry = n.valueIn ("entry", unsignedInt 16)
              start = n.pulseIn "start"
              cycles = n.valueOut ("cycles", unsignedInt 32)
              cyclesHigh = n.valueOut ("cycles_high", unsignedInt 32)
              answer = n.valueOut ("answer", unsignedInt boardCellWidth)
              finished = n.valueOut ("finished", unsignedInt 1)
              fault = n.valueOut ("fault", unsignedInt 1)
              undelivered = n.valueOut ("undelivered", unsignedInt 1) })
        (fun io ->
            let cluster =
                Cluster.cluster build boardKind program cores (fun ports -> ports.answer) [] io.start (pad boardCellWidth io.entry)

            for at, core in List.indexed cluster.cores do
                cluster.workers ==> core.ports.workers
                serveSocket core.ports.multiply (Fu.inPlace (boardMultiplierAs $"multiply_fixed_%d{at}") >> connectAs Connection.Forward)

                // A set of flags a core, in a block of its own.
                let flags = blockMem $"sieve_flags_%d{at}" (bitsToHold sieveSize) 1
                serveWindow core.ports.flags (blockReadWindow $"sieve_flags_read_%d{at}" flags) (memWriteWindow flags)

            let answering = wire "bench_answering" boardCellWidth

            let chosen =
                List.foldBack
                    (fun (answer: Stream<Expr list>) (otherwise: Expr) ->
                        let cell = (answer.layout.pack answer.payload)[0]
                        mux answer.valid cell otherwise)
                    cluster.answers
                    (lit 0UL boardCellWidth)

            chosen ==> answering

            let running = regBit "bench_running"
            let finished = regBit "bench_finished"
            let cycles = reg "bench_cycles" 64
            let answer = reg "bench_answer" boardCellWidth

            ifElse
                [ io.start,
                  (fun () ->
                      1UL ==> running
                      0UL ==> finished
                      0UL ==> cycles)
                  running &&& cluster.answering,
                  (fun () ->
                      0UL ==> running
                      1UL ==> finished
                      answering ==> answer)
                  running, (fun () -> (cycles + 1UL) ==> cycles) ]

            io.cycles (slice 31 0 cycles)
            io.cyclesHigh (slice 63 32 cycles)
            io.answer answer
            io.finished finished
            io.fault cluster.fault
            io.undelivered cluster.undelivered)

/// The board the benchmarks are built for. Moving them is this line.
let board = kv260

let boardTop () : BoardTop.BoardTop = BoardTop.boardTop board viaRegisters (boardDesignOf boardCores)

/// The same design with one core, for the simulator.
let boardTopOfOne () : BoardTop.BoardTop = BoardTop.boardTop board viaRegisters (boardDesignOf 1)

/// What one benchmark measured where it ran.
type BoardRun =
    { entry: BoardEntry
      cycles: uint64
      answer: uint64
      fault: bool
      undelivered: bool }

/// Run every benchmark whose word is in `only` (all of them when it is
/// empty) through `client`: set where it starts, start it, wait until it
/// has answered, read the count.
let runThrough (client: AxiLiteClient) (top: BoardTop.BoardTop) (only: string list) (tries: int) (each: BoardRun -> unit) =
    let program = boardProgram.Value

    let entry (name: string) =
        match top.registers |> List.tryFind (fst >> (=) name) with
        | Some(_, entry) -> entry
        | None -> failwith $"'{top.name}' has no register called '{name}'"

    let read (name: string) = client.read32 (entry name).offset

    for benchmark in boardEntries do
        if only.IsEmpty || List.contains benchmark.word only then
            let address = program.words |> List.find (fst >> (=) benchmark.word) |> snd
            client.write32 (entry "entry").offset (uint64 address)
            client.write32 (entry "start").offset 1UL

            let rec wait (left: int) =
                if read "finished" = 0UL then
                    if left = 0 then
                        let soFar = read "cycles"
                        failwith $"'{benchmark.word}' had not answered after %d{tries} looks; cycles so far %d{soFar}"

                    wait (left - 1)

            wait tries

            each
                { entry = benchmark
                  cycles = (read "cycles_high" <<< 32) ||| read "cycles"
                  answer = read "answer"
                  fault = read "fault" <> 0UL
                  undelivered = read "undelivered" <> 0UL }

/// A row for a run, as the log has them.
let printRun (clockHz: float) (run: BoardRun) =
    let expected = run.entry.expected ()

    let verdict =
        if run.fault then "FAULT"
        elif run.answer <> expected then $"WRONG: %d{run.answer}, not %d{expected}"
        elif run.undelivered then "right, but a message went undelivered"
        else "right"

    printfn $"| {run.entry.word} | {run.entry.what} | %d{run.cycles} | %.3f{float run.cycles / clockHz * 1000.0} ms | {verdict} |"
