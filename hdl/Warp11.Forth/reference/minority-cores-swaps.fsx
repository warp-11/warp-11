// What putting a thread away and bringing it back cost when the Minority
// Game runs on several cores, in the simulator: how many cells each
// copies, the cycles spent copying and in the steps that do not depend on
// size, and how many of those cycles the core stood idle. Build
// Warp11.Forth first.
//   dotnet fsi minority-cores-swaps.fsx <cores> <traders> forth|unit <ticks> [slots]
#r "../bin/Debug/net10.0/Warp11.dll"
#r "../bin/Debug/net10.0/Warp11.Forth.dll"
open Warp11
open Warp11.Forth

let cores = int fsi.CommandLineArgs[1]
let traders = int fsi.CommandLineArgs[2]
let turns = if fsi.CommandLineArgs[3] = "unit" then MinorityCores.ByUnit else MinorityCores.InForth
let wanted = int fsi.CommandLineArgs[4]
let slots = if fsi.CommandLineArgs.Length > 5 then int fsi.CommandLineArgs[5] else 4
let game: MinorityCores.CoresGame = { market = Minority.marketOf traders 3; cores = cores; slots = slots; turns = turns }
let source = MinorityCores.sourceOf game traders
let top = MinorityCores.topOf game source
let sim = Sim(top.top, checkAsserts = true)
sim.Reset()
let session = (MinorityCores.consoleOf (SimAxi.client sim) game source).Session
session.Line "setup" |> ignore
let program = session.Program
let own = program.ownCells
let goAt = program.words |> List.find (fun (name, _) -> name = "go") |> snd
session.Begin "begin go 0 until" |> ignore
let handles (name: string) = Array.init cores (fun core -> sim.Handle $"core_%d{core}_{name}")
let turn, completes, pc, away = handles "turn", handles "completes", handles "pc", handles "away_state"
let dataLeft, returnLeft = handles "away_data_left", handles "away_return_left"
let recordData, recordReturn = handles "away_record_data", handles "away_record_return"

type Swap =
    { mutable out: bool
      mutable cells: int
      mutable data: int
      mutable copying: int
      mutable other: int
      mutable waitingStop: int
      mutable idleCopying: int
      mutable idleOther: int
      mutable copied: bool }

let fresh () = { out = false; cells = 0; data = 0; copying = 0; other = 0; waitingStop = 0; idleCopying = 0; idleOther = 0; copied = false }
let current = Array.init cores (fun _ -> fresh ())
let previous = Array.zeroCreate<int> cores
let done' = ResizeArray<Swap>()
let mutable abandoned = 0
let warm = 3
let mutable ticks = -warm
let mutable cycles = 0L
let mutable idleNoSwap = 0L

while ticks < wanted do
    sim.Tick()
    if ticks >= 0 then cycles <- cycles + 1L

    for core in 0 .. cores - 1 do
        if core = 0 && sim.PeekAt turn[0] = 1UL && sim.PeekAt completes[0] = 1UL && int (sim.PeekAt pc[0]) = goAt then
            ticks <- ticks + 1

        let state = int (sim.PeekAt away[core])
        let idle = sim.PeekAt turn[core] = 0UL
        let swap = current[core]

        if state <> 0 then
            if previous[core] = 0 then
                current[core] <- fresh ()
                current[core].out <- state >= 7

            let swap = current[core]
            let copies = state = 4 || state = 12 || state = 13

            if copies && not swap.copied then
                swap.copied <- true

                if state = 4 then
                    swap.data <- int (sim.PeekAt dataLeft[core])
                    swap.cells <- swap.data + int (sim.PeekAt returnLeft[core])
                else
                    swap.data <- int (sim.PeekAt recordData[core])
                    swap.cells <- swap.data + int (sim.PeekAt recordReturn[core])

            if copies then
                swap.copying <- swap.copying + 1
                if idle then swap.idleCopying <- swap.idleCopying + 1
            elif state = 10 then
                swap.waitingStop <- swap.waitingStop + 1
                if idle then swap.idleOther <- swap.idleOther + 1
            else
                swap.other <- swap.other + 1
                if idle then swap.idleOther <- swap.idleOther + 1
        elif previous[core] <> 0 then
            if ticks >= 0 && ticks < wanted then
                if swap.copied then done'.Add swap else abandoned <- abandoned + 1

        previous[core] <- state

let per (total: float) = total / float wanted / float cores
let report (name: string) (swaps: Swap list) =
    let n = float swaps.Length
    let mean (f: Swap -> int) = (swaps |> List.sumBy f |> float) / n
    printfn "%s: %.1f a core a tick" name (per n)
    printfn "  cells copied %.1f (data stack %.1f, return stack %.1f)" (mean (fun s -> s.cells)) (mean (fun s -> s.data)) (mean (fun s -> s.cells - s.data))
    printfn "  cycles: copying %.1f, waiting for the thread to stop %.1f, the other steps %.1f" (mean (fun s -> s.copying)) (mean (fun s -> s.waitingStop)) (mean (fun s -> s.other))
    printfn "  idle cycles a core a tick: copying %.0f, steps that do not depend on size %.0f"
        (per (float (swaps |> List.sumBy (fun s -> s.idleCopying)))) (per (float (swaps |> List.sumBy (fun s -> s.idleOther))))

let all = List.ofSeq done'
printfn "%d cores, %d traders, %d slots a core, %d ticks of %.0f cycles; the program has %d own cells, in a block and not copied" cores traders slots wanted (float cycles / float wanted) own
report "put away" (all |> List.filter (fun s -> s.out))
report "brought back" (all |> List.filter (fun s -> not s.out))
printfn "put-aways begun and given up: %.1f a core a tick" (per (float abandoned))
let sizes = all |> List.countBy (fun s -> s.cells) |> List.sortBy fst
printfn "cells a swap: %s" (sizes |> List.map (fun (cells, count) -> sprintf "%d:%d" cells count) |> String.concat " ")
