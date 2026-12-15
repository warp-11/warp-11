/// The Forth workbench by itself: a core in the simulator, and the window
/// at it. A file named on the command line is the program it opens with;
/// `--checks` runs the workbench's checks with no window.
module Warp11.ForthView.Program

open Avalonia
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.FuncUI.Hosts
open Avalonia.Themes.Fluent
open Warp11.ForthView

type MainWindow(opened: string option) as this =
    inherit HostWindow()

    do
        this.Title <- "Warp 11 models"
        this.Width <- 1100.0
        this.Height <- 760.0
        this.Content <- View.view Workbench.cores opened

type App() =
    inherit Application()

    override this.Initialize() = this.Styles.Add(FluentTheme())

    override this.OnFrameworkInitializationCompleted() =
        match this.ApplicationLifetime with
        | :? IClassicDesktopStyleApplicationLifetime as desktop ->
            let opened =
                match desktop.Args |> Option.ofObj |> Option.defaultValue [||] |> Array.tryHead with
                | Some file -> Some(System.IO.File.ReadAllText file)
                | None -> None

            desktop.MainWindow <- MainWindow opened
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
