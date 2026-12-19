// Where the cycles of a tick go when the Minority Game runs on several
// cores, in the simulator: what each core did every cycle, the cycles of
// each word, each instruction of the trader's turn, and when each foreman
// was told and had gathered its crew. Build Warp11.Forth first.
//   dotnet fsi minority-cores-profile.fsx <cores> <traders> forth|unit|group <ticks> [slots] [ring]
// With `ring` the nodes are on a ring in place of the grid.
#r "../bin/Debug/net10.0/Warp11.dll"
#r "../bin/Debug/net10.0/Warp11.Forth.dll"
open System.Collections.Generic
open Warp11
open Warp11.Forth

let cores = int fsi.CommandLineArgs[1]
let traders = int fsi.CommandLineArgs[2]
let turns =
    match fsi.CommandLineArgs[3] with
    | "unit" -> MinorityCores.ByUnit
    | "group" -> MinorityCores.ByGroup
    | _ -> MinorityCores.InForth
let wanted = int fsi.CommandLineArgs[4]
let slots = if fsi.CommandLineArgs.Length > 5 then int fsi.CommandLineArgs[5] else 4
let network = if fsi.CommandLineArgs.Length > 6 && fsi.CommandLineArgs[6] = "ring" then OnCores.ringOfCores else OnCores.Grid
let game: MinorityCores.CoresGame = { market = Minority.marketOf traders 3; cores = cores; slots = slots; turns = turns }
let source = MinorityCores.sourceOf game traders
let top = MinorityCores.topOn network game source
let sim = Sim(top.top, checkAsserts = true)
sim.Reset()
let session = (MinorityCores.consoleOf (SimAxi.client sim) game source).Session
session.Line "setup" |> ignore
let program = session.Program
let starts = program.words |> List.sortBy snd |> List.toArray
let startOf (word: string) = program.words |> List.find (fun (name, _) -> name = word) |> snd

let wordAt (pc: int) =
    match starts |> Array.tryFindBack (fun (_, at) -> at <= pc) with
    | Some(name, _) when pc < program.instructions.Length -> name
    | _ -> "(typed line)"

// The observer plays without end and nothing more is asked of the session,
// so every cycle from here is counted. A tick begins when the observer
// runs the first instruction of `go`.
session.Begin "begin go 0 until" |> ignore
let goAt = startOf "go"
let handles (name: string) = Array.init cores (fun core -> sim.Handle $"core_%d{core}_{name}")
let turn, completes, parks, pc = handles "turn", handles "completes", handles "parks", handles "pc"
// A core with a slot for every thread has no controller to put one away.
let putsAway = let build = MinorityCores.buildOf game in build.threads > build.slots
let away, waiting, valid2 = (if putsAway then handles "away_state" else [||]), handles "ring_waiting", handles "valid_2"
let kinds = [| "instruction"; "retry"; "park"; "moving a stack"; "switching"; "idle" |]
let byKind = Array.init cores (fun _ -> Array.zeroCreate<int64> kinds.Length)
let byWord = Dictionary<string * int, int64>()
let byPc = Dictionary<int * int, int64>()
let add (table: Dictionary<'key, int64>) (key: 'key) = table[key] <- table.GetValueOrDefault key + 1L
let marks = [| "first told a trader"; "last told a trader"; "first gathered"; "last gathered" |]
let markSums = Array.init cores (fun _ -> Array.zeroCreate<int64> marks.Length)
let markNow = Array.init cores (fun _ -> Array.create marks.Length -1L)
let observerMarks = [| "first told a foreman"; "last told a foreman"; "first gathered"; "last gathered" |]
let observerSums = Array.zeroCreate<int64> observerMarks.Length
let observerNow = Array.create observerMarks.Length -1L
let warm = 3
let mutable ticks = -warm
let mutable cycles = 0L
let mutable sinceGo = 0L

let closeTick () =
    for core in 0 .. cores - 1 do
        for mark in 0 .. marks.Length - 1 do
            markSums[core][mark] <- markSums[core][mark] + markNow[core][mark]
            markNow[core][mark] <- -1L

    for mark in 0 .. observerMarks.Length - 1 do
        observerSums[mark] <- observerSums[mark] + observerNow[mark]
        observerNow[mark] <- -1L

let span (now: int64[]) (first: int) =
    if now[first] < 0L then now[first] <- sinceGo
    now[first + 1] <- sinceGo

while ticks < wanted do
    sim.Tick()
    sinceGo <- sinceGo + 1L
    if ticks >= 0 then cycles <- cycles + 1L

    for core in 0 .. cores - 1 do
        let at = int (sim.PeekAt pc[core])

        let kind =
            if sim.PeekAt turn[core] = 1UL then
                if sim.PeekAt completes[core] = 1UL then 0
                elif sim.PeekAt parks[core] = 1UL then 2
                else 1
            elif putsAway && sim.PeekAt away[core] <> 0UL then 3
            elif sim.PeekAt waiting[core] <> 0UL || sim.PeekAt valid2[core] = 1UL then 4
            else 5

        if core = 0 && kind = 0 && at = goAt then
            if ticks >= 0 then closeTick ()
            ticks <- ticks + 1
            sinceGo <- 0L

        if ticks >= 0 && ticks < wanted then
            byKind[core][kind] <- byKind[core][kind] + 1L

            if kind < 3 then
                add byWord (wordAt at, kind)
                add byPc (at, kind)

            if kind = 0 then
                match wordAt at with
                | "tell-crew" -> span markNow[core] 0
                | "gather-crew" -> span markNow[core] 2
                | "tell-foremen" -> span observerNow 0
                | "gather" -> span observerNow 2
                | _ -> ()

let aTick (count: int64) = float count / float wanted
let counted (table: Dictionary<'key, int64>) (key: 'key) = aTick (table.GetValueOrDefault key)
printfn "%A on %s, %d cores, %d traders, %d slots a core: %.0f cycles a tick over %d ticks; fault %d, undelivered %d, violations %d" turns (if network = OnCores.Grid then "a grid" else "a ring") cores traders slots (aTick cycles) wanted (sim.Peek "fault") (sim.Peek "undelivered") sim.ViolationCount
printfn "\nCycles a tick on each core, by what the core did:"
printfn "%-5s%s" "core" (kinds |> Array.map (sprintf "%16s") |> String.concat "")

for core in 0 .. cores - 1 do
    printfn "%-5d%s" core (byKind[core] |> Array.map (aTick >> sprintf "%16.0f") |> String.concat "")

printfn "\nCycles after the observer begins `go`, a mean over the ticks:"
printfn "observer: %s" (Array.zip observerMarks observerSums |> Array.map (fun (name, sum) -> sprintf "%s %.0f" name (aTick sum)) |> String.concat "; ")
printfn "%-5s%s" "core" (marks |> Array.map (sprintf "%22s") |> String.concat "")

for core in 0 .. cores - 1 do
    printfn "%-5d%s" core (markSums[core] |> Array.map (aTick >> sprintf "%22.0f") |> String.concat "")

printfn "\nCycles a tick by word, all cores together: instructions, retries, parks, and all three for each trader"

let words =
    byWord.Keys
    |> Seq.map fst
    |> Seq.distinct
    |> Seq.map (fun word -> word, [ for kind in 0..2 -> counted byWord (word, kind) ])
    |> Seq.sortByDescending (snd >> List.sum)

for word, counts in words do
    printfn "  %-14s%s   %7.1f" word (counts |> List.map (sprintf "%10.1f") |> String.concat "") (List.sum counts / float traders)

printfn "\nThe trader's words, an instruction a line: how often in one trader's turn it completed, was retried, parked"

for word in [ "turn"; "trader" ] |> List.filter (fun word -> program.words |> List.exists (fst >> (=) word)) do
    let first = startOf word
    let next = starts |> Array.map snd |> Array.filter (fun at -> at > first) |> Array.append [| program.instructions.Length |] |> Array.min

    for at in first .. next - 1 do
        let instruction = (sprintf "%A" program.instructions[at]).Split('\n') |> Array.map (fun part -> part.Trim()) |> String.concat " "
        printfn "  %-7s%3d  %-88s%s" word (at - first) instruction ([ for kind in 0..2 -> sprintf "%6.2f" (counted byPc (at, kind) / float traders) ] |> String.concat "")
