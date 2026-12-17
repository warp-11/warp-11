/// The workbench held to what it says it does, with no window: a program
/// loaded into a core in the simulator, typed at, broken into and stepped.
module Warp11.ForthView.Checks

open Warp11.ForthView.Workbench

let private source =
    """
: square ( n -- n ) dup dup begin 1- dup while >r over + r> repeat drop nip ;
: bump ( n -- n ) 1+ ;
: count-up ( -- ) 0 begin bump again ;
: main ( -- ) ;
"""

let private fresh () =
    let bench = Workbench plainCore
    bench, bench.Load source

let private placeOf (bench: Workbench) (slot: int) =
    bench.Look slot |> Option.map (fun detail -> detail.row.place, detail.row.state, detail.data, detail.returns)

let private loads () =
    match fresh () with
    | _, [ said ] when said.StartsWith "loaded 4 words" -> None
    | _, said -> Some $"loading said %A{said}"

let private linesRun () =
    let bench, _ = fresh ()
    let squared = bench.Line "5 square"
    let defined = bench.Line ": twice dup + ;"
    let twice = bench.Line "twice"

    if squared <> [ "ok  25" ] then Some $"`5 square` said %A{squared}"
    elif twice <> [ "ok  50" ] then Some $"a word defined at the prompt, used: %A{defined} then %A{twice}"
    else None

let private refusalsAreSaid () =
    let bench, _ = fresh ()
    let line = bench.Line "nonsense"
    let load = bench.Load ": broken ( -- ) 1 ;  : main ;"
    let still = bench.Line "2 square"

    match line, load with
    | [ first ], [ second ] when first.Contains "not a word" && second.Contains "broken" ->
        if still = [ "ok  4" ] then None else Some $"after a load that was refused the old program should still be there; `2 square` said %A{still}"
    | _ -> Some $"a line that does not compile said %A{line}, and a program that does not said %A{load}"

let private breaksAndSteps () =
    let bench, _ = fresh ()
    let started = bench.Start "count-up"
    bench.ToggleBreak "bump" |> ignore
    let events = bench.Advance 2000

    match bench.Threads() |> List.tryFind (fun row -> row.state = AtBreak) with
    | None -> Some $"no thread reached the break at bump: started %A{started}, then %A{events}, threads %A{bench.Threads()}"
    | Some row ->
        let before = placeOf bench row.slot

        let steps =
            [ for _ in 1..4 do
                  bench.Step row.slot |> ignore
                  bench.Advance 200 |> ignore
                  yield placeOf bench row.slot |> Option.map (fun (place, state, _, _) -> place, state) ]

        let wanted = [ for place in [ "1+"; "1+ +1"; "count-up +2"; "count-up +1" ] -> Some(place, Stopped) ]

        match before with
        | Some("bump", AtBreak, [ count ], [ "count-up +2" ]) when steps = wanted ->
            bench.ToggleBreak "bump" |> ignore
            bench.Resume row.slot |> ignore
            bench.Advance 2000 |> ignore

            match bench.Look row.slot with
            | Some { row = { state = Running }; data = now :: _ } when now > count -> None
            | later -> Some $"resumed after the break was cleared, the thread is %A{later}; it had counted %d{count}"
        | _ -> Some $"at the break the thread was %A{before}, and four steps went %A{steps}"

let private stops () =
    let bench, _ = fresh ()
    bench.Start "count-up" |> ignore
    bench.Advance 1000 |> ignore
    let slot = (bench.Threads() |> List.find (fun row -> row.state = Running)).slot
    bench.Stop slot |> ignore
    bench.Advance 200 |> ignore
    let first = placeOf bench slot
    bench.Advance 2000 |> ignore
    let second = placeOf bench slot

    match first, second with
    | Some(_, Stopped, _, _), Some(_, Stopped, _, _) when first = second -> None
    | _ -> Some $"a stopped thread was %A{first} and then %A{second}"

/// The Minority Game's core: the game started from the workbench plays
/// rounds; a trader stopped at its turn shows its number, the round's
/// message on its stack and its own cells by name; and it is stepped and
/// let go, and the game plays on.
let private gameIsDebugged () =
    let bench = Workbench gameCore
    let loaded = bench.Load gameCore.sample
    let ticks () = bench.Value "ticks" |> Option.defaultValue -1L

    let until (most: int) (found: unit -> bool) =
        let rec go (left: int) = if found () || left = 0 then () else (bench.Advance 500 |> ignore; go (left - 1))
        go most

    bench.Press("setup", false) |> ignore
    until 100 (fun () -> not bench.Busy)
    bench.Press("go", true) |> ignore
    until 200 (fun () -> ticks () >= 2L)
    let played = ticks ()
    bench.ToggleBreak "turn" |> ignore
    until 100 (fun () -> bench.Threads() |> List.exists (fun row -> row.state = AtBreak))

    match bench.Threads() |> List.tryFind (fun row -> row.state = AtBreak) with
    | None -> Some $"no trader reached the break at `turn`: loading said %A{loaded}, and the game reached tick %d{played}"
    | Some row ->
        let before = bench.Look row.slot
        bench.Step row.slot |> ignore
        let after = bench.Look row.slot
        bench.ToggleBreak "turn" |> ignore

        for held in bench.Threads() do
            if held.state = AtBreak || held.state = Stopped then bench.Resume held.slot |> ignore

        let reached = ticks ()
        until 200 (fun () -> ticks () >= reached + 2L)
        let later = ticks ()

        match before, after with
        | Some stopped, Some stepped ->
            let names = stopped.own |> List.map fst

            if played < 2L then Some $"the game reached only tick %d{played} before the break"
            elif row.number.IsNone then Some "a slot of a core with a thread table does not say which thread it holds"
            elif stopped.row.place <> "turn" || stopped.data.Length <> 2 then Some $"at the break the trader is at {stopped.row.place} with %A{stopped.data} on its stack; a round's message is two cells"
            elif not (List.contains "score" names && List.contains "scores +4" names) then Some $"its own cells are named %A{names}"
            elif stepped.row.place <> "turn +1" || stepped.row.state <> Stopped then Some $"stepped, the trader is at {stepped.row.place}, %A{stepped.row.state}"
            elif later < reached + 2L then Some $"let go at tick %d{reached}, the game reached only tick %d{later}"
            else None
        | _ -> Some $"the trader at the break could not be looked into: %A{before} then %A{after}"

/// The Minority Game as a model: its interface is what its program
/// declares; `setup` and `go` pressed as buttons play the game in F#,
/// read from its variables; `go` pressed forever plays on until it is
/// released, and ends at a tick; and `setup` again, with `number` set,
/// begins a game of that many.
let private modelPlays () =
    let game = Warp11.Forth.Minority.workbenchGame
    let bench = Workbench gameCore
    bench.Load gameCore.sample |> ignore
    let value (name: string) = bench.Value name |> Option.map int |> Option.defaultValue -1

    /// The history and how many chose one after each of so many rounds,
    /// with the first `number` of the market's traders.
    let played (number: int) (rounds: int) =
        ({ game.market with traders = game.market.traders[0 .. number - 1] }, [ 1..rounds ])
        ||> List.scan (fun before _ -> Warp11.Forth.Minority.round before)
        |> List.map (fun market -> market.history, market.traders |> Array.filter (fun trader -> trader.choice = 1) |> Array.length)

    let settle (most: int) (settled: unit -> bool) =
        let rec go (left: int) = if settled () || left = 0 then () else (bench.Advance 500 |> ignore; go (left - 1))
        go most

    let widgets = bench.Widgets
    let number = value "number"
    let pressed = bench.Press("setup", false)
    settle 100 (fun () -> not bench.Busy)
    let atSetup = value "history", value "ones"
    bench.Press("go", true) |> ignore
    settle 200 (fun () -> value "ticks" >= 4)
    let wentOn = bench.Going
    bench.Release() |> ignore
    settle 100 (fun () -> not bench.Busy)
    let ticks = value "ticks"
    let after = value "history", value "ones"
    bench.Advance 500 |> ignore
    let stayed = value "ticks"
    bench.Set("number", 5L) |> ignore
    bench.Press("setup", false) |> ignore
    settle 100 (fun () -> not bench.Busy)
    let fewer = value "number", value "ticks", (value "history", value "ones")

    let wantedWidgets =
        [ Warp11.Forth.Ports.Slider("number", 1L, int64 game.market.traders.Length, 2L, int64 number)
          Warp11.Forth.Ports.Monitor "history"
          Warp11.Forth.Ports.Monitor "minority"
          Warp11.Forth.Ports.Plot "ones"
          Warp11.Forth.Ports.Button("setup", false)
          Warp11.Forth.Ports.Button("go", true) ]

    if widgets <> wantedWidgets then Some $"the model's interface is %A{widgets}"
    elif atSetup <> List.head (played number 0) then Some $"after setup the core has %A{atSetup}; the game has %A{List.head (played number 0)}; pressing said %A{pressed}"
    elif ticks < 4 || not wentOn then Some $"go forever reached only tick %d{ticks}"
    elif bench.Going || bench.Busy then Some "released, go is still going"
    elif after <> List.last (played number ticks) then Some $"after %d{ticks} ticks the core has %A{after}; the game has %A{List.last (played number ticks)}"
    elif stayed <> ticks then Some $"released at tick %d{ticks}, the core went on to %d{stayed}"
    elif fewer <> (5, 0, List.head (played 5 0)) then Some $"set up again with five traders, the core has %A{fewer}; the game has %A{List.head (played 5 0)}"
    else None

/// The same game on two cores, a foreman a core: `setup` and `go` play
/// the game in F#, and with `number` set to 5, so that one core has three
/// traders and the other two, it is that game.
let private coresPlayOn (game: Warp11.Forth.MinorityCores.CoresGame) (core: Core) () =
    let bench = Workbench core
    bench.Load core.sample |> ignore
    let value (name: string) = bench.Value name |> Option.map int |> Option.defaultValue -1

    let played (number: int) (rounds: int) =
        ({ game.market with traders = game.market.traders[0 .. number - 1] }, [ 1..rounds ])
        ||> List.fold (fun before _ -> Warp11.Forth.Minority.round before)
        |> fun market -> market.history, market.traders |> Array.filter (fun trader -> trader.choice = 1) |> Array.length

    let settle (most: int) (settled: unit -> bool) =
        let rec go (left: int) = if settled () || left = 0 then () else (bench.Advance 500 |> ignore; go (left - 1))
        go most

    let run (number: int) =
        bench.Set("number", int64 number) |> ignore
        bench.Press("setup", false) |> ignore
        settle 200 (fun () -> not bench.Busy)
        let atSetup = value "history", value "ones"
        bench.Press("go", true) |> ignore
        settle 300 (fun () -> value "ticks" >= 4)
        bench.Release() |> ignore
        settle 200 (fun () -> not bench.Busy)
        let ticks = value "ticks"
        atSetup, ticks, (value "history", value "ones")

    [ for number in [ game.market.traders.Length; 5 ] do
          let atSetup, ticks, after = run number

          if atSetup <> played number 0 then
              yield $"%d{number} traders on %d{game.cores} cores: after setup the cores have %A{atSetup}; the game has %A{played number 0}"
          elif ticks < 4 then
              yield $"%d{number} traders on %d{game.cores} cores: go forever reached only tick %d{ticks}"
          elif after <> played number ticks then
              yield $"%d{number} traders on %d{game.cores} cores: after %d{ticks} ticks the cores have %A{after}; the game has %A{played number ticks}" ]
    |> List.tryHead

let private coresPlay = coresPlayOn Warp11.Forth.MinorityCores.simulatedGame coresCore
let private coresUnitPlay = coresPlayOn Warp11.Forth.MinorityCores.simulatedUnitGame coresUnitCore
let private coresGroupPlay = coresPlayOn Warp11.Forth.MinorityCores.simulatedGroupGame coresGroupCore

let checks: (string * (unit -> string option)) list =
    [ "workbench: a program is loaded into a fresh core", loads
      "workbench: a typed line runs, and a word defined at the prompt is kept", linesRun
      "workbench: what does not compile is said, and the core is left as it was", refusalsAreSaid
      "workbench: a thread reaches a break, is stepped an instruction at a time, and goes on", breaksAndSteps
      "workbench: a stopped thread stays where it is", stops
      "workbench: the Minority Game's core plays, a trader is stopped at its turn with its own cells named, stepped and let go", gameIsDebugged
      "model: the Minority Game's buttons, slider and variables play the game in F#, and go forever ends at a tick when released", modelPlays
      "model: the Minority Game on two cores, a foreman a core, plays the game in F# with eleven traders and with five", coresPlay
      "model: the same with a unit among the messages working out each turn plays the game in F#", coresUnitPlay
      "model: the same with each core's traders as records one actor holds plays the game in F#", coresGroupPlay ]
