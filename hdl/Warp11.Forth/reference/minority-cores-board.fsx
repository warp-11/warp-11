// The Minority Game on several cores of a KV260, through the session the
// window uses: setup, go forever for three seconds, and the board held to
// the game in F#. Build Warp11.ForthView first.
//   dotnet fsi minority-cores-board.fsx <address> <cores> <traders> [unit]
#r "../../Warp11.ForthView/bin/Debug/net10.0/Warp11.dll"
#r "../../Warp11.ForthView/bin/Debug/net10.0/Warp11.Host.dll"
#r "../../Warp11.ForthView/bin/Debug/net10.0/Warp11.Forth.dll"
#r "../../Warp11.ForthView/bin/Debug/net10.0/Warp11.ForthView.dll"
open Warp11.ForthView.Workbench
let address = fsi.CommandLineArgs[1]
let onCores = int (fsi.CommandLineArgs[2])
let traders = int (fsi.CommandLineArgs[3])
let turns = if fsi.CommandLineArgs.Length > 4 then Warp11.Forth.MinorityCores.ByUnit else Warp11.Forth.MinorityCores.InForth
let game = Warp11.Forth.MinorityCores.boardGameOf traders onCores turns
let core = coresBoardCore address onCores traders turns
let bench = Workbench core
let watch = System.Diagnostics.Stopwatch.StartNew()
printfn "load: %A (%.1f s)" (bench.Load core.sample) watch.Elapsed.TotalSeconds
let value (name: string) = bench.Value name |> Option.map int |> Option.defaultValue -1
let played (number: int) (rounds: int) =
    ({ game.market with traders = game.market.traders[0 .. number - 1] }, [ 1..rounds ])
    ||> List.fold (fun before _ -> Warp11.Forth.Minority.round before)
    |> fun market -> market.history, market.traders |> Array.filter (fun trader -> trader.choice = 1) |> Array.length
let settle (seconds: float) (settled: unit -> bool) =
    let until = System.DateTime.UtcNow.AddSeconds seconds
    while not (settled ()) && System.DateTime.UtcNow < until do
        bench.Advance 0 |> ignore
        System.Threading.Thread.Sleep 20
printfn "widgets: %d; number %d" bench.Widgets.Length (value "number")
watch.Restart()
printfn "setup: %A" (bench.Press("setup", false))
settle 20.0 (fun () -> not bench.Busy)
printfn "after setup (%.1f s): history %d ones %d ticks %d; the game has %A" watch.Elapsed.TotalSeconds (value "history") (value "ones") (value "ticks") (played (value "number") 0)
printfn "go: %A" (bench.Press("go", true))
let first = value "ticks"
watch.Restart()
System.Threading.Thread.Sleep 3000
bench.Advance 0 |> ignore
let later = value "ticks"
let seconds = watch.Elapsed.TotalSeconds
printfn "go ran %d ticks in %.2f s: %.0f a second" (later - first) seconds (float (later - first) / seconds)
printfn "release: %A" (bench.Release())
settle 10.0 (fun () -> not bench.Busy)
let ticks = value "ticks"
let got = value "history", value "ones"
printfn "stopped at tick %d: the board has %A; the game has %A; busy %b" ticks got (played (value "number") ticks) bench.Busy
bench.Set("number", 51L) |> ignore
watch.Restart()
bench.Press("setup", false) |> ignore
settle 30.0 (fun () -> not bench.Busy)
printfn "set up again with 51 (%.1f s): number %d ticks %d; the board has %A; the game has %A" watch.Elapsed.TotalSeconds (value "number") (value "ticks") (value "history", value "ones") (played 51 0)
bench.Press("go", true) |> ignore
System.Threading.Thread.Sleep 2000
bench.Release() |> ignore
settle 10.0 (fun () -> not bench.Busy)
let ticks51 = value "ticks"
printfn "51 traders stopped at tick %d: the board has %A; the game has %A" ticks51 (value "history", value "ones") (played 51 ticks51)
