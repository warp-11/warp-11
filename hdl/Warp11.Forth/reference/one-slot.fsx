// The core with one slot (OneSlot.fs) on the benchmarks a single thread
// runs: recursive fib, the BYTE sieve and the 32 by 24 Mandelbrot, the
// words as Benchmarks.fs has them. Each is started on the core in the
// simulator and its answer held to the software model's; the cycles are
// from the start being taken to the answer. With a directory it also
// writes the core alone as Verilog, and the existing core with two slots
// for the same kind and program beside it, for their area. Build
// Warp11.Forth first.
// `--slow n` puts n stages more between the core and the multiply, a
// unit that takes that long; `--patience n` is the cycles a thread waits
// for a port before it leaves the core to another (zero, the default:
// however long).
//   dotnet fsi one-slot.fsx [fib-24 | fib-34 | sieve | mandel-one | fib-four | mixed]... [--block] [--slow n] [--patience n] [--emit <directory>]
#r "../bin/Debug/net10.0/Warp11.dll"
#r "../bin/Debug/net10.0/Warp11.Forth.dll"
open Warp11
open Warp11.Forth
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer
open Warp11.Forth.OneSlot

type BenchPorts =
    { answer: StreamOutputPorts<Expr list>
      multiply: SocketPorts<Expr * Expr, Expr>
      flags: ForthWindow }

let depths = { data = 63; returns = 63; mailbox = 7; message = 4; outgoing = 128; incoming = 2 }

let kind : ForthKind<BenchPorts> =
    forthKind "OneSlotBench" Benchmarks.boardCellWidth depths (fun k ->
        { answer = k.streamOut "answer" [ "value", unsignedInt Benchmarks.boardCellWidth ]
          multiply = k.socketFor "multiply" (Benchmarks.boardMultiplierAs "multiply_fixed")
          flags = k.window "flags" (Benchmarks.sieveSize + 1) (unsignedInt 1) ReadWrite })

let picture = Benchmarks.smallPicture

let source =
    $"""
%d{4L <<< Benchmarks.boardFractionBits} constant four
: fib ( n -- f ) dup 2 < if exit then dup 1 - fib swap 2 - fib + ;
: fib-21 21 fib answer out ;
: fib-24 24 fib answer out ;
: fib-34 34 fib answer out ;

%d{Benchmarks.sieveSize} constant size
: fill-flags ( -- ) 0 begin 1 over flags! 1 + dup size = until drop ;
: strike ( prime k -- ) begin dup size < while 0 over flags! over + repeat 2drop ;
: pass ( -- count )
  fill-flags 0 0
  begin
    dup flags@ if dup dup + 3 + 2dup + strike swap 1 + swap then
    1 + dup size =
  until drop ;
: ten-passes ( -- count ) 0 10 begin swap drop pass swap 1 - dup 0= until drop ;
: sieve ten-passes answer out ;

%d{picture.limit} constant small-most
%d{picture.step} constant small-step
%d{picture.left} constant small-left
%d{picture.top} constant small-top
%d{picture.columns} constant small-columns

: small-escape ( cx cy -- n )
  >r >r 0 0 0
  begin
    2dup multiply 2* r> r@ swap >r + >r
    dup multiply swap dup multiply
    2dup + four u< 0= if 2drop r> drop r> drop r> drop exit then
    swap - r> swap r@ + swap
    rot 1+ dup small-most = if nip nip r> drop r> drop exit then -rot
  again ;

: small-row ( cy -- sum )
  0 small-left small-columns
  begin >r
    dup >r rot dup >r small-escape + r> swap r>
    small-step +
    r> 1 - dup 0=
  until drop drop nip ;

: mandel-one 0 small-top %d{picture.rows} begin >r dup small-row rot + swap small-step + r> 1 - dup 0= until drop drop answer out ;
: main ;
"""

let entries = [ "fib-21"; "fib-24"; "fib-34"; "sieve"; "mandel-one" ]
let threads = 4
let program = compileFor (OneSlot { threads = threads; rings = 16 * threads + 256 }) kind.kind source entries
let addressOf (word: string) = program.words |> List.find (fst >> (=) word) |> snd

let arguments = List.ofArray fsi.CommandLineArgs[1..]

/// The stacks in LUT memory, as the existing core's board builds have
/// them, or in block RAM with `--block`.
let stacks = if List.contains "--block" arguments then InBlock else InLutMemory

let numberAfter (flag: string) =
    match arguments |> List.tryFindIndex ((=) flag) with
    | Some at -> int arguments[at + 1]
    | None -> 0

let slow = numberAfter "--slow"
let patience = numberAfter "--patience"

let build =
    { threads = threads
      slice = 256
      patience = patience
      table = InLutMemory
      dataStack = stacks
      returnStack = stacks
      cells = InBlock }

type TopIo =
    { start: StreamInputPorts<Expr list>
      valid: Expr
      value: Expr
      fault: Expr
      idle: Expr }

let top =
    defModule
        "OneSlotBenchTop"
        (fun p ->
            { start = streamInputPortsAs p "start" (layoutOfList [ "entry", unsignedInt Instructions.addressWidth ])
              valid = p.outPort "answer_valid" 1
              value = p.outPort "answer_value" Benchmarks.boardCellWidth
              fault = p.outPort "fault" 1
              idle = p.outPort "idle" 1 })
        (fun (io: TopIo) ->
            let core = forthOneSlot build kind program |> instanceNamed "core"
            streamSource io.start |> streamToInputPorts core.start
            let answer = streamOfOutputPorts core.ports.answer
            lit 1UL 1 ==> answer.ready
            answer.valid ==> io.valid
            (answer.layout.pack answer.payload)[0] ==> io.value
            let delayed (results: Stream<Expr>) = (results, [ 1..slow ]) ||> List.fold (fun stream _ -> connectAs Connection.Forward stream)
            serveSocket core.ports.multiply (Fu.inPlace (Benchmarks.boardMultiplierAs "multiply_fixed_0") >> connectAs Connection.Forward >> delayed)
            let flags = blockMem "sieve_flags" (bitsToHold Benchmarks.sieveSize) 1
            serveWindow core.ports.flags (blockReadWindow "sieve_flags_read" flags) (memWriteWindow flags)
            core.fault ==> io.fault
            core.idle ==> io.idle)

let rec fib (n: int) : uint64 = if n < 2 then uint64 n else fib (n - 1) + fib (n - 2)

/// What a run starts, a thread each, and the answers it should give.
let runs =
    [ "fib-24", [ "fib-24" ], [ fib 24 ]
      "fib-34", [ "fib-34" ], [ fib 34 ]
      "sieve", [ "sieve" ], [ 1899UL ]
      "mandel-one", [ "mandel-one" ], [ Benchmarks.pictureModel picture ]
      "fib-four", [ "fib-21"; "fib-21"; "fib-21"; "fib-21" ], [ fib 21; fib 21; fib 21; fib 21 ]
      "mixed", [ "mandel-one"; "fib-21"; "fib-21"; "fib-21" ], [ Benchmarks.pictureModel picture; fib 21; fib 21; fib 21 ] ]

let run (name: string) (words: string list) (expected: uint64 list) =
    let sim = Sim(top.def, checkAsserts = true)
    sim.Reset()
    let answers = ResizeArray<uint64>()
    let mutable cycles = 0
    let mutable waiting = words

    let step () =
        if sim.Peek "answer_valid" = 1UL then answers.Add(sim.Peek "answer_value")
        sim.Tick()
        if answers.Count < expected.Length then cycles <- cycles + 1

    while answers.Count < expected.Length && cycles < 400_000_000 && sim.Peek "fault" = 0UL do
        match waiting with
        | word :: rest ->
            sim.Poke("start_entry", uint64 (addressOf word))
            sim.Poke("start_valid", 1UL)
            let taken = sim.Peek "start_ready" = 1UL
            step ()
            if taken then waiting <- rest
            if waiting.IsEmpty then sim.Poke("start_valid", 0UL)
        | [] -> step ()

    let verdict =
        if sim.Peek "fault" = 1UL then "FAULT"
        elif sim.ViolationCount > 0 then "one of the design's own claims failed"
        elif List.sort (List.ofSeq answers) = List.sort expected then "right"
        else $"WRONG: %A{List.ofSeq answers}, not %A{expected}"

    printfn $"{name}: %d{cycles} cycles; {verdict}"

/// A benchmark of `Benchmarks.fs`, written for the other core, compiled
/// for this one unchanged and run from `main`.
type BenchmarkIo =
    { valid: Expr
      value: Expr
      fault: Expr }

let benchmarkTop (benchmark: Benchmarks.Benchmark) (threadsHeld: int) =
    let cellWidth = 16
    let answerFields = [ "value", unsignedInt cellWidth ]
    let target = OneSlot { threads = threadsHeld; rings = 16 * threadsHeld + 256 }
    let built = { build with threads = threadsHeld }

    defModule
        "OneSlotBenchmark"
        (fun p ->
            { valid = p.outPort "answer_valid" 1
              value = p.outPort "answer_value" cellWidth
              fault = p.outPort "fault" 1 })
        (fun (io: BenchmarkIo) ->
            let started = regBit "started"
            1UL ==> started

            let tie (core: OneSlotCore<'ports>) (answer: StreamOutputPorts<Expr list>) =
                bnot started ==> core.start.valid
                lit 0UL Instructions.addressWidth ==> (core.start.layout.pack core.start.payload)[0]
                let answers = streamOfOutputPorts answer
                lit 1UL 1 ==> answers.ready
                answers.valid ==> io.valid
                (answers.layout.pack answers.payload)[0] ==> io.value
                core.fault ==> io.fault

            if benchmark.fixedPoint then
                let kind =
                    forthKind "OneSlotBenchFixed" cellWidth benchmark.depths (fun k ->
                        ({ answer = k.streamOut "answer" answerFields
                           multiply = k.socketFor "multiply" (Benchmarks.fixedMultiplierAs "multiply_fixed") }
                        : Benchmarks.FixedPorts))

                let program = compileFor target kind.kind benchmark.source []
                let core = forthOneSlot built kind program |> instanceNamed "core"
                tie core core.ports.answer
                serveSocket core.ports.multiply (Fu.inPlace (Benchmarks.fixedMultiplierAs "multiply_fixed"))
            else
                let kind = forthKind "OneSlotBenchPlain" cellWidth benchmark.depths (fun k -> ({ answer = k.streamOut "answer" answerFields }: Benchmarks.PlainPorts))
                let program = compileFor target kind.kind benchmark.source []
                let core = forthOneSlot built kind program |> instanceNamed "core"
                tie core core.ports.answer)

let benchmarks =
    [ "fib-threads", Benchmarks.fibonacciThreads 4 21, 8
      "ring", Benchmarks.threadRing 16 1000, 32
      // The collector's name is written into this program as the other
      // core makes names; here a name is the thread's number, and the
      // collector is the second thread made.
      "ring-loaded",
      (let loaded = Benchmarks.threadRingLoaded 16 400
       { loaded with source = System.Text.RegularExpressions.Regex.Replace(loaded.source, @"with 1 \d+ send", "with 1 1 send") }),
      32
      "mandel-threads", Benchmarks.mandelbrotThreads (), 32 ]

let runBenchmark (name: string) (benchmark: Benchmarks.Benchmark) (threadsHeld: int) =
    let sim = Sim((benchmarkTop benchmark threadsHeld).def, checkAsserts = true)
    sim.Reset()
    let mutable cycles = 0
    let mutable instructions = 0

    let traced = numberAfter "--trace"
    let mutable quiet = 0

    while sim.Peek "answer_valid" = 0UL && sim.Peek "fault" = 0UL && cycles < (match numberAfter "--limit" with 0 -> 200_000_000 | limit -> limit) && quiet < 100_000 do
        if cycles < traced then
            let peek (signal: string) = sim.Peek $"core_{signal}"
            eprintfn $"""%6d{cycles} run %d{peek "running"} thread %d{peek "thread"} pc %4d{peek "pc"} top %6d{peek "top"} dp %d{peek "data_pointer"} rp %d{peek "return_pointer"} done %d{peek "completes"} hold %d{peek "holding"} staged %d{peek "staged_valid"}/%d{peek "staged_thread"} woken %d{peek "woken_count"} queue %d{peek "run_count"} marks %d{peek "marks"}"""

        if sim.Peek "core_completes" = 1UL then
            instructions <- instructions + 1
            quiet <- 0
        else
            quiet <- quiet + 1

        sim.Tick()
        cycles <- cycles + 1

    let answer = sim.Peek "answer_value"

    let verdict =
        if sim.Peek "fault" = 1UL then "FAULT"
        elif sim.ViolationCount > 0 then "one of the design's own claims failed"
        elif sim.Peek "answer_valid" = 0UL then "no answer"
        elif answer = benchmark.expected then "right"
        else $"WRONG: %d{answer}, not %d{benchmark.expected}"

    printfn $"{name}: %d{cycles} cycles, %d{instructions} instructions; {verdict}"

for name, benchmark, threadsHeld in benchmarks do
    if List.contains name arguments then runBenchmark name benchmark threadsHeld

match arguments |> List.tryFindIndex ((=) "--emit") with
| Some at ->
    let directory = arguments[at + 1]
    System.IO.Directory.CreateDirectory directory |> ignore
    let name = if stacks = InBlock then "one-slot-block.v" else "one-slot.v"
    System.IO.File.WriteAllText(System.IO.Path.Combine(directory, name), emitDesign (forthOneSlot build kind program).def + "\n")

    let twoSlots =
        { ForthBuild.allBlock 2 with
            records = InLutMemory
            dataStack = InLutMemory
            returnStack = InLutMemory
            answers = InLutMemory
            ring = InLutMemory
            tables = InLutMemory }

    System.IO.File.WriteAllText(System.IO.Path.Combine(directory, "two-slots.v"), emitDesign (forthCore twoSlots kind program).def + "\n")
| None ->
    for name, words, expected in runs do
        let named = arguments |> List.filter (fun argument -> runs |> List.exists (fun (run, _, _) -> run = argument))
        let others = arguments |> List.exists (fun argument -> benchmarks |> List.exists (fun (run, _, _) -> run = argument))

        if (named.IsEmpty && not others) || List.contains name named then
            run name words expected
