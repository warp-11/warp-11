/// The window by itself. A file named on the command line is the program
/// the first core opens with; `--board <address>` puts the Minority Game on
/// a KV260 first among the cores; `--checks` runs the checks with no
/// window.
module Warp11.ForthView.Program

open Avalonia
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.FuncUI.Hosts
open Avalonia.Themes.Fluent
open Warp11.ForthView

type MainWindow(cores: Workbench.Core list, opened: string option) as this =
    inherit HostWindow()

    do
        this.Title <- "Warp 11 models"
        this.Width <- 1100.0
        this.Height <- 760.0
        this.Content <- View.view cores opened

type App() =
    inherit Application()

    override this.Initialize() = this.Styles.Add(FluentTheme())

    override this.OnFrameworkInitializationCompleted() =
        match this.ApplicationLifetime with
        | :? IClassicDesktopStyleApplicationLifetime as desktop ->
            let cores, opened =
                match desktop.Args |> Option.ofObj |> Option.defaultValue [||] |> List.ofArray with
                | [ "--board"; address ] -> Workbench.boardCore address :: Workbench.cores, None
                | "--board" :: address :: onCores :: traders :: how when how = [] || how = [ "unit" ] ->
                    let turns = if how.IsEmpty then Warp11.Forth.MinorityCores.InForth else Warp11.Forth.MinorityCores.ByUnit
                    Workbench.coresBoardCore address (int onCores) (int traders) turns :: Workbench.boardCore address :: Workbench.cores, None
                | [ file ] -> Workbench.cores, Some(System.IO.File.ReadAllText file)
                | _ -> Workbench.cores, None

            desktop.MainWindow <- MainWindow(cores, opened)
        | _ -> ()

        base.OnFrameworkInitializationCompleted()

[<EntryPoint>]
let main argv =
    match List.ofArray argv with
    | [ "--checks" ] ->
        let results =
            [ for name, run in Checks.checks ->
                  let outcome =
                      try
                          run ()
                      with error ->
                          Some $"failed: {error.Message}"

                  match outcome with
                  | None ->
                      printfn $"  ok    {name}"
                      true
                  | Some problem ->
                      printfn $"  FAIL  {name}\n        {problem}"
                      false ]

        let failed = results |> List.filter not |> List.length
        printfn $"\n%d{results.Length - failed} of %d{results.Length} checks hold"
        if failed = 0 then 0 else 1
    | _ -> AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(argv)
