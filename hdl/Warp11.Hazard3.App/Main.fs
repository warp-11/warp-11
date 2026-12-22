/// The port's desktop head: a Hazard3 on the benchmarks' bench, a small
/// program in its memory, opened in the step-through debugger.
///
///     dotnet run --project Warp11.Hazard3.App                      # RV32I
///     dotnet run --project Warp11.Hazard3.App -- "Hazard3, RV32IM"
///
/// A separate project for the reason `Warp11.Designs.App` is: this carries
/// Avalonia, and `Warp11.Hazard3` is what `check.sh` and `tests.sh` build.
module Warp11.Hazard3.App

open Warp11.SimView
open Warp11.Hazard3

/// The catalog's own spelling of a label, matched case-insensitively, so
/// that a mistyped one is an error with the list and not the first entry.
let private canonical (label: string) =
    Registry.catalog.entries
    |> List.tryFind (fun e -> System.String.Equals(e.label, label, System.StringComparison.OrdinalIgnoreCase))
    |> Option.map (fun e -> e.label)

[<EntryPoint>]
let main argv =
    match Array.tryHead argv with
    | Some label when (canonical label).IsNone ->
        eprintfn $"no design labelled '{label}'. This catalog holds:"

        for e in Registry.catalog.entries do
            eprintfn $"  {e.label}"

        1
    | initial ->
        Warp11.SimView.Desktop.run (View.FromCatalog(Registry.catalog, Option.bind canonical initial)) [ Pages.verilog ]
