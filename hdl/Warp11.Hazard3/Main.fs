module Warp11.Hazard3.Main

[<EntryPoint>]
let main argv =
    match argv with
    | [| "checks"; outDir; upstream |] ->
        Checks.write outDir upstream
        0
    // A program on the port's CPU in the Sim, on the bench the benchmarks are
    // measured on: the cycles to its answer, the answer, and how fast the
    // Sim ran it.
    | [| "run"; label; image |] ->
        let config = configurations |> List.find (fun (name, _) -> name = label) |> snd

        match Bench.run config 65536 (Bench.readImage image) 4_000_000_000L with
        | Some ran ->
            printfn $"%d{ran.cycles} cycles, answer %d{ran.answer}, %.1f{ran.seconds} s, %.0f{float ran.cycles / ran.seconds} cycles a second"
            0
        | None ->
            printfn "no answer"
            1
    // The bench as Verilog, for a simulator that is not ours.
    | [| "bench"; label; image; outFile |] ->
        let config = configurations |> List.find (fun (name, _) -> name = label) |> snd
        System.IO.File.WriteAllText(outFile, Warp11.Verilog.emitDesign (Bench.bench config 65536 (Bench.readImage image)).def + "\n")
        0
    | [| "testbenches"; outDir |] ->
        Checks.writeTestbenches outDir
        0
    // Every configuration as upstream's parameters, a line each, for
    // check.sh to hold against upstream's own configuration files.
    | [| "configurations" |] ->
        for label, config in configurations do
            for parameter, value in verilogParameters config do
                printfn $"{label} {parameter} {value}"

        0
    | _ ->
        printfn "Hazard3 in the DSL. notes/HAZARD3_PORT.md is the plan; check.sh holds the port to upstream."
        printfn "  checks <directory> <upstream's hdl directory>   what check.sh runs, a directory a check"
        printfn "  run <configuration> <image.hex>                 a program on the port's CPU in the Sim"
        printfn "  bench <configuration> <image.hex> <out.v>       the same bench as Verilog"
        printfn "  testbenches <directory>                         what tests.sh runs, the port's CPU for upstream's testbench"
        printfn "  configurations                                  every configuration as upstream's parameters"
        0
