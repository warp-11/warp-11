// The ants on several cores, in the simulator: every tick's scent, food
// and ants held to the model in F#, and the cycles of each tick. Build
// Warp11.Forth first.
//   dotnet fsi ants-cores.fsx <cores> <side> <ants> <ticks> [seed] [ring]
// With `ring` the cores are on a ring in place of the grid.
#r "../bin/Debug/net10.0/Warp11.dll"
#r "../bin/Debug/net10.0/Warp11.Forth.dll"
open Warp11.Forth
open Warp11.Forth.Ants

let argument (at: int) (otherwise: int) = if fsi.CommandLineArgs.Length > at then int fsi.CommandLineArgs[at] else otherwise
let cores, side, ants, ticks, seed = argument 1 4, argument 2 23, argument 3 12, argument 4 30, argument 5 1

let network = if fsi.CommandLineArgs.Length > 6 && fsi.CommandLineArgs[6] = "ring" then OnCores.ringOfCores else OnCores.Grid

match AntsCores.playBesideOn network (AntsCores.tiledOf { netLogos with side = side; ants = ants } seed cores) ticks with
| Error wrong -> failwith wrong
| Ok(spent, world) ->
    let mean = List.averageBy float spent
    let carried = world.ants |> Array.filter (fun ant -> ant.carrying) |> Array.length
    printfn "%d cores on %s, %d by %d, %d ants: %d ticks, each the model's; %d pieces stored, %d carried" cores (if network = OnCores.Grid then "a grid" else "a ring") side side ants ticks world.stored carried
    printfn "about %.0f cycles a tick (first %d, last %d), %.0f ticks a second at 100 MHz" mean spent.Head (List.last spent) (1e8 / mean)
