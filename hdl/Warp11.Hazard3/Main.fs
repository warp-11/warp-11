module Warp11.Hazard3.Main

[<EntryPoint>]
let main argv =
    match argv with
    | [| "checks"; outDir; upstream |] ->
        Checks.write outDir upstream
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
        printfn "  configurations                                  every configuration as upstream's parameters"
        0
