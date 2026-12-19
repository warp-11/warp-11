// The ants on several cores of a KV260, through the session the window
// uses: setup, go forever for some seconds, and what the board says of
// itself. Build Warp11.ForthView first.
//   dotnet fsi ants-cores-board.fsx <address> <cores> [ring] [seconds]
// A run on the board is not held to the model tick by tick as one in the
// simulator is: what is held here is that no ant is made or lost, that
// food comes home, and that ticks pass.
#r "../../Warp11.ForthView/bin/Debug/net10.0/Warp11.dll"
#r "../../Warp11.ForthView/bin/Debug/net10.0/Warp11.Host.dll"
#r "../../Warp11.ForthView/bin/Debug/net10.0/Warp11.Forth.dll"
#r "../../Warp11.ForthView/bin/Debug/net10.0/Warp11.ForthView.dll"
open Warp11.Forth
open Warp11.ForthView.Workbench
let address = fsi.CommandLineArgs[1]
let onCores = int (fsi.CommandLineArgs[2])
let said (word: string) = fsi.CommandLineArgs |> Array.skip 3 |> Array.contains word
let network = if said "ring" then OnCores.ringOfCores else OnCores.Grid
let seconds = fsi.CommandLineArgs |> Array.skip 3 |> Array.tryPick (fun word -> match System.Double.TryParse word with | true, n -> Some n | _ -> None) |> Option.defaultValue 3.0
let tiled = AntsCores.tiledOf Ants.netLogos 1 onCores
let bench = Workbench(antsBoardCore address network tiled)
let watch = System.Diagnostics.Stopwatch.StartNew()
printfn "load: %A (%.1f s)" (bench.Load (AntsCores.sourceOf tiled)) watch.Elapsed.TotalSeconds
let value (name: string) = bench.Value name |> Option.map int |> Option.defaultValue -1
let settle (seconds: float) (settled: unit -> bool) =
    let until = System.DateTime.UtcNow.AddSeconds seconds
    while not (settled ()) && System.DateTime.UtcNow < until do
        bench.Advance 0 |> ignore
        System.Threading.Thread.Sleep 20
watch.Restart()
printfn "setup: %A" (bench.Press("setup", false))
settle 60.0 (fun () -> not bench.Busy)
printfn "after setup (%.1f s): ticks %d, stored %d, busy %b" watch.Elapsed.TotalSeconds (value "ticks") (value "stored") bench.Busy
printfn "go: %A" (bench.Press("go", true))
let first = value "ticks"
watch.Restart()
System.Threading.Thread.Sleep(int (1000.0 * seconds))
bench.Advance 0 |> ignore
let later = value "ticks"
let spent = watch.Elapsed.TotalSeconds
printfn "go ran %d ticks in %.2f s: %.0f a second, %.0f cycles a tick at 100 MHz" (later - first) spent (float (later - first) / spent) (1e8 * spent / float (max 1 (later - first)))
printfn "release: %A" (bench.Release())
settle 10.0 (fun () -> not bench.Busy)
let ants = tiled.world.settings.ants
let food = Array.sum tiled.world.food
printfn "stopped at tick %d: the tiles hold %d ants of %d; %d pieces of food are home of %d; busy %b" (value "ticks") (value "held") ants (value "stored") food bench.Busy
