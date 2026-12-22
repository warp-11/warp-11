// The Minority Game of `Minority.fs` on one core with one slot: the same
// trader and observer, compiled for this core, its windows and units
// served as the board design serves them, every round and score held to
// the game in F#. Build Warp11.Forth first.
//   dotnet fsi one-slot-minority.fsx [traders rounds] [--rings n] [--patience n] [--emit <directory>]
#r "../bin/Debug/net10.0/Warp11.dll"
#r "../bin/Debug/net10.0/Warp11.Forth.dll"
open Warp11
open Warp11.Forth
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer
open Warp11.Forth.OneSlot
open Warp11.Forth.Minority

let arguments = List.ofArray fsi.CommandLineArgs[1..]

let numberAfter (flag: string) (otherwise: int) =
    match arguments |> List.tryFindIndex ((=) flag) with
    | Some at -> int arguments[at + 1]
    | None -> otherwise

let shape = arguments |> List.takeWhile (fun argument -> not (argument.StartsWith "--"))
let traders, rounds = match shape with [ t; r ] -> int t, int r | _ -> 101, 100
let market = marketOf traders 1
let kind = gameKind traders
let threads = 1 <<< bitsToHold traders
/// Cells kept for every mailbox's ring together.
let rings = numberAfter "--rings" (16 * threads + 512)

let program =
    compileFor (OneSlot { threads = threads; rings = rings }) kind.kind (traderRoom traders + traderSource + observerSource traders rounds market.history) []

let build =
    { threads = threads
      slice = 256
      patience = numberAfter "--patience" 2
      table = InLutMemory
      dataStack = InBlock
      returnStack = InBlock
      cells = InBlock }

type GameIo =
    { roundValid: Expr
      roundHistory: Expr
      roundOnes: Expr
      scoredValid: Expr
      scoredTable: Expr
      scoredScore: Expr
      fault: Expr }

let top =
    defModule
        "OneSlotMinority"
        (fun p ->
            { roundValid = p.outPort "round_valid" 1
              roundHistory = p.outPort "round_history" 32
              roundOnes = p.outPort "round_ones" 32
              scoredValid = p.outPort "scored_valid" 1
              scoredTable = p.outPort "scored_table" 32
              scoredScore = p.outPort "scored_score" 32
              fault = p.outPort "fault" 1 })
        (fun (io: GameIo) ->
            let core = forthOneSlot build kind program |> instanceNamed "core"
            let started = regBit "started"
            1UL ==> started
            bnot started ==> core.start.valid
            lit 0UL Instructions.addressWidth ==> (core.start.layout.pack core.start.payload)[0]

            let says = blockRom "says_words" 1 (romWords (traders * tableWords) (fun values -> fillSays values market.traders))
            serveReadWindow core.ports.says (blockReadWindow "says" says)
            let setup = blockRom "setup_words" 32 (romWords (traders * setupWords) (fun values -> fillSetup values market.traders))
            serveReadWindow core.ports.setup (blockReadWindow "setup" setup)
            let names = blockMem "names_words" (indexWidthOf traders) 32
            serveWindow core.ports.names (blockReadWindow "names" names) (memWriteWindow names)
            let data = distributedMem "data_words" (indexWidthOf variableWords) 32
            serveWindow core.ports.data (lutReadWindow data) (memWriteWindow data)
            serveSocket core.ports.scramble (scrambleUnit "")
            serveSocket core.ports.scale (scaleUnit "")

            let said = streamOfOutputPorts core.ports.round
            lit 1UL 1 ==> said.ready
            said.valid ==> io.roundValid
            let roundCells = said.layout.pack said.payload
            roundCells[0] ==> io.roundHistory
            roundCells[1] ==> io.roundOnes
            let scored = streamOfOutputPorts core.ports.scored
            lit 1UL 1 ==> scored.ready
            scored.valid ==> io.scoredValid
            let scoredCells = scored.layout.pack scored.payload
            scoredCells[0] ==> io.scoredTable
            scoredCells[1] ==> io.scoredScore
            core.fault ==> io.fault)

match arguments |> List.tryFindIndex ((=) "--emit") with
| Some at ->
    let directory = arguments[at + 1]
    System.IO.Directory.CreateDirectory directory |> ignore
    System.IO.File.WriteAllText(System.IO.Path.Combine(directory, "one-slot-minority.v"), emitDesign (forthOneSlot build kind program).def + "\n")
| None ->
    let sim = Sim(top.def, checkAsserts = true)
    sim.Reset()
    let said = ResizeArray<int * int * int>()
    let scores = ResizeArray<int * int>()
    let mutable cycles = 0
    let mutable instructions = 0
    let mutable quiet = 0

    while scores.Count < traders && sim.Peek "fault" = 0UL && quiet < 1_000_000 do
        if sim.Peek "round_valid" = 1UL then said.Add(int (sim.Peek "round_history"), int (sim.Peek "round_ones"), cycles)
        if sim.Peek "scored_valid" = 1UL then scores.Add(int (sim.Peek "scored_table") / tableWords, int (sim.Peek "scored_score"))

        if sim.Peek "core_completes" = 1UL then
            instructions <- instructions + 1
            quiet <- 0
        else
            quiet <- quiet + 1

        sim.Tick()
        cycles <- cycles + 1

    let run =
        { cycles = uint64 cycles
          fault = sim.Peek "fault" = 1UL || sim.ViolationCount > 0
          undelivered = false
          rounds = List.ofSeq said
          scores = Map.ofSeq scores }

    let spans = run.rounds |> List.map (fun (_, _, cycle) -> cycle) |> List.pairwise |> List.map (fun (before, after) -> after - before)
    let game = { market = market; rounds = rounds; slots = 1 }
    printfn $"%d{traders} traders, %d{rounds} rounds, %d{rings} cells for rings, %d{program.memoryCells} cells of memory, %d{program.instructions.Length} instructions of program"
    printfn $"%d{cycles} cycles, %d{instructions} instructions; %.0f{if spans.IsEmpty then 0.0 else List.averageBy float spans} cycles a round"

    match wrongWith game run with
    | None -> printfn "every round and every score as the game in F# has them"
    | Some problem -> printfn $"WRONG: {problem}"
