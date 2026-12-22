/// The living checks: the encoding, the compiler's refusals, each program
/// against what it must compute on the twin alone, and the layer beside
/// the twin at every completed instruction.
module Warp11.Forth.Main

open Warp11
open Warp11.Forth.Instructions
open Warp11.Forth.Ports
open Warp11.Forth.Twin
open Warp11.Forth.Compiler
open Warp11.Forth.Bench
open Warp11.Forth.Programs
open Warp11.Forth.Cases

/// What is wrong, if anything, where a check that throws is a check that
/// fails.
let private outcomeOf (run: unit -> string option) : string option =
    try
        run ()
    with
    | ForthError message -> Some $"refused: {message}"
    | StackFault message -> Some $"stack fault: {message}"
    | Kernels.KernelError(line, message) -> Some $"refused: line %d{line}: {message}"
    | Failure message -> Some $"failed: {message}"

let private shown (name: string) (outcome: string option) : bool =
    match outcome with
    | None ->
        printfn $"  ok    {name}"
        true
    | Some problem ->
        printfn $"  FAIL  {name}\n        {problem}"
        false

let private encodingRoundTrips () =
    let moves = [ -1; 0; 1 ]
    let flags = [ false; true ]

    let every =
        [ for value in [ 0; 1; 0x7FFF ] -> Literal value
          for address in [ 0; 1; 0x1FFF ] do
              yield Jump address
              yield Branch address
              yield Call address
          for operation in operations do
              for returns in flags do
                  for writeNext in flags do
                      for writeReturn in flags do
                          for dataMove in moves do
                              for returnMove in moves ->
                                  Compute
                                      { operation = operation
                                        returns = returns
                                        writeNext = writeNext
                                        writeReturn = writeReturn
                                        dataMove = dataMove
                                        returnMove = returnMove }
          for index in [ 0; 1; externalOperationsMost - 1 ] do
              for returns in flags do
                  for takesResult in flags do
                      for dataMove in moves ->
                          External
                              { index = index
                                returns = returns
                                takesResult = takesResult
                                dataMove = dataMove }
          for writes in flags do
              for place, absolute, inUse in [ None, false, false; None, true, false; None, false, true; Some 1, false, false; Some 31, false, false; Some 31, false, true ] do
                  for returns in flags ->
                      Own
                          { writes = writes
                            place = place
                            returns = returns
                            absolute = absolute
                            inUse = inUse } ]

    every
    |> List.tryPick (fun instruction ->
        let word = encode instruction

        if word < 0 || word > 0xFFFF then Some $"%A{instruction} encodes outside 16 bits"
        elif decode word <> Some instruction then Some $"%A{instruction} encodes to 0x%04x{word}, which decodes to %A{decode word}"
        else None)

/// A kind with nothing to reach: its threads keep cells of their own.
let private keepingKind =
    { name = "ForthKeeping"
      cellWidth = 16
      ports = [] }

let private keepingSource =
    """
8 4 allocator room
own total
own last
3 own each

: add ( a b -- ) + dup last own!  total own@ + total own! ;
: third ( n -- ) each 2 + own! ;
: fetched ( -- n ) each 2 + own@ ;
: keeper ( a b -- ) room own-block  0 total own!  2dup add add  5 third  fetched total own@ + total own! ;
: main ( -- ) ;
"""

/// A thread on the twin keeps cells under its stack: named ones, and one
/// reached at a place it works out.
let private ownCellsOnTheTwin () =
    let program = compileWith keepingKind keepingSource [ "keeper" ]
    let twin = twinOf keepingKind program
    let bench = Bench(keepingKind, Prompt, [], [])
    let keeper = program.words |> List.find (fst >> (=) "keeper") |> snd

    let rec run (state: TwinState) (left: int) =
        if state.ended || left = 0 then
            state
        else
            bench.Prepare()
            let drive = Twin.drive twin state
            let answer = bench.Answer drive
            bench.Commit(drive, answer)
            run (step twin state answer) (left - 1)

    let ended = run (startAt twin keeper [ 3UL; 4UL ]) 1000
    let cells = ended.own |> Option.map List.ofArray |> Option.defaultValue []

    if program.owned <> [ "total", 0; "last", 1; "each", 2 ] || program.ownCells <> 5 then
        Some $"own cells are placed %A{program.owned}, %d{program.ownCells} in all"
    elif not ended.ended then Some "the thread did not end"
    elif cells[0] <> 19UL || cells[1] <> 7UL || cells[4] <> 5UL then Some $"the thread left its cells %A{cells}; they must be 19, 7 and at the fifth 5"
    elif ended.dataPointer <> 0 then Some $"the thread ended with its stack at %d{ended.dataPointer}"
    else None

/// A program the compiler must refuse, and a phrase its refusal must carry.
let private refusals =
    let plain = operationsKind 16

    [ "a stack comment whose counts are wrong", plain, ": twice ( n -- n n n ) dup ; : main begin 1 twice 2drop again ;", "says"
      "an `if` whose sides leave different depths", plain, ": main begin 1 if 2 then again ;", "two sides"
      "a bare `?dup`", plain, ": main begin 1 ?dup drop again ;", "?dup"
      "a loop that does not leave the stack as it found it", plain, ": main begin 1 again ;", "loop"
      "a port the core kind does not have", plain, ": main begin missing in again ;", "not a word"
      "a stream used without its direction", plain, ": main begin pair drop again ;", "stream in"
      "`*` with no multiply socket", plain, ": main begin 2 3 * drop again ;", "socket"
      "a variable with no data window", plain, "variable x : main begin x drop again ;", "window"
      "a word that calls itself with no stack comment", plain, ": down 1- dup if down then ; : main begin 3 down drop again ;", "stack comment"
      "an entry word that takes cells", plain, ": main drop ;", "empty stack"
      "a word that returns with its own cells on the return stack", plain, ": keep ( n -- ) >r ; : main begin 1 keep again ;", "return stack"
      "a program with no entry word", plain, ": other ( -- ) ;", "main"
      "an own cell with a word's name", plain, "own x : x ; : main ;", "another name"
      "an own cell declared twice", plain, "own x own x : main ;", "more than once"
      "an own cell of no cells", plain, "0 own x : main ;", "one at least"
      "`own@` in a program with no own cells", plain, ": main begin 1 own@ drop again ;", "declares none"
      "own cells and no allocator", plain, "own y : main ;", "no allocator"
      "a named cell past the first 32 of its block", plain, "40 8 allocator a 32 own run own late : main a own-block late own@ drop ;", "first 32"
      "`use` in a program with no allocator", plain, ": main begin 5 use again ;", "declares none"
      "`own-block` with no allocator named", plain, "4 4 allocator a own y : main own-block ;", "allocator's name"
      "`free` in a program with no allocator", plain, ": main begin 5 free again ;", "declares none"
      "an allocator with a word's name", plain, "4 4 allocator a : a ; : main ;", "another name"
      "an allocator with no numbers", plain, "allocator a : main ;", "two numbers"
      "`handler`, which is gone", plain, ": h ( -- ) ; handler : main ;", "handler"
      "a slider with three numbers", plain, "1 10 1 slider n : main ;", "four numbers"
      "a slider that starts outside its range", plain, "1 10 1 11 slider n : main ;", "between the two"
      "a monitor of what is not a variable", plain, "monitor n : main ;", "not a variable"
      "a button of what is not a word", plain, "button go : main ;", "not a word"
      "`forever` with no button after it", plain, "variable n forever monitor n : main ;", "followed by `button`"
      "a variable declared twice, once by a slider", plain, "variable n 1 10 1 5 slider n : main ;", "twice over" ]

let private refuses (kind: ForthKind) (source: string) (phrase: string) () =
    try
        compile kind source |> ignore
        Some "it compiled"
    with ForthError message ->
        if message.Contains phrase then None else Some $"refused for another reason: {message}"

let private limit = 2_000_000

let private finishedAt (case: Case) (bench: Bench) = (bench.Delivered case.output).Length >= case.expected.Length

let private twinComputes (case: Case) (manner: Manner) () =
    let twin = twinOf case.kind (compile case.kind case.source)
    let bench = Bench(case.kind, manner, case.feeds, case.served)
    runTwin twin bench limit (finishedAt case) |> ignore
    firstDifference case.expected (bench.Delivered case.output)

/// The deepest each stack got in a run of the twin, against what the
/// compiler derived.
let private depthsHold (case: Case) () =
    let program = compile case.kind case.source
    let twin = twinOf case.kind program
    let bench = Bench(case.kind, Prompt, case.feeds, case.served)

    let rec go (state: TwinState) (deepest: int * int) (cycle: int) =
        if finishedAt case bench || cycle >= limit then
            deepest
        else
            bench.Prepare()
            let drive = Twin.drive twin state
            let answer = bench.Answer drive

            let answer =
                match drive, program.instructions[state.pc] with
                | Taking(port, _), External e when answer.complete ->
                    match twin.operations[e.index] with
                    | TakeField(_, field, _) -> { answer with result = bench.Field(port, field) }
                    | _ -> answer
                | _ -> answer

            bench.Commit(drive, answer)
            let state = step twin state answer
            go state (max (fst deepest) state.dataPointer, max (snd deepest) state.returnPointer) (cycle + 1)

    let data, returns = go (start twin) (0, 0) 0

    if data <> program.dataDepth || returns <> program.returnDepth then
        Some $"derived %d{program.dataDepth} data and %d{program.returnDepth} return cells; the run reached %d{data} and %d{returns}"
    else
        None

/// Every check whose name has `only` in it, run; each whether it held.
/// The checks whose name has `only`, each run and printed. They share
/// nothing, so with `together` they run on every processor at once; each
/// is still printed in its place, as soon as all before it are done.
let private checks (together: bool) (only: string) =
    let check (name: string) (run: unit -> string option) = if name.Contains only then [ name, run ] else []

    let listed =
      [ yield! check "every instruction encodes to 16 bits and decodes to itself" encodingRoundTrips

        for label, kind, source, phrase in refusals do
            yield! check $"refused: {label}" (refuses kind source phrase)

        yield! check "own cells on the twin: named ones and one at a place worked out" ownCellsOnTheTwin

        for case in cases do
            yield! check $"{case.label}: the twin computes it" (twinComputes case Prompt)
            yield! check $"{case.label}: the twin computes it through stalls" (twinComputes case (Stalling 3))
            yield! check $"{case.label}: derived stack depths are the depths reached" (depthsHold case)

        for label, run in LayerChecks.checks do
            yield! check label run

        for label, run in Benchmarks.recursionChecks do
            yield! check label run

        for label, run in Mandelbrot.checks do
            yield! check label run

        for label, run in Minority.checks do
            yield! check label run

        for label, run in Ants.checks do
            yield! check label run

        for label, run in AntsCores.checks do
            yield! check label run

        for label, run in KernelChecks.checks do
            yield! check label run ]

    if together then
        listed
        |> List.map (fun (name, run) -> name, System.Threading.Tasks.Task.Run(fun () -> outcomeOf run))
        |> List.map (fun (name, outcome) -> shown name outcome.Result)
    else
        listed |> List.map (fun (name, run) -> shown name (outcomeOf run))

let private report () =
    for case in cases do
        let program = compile case.kind case.source
        let twin = twinOf case.kind program
        let bench = Bench(case.kind, Prompt, case.feeds, case.served)
        let run = runTwin twin bench limit (finishedAt case)

        printfn
            $"  {case.label}: %d{program.instructions.Length} instructions, data stack %d{program.dataDepth}, return stack %d{program.returnDepth}, %d{run.cycles} cycles for %d{case.expected.Length} beats"

[<EntryPoint>]
let main argv =
    match List.ofArray argv with
    | "minority-board" :: directory :: shape ->
        let game = Minority.boardGameOf shape
        let out = Warp11.Build.write directory (Minority.topOf game)

        for file in out.files do
            printfn $"wrote {file}"

        printfn $"build with: {out.run}"
        printfn $"Warp 11 Forth: the Minority Game, %d{game.market.traders.Length} traders, %d{game.rounds} rounds, one core of %d{game.slots} slots"
        0
    | "minority-cores-board" :: directory :: cores :: traders :: how when how |> List.forall (fun word -> List.contains word [ "unit"; "group"; "ring"; "slots2" ]) ->
        // `unit` or `group` says how the turns are taken, `ring` puts the
        // cores on a ring in place of the grid, `slots2` gives a core two
        // slots where it has four.
        let turns =
            if List.contains "unit" how then MinorityCores.ByUnit
            elif List.contains "group" how then MinorityCores.ByGroup
            else MinorityCores.InForth

        let network = if List.contains "ring" how then OnCores.ringOfCores else OnCores.Grid
        let game = { MinorityCores.boardGameOf (int traders) (int cores) turns with slots = (if List.contains "slots2" how then 2 else 4) }
        let out = Warp11.Build.write directory (MinorityCores.topOn network game (MinorityCores.boardSourceOf game))

        for file in out.files do
            printfn $"wrote {file}"

        printfn $"build with: {out.run}"
        let build = MinorityCores.buildOf game
        printfn $"Warp 11 Forth: the Minority Game as a model on %d{game.cores} cores, %d{game.market.traders.Length} traders, %d{MinorityCores.berths game} a core at most; each core %d{build.slots} slots and a table of %d{build.threads} threads"
        0
    | "ants-cores-board" :: directory :: cores :: how when how = [] || how = [ "ring" ] ->
        let network = if how.IsEmpty then OnCores.Grid else OnCores.ringOfCores
        let tiled = AntsCores.tiledOf Ants.netLogos 1 (int cores)
        let out = Warp11.Build.write directory (AntsCores.topOn network tiled (AntsCores.sourceOf tiled))

        for file in out.files do
            printfn $"wrote {file}"

        printfn $"build with: {out.run}"
        let settings = tiled.world.settings
        printfn $"Warp 11 Forth: the ants on %d{tiled.cores} cores, a tile each, %d{settings.ants} ants on %d{settings.side} by %d{settings.side} patches"
        0
    | [ "ants-lanes-board"; directory ] ->
        let out = Warp11.Build.write directory (AntsBoard.top AntsBoard.boardSpec)

        for file in out.files do
            printfn $"wrote {file}"

        printfn $"build with: {out.run}"
        0
    | [ "minority-model-board"; directory ] ->
        let game = Minority.modelGame
        let out = Warp11.Build.write directory (Minority.workbenchTop game Minority.modelGameSource)

        for file in out.files do
            printfn $"wrote {file}"

        printfn $"build with: {out.run}"
        printfn $"Warp 11 Forth: the Minority Game as a model, %d{game.market.traders.Length} traders on one core of %d{game.slots} slots, its debug port and its variables behind the host's registers"
        0
    | "minority-sim" :: shape ->
        let game = Minority.boardGameOf shape
        let run = Minority.runInSimulator game 100_000_000
        let spans = run.rounds |> List.map (fun (_, _, cycle) -> cycle) |> List.pairwise |> List.map (fun (before, after) -> after - before)
        printfn $"Warp 11 Forth: the Minority Game's board design in the simulator, %d{game.market.traders.Length} traders, %d{game.rounds} rounds, %d{game.slots} slots"
        printfn $"%d{run.cycles} cycles; %.0f{List.averageBy float spans} a round; fault %b{run.fault}; undelivered %b{run.undelivered}"

        match Minority.wrongWith game run with
        | None ->
            printfn "every round and every score as the game in F# has them"
            0
        | Some problem ->
            printfn $"{problem}"
            1
    | "minority-check" :: cycles :: rounds :: scores :: shape ->
        let game = Minority.boardGameOf shape
        let run = Minority.runFromFiles (uint64 cycles) rounds scores
        let spans = run.rounds |> List.map (fun (_, _, cycle) -> cycle) |> List.pairwise |> List.map (fun (before, after) -> after - before)
        printfn $"Warp 11 Forth: the Minority Game a board played, %d{game.market.traders.Length} traders, %d{game.rounds} rounds"
        printfn $"%d{run.cycles} cycles; %.0f{List.averageBy float spans} a round"

        match Minority.wrongWith game run with
        | None ->
            printfn "every round and every score as the game in F# has them"
            0
        | Some problem ->
            printfn $"{problem}"
            1
    | [ "minority-software" ] ->
        printfn "Warp 11 Forth: the Minority Game in plain F#, on this computer"

        for traders in [ 101; 501; 1501 ] do
            let market = Minority.marketOf traders 1
            let warmed = (market, [ 1..2000 ]) ||> List.fold (fun before _ -> Minority.round before)
            let rounds = 10_000
            let watch = System.Diagnostics.Stopwatch.StartNew()
            let after = (warmed, [ 1..rounds ]) ||> List.fold (fun before _ -> Minority.round before)
            let seconds = watch.Elapsed.TotalSeconds
            printfn $"  %d{traders} traders: %d{rounds} rounds in %.3f{seconds} s, %.0f{float rounds / seconds} a second (history %d{after.history})"

        0
    | [ "ants-software" ] ->
        printfn "Warp 11 Forth: the ants in plain F#, on this computer, 1,000 ticks from the start"
        let run () = (Ants.worldOf Ants.netLogos 1, [ 1..1000 ]) ||> List.fold (fun before _ -> Ants.tick before)
        run () |> ignore
        run () |> ignore

        for _ in 1..3 do
            let watch = System.Diagnostics.Stopwatch.StartNew()
            let after = run ()
            let seconds = watch.Elapsed.TotalSeconds
            printfn $"  %.3f{seconds} s, %.0f{1000.0 / seconds} ticks a second (%d{after.stored} pieces stored)"

        0
    | [ "ants-piles"; runs ] ->
        printfn "run,pile 1 empty,pile 2 empty,pile 3 empty,most scent on a patch"

        for seed in 1 .. int runs do
            let rec go (world: Ants.World) (empty: int option list) (most: int) =
                let left = Ants.left world
                let empty = List.map2 (fun at food -> if food = 0 then at |> Option.orElse (Some world.ticks) else None) empty left
                let most = max most (Array.max world.scent)
                if List.sum left = 0 || world.ticks >= 5000 then empty, most else go (Ants.tick world) empty most

            let empty, most = go (Ants.worldOf Ants.netLogos seed) [ None; None; None ] 0
            let shown = empty |> List.map (Option.map string >> Option.defaultValue "") |> String.concat ","
            printfn $"%d{seed},{shown},%d{most / Ants.one}"

        0
    | [ "minority" ] ->
        Minority.report ()
        0
    | [ "emit"; directory ] ->
        System.IO.Directory.CreateDirectory directory |> ignore

        for name, design in LayerChecks.designs () do
            System.IO.File.WriteAllText(System.IO.Path.Combine(directory, $"{name}.v"), emitDesign design + "\n")

        0
    | [ "emit-layer"; directory; slots ] ->
        System.IO.Directory.CreateDirectory directory |> ignore
        let design = (LayerChecks.measured (Layer.ForthBuild.allBlock (int slots))).def
        System.IO.File.WriteAllText(System.IO.Path.Combine(directory, "ForthLayerMeasured.v"), emitDesign design + "\n")
        0
    | [ "emit-parent"; directory; slots ] ->
        System.IO.Directory.CreateDirectory directory |> ignore
        let design = (LayerChecks.squaresInParent (Layer.ForthBuild.allBlock (int slots))).def
        System.IO.File.WriteAllText(System.IO.Path.Combine(directory, "ForthSquaresInParent.v"), emitDesign design + "\n")
        0
    | [ "emit-repl"; directory ] ->
        System.IO.Directory.CreateDirectory directory |> ignore
        let design = (LayerChecks.replInParent (Layer.ForthBuild.allBlock 16)).def
        System.IO.File.WriteAllText(System.IO.Path.Combine(directory, "ForthReplInParent.v"), emitDesign design + "\n")
        0
    | [ "emit-costs"; directory ] ->
        System.IO.Directory.CreateDirectory directory |> ignore
        let kind = LayerChecks.checkKind 16
        let program = Compiler.compile kind.kind ": main begin again ;"
        let write (name: string) (design: ModuleDef) = System.IO.File.WriteAllText(System.IO.Path.Combine(directory, name), emitDesign design + "\n")
        write "Placer.v" (Placer.placer 16 4 3 16).def
        write "CorePlain.v" (Layer.forthCore (Layer.ForthBuild.allBlock 64) kind program).def
        write "CoreReports.v" (Layer.forthCore { Layer.ForthBuild.allBlock 64 with reports = 8 } kind program).def
        write "CoreDebug.v" (Layer.forthCore { Layer.ForthBuild.allBlock 64 with debug = true; codeWords = 1024 } kind program).def
        write "CoreCode.v" (Layer.forthCore { Layer.ForthBuild.allBlock 64 with debug = false } kind (Compiler.compile kind.kind (": main " + String.replicate 1000 "1 drop " + ";"))).def
        0
    | [ "board"; name; directory ] ->
        let out = Warp11.Build.write directory (OnBoard.replTop (OnBoard.replOn name))

        for file in out.files do
            printfn $"wrote {file}"

        printfn $"build with: {out.run}"
        0
    | "repl" :: where ->
        let console =
            match where with
            | [] ->
                printfn "Warp 11 Forth: a core in the simulator."
                let _, _, console = LayerChecks.replSession (Layer.ForthBuild.allBlock 16)
                console
            | [ name; reach ] ->
                let on = OnBoard.replOn name
                let top = OnBoard.replTop on

                match on.board.host with
                | UartAt baud when reach.StartsWith "/" ->
                    printfn $"Warp 11 Forth: a core on the {name}, over {reach} at %d{baud} baud."
                    OnBoard.replConsoleOn (Warp11.Host.Serial.openForMap reach baud top.map).Client on
                | NoHost -> failwith $"the {name} has no host"
                | _ ->
                    let host, port =
                        match reach.Split ':' with
                        | [| host; port |] -> host, int port
                        | _ -> reach, Warp11.Host.Network.defaultPort

                    printfn $"Warp 11 Forth: a core on the {name}, through warp11_forward at {host}:%d{port}."
                    OnBoard.replConsoleOn (Warp11.Host.Network.openForMap host port top.map).Client on
            | _ -> failwith "repl, or repl <board> <serial port, or the board's address>"

        printfn "A line is run; one that begins with `:` is a definition, and one that begins with `/` is for the debugger."

        let rec lines () =
            printf "> "

            match System.Console.ReadLine() with
            | null -> ()
            | line when line.Trim() = "" -> lines ()
            | line ->
                try
                    if line.TrimStart().StartsWith "/" then
                        for shown in console.Run line do
                            printfn $"  {shown}"
                    else
                        let stack = console.Session.Line line
                        let shown = stack |> List.map string |> String.concat " "
                        printfn $"  ok  {shown}"

                    for shown in console.Events() do
                        printfn $"  {shown}"
                with
                | Compiler.ForthError message
                | Failure message -> printfn $"  {message}"

                lines ()

        lines ()
        0
    | [ "bench-emit"; directory ] ->
        System.IO.Directory.CreateDirectory directory |> ignore

        for at, benchmark in List.indexed (Benchmarks.all ()) do
            try
                let file = System.IO.Path.Combine(directory, $"Benchmark%d{at}.v")
                System.IO.File.WriteAllText(file, emitDesign (Benchmarks.inParent benchmark).def + "\n")
                printfn $"{file}: {benchmark.name}"
            with
            | Compiler.ForthError message
            | Failure message -> printfn $"{benchmark.name}: does not build: {message}"

        0
    | [ "bench-board"; directory ] ->
        let out = Warp11.Build.write directory (Benchmarks.boardTop ())

        for file in out.files do
            printfn $"wrote {file}"

        printfn $"build with: {out.run}"
        0
    | "bench-sim" :: cores :: only ->
        let top = if cores = "1" then Benchmarks.boardTopOfOne () else Benchmarks.boardTop ()
        let sim = Sim(top.top, checkAsserts = true)
        sim.Reset()
        printfn $"Warp 11 Forth: the board's benchmark design in the simulator, {cores} of its cores"
        Benchmarks.runThrough (Warp11.SimAxi.client sim) top only 100_000_000 (Benchmarks.printRun (float top.board.fabricHz))
        if sim.ViolationCount > 0 then printfn "the design's own claims failed"
        0
    | "mandel-board" :: directory :: how when how.IsEmpty || how.Head = "measured" ->
        let shape = { Mandelbrot.boardShape with measured = not how.IsEmpty }

        let shape =
            match how with
            | [ _; mailbox; incoming ] -> { shape with mailbox = int mailbox; incoming = int incoming }
            | _ -> shape

        let shape =
            match System.Environment.GetEnvironmentVariable "MANDEL_LANES_HZ" with
            | null -> shape
            | text -> { shape with lanesClock = Some(int text) }

        let shape =
            match System.Environment.GetEnvironmentVariable "MANDEL_DEPTH" with
            | null -> shape
            | text ->
                match text.Split ',' with
                | [| products; kept |] -> { shape with depth = { products = int products; kept = kept = "1" } }
                | _ -> failwith "MANDEL_DEPTH is the registers after the multiply and whether the kept products are registered, as 4,1"

        let out = Warp11.Build.write directory (Mandelbrot.topOf shape)

        for file in out.files do
            printfn $"wrote {file}"

        printfn $"build with: {out.run}"
        0
    | [ "mandel-lane"; directory; products; kept ] ->
        System.IO.Directory.CreateDirectory directory |> ignore
        let depth: Mandelbrot.LaneDepth = { products = int products; kept = kept = "1" }
        let lane = Mandelbrot.laneNode 10 depth Mandelbrot.boardShape.picture false
        let file = System.IO.Path.Combine(directory, "MandelbrotLaneNode.v")
        System.IO.File.WriteAllText(file, emitDesign lane.def + "\n")
        printfn $"wrote {file}"
        0
    | [ "mandel-farm"; directory; products; kept ] ->
        System.IO.Directory.CreateDirectory directory |> ignore
        let depth: Mandelbrot.LaneDepth = { products = int products; kept = kept = "1" }
        let shape = Mandelbrot.boardShape
        let farm = Mandelbrot.ringFarmOwn Benchmarks.boardBuild.nodeBits depth shape.picture shape.lanes shape.groups 2 false
        let file = System.IO.Path.Combine(directory, "Farm.v")
        System.IO.File.WriteAllText(file, emitDesign farm.def + "\n")
        printfn $"wrote {file}: {farm.def.name}"
        0
    | [ "mandel-predict" ] ->
        let shape = Mandelbrot.boardShape
        let atBest = Mandelbrot.lapsOf shape.picture / int64 shape.lanes
        printfn $"Warp 11 Forth: the Mandelbrot example, %d{shape.picture.columns}x%d{shape.picture.rows}: %d{atBest} cycles with %d{shape.lanes} lanes never idle, %.3f{float atBest / float Mandelbrot.board.fabricHz} s"
        0
    | [ "mandel-check"; file ] ->
        let shape = Mandelbrot.boardShape
        let bytes = System.IO.File.ReadAllBytes file
        let expected = Mandelbrot.pictureCells shape.picture

        if bytes.Length <> 4 * expected.Length then
            printfn $"{file} holds %d{bytes.Length / 4} cells and the picture is %d{expected.Length}"
            1
        else
            let cellAt (at: int) = System.BitConverter.ToUInt32(bytes, 4 * at)
            let wrong = Seq.sum (seq { for at in 0 .. expected.Length - 1 -> if cellAt at = expected[at] then 0 else 1 })
            let unstored = Seq.sum (seq { for at in 0 .. expected.Length - 1 -> if cellAt at = 0x5AA55AA5u then 1 else 0 })
            let inside = expected |> Array.sumBy (fun bits -> int64 (System.Numerics.BitOperations.PopCount bits))
            let atBest = Mandelbrot.lapsOf shape.picture / int64 shape.lanes
            printfn $"Warp 11 Forth: the Mandelbrot picture a board stored, %d{shape.picture.columns}x%d{shape.picture.rows}"
            printfn $"%d{expected.Length - wrong} of %d{expected.Length} cells as software has them; %d{unstored} never stored; %d{inside} points inside; %d{atBest} cycles with %d{shape.lanes} lanes never idle"
            if wrong = 0 then 0 else 1
    | [ "kernels" ] ->
        KernelChecks.report KernelChecks.escapeSource |> List.iter (printfn "%s")
        0
    | [ "kernels"; file ] ->
        try
            KernelChecks.report (System.IO.File.ReadAllText file) |> List.iter (printfn "%s")
            0
        with Kernels.KernelError(line, message) ->
            printfn $"line %d{line}: {message}"
            1
    | "mandel-sim" :: sizes ->
        let measured = List.contains "measured" sizes
        let sizes = sizes |> List.filter ((<>) "measured")
        let small = { Mandelbrot.smallShape with measured = measured }

        let shape =
            match sizes |> List.map int with
            | columns :: rows :: lanes :: cores :: rest when rest.Length <= 2 ->
                let storers = List.truncate 1 rest

                let groups =
                    match rest with
                    | [ _; groups ] -> groups
                    | _ -> [ 1 .. min cores 8 ] |> List.filter (fun groups -> lanes % groups = 0) |> List.max

                { small with
                    picture = { small.picture with columns = columns; rows = rows; step = int32 (3L * (1L <<< Benchmarks.boardFractionBits) / int64 columns) }
                    lanes = lanes
                    groups = groups
                    cores = cores
                    storers = (match storers with | [ storers ] -> storers | _ -> 1) }
            | _ -> small

        let shape =
            match System.Environment.GetEnvironmentVariable "MANDEL_MAILBOX" with
            | null -> shape
            | text ->
                match text.Split ',' |> Array.map int with
                | [| mailbox; incoming |] -> { shape with mailbox = mailbox; incoming = incoming }
                | _ -> failwith "MANDEL_MAILBOX is the thread's limit and the messages not yet filed, as 62,16"

        let shape =
            match System.Environment.GetEnvironmentVariable "MANDEL_LANES_HZ" with
            | null -> shape
            | text -> { shape with lanesClock = Some(int text) }

        let shape =
            match System.Environment.GetEnvironmentVariable "MANDEL_DEPTH" with
            | null -> shape
            | text ->
                match text.Split ',' with
                | [| products; kept |] -> { shape with depth = { products = int products; kept = kept = "1" } }
                | _ -> failwith "MANDEL_DEPTH is the registers after the multiply and whether the kept products are registered, as 4,1"

        match System.Environment.GetEnvironmentVariable "MANDEL_SLICE" with
        | null -> ()
        | text -> Mandelbrot.sliceCycles <- int text

        let limit = match System.Environment.GetEnvironmentVariable "MANDEL_LIMIT" with | null -> 50_000_000 | text -> int text
        let run = Mandelbrot.runInSimulator shape limit
        printfn $"Warp 11 Forth: the Mandelbrot example in the simulator, %d{shape.picture.columns}x%d{shape.picture.rows}, %d{shape.lanes} lanes, %d{shape.cores} cores"
        printfn $"%d{run.cycles} cycles, %d{run.atBest} with the lanes never idle; %d{run.cells - run.wrong} of %d{run.cells} cells of the picture as software has them, %d{run.inside} points inside; fault %b{run.fault}; undelivered %b{run.undelivered}"

        if measured then
            // Lanes on a clock of their own count their own cycles.
            let lanes =
                match shape.lanesClock with
                | Some _ -> run.watch |> List.filter (fun (what, _) -> what.StartsWith "lanes_") |> List.sumBy snd
                | None -> uint64 shape.lanes * run.cycles

            let share (count: uint64) (among: uint64) = 100.0 * float count / float among
            let shown = run.watch |> List.filter (fun (what, _) -> what.StartsWith "lanes_") |> List.map (fun (what, count) -> $"{what} %.1f{share count lanes}%%") |> String.concat ", "
            printfn $"of %d{lanes} lane-cycles: {shown}"

            for what, count in run.watch do
                if not (what.StartsWith "lanes_") then
                    printfn $"{what}: %d{count}, %.3f{float count / float run.cycles} a cycle"

        if run.wrong = 0 && not run.fault && not run.undelivered then 0 else 1
    | "bench-messages" :: only when only.Length <= 1 ->
        printfn "Warp 11 Forth: messages under load, in the simulator"
        Traffic.report (match only with | [ name ] -> name | _ -> "")
        0
    | "bench-run" :: address :: only ->
        let top = Benchmarks.boardTop ()
        use link = Warp11.Host.Network.openForMap address Warp11.Host.Network.defaultPort top.map
        printfn $"Warp 11 Forth: the benchmarks on the {top.board.name} at {address}"
        Benchmarks.runThrough link.Client top only 1_000_000 (Benchmarks.printRun (float top.board.fabricHz))
        0
    | [ "bench-mix" ] ->
        printfn "Warp 11 Forth: what the benchmarks' instructions are"

        for benchmark in [ Benchmarks.fibonacci 20; Benchmarks.threadRing 16 1000; Benchmarks.mandelbrot (); Benchmarks.mandelbrotThreads () ] do
            let mix = Benchmarks.instructionMix 20_000_000 benchmark
            let total = mix.counts |> Map.toSeq |> Seq.sumBy snd
            let shares = [ for kind in [ "literal"; "compute"; "call"; "jump"; "branch"; "external" ] -> let n = mix.counts |> Map.tryFind kind |> Option.defaultValue 0 in $"{kind} %.0f{100.0 * float n / float total}%%" ]
            let shown = String.concat ", " shares
            printfn $"{benchmark.name}: %d{total} instructions; {shown}; %.1f{mix.betweenExternals} between externals; %.2f{mix.sameKindRun} in a row of one kind; %.1f{mix.betweenCallsAndExternals} between calls, returns and externals; %.0f{100.0 * mix.inLongRuns}%% of instructions in runs of ten or more between externals"

        0
    | "bench" :: rest ->
        printfn "Warp 11 Forth: benchmarks in the simulator, seconds at 172 MHz"

        match rest with
        | [] -> Benchmarks.report 172.0e6 "" 50_000_000
        | [ only ] -> Benchmarks.report 172.0e6 only 50_000_000
        | [ only; limit ] -> Benchmarks.report 172.0e6 only (int limit)
        | only :: limit :: slice :: _ ->
            Benchmarks.benchSlice <- int slice
            Benchmarks.report 172.0e6 only (int limit)

        0
    | [ "load" ] ->
        printfn "Warp 11 Forth: the message network under load"
        Load.report ()
        0
    | [ "checks"; only ] ->
        printfn $"Warp 11 Forth: the living checks named '{only}'"
        let results = checks true only
        let failed = results |> List.filter not |> List.length
        printfn ""
        printfn $"%d{results.Length - failed} of %d{results.Length} checks hold"
        if failed = 0 then 0 else 1
    | [ "one-at-a-time" ] ->
        printfn "Warp 11 Forth: the living checks, one at a time"
        let results = checks false ""
        let failed = results |> List.filter not |> List.length
        printfn ""
        printfn $"%d{results.Length - failed} of %d{results.Length} checks hold"
        if failed = 0 then 0 else 1
    | _ ->
        printfn "Warp 11 Forth: the living checks"
        let results = checks true ""
        printfn ""
        report ()
        LayerChecks.report ()
        let failed = results |> List.filter not |> List.length
        printfn ""
        printfn $"%d{results.Length - failed} of %d{results.Length} checks hold"
        if failed = 0 then 0 else 1
