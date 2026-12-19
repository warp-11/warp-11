/// A Forth core one can load a program into, type at, and stop and step:
/// what the workbench's window shows, with no window in it. The core is
/// the REPL design, in the simulator or on a board, reached the same way.
module Warp11.ForthView.Workbench

open Warp11
open Warp11.Forth
open Warp11.Forth.Compiler
open Warp11.Forth.Ports
open Warp11.Forth.Layer

/// What a thread is doing.
type ThreadState =
    | Running
    /// Parked on something outside the core.
    | Waiting
    /// Parked at a break set here.
    | AtBreak
    /// Kept from running by the workbench.
    | Stopped
    /// The thread typed lines run on, between lines.
    | AtPrompt

let describe (state: ThreadState) =
    match state with
    | Running -> "running"
    | Waiting -> "waiting"
    | AtBreak -> "at a break"
    | Stopped -> "stopped"
    | AtPrompt -> "the prompt's"

/// A thread as the list of threads has it.
type ThreadRow =
    { slot: int
      /// Which thread the slot holds, in a core that has more threads than
      /// slots.
      number: int option
      /// Where it is: a word, and how far into it.
      place: string
      state: ThreadState }

/// A thread looked into.
type ThreadDetail =
    { row: ThreadRow
      /// Its own cells, each by the name the program gives it.
      own: (string * uint64) list
      /// The data stack, the top last.
      data: uint64 list
      /// The return stack as places in the code, the top last.
      returns: string list }

/// A core the workbench has made and reached.
type Reached =
    { console: Repl.Console
      /// The core has more threads than slots, and a slot says which
      /// thread it holds.
      numbered: bool
      /// Move the design on by so many cycles, where it is the
      /// workbench's to move. A board moves by itself.
      advance: int -> unit
      /// A word of the program's variables read, and one set, where the
      /// design lets the host reach them.
      variable: ((int -> uint64) * (int -> uint64 -> unit)) option
      /// What the design has to say for itself since it was last asked.
      notes: unit -> string list
      /// Let go of the core, when another is made in its place.
      close: unit -> unit }

/// A kind of core the workbench can make: its name, a program to open it
/// with, and how a core running a program is made and reached.
type Core =
    { name: string
      sample: string
      /// A word worth starting in the sample.
      start: string
      /// Milliseconds of each look the window spends moving a core in the
      /// simulator on.
      spend: int
      reach: string -> Reached }

/// The plain core in the simulator: the REPL design as the KV260 has it,
/// with sixteen slots so that a look at every thread is quick.
let private plain: OnBoard.ReplOn =
    { board = kv260
      build = { ForthBuild.allBlock 16 with debug = true; codeWords = 1024 }
      depths = { data = 15; returns = 15; mailbox = 7; message = 4; outgoing = 128; incoming = 2 } }

let private plainSample =
    """\ A counter that never ends, and a word to try at the prompt.

: square ( n -- n ) dup dup begin 1- dup while >r over + r> repeat drop nip ;

: count-up ( -- ) 0 begin 1+ again ;

: main ( -- ) ;
"""

let plainCore: Core =
    { name = "a plain core, in the simulator"
      sample = plainSample
      start = "count-up"
      spend = 40
      reach =
        fun source ->
            let top = BoardTop.boardTop plain.board viaRegisters (OnBoard.replDesignOf source plain.build plain.depths)
            let sim = Sim(top.top, checkAsserts = true)
            sim.Reset()

            { console = OnBoard.debugConsole (Warp11.SimAxi.client sim) top (OnBoard.replKind plain.depths).kind plain.build source
              numbered = false
              advance = fun cycles -> for _ in 1..cycles do sim.Tick()
              variable = None
              notes = fun () -> []
              close = ignore } }

/// The Minority Game's core in the simulator: an observer and its traders
/// as threads, on fewer slots than there are traders. Start `main` to play.
let gameCore: Core =
    let game = Minority.workbenchGame

    { name = $"the Minority Game's core, %d{game.market.traders.Length} traders on %d{game.slots} slots, in the simulator"
      sample = Minority.workbenchSource game
      start = "setup"
      spend = 150
      reach =
        fun source ->
            let top = Minority.workbenchTop game source
            let sim = Sim(top.top, checkAsserts = true)
            sim.Reset()
            let client = Warp11.SimAxi.client sim

            let field (name: string) =
                match top.registers |> List.tryFind (fst >> (=) name) with
                | Some(_, ({ kind = RoField(at, bits) } as entry)) -> (client.read32 entry.offset >>> at) &&& ((1UL <<< bits) - 1UL)
                | _ -> failwith $"the game's design has no value called '{name}'"

            let mutable told = 0UL

            { console = Minority.workbenchConsole client game source
              numbered = true
              advance = fun cycles -> for _ in 1..cycles do sim.Tick()
              variable = Some(OnBoard.variablesReach client top)
              notes =
                fun () ->
                    match field "rounds_said" with
                    | rounds when rounds <> told ->
                        told <- rounds
                        let history, ones = field "last_history", field "last_ones"
                        [ $"round %d{rounds}: the history is %d{history}, and %d{ones} chose one" ]
                    | _ -> []
              close = ignore } }

/// The Minority Game on several cores in the simulator: a foreman a core,
/// the observer on the first.
let private coresCoreOf (game: MinorityCores.CoresGame) (sample: string) : Core =
    let how =
        match game.turns with
        | MinorityCores.InForth -> ""
        | MinorityCores.ByUnit -> ", a unit for the turns"
        | MinorityCores.ByGroup -> ", an actor a core for its traders"

    { name = $"the Minority Game on %d{game.cores} cores{how}, %d{game.market.traders.Length} traders, in the simulator"
      sample = sample
      start = "setup"
      spend = 150
      reach =
        fun source ->
            let top = MinorityCores.topOf game source
            let sim = Sim(top.top, checkAsserts = true)
            sim.Reset()
            let client = Warp11.SimAxi.client sim

            { console = MinorityCores.consoleOf client game source
              numbered = true
              advance = fun cycles -> for _ in 1..cycles do sim.Tick()
              variable = Some(OnBoard.variablesReach client top)
              notes = fun () -> []
              close = ignore } }

/// What a command on the board said, and whether it ended well.
let private onBoard (address: string) (command: string) : bool * string =
    let start = System.Diagnostics.ProcessStartInfo("ssh", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)

    for argument in [ "-o"; "BatchMode=yes"; "-o"; "ConnectTimeout=5"; $"ubuntu@{address}"; command ] do
        start.ArgumentList.Add argument

    use running = System.Diagnostics.Process.Start start
    let said = running.StandardOutput.ReadToEnd() + running.StandardError.ReadToEnd()
    running.WaitForExit()
    running.ExitCode = 0, said.Trim()

/// A model's cores on a KV260 at `address`: the app a build installs,
/// with `warp11_forward` and the build's seam, in a directory called
/// `seam`, in `~/warp11-driver`. A fresh core is the app loaded again;
/// the board then runs by itself, and the window only asks. `built` is
/// the program the bitstream runs, and `consoleAt` the sessions at it.
let private onKv260
    (address: string)
    (name: string)
    (app: string)
    (seam: string)
    (built: string)
    (top: unit -> BoardTop.BoardTop)
    (consoleAt: AxiLiteClient -> Repl.Console)
    : Core =
    let mutable link: Warp11.Host.Network.NetworkLink option = None

    { name = name
      sample = built
      start = "setup"
      spend = 0
      reach =
        fun source ->
            link |> Option.iter (fun open' -> (open' :> System.IDisposable).Dispose())
            link <- None

            let loaded, said =
                onBoard
                    address
                    $"pkill -x warp11_forward; sudo -n xmutil unloadapp >/dev/null 2>&1; sudo -n xmutil loadapp {app} >/dev/null 2>&1 || exit 3; sleep 2; cd ~/warp11-driver || exit 4; nohup ./warp11_forward --board {seam} > forward.log 2>&1 < /dev/null & sleep 1"

            if not loaded then
                failwith $"the board at {address} did not load '{app}': {said}"

            let top = top ()
            let opened = Warp11.Host.Network.openForMap address Warp11.Host.Network.defaultPort top.map
            link <- Some opened
            let client = opened.Client
            let console = consoleAt client

            if source <> built then
                console.Session.Replace source |> ignore

            let get, set = OnBoard.variablesReach client top

            for _, index, start in console.Session.Program.variables do
                set index start

            { console = console
              numbered = true
              advance = ignore
              variable = Some(get, set)
              notes = fun () -> []
              close = fun () -> (opened :> System.IDisposable).Dispose() } }

/// The Minority Game's one core on a KV260: the bitstream `Warp11.Forth
/// -- minority-model-board` builds.
let boardCore (address: string) : Core =
    let game = Minority.modelGame
    let built = Minority.modelGameSource

    onKv260
        address
        $"the Minority Game on one core, %d{game.market.traders.Length} traders on %d{game.slots} slots, on the KV260 at {address}"
        "forth-minority-workbench-axi"
        "forth-minority-model"
        built
        (fun () -> Minority.workbenchTop game built)
        (fun client ->
            OnBoard.debugConsoleLaid client (Minority.workbenchTop game built) (Minority.kindFor game.market.traders.Length) (Minority.workbenchBuild game) built (Repl.definedIn built))

/// The Minority Game on `cores` cores of a KV260: the bitstream
/// `Warp11.Forth -- minority-cores-board <dir> <cores>` builds.
let coresBoardCore (address: string) (cores: int) (traders: int) (turns: MinorityCores.Turns) : Core =
    let game = MinorityCores.boardGameOf traders cores turns
    let built = MinorityCores.boardSourceOf game
    let how = if turns = MinorityCores.ByUnit then ", a unit for the turns" else ""

    onKv260
        address
        $"the Minority Game on %d{cores} cores{how}, %d{game.market.traders.Length} traders, on the KV260 at {address}"
        (if turns = MinorityCores.ByUnit then "forth-minority-cores-unit-axi" else "forth-minority-cores-axi")
        (if turns = MinorityCores.ByUnit then "forth-minority-cores-unit" else "forth-minority-cores")
        built
        (fun () -> MinorityCores.topOf game built)
        (fun client -> MinorityCores.consoleOf client game built)

/// The Minority Game on a KV260 as `game` and `network` say: the app and
/// its seam are named for how the turns are taken, as the build names them.
let coresBoardCoreOn (address: string) (network: OnCores.Network) (game: MinorityCores.CoresGame) : Core =
    let built = MinorityCores.boardSourceOf game

    let named, how =
        match game.turns with
        | MinorityCores.InForth -> "", ""
        | MinorityCores.ByUnit -> "-unit", ", a unit for the turns"
        | MinorityCores.ByGroup -> "-group", ", an actor a core"

    onKv260
        address
        $"the Minority Game on %d{game.cores} cores{how}, %d{game.market.traders.Length} traders, on the KV260 at {address}"
        $"forth-minority-cores{named}-axi"
        $"forth-minority-cores{named}"
        built
        (fun () -> MinorityCores.topOn network game built)
        (fun client -> MinorityCores.consoleOn network client game built)

/// The ants on a KV260, a tile a core.
let antsBoardCore (address: string) (network: OnCores.Network) (tiled: AntsCores.TiledWorld) : Core =
    let built = AntsCores.sourceOf tiled

    onKv260
        address
        $"the ants on %d{tiled.cores} cores, a tile each, on the KV260 at {address}"
        "forth-ants-axi"
        "forth-ants"
        built
        (fun () -> AntsCores.topOn network tiled built)
        (fun client -> AntsCores.consoleOn network client tiled built)

let coresCore: Core = coresCoreOf MinorityCores.simulatedGame MinorityCores.simulatedSource

/// The same with a unit beside each core that works out the turns.
let coresUnitCore: Core = coresCoreOf MinorityCores.simulatedUnitGame MinorityCores.simulatedUnitSource

/// The same with each core's traders held by one actor.
let coresGroupCore: Core = coresCoreOf MinorityCores.simulatedGroupGame MinorityCores.simulatedGroupSource

/// The cores the window offers.
let cores: Core list = [ gameCore; coresCore; coresUnitCore; coresGroupCore; plainCore ]

/// The workbench at one kind of core, made afresh each time a program is
/// loaded. Until one is, there is no core and nothing to look at.
type Workbench(core: Core) =
    let mutable reached: Reached option = None
    let mutable breaks: string list = []
    let mutable loaded: string list = []
    let mutable stopped: Set<int> = Set.empty
    let mutable source = core.sample
    let mutable settings: Map<string, int64> = Map.empty
    let mutable going = false

    /// Slots whose thread reached a break that has since been taken
    /// away: still waiting there until it is let go.
    let mutable parked: Set<int> = Set.empty

    /// The variable a word run again and again looks at to know when to
    /// stop.
    let goingWord = "repl-going"

    let said (run: unit -> string list) : string list =
        try
            run ()
        with
        | ForthError message -> [ message ]
        | Twin.StackFault message -> [ $"stack fault: {message}" ]
        | Failure message -> [ message ]

    let there () =
        match reached with
        | Some found -> found
        | None -> raise (ForthError "there is no core yet: load a program")

    let session () = (there ()).console.Session

    /// An address as the word it is in and how far, with a space between:
    /// a word may end in `+`.
    let placeOf (address: int) : string =
        match (session ()).Words |> List.filter (fun (_, start) -> start <= address) |> List.sortBy snd |> List.tryLast with
        | Some(word, start) when start = address -> word
        | Some(word, start) -> $"{word} +%d{address - start}"
        | None -> string address

    let rowOf (slot: int) (seen: Repl.ThreadSeen) : ThreadRow =
        { slot = slot
          number = if (there ()).numbered then Some seen.number else None
          place = placeOf seen.pc
          state =
            if seen.waiting && ((session ()).BreakAt seen.pc || parked.Contains slot) then AtBreak
            elif seen.waiting && (session ()).LineThread = Some slot then AtPrompt
            elif seen.waiting then Waiting
            elif stopped.Contains slot then Stopped
            else Running }

    /// The kind of core this is.
    member _.Core: Core = core

    /// Whether a program has been loaded, and so whether there is a core.
    member _.HasCore: bool = reached.IsSome

    /// The words of the program last loaded.
    member _.Loaded: string list = loaded

    /// The words a break is set at.
    member _.Breaks: string list = breaks

    /// A fresh core running `source`. Nothing runs until a word is
    /// started. Returns what to say; a program that does not compile
    /// leaves the core there was.
    member _.Load(program: string) : string list =
        said (fun () ->
            let fresh = core.reach program
            let words = fresh.console.Session.LayAll()
            reached |> Option.iter (fun old -> old.close ())
            reached <- Some fresh
            source <- program
            settings <- Map.empty
            going <- false
            breaks <- []
            stopped <- Set.empty
            parked <- Set.empty
            loaded <- words
            [ $"loaded %d{loaded.Length} words, %d{fresh.console.Session.CodeSize} instructions" ])

    /// A typed line: one that begins with `/` is the debugger's, a
    /// definition is kept, and anything else runs. Returns what to say.
    member _.Line(line: string) : string list =
        said (fun () ->
            if line.TrimStart().StartsWith "/" then
                (there ()).console.Run line
            elif (session ()).LineRunning then
                // The observer is running a line; only what lays no code
                // may be said meanwhile, and the session says which that is.
                if (session ()).Begin line then [] else [ "ok" ]
            else
                let stack = (session ()).Line line
                let shown = if stack.IsEmpty then "" else "  " + (stack |> List.map string |> String.concat " ")
                [ $"ok{shown}" ])

    /// Start a thread on a word. Returns what to say.
    member _.Start(word: string) : string list =
        said (fun () -> [ $"slot %d{(session ()).Start(word.ToLowerInvariant())}: a thread started on {word}" ])

    /// Set a break at a word's first instruction, or take it away.
    member _.ToggleBreak(word: string) : string list =
        said (fun () ->
            let word = word.ToLowerInvariant()
            let address = (session ()).Lay word

            if List.contains word breaks then
                for slot in 0 .. (session ()).Slots - 1 do
                    match (session ()).Read(slot, 0) with
                    | seen when seen.alive && seen.waiting && seen.pc = address -> parked <- parked.Add slot
                    | _ -> ()

                (session ()).ClearBreak address
                breaks <- breaks |> List.filter ((<>) word)
                [ $"no break at {word}" ]
            else
                (session ()).SetBreak address
                breaks <- breaks @ [ word ]
                [ $"break at {word}" ])

    /// Keep a thread from running, from its next turn.
    member _.Stop(slot: int) : string list =
        said (fun () ->
            (session ()).Stop slot
            stopped <- stopped.Add slot
            [])

    /// Let a thread go on, whether the workbench stopped it or it is at a
    /// break.
    member _.Resume(slot: int) : string list =
        said (fun () ->
            let seen = (session ()).Read(slot, 0)
            stopped <- stopped.Remove slot

            if seen.waiting && ((session ()).BreakAt seen.pc || parked.Contains slot) then
                parked <- parked.Remove slot
                (session ()).Resume slot
                (session ()).Continue slot
            else
                (session ()).Resume slot

            [])

    /// One instruction of a thread that is stopped. A thread at a break
    /// set here runs the instruction the break stands in for, and stops
    /// again before the next.
    member _.Step(slot: int) : string list =
        said (fun () ->
            let seen = (session ()).Read(slot, 0)

            if seen.waiting && ((session ()).BreakAt seen.pc || parked.Contains slot) then
                parked <- parked.Remove slot
                (session ()).Stop slot
                (session ()).Continue slot

            (session ()).Step slot
            stopped <- stopped.Add slot
            [])

    /// The threads the core holds in its slots.
    member _.Threads() : ThreadRow list =
        try
            [ for slot in 0 .. (session ()).Slots - 1 do
                  match (session ()).Read(slot, 0) with
                  | seen when seen.alive -> yield rowOf slot seen
                  | _ -> () ]
        with
        | ForthError _
        | Failure _ -> []

    /// One thread, its own cells and its stacks, if the slot holds one.
    member _.Look(slot: int) : ThreadDetail option =
        try
            match (session ()).Read(slot, 0) with
            | seen when seen.alive ->
                Some
                    { row = rowOf slot seen
                      own = (session ()).OwnCells slot
                      data = (session ()).DataStack slot
                      returns = (session ()).ReturnStack slot |> List.map (fun cell -> placeOf (int cell)) }
            | _ -> None
        with
        | ForthError _
        | Failure _ -> None

    /// The model's interface, as the program in the core declares it.
    member _.Widgets: Widget list =
        match reached with
        | Some found -> found.console.Session.Program.widgets
        | None -> []

    /// A variable of the program's, as a signed number; none where there
    /// is no core, no such variable, or no way for the host to reach it.
    member _.Value(name: string) : int64 option =
        match reached with
        | Some({ variable = Some(get, _) } as found) ->
            found.console.Session.Program.variables
            |> List.tryFind (fun (variable, _, _) -> variable = name)
            |> Option.map (fun (_, index, _) -> int64 (int32 (uint32 (get index))))
        | _ -> None

    /// Set a variable of the program's. What is set is kept, and set again
    /// in each fresh core `Press` makes for `setup`.
    member _.Set(name: string, value: int64) : string list =
        said (fun () ->
            settings <- settings |> Map.add name value

            match (there ()).variable, (session ()).Program.variables |> List.tryFind (fun (variable, _, _) -> variable = name) with
            | Some(_, set), Some(_, index, _) ->
                set index (uint64 (uint32 (int32 value)))
                []
            | None, _ -> [ "this core's variables are not the host's to set" ]
            | _, None -> [ $"'{name}' is not a variable of the program" ])

    /// Whether the session's thread, the observer, is running a line.
    member _.Busy: bool =
        match reached with
        | Some found -> found.console.Session.LineRunning
        | None -> false

    /// Whether a word is being run again and again.
    member _.Going: bool = going

    /// Run a word at the observer, as a button does, without waiting for
    /// it; `forever` runs it again each time it ends, until `Release`.
    /// `setup` begins from a fresh core, as NetLogo's begins with
    /// `clear-all`, with what has been set kept.
    member this.Press(word: string, forever: bool) : string list =
        said (fun () ->
            let before =
                if word = "setup" then
                    let kept = settings
                    let loaded = this.Load source
                    settings <- kept

                    for name, value in Map.toList kept do
                        this.Set(name, value) |> ignore

                    loaded |> List.filter (fun line -> not (line.StartsWith "loaded"))
                else
                    []

            if forever then
                if not ((session ()).Program.variables |> List.exists (fun (name, _, _) -> name = goingWord)) then
                    (session ()).Begin $"variable {goingWord}" |> ignore

                this.Set(goingWord, 1L) |> ignore
                settings <- settings |> Map.remove goingWord
                (session ()).Begin $"begin {word} {goingWord} @ 0= until" |> ignore
                going <- true
            else
                (session ()).Begin word |> ignore

            before)

    /// Have the word that is run again and again end after this time.
    member this.Release() : string list =
        said (fun () ->
            this.Set(goingWord, 0L) |> ignore
            settings <- settings |> Map.remove goingWord
            [])

    /// Let the core run on, where that is the workbench's to do, and say
    /// what threads reached a break meanwhile and what the design has to
    /// say for itself. `cycles` at a time for `core.spend` milliseconds.
    member _.Advance(cycles: int) : string list =
        match reached with
        | None -> []
        | Some found ->
            said (fun () ->
                let watch = System.Diagnostics.Stopwatch.StartNew()
                found.advance cycles

                while watch.ElapsedMilliseconds < int64 core.spend do
                    found.advance cycles

                let ended =
                    if found.console.Session.LineRunning then
                        match found.console.Session.LinePassed() with
                        | Some _ ->
                            going <- false
                            [ "the observer is done" ]
                        | None -> []
                    else
                        []

                // The console says "thread 3" for the thread in slot 3,
                // which in a core whose threads have numbers of their own
                // reads as another thread.
                let events =
                    found.console.Events()
                    |> List.map (fun event -> if found.numbered && event.StartsWith "thread " then "the thread in slot " + event.Substring 7 else event)

                ended @ events @ found.notes ())
