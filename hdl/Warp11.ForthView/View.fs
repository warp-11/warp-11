/// The window: a model's interface, its notes and its code as three tabs
/// over one session, and a line to type at the observer underneath. It
/// knows only `Workbench`, which is the session; it keeps no model and no
/// list of widgets of its own, and asks the session for both each time it
/// looks.
module Warp11.ForthView.View

open Avalonia
open Avalonia.Controls
open Avalonia.Controls.Shapes
open Avalonia.FuncUI
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.Types
open Avalonia.Input
open Avalonia.Layout
open Avalonia.Media
open Warp11.Forth.Ports
open Warp11.ForthView.Workbench

let private mono = FontFamily "monospace"

/// Lines the bottom pane keeps, and points a plot keeps.
let private kept = 400
let private plotted = 2000

/// How often the window looks at the core, and moves one in the simulator
/// on.
let private lookEvery = System.TimeSpan.FromMilliseconds 250.0

/// The variable a model counts its ticks in, as NetLogo's `ticks`.
let private ticksName = "ticks"

/// A plot's drawing, in the window's own units.
let private plotWidth = 440.0
let private plotHeight = 150.0

/// What a program says of itself: the comment it opens with.
let private notesOf (source: string) : string =
    source.Split '\n'
    |> Array.map (fun line -> line.TrimEnd())
    |> Array.skipWhile (fun line -> line = "")
    |> Array.takeWhile (fun line -> line.StartsWith "\\")
    |> Array.map (fun line -> line.TrimStart('\\').TrimStart())
    |> String.concat "\n"

/// The window over the cores it can make. `opened`, when there is one, is
/// the program the first core opens with in place of its own.
let view (cores: Core list) (opened: string option) : Component =
    Component(fun ctx ->
        let benches = ctx.useState (cores |> List.map Workbench)
        let at = ctx.useState 0
        let bench = benches.Current[at.Current]
        let source = ctx.useState (opened |> Option.defaultValue cores.Head.sample)
        let said = ctx.useState ([]: string list)
        let threads = ctx.useState ([]: ThreadRow list)
        let chosen = ctx.useState (None: int option)
        let looked = ctx.useState (None: ThreadDetail option)
        let typed = ctx.useState ""
        let word = ctx.useState cores.Head.start
        let widgets = ctx.useState ([]: Widget list)
        let values = ctx.useState (Map.empty: Map<string, int64>)
        let set = ctx.useState (Map.empty: Map<string, int64>)
        let points = ctx.useState (Map.empty: Map<string, (int64 * int64) list>)
        let busy = ctx.useState false
        let going = ctx.useState false
        let tab = ctx.useState 0
        let palette = Warp11.SimView.Theme.ofVariant (Warp11.SimView.Theme.currentVariant ())

        let say (lines: string list) =
            if not lines.IsEmpty then
                let all = said.Current @ lines
                said.Set(if all.Length > kept then List.skip (all.Length - kept) all else all)

        /// What the session has now: its threads, its widgets and the
        /// variables they show. A tick that has moved on adds a point to
        /// each plot; one that has gone back is a new game, and the plots
        /// begin again.
        let look () =
            let now = benches.Current[at.Current]

            // A look at the threads holds the core's controller off for its
            // length, so they are looked at only while their tab is shown.
            if tab.Current = 2 then
                threads.Set(now.Threads())
                looked.Set(chosen.Current |> Option.bind now.Look)

            busy.Set now.Busy
            going.Set now.Going
            let declared = now.Widgets
            widgets.Set declared

            let shown =
                declared
                |> List.choose (function
                    | Slider(name, _, _, _, _)
                    | Monitor name
                    | Plot name -> Some name
                    | Button _ -> None)

            let read = (ticksName :: shown) |> List.distinct |> List.choose (fun name -> now.Value name |> Option.map (fun value -> name, value)) |> Map.ofList
            let before = values.Current |> Map.tryFind ticksName
            values.Set read

            match Map.tryFind ticksName read, before with
            | Some tick, Some last when tick < last -> points.Set Map.empty
            | Some tick, last when last <> Some tick ->
                points.Set(
                    (points.Current, declared)
                    ||> List.fold (fun all widget ->
                        match widget with
                        | Plot name ->
                            match Map.tryFind name read with
                            | Some value ->
                                let line = (tick, value) :: (all |> Map.tryFind name |> Option.defaultValue [])
                                all |> Map.add name (List.truncate plotted line)
                            | None -> all
                        | _ -> all)
                )
            | _ -> ()

        let act (what: unit -> string list) =
            say (what ())
            look ()

        let load () =
            chosen.Set None
            set.Set Map.empty
            points.Set Map.empty
            values.Set Map.empty
            act (fun () -> benches.Current[at.Current].Load source.Current)

        ctx.useEffect (
            handler =
                (fun () ->
                    load ()

                    Avalonia.Threading.DispatcherTimer.Run(
                        (fun () ->
                            say ((benches.Current[at.Current]).Advance 200)
                            look ()
                            true),
                        lookEvery
                    )),
            triggers = [ EffectTrigger.AfterInit ]
        )

        let button (label: string) (enabled: bool) (click: unit -> unit) : IView =
            Button.create
                [ Button.content label
                  Button.isEnabled enabled
                  Button.margin (Thickness(0.0, 0.0, 6.0, 0.0))
                  Button.onClick ((fun _ -> click ()), SubPatchOptions.Always) ]

        let heading (text: string) : IView =
            TextBlock.create
                [ TextBlock.text text
                  TextBlock.fontSize 11.0
                  TextBlock.foreground palette.muted
                  TextBlock.margin (Thickness(0.0, 0.0, 0.0, 4.0)) ]

        // ---- the Interface tab ------------------------------------------------

        let buttonOf (wordOf: string) (forever: bool) : IView =
            if forever then
                let label = if going.Current then $"stop {wordOf}" else $"{wordOf} ↻"
                let enabled = going.Current || not busy.Current

                button label enabled (fun () ->
                    if going.Current then
                        act (fun () -> bench.Release())
                    else
                        act (fun () -> bench.Press(wordOf, true)))
            else
                button wordOf (not busy.Current) (fun () ->
                    if wordOf = "setup" then points.Set Map.empty
                    act (fun () -> bench.Press(wordOf, false)))

        let sliderOf (name: string) (least: int64) (most: int64) (step: int64) (start: int64) : IView =
            let value = set.Current |> Map.tryFind name |> Option.defaultValue start

            StackPanel.create
                [ StackPanel.margin (Thickness(0.0, 0.0, 0.0, 10.0))
                  StackPanel.children
                      [ DockPanel.create
                            [ DockPanel.children
                                  [ TextBlock.create
                                        [ TextBlock.dock Dock.Right
                                          TextBlock.fontFamily mono
                                          TextBlock.text (string value) ]
                                    TextBlock.create [ TextBlock.text name ] ] ]
                        Slider.create
                            [ Slider.minimum (float least)
                              Slider.maximum (float most)
                              Slider.tickFrequency (float step)
                              Slider.isSnapToTickEnabled true
                              Slider.value (float value)
                              Slider.onValueChanged (
                                  (fun moved ->
                                      let snapped = least + ((int64 (round moved) - least) / step) * step

                                      if snapped <> value then
                                          set.Set(set.Current |> Map.add name snapped)
                                          say (bench.Set(name, snapped))),
                                  SubPatchOptions.Always
                              ) ] ] ]

        let monitorOf (name: string) : IView =
            Border.create
                [ Border.borderBrush palette.muted
                  Border.borderThickness 1.0
                  Border.cornerRadius 3.0
                  Border.padding (Thickness(8.0, 4.0))
                  Border.margin (Thickness(0.0, 0.0, 0.0, 6.0))
                  Border.child (
                      DockPanel.create
                          [ DockPanel.children
                                [ TextBlock.create
                                      [ TextBlock.dock Dock.Right
                                        TextBlock.fontFamily mono
                                        TextBlock.text (values.Current |> Map.tryFind name |> Option.map string |> Option.defaultValue "") ]
                                  TextBlock.create [ TextBlock.foreground palette.muted; TextBlock.text name ] ] ]
                  ) ]

        /// One variable against the ticks: a line two units thick in the one
        /// accent colour, its range at the left, the last value at the
        /// right, and nothing else. One series, so its title names it.
        let plotOf (name: string) : IView =
            let line = points.Current |> Map.tryFind name |> Option.defaultValue [] |> List.rev
            let label (text: string) (dock: Dock) (alignment: HorizontalAlignment) : IView =
                TextBlock.create
                    [ TextBlock.dock dock
                      TextBlock.fontSize 11.0
                      TextBlock.fontFamily mono
                      TextBlock.foreground palette.muted
                      TextBlock.horizontalAlignment alignment
                      TextBlock.text text ]

            let drawn, low, high, first, last =
                match line with
                | [] -> [], 0L, 1L, 0L, 0L
                | _ ->
                    let low = line |> List.map snd |> List.min
                    let high = line |> List.map snd |> List.max
                    let low, high = if low = high then low - 1L, high + 1L else low, high
                    let first, last = fst line.Head, fst (List.last line)
                    let across = float (max 1L (last - first))

                    [ for tick, value in line ->
                          Point(
                              float (tick - first) / across * plotWidth,
                              plotHeight - float (value - low) / float (high - low) * plotHeight
                          ) ],
                    low,
                    high,
                    first,
                    last

            StackPanel.create
                [ StackPanel.margin (Thickness(0.0, 0.0, 0.0, 16.0))
                  StackPanel.children
                      [ DockPanel.create
                            [ DockPanel.width (plotWidth + 44.0)
                              DockPanel.horizontalAlignment HorizontalAlignment.Left
                              DockPanel.children
                                  [ TextBlock.create
                                        [ TextBlock.dock Dock.Right
                                          TextBlock.fontFamily mono
                                          TextBlock.text (line |> List.tryLast |> Option.map (snd >> string) |> Option.defaultValue "") ]
                                    TextBlock.create [ TextBlock.fontWeight FontWeight.SemiBold; TextBlock.text name ] ] ]
                        DockPanel.create
                            [ DockPanel.width (plotWidth + 44.0)
                              DockPanel.horizontalAlignment HorizontalAlignment.Left
                              DockPanel.margin (Thickness(0.0, 4.0, 0.0, 0.0))
                              DockPanel.children
                                  [ DockPanel.create
                                        [ DockPanel.dock Dock.Bottom
                                          DockPanel.margin (Thickness(44.0, 2.0, 0.0, 0.0))
                                          DockPanel.children
                                              [ label (string last) Dock.Right HorizontalAlignment.Right
                                                label $"{ticksName} %d{first}" Dock.Left HorizontalAlignment.Left ] ]
                                    DockPanel.create
                                        [ DockPanel.dock Dock.Left
                                          DockPanel.width 40.0
                                          DockPanel.margin (Thickness(0.0, 0.0, 4.0, 0.0))
                                          DockPanel.lastChildFill false
                                          DockPanel.children
                                              [ label (string high) Dock.Top HorizontalAlignment.Right
                                                label (string low) Dock.Bottom HorizontalAlignment.Right ] ]
                                    Border.create
                                        [ Border.borderBrush palette.muted
                                          Border.borderThickness (Thickness(1.0, 0.0, 0.0, 1.0))
                                          Border.child (
                                              Canvas.create
                                                  [ Canvas.width plotWidth
                                                    Canvas.height plotHeight
                                                    Canvas.clipToBounds true
                                                    Canvas.children
                                                        [ Polyline.create
                                                              [ Polyline.points drawn
                                                                Polyline.stroke palette.accent
                                                                Polyline.strokeThickness 2.0
                                                                Polyline.strokeJoin PenLineJoin.Round ] ] ]
                                          ) ] ] ] ] ]

        let interfaceTab: IView =
            match widgets.Current with
            | [] ->
                TextBlock.create
                    [ TextBlock.margin (Thickness 12.0)
                      TextBlock.foreground palette.muted
                      TextBlock.textWrapping TextWrapping.Wrap
                      TextBlock.text
                          "This program declares no interface. Outside any definition, or at the line below: `1 100 1 50 slider name`, `monitor name`, `plot name`, `button word`, `forever button word`." ]
            | declared ->
                DockPanel.create
                    [ DockPanel.margin (Thickness(4.0, 10.0, 4.0, 0.0))
                      DockPanel.children
                          [ StackPanel.create
                                [ StackPanel.dock Dock.Left
                                  StackPanel.width 250.0
                                  StackPanel.margin (Thickness(0.0, 0.0, 28.0, 0.0))
                                  StackPanel.children
                                      [ yield
                                            StackPanel.create
                                                [ StackPanel.orientation Orientation.Horizontal
                                                  StackPanel.margin (Thickness(0.0, 0.0, 0.0, 6.0))
                                                  StackPanel.children
                                                      [ for widget in declared do
                                                            match widget with
                                                            | Button(wordOf, forever) -> yield buttonOf wordOf forever
                                                            | _ -> () ] ]
                                            :> IView
                                        yield
                                            TextBlock.create
                                                [ TextBlock.fontFamily mono
                                                  TextBlock.margin (Thickness(0.0, 0.0, 0.0, 14.0))
                                                  TextBlock.text (
                                                      match values.Current |> Map.tryFind ticksName with
                                                      | Some tick -> $"{ticksName}: %d{tick}"
                                                      | None -> ""
                                                  ) ]
                                            :> IView
                                        for widget in declared do
                                            match widget with
                                            | Slider(name, least, most, step, start) -> yield sliderOf name least most step start
                                            | _ -> ()
                                        for widget in declared do
                                            match widget with
                                            | Monitor name -> yield monitorOf name
                                            | _ -> () ] ]
                            ScrollViewer.create
                                [ ScrollViewer.content (
                                      StackPanel.create
                                          [ StackPanel.children
                                                [ for widget in declared do
                                                      match widget with
                                                      | Plot name -> yield plotOf name
                                                      | _ -> () ] ]
                                  ) ] ] ]

        // ---- the Info tab -----------------------------------------------------

        let infoTab: IView =
            ScrollViewer.create
                [ ScrollViewer.content (
                      TextBlock.create
                          [ TextBlock.margin (Thickness 12.0)
                            TextBlock.textWrapping TextWrapping.Wrap
                            TextBlock.lineHeight 22.0
                            TextBlock.text (
                                match notesOf source.Current with
                                | "" -> "This program opens with no comment. What it opens with, in lines that begin with \\, is shown here."
                                | notes -> notes
                            ) ]
                  ) ]

        // ---- the Code tab -----------------------------------------------------

        let editor: IView =
            DockPanel.create
                [ DockPanel.children
                      [ StackPanel.create
                            [ StackPanel.dock Dock.Bottom
                              StackPanel.orientation Orientation.Horizontal
                              StackPanel.margin (Thickness(0.0, 6.0, 0.0, 0.0))
                              StackPanel.children
                                  [ button "Load" true load
                                    TextBox.create
                                        [ TextBox.width 150.0
                                          TextBox.fontFamily mono
                                          TextBox.margin (Thickness(12.0, 0.0, 6.0, 0.0))
                                          TextBox.text word.Current
                                          TextBox.placeHolderText "a word"
                                          TextBox.onTextChanged (word.Set, SubPatchOptions.Always) ]
                                    button "Start" (word.Current <> "") (fun () -> act (fun () -> bench.Start word.Current))
                                    button
                                        (if List.contains (word.Current.ToLowerInvariant()) bench.Breaks then "Clear break" else "Break")
                                        (word.Current <> "")
                                        (fun () -> act (fun () -> bench.ToggleBreak word.Current))
                                    TextBlock.create
                                        [ TextBlock.verticalAlignment VerticalAlignment.Center
                                          TextBlock.foreground palette.muted
                                          TextBlock.text (
                                              match bench.Breaks with
                                              | [] -> ""
                                              | breaks -> "breaks at: " + String.concat ", " breaks
                                          ) ] ] ]
                        TextBox.create
                            [ TextBox.acceptsReturn true
                              TextBox.acceptsTab true
                              TextBox.fontFamily mono
                              TextBox.fontSize 13.0
                              TextBox.text source.Current
                              TextBox.onTextChanged (source.Set, SubPatchOptions.Always) ] ] ]

        let threadRow (row: ThreadRow) : IView =
            Button.create
                [ Button.horizontalAlignment HorizontalAlignment.Stretch
                  Button.horizontalContentAlignment HorizontalAlignment.Left
                  Button.padding (Thickness(8.0, 3.0))
                  Button.margin (Thickness(0.0, 0.0, 0.0, 2.0))
                  Button.background (if chosen.Current = Some row.slot then palette.accent else Brushes.Transparent :> IBrush)
                  Button.content (
                      TextBlock.create
                          [ TextBlock.fontFamily mono
                            TextBlock.text (
                                let thread =
                                    match row.number with
                                    | Some number -> $"  thread %-3d{number}"
                                    | None -> ""

                                $"slot %d{row.slot}{thread}  %-14s{row.place}  {describe row.state}"
                            ) ]
                  )
                  Button.onClick (
                      (fun _ ->
                          chosen.Set(Some row.slot)
                          looked.Set(bench.Look row.slot)),
                      SubPatchOptions.Always
                  ) ]

        let cells (stack: string list) = if stack.IsEmpty then "empty" else String.concat "  " stack

        let thread: IView =
            match looked.Current with
            | None ->
                TextBlock.create
                    [ TextBlock.foreground palette.muted
                      TextBlock.text "Choose a thread to look into it." ]
            | Some detail ->
                let slot = detail.row.slot

                StackPanel.create
                    [ StackPanel.spacing 4.0
                      StackPanel.children
                          [ TextBlock.create
                                [ TextBlock.fontFamily mono
                                  TextBlock.text (
                                      let thread =
                                          match detail.row.number with
                                          | Some number -> $"thread %d{number} in slot %d{slot}"
                                          | None -> $"the thread in slot %d{slot}"

                                      $"{thread}, at {detail.row.place}, {describe detail.row.state}"
                                  ) ]
                            TextBlock.create
                                [ TextBlock.fontFamily mono
                                  TextBlock.textWrapping TextWrapping.Wrap
                                  TextBlock.text ("data    " + cells (List.map string detail.data)) ]
                            TextBlock.create
                                [ TextBlock.fontFamily mono
                                  TextBlock.textWrapping TextWrapping.Wrap
                                  TextBlock.text ("return  " + cells detail.returns) ]
                            TextBlock.create
                                [ TextBlock.fontFamily mono
                                  TextBlock.textWrapping TextWrapping.Wrap
                                  TextBlock.isVisible (not detail.own.IsEmpty)
                                  TextBlock.text ("own     " + (detail.own |> List.map (fun (name, value) -> $"{name} %d{int32 (uint32 value)}") |> String.concat "   ")) ]
                            StackPanel.create
                                [ StackPanel.orientation Orientation.Horizontal
                                  StackPanel.margin (Thickness(0.0, 6.0, 0.0, 0.0))
                                  StackPanel.children
                                      [ button "Stop" (detail.row.state = Running) (fun () -> act (fun () -> bench.Stop slot))
                                        button "Step" (detail.row.state = Stopped || detail.row.state = AtBreak) (fun () -> act (fun () -> bench.Step slot))
                                        button "Resume" (detail.row.state = Stopped || detail.row.state = AtBreak) (fun () -> act (fun () -> bench.Resume slot)) ] ] ] ]

        let side: IView =
            DockPanel.create
                [ DockPanel.margin (Thickness(12.0, 0.0, 0.0, 0.0))
                  DockPanel.children
                      [ Border.create
                            [ Border.dock Dock.Bottom
                              Border.borderBrush palette.muted
                              Border.borderThickness (Thickness(0.0, 1.0, 0.0, 0.0))
                              Border.padding (Thickness(0.0, 8.0, 0.0, 0.0))
                              Border.minHeight 150.0
                              Border.child (StackPanel.create [ StackPanel.children [ heading "THREAD"; thread ] ]) ]
                        DockPanel.create [ DockPanel.dock Dock.Top; DockPanel.children [ heading "THREADS" ] ]
                        ScrollViewer.create
                            [ ScrollViewer.content (
                                  StackPanel.create
                                      [ StackPanel.children (
                                            match threads.Current with
                                            | [] ->
                                                [ TextBlock.create
                                                      [ TextBlock.foreground palette.muted
                                                        TextBlock.text "No threads. Start a word." ]
                                                  :> IView ]
                                            | rows -> List.map threadRow rows
                                        ) ]
                              ) ] ] ]

        let codeTab: IView =
            Grid.create
                [ Grid.margin (Thickness(0.0, 8.0, 0.0, 0.0))
                  Grid.columnDefinitions "3*,2*"
                  Grid.children
                      [ Border.create [ Grid.column 0; Border.child editor ]
                        Border.create [ Grid.column 1; Border.child side ] ] ]

        // ---- what is under every tab -------------------------------------------

        let log = String.concat "\n" said.Current

        let console: IView =
            DockPanel.create
                [ DockPanel.children
                      [ DockPanel.create
                            [ DockPanel.dock Dock.Bottom
                              DockPanel.margin (Thickness(0.0, 6.0, 0.0, 0.0))
                              DockPanel.children
                                  [ TextBlock.create
                                        [ TextBlock.dock Dock.Left
                                          TextBlock.fontFamily mono
                                          TextBlock.verticalAlignment VerticalAlignment.Center
                                          TextBlock.foreground palette.muted
                                          TextBlock.margin (Thickness(0.0, 0.0, 8.0, 0.0))
                                          TextBlock.text "observer>" ]
                                    TextBox.create
                                        [ TextBox.fontFamily mono
                                          TextBox.placeHolderText "a line to run, a definition, a word of the interface such as `plot ones`, or a debugger command such as /threads"
                                          TextBox.text typed.Current
                                          TextBox.onTextChanged (typed.Set, SubPatchOptions.Always)
                                          TextBox.onKeyDown (
                                              (fun e ->
                                                  if e.Key = Key.Enter && typed.Current.Trim() <> "" then
                                                      e.Handled <- true
                                                      let line = typed.Current
                                                      typed.Set ""
                                                      say [ $"> {line}" ]
                                                      act (fun () -> bench.Line line |> List.map (fun shown -> $"  {shown}"))),
                                              SubPatchOptions.Always
                                          ) ] ] ]
                        TextBox.create
                            [ TextBox.isReadOnly true
                              TextBox.acceptsReturn true
                              TextBox.fontFamily mono
                              TextBox.fontSize 12.0
                              TextBox.text log
                              TextBox.caretIndex log.Length ] ] ]

        let which: IView =
            StackPanel.create
                [ StackPanel.orientation Orientation.Horizontal
                  StackPanel.margin (Thickness(0.0, 0.0, 0.0, 6.0))
                  StackPanel.children
                      [ TextBlock.create
                            [ TextBlock.verticalAlignment VerticalAlignment.Center
                              TextBlock.foreground palette.muted
                              TextBlock.margin (Thickness(0.0, 0.0, 8.0, 0.0))
                              TextBlock.text "Core" ]
                        ComboBox.create
                            [ ComboBox.minWidth 420.0
                              ComboBox.dataItems (cores |> List.map (fun core -> core.name))
                              ComboBox.selectedIndex at.Current
                              ComboBox.onSelectedIndexChanged (
                                  (fun index ->
                                      if index >= 0 && index <> at.Current then
                                          at.Set index
                                          source.Set cores[index].sample
                                          word.Set cores[index].start
                                          chosen.Set None
                                          looked.Set None
                                          threads.Set []
                                          set.Set Map.empty
                                          points.Set Map.empty
                                          values.Set Map.empty
                                          say ((benches.Current[index]).Load cores[index].sample)),
                                  SubPatchOptions.Always
                              ) ] ] ]

        Grid.create
            [ Grid.margin (Thickness 10.0)
              Grid.rowDefinitions "Auto,*,8,190"
              Grid.children
                  [ Border.create [ Grid.row 0; Border.child which ]
                    TabControl.create
                        [ Grid.row 1
                          TabControl.selectedIndex tab.Current
                          TabControl.onSelectedIndexChanged ((fun index -> if index >= 0 then tab.Set index), SubPatchOptions.Always)
                          TabControl.viewItems
                              [ TabItem.create [ TabItem.header "Interface"; TabItem.content interfaceTab ]
                                TabItem.create [ TabItem.header "Info"; TabItem.content infoTab ]
                                TabItem.create [ TabItem.header "Code"; TabItem.content codeTab ] ] ]
                    Border.create [ Grid.row 3; Border.child console ] ] ])
