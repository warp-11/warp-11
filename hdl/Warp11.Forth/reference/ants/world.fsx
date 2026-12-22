// The ants model's starting world, and what it is after some ticks, for
// ants.c to start from and be held to: the model of `Ants.fs` exactly,
// its random food and its table of sines included. Build Warp11.Forth
// first.
//   dotnet fsi world.fsx <file> <side> <ants> [ticks]
// With ticks, the world after that many is worked out by `Ants.tick` and
// written after the start.
#r "../../bin/Debug/net10.0/Warp11.Forth.dll"
open Warp11.Forth.Ants

let arguments = fsi.CommandLineArgs[1..]
let settings = { netLogos with side = int arguments[1]; ants = int arguments[2] }
let start = worldOf settings 1
let lines = ResizeArray<string>()
lines.Add $"%d{settings.side} %d{settings.ants} %d{settings.diffusion} %d{settings.evaporation}"
lines.Add(String.concat " " [ for sine in sines -> string sine ])
lines.Add(String.concat " " [ for food in start.food -> string food ])

for ant in start.ants do
    lines.Add $"%d{ant.x} %d{ant.y} %d{ant.heading} %d{if ant.carrying then 1 else 0} %d{ant.generator}"

/// What a world comes to, as ants.c says it: food stored, food left,
/// scent in all, and the ants folded into one number.
let summary (world: World) =
    let scent = world.scent |> Array.sumBy int64

    let ants =
        world.ants
        |> Array.fold (fun (sum: uint64) ant -> sum * 1000003UL + uint64 (uint32 ant.x) * 31UL + uint64 (uint32 ant.y) * 17UL + uint64 ant.heading * 7UL + (if ant.carrying then 1UL else 0UL)) 0UL

    $"%d{world.stored} %d{Array.sum world.food} %d{scent} %d{ants}"

if arguments.Length > 3 then
    let ticks = int arguments[3]
    let after = (start, [ 1..ticks ]) ||> List.fold (fun world _ -> tick world)
    lines.Add $"after %d{ticks} {summary after}"

System.IO.File.WriteAllLines(arguments[0], lines)
