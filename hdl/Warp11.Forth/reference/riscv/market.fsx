// A market for the C trader and what the game in F# makes of it after so
// many rounds: `marketOf traders 1`, which for 101 traders is the market
// the one-core Forth build plays. For one core it is one header, the
// traders ready to play and ROUNDS the first length named unless the
// compiler is given another. For more it is a directory with a header a
// core (core-0/market.h and on), each with that core's share: trader i is
// core (i mod cores)'s. Build Warp11.Forth first.
//   dotnet fsi market.fsx <market.h, or the directory> <traders> <cores> <rounds>...
#r "../../bin/Debug/net10.0/Warp11.dll"
#r "../../bin/Debug/net10.0/Warp11.Forth.dll"
open Warp11.Forth
open Warp11.Forth.Minority

let out = fsi.CommandLineArgs[1]
let traders = int fsi.CommandLineArgs[2]
let cores = int fsi.CommandLineArgs[3]
let lengths = [ for rounds in fsi.CommandLineArgs[4..] -> int rounds ]
let market = marketOf traders 1

let checksum (rounds: int) =
    let final = (market, [ 1..rounds ]) ||> List.fold (fun before _ -> round before)
    // Added up as the C adds it, round the end of 32 bits: `Array.sum` would stop at the overflow.
    let weighted = (0u, Array.indexed final.traders) ||> Array.fold (fun sum (index, trader) -> sum + uint32 (index + 1) * uint32 trader.score)
    weighted * uint32 histories + uint32 final.history

let saysOf (trader: Trader) =
    let rows =
        [ for strategy in 0 .. strategies - 1 ->
              let cells = [ for history in 0 .. histories - 1 -> string trader.says[strategy, history] ]
              "{" + String.concat "," cells + "}" ]

    "  {" + String.concat ",\n   " rows + "}"

let startOf (trader: Trader) = $"  {{{{0}}, 0, %d{trader.choice}, %d{trader.chosen}, 0x%08X{trader.generator}u}}"

let header (defines: string list) (share: Trader list) (starts: string) =
    String.concat
        "\n"
        ([ "// Written by market.fsx; do not edit."; $"#define TRADERS %d{traders}" ]
         @ defines
         @ [ $"#define FIRST_HISTORY %d{market.history}"
             $"static const uint8_t says[%d{share.Length}][STRATEGIES][HISTORIES] = {{"
             String.concat ",\n" (share |> List.map saysOf)
             "};"
             $"{starts}[%d{share.Length}] = {{"
             String.concat ",\n" (share |> List.map startOf)
             "};"
             "" ])

if cores = 1 then
    let rounds = [ "#ifndef ROUNDS"; $"#define ROUNDS %d{lengths.Head}"; "#endif" ]
    System.IO.File.WriteAllText(out, header rounds (List.ofArray market.traders) "static struct trader traders")
else
    for core in 0 .. cores - 1 do
        let share = [ for index in core .. cores .. traders - 1 -> market.traders[index] ]
        let defines = [ $"#define CORES %d{cores}"; $"#define NODE %d{core}"; $"#define LOCAL_TRADERS %d{share.Length}" ]
        let directory = System.IO.Path.Combine(out, $"core-%d{core}")
        System.IO.Directory.CreateDirectory directory |> ignore
        System.IO.File.WriteAllText(System.IO.Path.Combine(directory, "market.h"), header defines share "static const struct trader starting")

printfn $"mandelbrot %d{Benchmarks.pictureModel Benchmarks.smallPicture}"

for rounds in lengths do
    printfn $"minority-%d{traders}-%d{rounds} %d{checksum rounds}"
