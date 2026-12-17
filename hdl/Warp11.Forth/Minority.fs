/// The Minority Game (Challet and Zhang; NetLogo's model of that name) as
/// the first model on threads: a trader is a thread that keeps what it
/// knows in cells of its own and waits for a message a round. Here so
/// far: the game in plain F#, the trader in Forth, that trader on the twin
/// held to the game, and traders on a core that has fewer slots than
/// traders. `notes/SLEEPING_THREADS.md` is the plan.
module Warp11.Forth.Minority

open Warp11
open Warp11.Forth.Instructions
open Warp11.Forth.Ports
open Warp11.Forth.Twin
open Warp11.Forth.Compiler
open Warp11.Forth.Bench
open Warp11.Forth.Layer
open Warp11.Forth.LayerBench

/// Strategies a trader holds, and the rounds of history a strategy reads:
/// NetLogo's defaults.
let strategies = 5
let memory = 6
let histories = 1 <<< memory

// ---------------------------------------------------------------------------
// Random numbers. A trader keeps its own generator in a cell of its own,
// so what it draws does not depend on which core runs it or when. The
// state moves on by `stride` and is scrambled; a draw below `n` is the
// high half of the scrambled word times `n`, which needs no division.

let stride = 0x9E3779B9u

/// Two multiplies and three shifts (the `lowbias32` mixing function):
/// what a hardware unit does in two multiplier stages.
let scramble (word: uint32) : uint32 =
    let a = word ^^^ (word >>> 16)
    let b = a * 0x7FEB352Du
    let c = b ^^^ (b >>> 15)
    let d = c * 0x846CA68Bu
    d ^^^ (d >>> 16)

let scale (word: uint32) (below: uint32) : uint32 = uint32 ((uint64 word * uint64 below) >>> 32)

// ---------------------------------------------------------------------------
// The game in plain F#: what everything else is held to.

type Trader =
    { /// What each strategy says to choose after each history.
      says: int[,]
      /// What each strategy would have scored so far.
      scores: int[]
      /// Rounds this trader was in the minority.
      score: int
      choice: int
      /// The strategy it is using.
      chosen: int
      generator: uint32 }

type Market = { traders: Trader[]; history: int }

/// The side fewer traders chose; a tie cannot happen with an odd number.
let minorityOf (traders: Trader[]) =
    let zeros = traders |> Array.filter (fun trader -> trader.choice = 0) |> Array.length
    if zeros <= (traders.Length - 1) / 2 then 0 else 1

let historyAfter (history: int) (minority: int) = ((history <<< 1) + minority) &&& (histories - 1)

/// One trader's turn: each strategy that would have won scores a point,
/// the best-scoring strategy is taken up with a tie broken at random, the
/// trader scores if it was in the minority, and it chooses again.
let turn (history: int) (minority: int) (trader: Trader) : Trader =
    let scores = trader.scores |> Array.mapi (fun strategy score -> if trader.says[strategy, history] = minority then score + 1 else score)

    let _, _, chosen, generator =
        ((-1, 0, trader.chosen, trader.generator), [ 0 .. strategies - 1 ])
        ||> List.fold (fun (best, ties, chosen, generator) strategy ->
            if scores[strategy] > best then
                scores[strategy], 1, strategy, generator
            elif scores[strategy] = best then
                let generator = generator + stride
                let taken = scale (scramble generator) (uint32 (ties + 1)) = 0u
                best, ties + 1, (if taken then strategy else chosen), generator
            else
                best, ties, chosen, generator)

    { trader with
        scores = scores
        score = trader.score + (if trader.choice = minority then 1 else 0)
        chosen = chosen
        choice = trader.says[chosen, historyAfter history minority]
        generator = generator }

let round (market: Market) : Market =
    let minority = minorityOf market.traders

    { traders = market.traders |> Array.map (turn market.history minority)
      history = historyAfter market.history minority }

/// A market of `traders` as NetLogo sets one up: random strategies, a
/// random history, each trader on a random strategy and choosing by it.
let marketOf (traders: int) (seed: int) : Market =
    let random = System.Random seed
    let history = random.Next histories

    { history = history
      traders =
        [| for trader in 0 .. traders - 1 ->
               let says = Array2D.init strategies histories (fun _ _ -> random.Next 2)
               let chosen = random.Next strategies

               { says = says
                 scores = Array.zeroCreate strategies
                 score = 0
                 choice = says[chosen, history]
                 chosen = chosen
                 generator = scramble (uint32 seed ^^^ uint32 trader) } |] }

// ---------------------------------------------------------------------------
// A trader as a thread, and the observer that runs the game.

/// Places a history takes in a trader's table: one a strategy, rounded up
/// to a power of two so that a place is found by doubling.
let placeBits = bitsToHold strategies
let places = 1 <<< placeBits

/// Words of `says` one trader's strategies take.
let tableWords = histories * places

/// Words of `setup` a trader is spawned from: where its strategies are,
/// its choice, its strategy and its generator.
let setupWords = 4

/// What a thread of the game needs of its core. The observer's mailbox
/// takes every trader's answer at once, two cells each at the end.
let private gameDepths (traders: int) =
    { data = 47; returns = 15; mailbox = 2 * traders; message = 8; outgoing = 128; incoming = 2 }

let cell = unsignedInt 32

/// Words of the `data` window: the variables a game's program may have.
let variableWords = 16

/// What a core of the game reaches.
type GamePorts =
    { /// What every strategy says, a trader after another. Only read.
      says: ForthWindow
      /// What each trader starts with. Only read.
      setup: ForthWindow
      /// Where the observer keeps the traders' names.
      names: ForthWindow
      /// The observer's variables.
      data: ForthWindow
      scramble: SocketPorts<Expr list, Expr list>
      scale: SocketPorts<Expr list, Expr list>
      /// How each round went: the history after it and how many chose one.
      round: StreamOutputPorts<Expr list>
      /// What each trader scored, with where its strategies are.
      scored: StreamOutputPorts<Expr list> }

/// A core kind for `traders` of them.
let gameKind (traders: int) : ForthKind<GamePorts> =
    forthKind "MinorityGame" 32 (gameDepths traders) (fun k ->
        { says = k.window "says" (traders * tableWords) (unsignedInt 1) ReadOnly
          setup = k.window "setup" (traders * setupWords) cell ReadOnly
          names = k.window "names" traders cell ReadWrite
          data = k.window dataWindow variableWords cell ReadWrite
          scramble = k.socket "scramble" [ "word", cell ] ("scrambled", cell)
          scale = k.socket "scale" [ "word", cell; "below", cell ] ("draw", cell)
          round = k.streamOut "round" [ "history", cell; "ones", cell ]
          scored = k.streamOut "scored" [ "table", cell; "score", cell ] })

/// The same kind as a list of ports, for the compiler and the twin.
let kindFor (traders: int) : ForthKind = (gameKind traders).kind

/// The trader. It is spawned with who runs the game, where its strategies
/// are in `says`, its choice, its strategy and its generator, and tells
/// the observer its name and its choice. A round is a message of the
/// history and the minority, answered with its next choice; a history of
/// -1 asks what it has scored.
/// The allocator a trader takes its own cells from: a block for every
/// thread the core's table holds.
let traderRoom (traders: int) = $"16 %d{1 <<< bitsToHold (traders + 1)} allocator room\n"

let traderSource =
    let doublings = String.replicate placeBits "2* "

    $"""
$%x{stride} constant stride
%d{strategies} constant strategies
%d{histories - 1} constant history-mask

own boss                     \ who runs the game
own table                    \ where its strategies start in `says`
own score                    \ rounds this trader was in the minority
own choice                   \ what it last chose
own chosen                   \ the strategy it is using
own seed                     \ its random generator
%d{strategies} own scores    \ what each strategy would have scored so far
own origin                   \ scratch: where the history just played is in `says`
own won                      \ scratch: the minority of that round
own best                     \ scratch: the highest strategy score seen
own ties                     \ scratch: how many strategies share it

: by-places ( n -- n ) {doublings}table own@ + ;
: random ( n -- r ) seed own@ stride + dup seed own!  scramble swap scale ;

: credit ( strategy -- )
  dup origin own@ + says@ won own@ = if
    scores + dup own@ 1+ swap own!
  else drop then ;

: consider ( strategy -- )
  dup scores + own@
  dup best own@ > if
    best own!  chosen own!  1 ties own!
  else
    best own@ = if
      ties own@ 1+ dup ties own!  random 0= if chosen own! else drop then
    else drop then
  then ;

: credit-all ( -- ) 0 begin dup credit 1+ dup strategies = until drop ;
: consider-all ( -- ) 0 begin dup consider 1+ dup strategies = until drop ;
: forget ( -- ) 0 begin 0 over scores + own! 1+ dup strategies = until drop ;

: turn ( history minority -- )
  won own!
  dup by-places origin own!
  credit-all
  -1 best own!  0 ties own!  consider-all
  choice own@ won own@ = if score own@ 1+ score own! then
  2* won own@ + history-mask and
  by-places chosen own@ + says@
  choice own!
  with choice own@ boss own@ send ;

: tell-score ( -- ) with table own@ score own@ boss own@ send ;

: trader ( boss table choice chosen seed -- )
  room own-block
  seed own!  chosen own!  choice own!  table own!  boss own!
  0 score own!  forget
  with self choice own@ boss own@ send
  begin
    receive ( history minority )
    over -1 = if 2drop tell-score else turn then
  again ;
"""

/// The observer, which is `main`: it spawns every trader and keeps its
/// name, then for each round tells every trader the history and the
/// minority, gathers their choices and says how the round went; at the
/// end it asks every trader its score and hands each on.
let private observerSource (traders: int) (rounds: int) (history: int) =
    $"""
%d{traders} constant traders
%d{rounds} constant rounds
%d{(traders - 1) / 2} constant half

variable history

: enlist ( i -- choice )
  2* 2* >r
  with self  r@ setup@  r@ 1+ setup@  r@ 2 + setup@  r@ 3 + setup@  this-core spawn trader
  receive ( name choice ) swap r> 2/ 2/ names! ;

: enlist-all ( -- ones ) 0 0 begin dup enlist rot + swap 1+ dup traders = until drop ;

: tell-all ( history minority -- )
  0 begin
    >r  with over over r@ names@ send  r> 1+ dup traders =
  until drop 2drop ;

: gather ( -- ones ) 0 traders begin swap receive + swap 1- dup 0= until drop ;

: minority-of ( ones -- minority ) traders swap - half > if 1 else 0 then ;

: play ( ones -- )
  rounds begin
    >r
    minority-of
    history @ over tell-all
    history @ 2* + history-mask and history !
    gather
    history @ over round out
    r> 1- dup 0=
  until 2drop ;

: collect ( -- )
  -1 0 tell-all
  traders begin receive ( table score ) scored out 1- dup 0= until drop ;

: main ( -- )
  %d{history} history !
  enlist-all play collect ;
"""

let served: (string * Served) list =
    [ "scramble", (fun operands -> uint64 (scramble (uint32 operands[0])))
      "scale", (fun operands -> uint64 (scale (uint32 operands[0]) (uint32 operands[1]))) ]

let unsigned (value: int) = uint64 (uint32 value)

/// What a trader is spawned with, after who runs the game.
let spawnedWith (index: int) (trader: Trader) : uint64 list =
    [ uint64 (index * tableWords); unsigned trader.choice; unsigned trader.chosen; uint64 trader.generator ]

/// Every trader's strategies into the words of `says`.
let fillSays (says: uint64[]) (traders: Trader[]) =
    for index, trader in Array.indexed traders do
        for strategy in 0 .. strategies - 1 do
            for past in 0 .. histories - 1 do
                says[index * tableWords + past * places + strategy] <- uint64 trader.says[strategy, past]

/// What every trader starts with into the words of `setup`.
let fillSetup (setup: uint64[]) (traders: Trader[]) =
    for index, trader in Array.indexed traders do
        for at, word in List.indexed (spawnedWith index trader) do
            setup[index * setupWords + at] <- word

// ---------------------------------------------------------------------------
// On the twin: every trader a thread of its own, kept from round to round.

/// A market's traders as threads on the twin, each waiting in `receive`.
type TwinMarket =
    { twin: Twin
      bench: Bench
      threads: TwinState[]
      history: int
      /// Cycles the twin has spent, every thread's together.
      cycles: int }

/// Run a thread until it waits for a message it has not got, handing it
/// `mail` as one message.
let private untilItWaits (twin: Twin) (bench: Bench) (state: TwinState) (mail: uint64 list) : TwinState * int =
    let rec run (state: TwinState) (mail: uint64 list) (cycles: int) =
        if state.ended then
            failwith "a trader ended"
        elif cycles > 100_000 then
            failwith "a trader did not come back to `receive`"
        else
            match drive twin state, mail with
            | Receiving, [] -> state, cycles
            | Receiving, message -> run (step twin state { quietAnswer with message = message }) [] (cycles + 1)
            | drive, _ ->
                bench.Prepare()
                let answer = bench.Answer drive
                bench.Commit(drive, answer)
                run (step twin state answer) mail (cycles + 1)

    run state mail 0

let private twinMarketOf (market: Market) : TwinMarket =
    let kind = kindFor market.traders.Length
    let program = compileWith kind (traderRoom market.traders.Length + traderSource + ": main ( -- ) ;") [ "trader" ]
    let twin = twinOf kind program
    let bench = Bench(kind, Warp11.Forth.Bench.Manner.Prompt, [], served)
    fillSays (bench.Memory "says") market.traders
    let trader = program.words |> List.find (fst >> (=) "trader") |> snd

    let started =
        [| for index, one in Array.indexed market.traders -> untilItWaits twin bench (startAt twin trader (0UL :: spawnedWith index one)) [] |]

    { twin = twin
      bench = bench
      threads = started |> Array.map (fun (state, _) -> { state with sent = [] })
      history = market.history
      cycles = started |> Array.sumBy snd }

/// The cell of a thread's own that the program calls `name`, and `at`
/// cells after it.
let private ownCell (market: TwinMarket) (state: TwinState) (name: string) (at: int) : int =
    let place = market.twin.program.owned |> List.find (fst >> (=) name) |> snd
    int (int32 (uint32 state.own.Value[place + at]))

/// One round on the twin: the round's message to every trader, each run
/// until it waits again. With it, anything wrong in what the traders sent.
let private twinRound (market: TwinMarket) (minority: int) : TwinMarket * string option =
    let turns = market.threads |> Array.map (fun state -> untilItWaits market.twin market.bench state [ uint64 market.history; uint64 minority ])

    let wrong =
        turns
        |> Array.indexed
        |> Array.tryPick (fun (index, (state, _)) ->
            let chose = ownCell market state "choice" 0

            match state.sent with
            | [ [ _; choice ] ] when int choice = chose -> None
            | sent -> Some $"trader %d{index} chose %d{chose} and sent %A{sent}")

    { market with
        threads = turns |> Array.map (fun (state, _) -> { state with sent = [] })
        history = historyAfter market.history minority
        cycles = market.cycles + (turns |> Array.sumBy snd) },
    wrong

let private checkTraders = 101
let private checkRounds = 20

/// Every round on the twin leaves every trader as the game in F# leaves it.
let private twinPlaysTheGame () : string option =
    let rec play (modelled: Market) (onTwin: TwinMarket) (left: int) =
        if left = 0 then
            None
        else
            let minority = minorityOf modelled.traders
            let modelled = round modelled
            let onTwin, wrong = twinRound onTwin minority

            match wrong with
            | Some problem -> Some $"round %d{checkRounds - left + 1}: {problem}"
            | None ->
                let cell = ownCell onTwin

                let differs =
                    Array.zip modelled.traders onTwin.threads
                    |> Array.indexed
                    |> Array.tryFind (fun (_, (wanted, got)) ->
                        wanted.score <> cell got "score" 0
                        || wanted.choice <> cell got "choice" 0
                        || wanted.chosen <> cell got "chosen" 0
                        || wanted.generator <> uint32 (cell got "seed" 0)
                        || wanted.scores <> [| for strategy in 0 .. strategies - 1 -> cell got "scores" strategy |])

                match differs with
                | Some(index, (wanted, got)) ->
                    let score, choice, chosen = cell got "score" 0, cell got "choice" 0, cell got "chosen" 0

                    Some
                        $"round %d{checkRounds - left + 1}, trader %d{index}: the game has score %d{wanted.score} choice %d{wanted.choice} strategy %d{wanted.chosen} scores %A{wanted.scores}; the twin has %d{score} %d{choice} %d{chosen}"
                | None -> play modelled onTwin (left - 1)

    let market = marketOf checkTraders 1
    play market (twinMarketOf market) checkRounds

/// The game's own property: each round the traders who score are the
/// smaller side, so fewer than half of them.
let private winnersAreTheMinority () : string option =
    let rec play (market: Market) (left: int) =
        if left = 0 then
            None
        else
            let after = round market
            let winners = Array.zip market.traders after.traders |> Array.filter (fun (before, now) -> now.score = before.score + 1) |> Array.length
            let minority = minorityOf market.traders
            let chose = market.traders |> Array.filter (fun trader -> trader.choice = minority) |> Array.length

            if winners <> chose then Some $"%d{winners} traders scored and %d{chose} were in the minority"
            elif 2 * winners >= market.traders.Length then Some $"%d{winners} of %d{market.traders.Length} traders scored in one round"
            else play after (left - 1)

    play (marketOf 501 7) 200

// ---------------------------------------------------------------------------
// The whole game on a core: the observer and every trader as threads, on
// fewer slots than there are traders.

/// A core for `traders` of them and the observer, on `slots` slots with
/// the traders that are not running put away. A trader keeps its slot for
/// about three turns before another may have it.
let gameBuild (slots: int) (traders: int) : ForthBuild =
    let threads = 1 <<< bitsToHold traders

    { ForthBuild.allBlock slots with
        dataStack = InLutMemory
        returnStack = InLutMemory
        threads = threads
        store = 32 * threads
        stay = 1024
        mailPool = 4 * threads }

/// How a game on a core went.
type GameRun =
    { run: LayerRun
      /// The history and the count of ones after each round, as the
      /// observer said them.
      rounds: (int * int) list
      /// What each trader scored, by where its strategies are.
      scores: Map<int, int>
      /// The cycle each round was said at.
      saidAt: int list }

/// `market` played for `rounds` on `build`, the units answering as
/// `manner` says.
let playOnCore (build: ForthBuild) (market: Market) (rounds: int) (manner: Manner) : GameRun =
    let traders = market.traders.Length
    let kind = kindFor traders
    let program = compile kind (traderRoom traders + traderSource + observerSource traders rounds market.history)
    let outside = Outside(kind, [], served)
    fillSays (outside.Memory "says") market.traders
    fillSetup (outside.Memory "setup") market.traders
    let saidAt = ResizeArray<int>()
    let cycle = ref 0
    let since = ref 0

    let finished () =
        cycle.Value <- cycle.Value + 1
        if (outside.Delivered "round").Length > saidAt.Count then saidAt.Add cycle.Value
        if (outside.Delivered "scored").Length >= traders then since.Value <- since.Value + 1
        since.Value > 100

    let run = runLayer build (gameKind traders) program [ 0 ] outside manner (traders * (rounds + 3) * 4000) finished

    { run = run
      rounds = [ for beat in outside.Delivered "round" -> int beat[0], int beat[1] ]
      scores = Map.ofList [ for beat in outside.Delivered "scored" -> int beat[0] / tableWords, int beat[1] ]
      saidAt = List.ofSeq saidAt }

/// The whole game on a core is the game in F#: after every round the
/// history and how many chose one, and at the end every trader's score.
let private corePlaysTheGame (traders: int) (rounds: int) (build: ForthBuild) (manner: Manner) () : string option =
    let market = marketOf traders 3
    let played = (market, [ 1..rounds ]) ||> List.scan (fun before _ -> round before)
    let wanted = [ for after in List.tail played -> after.history, after.traders |> Array.filter (fun trader -> trader.choice = 1) |> Array.length ]
    let final = List.last played
    let game = playOnCore build market rounds manner

    let wrongScore =
        [ for index, trader in Array.indexed final.traders do
              match Map.tryFind index game.scores with
              | Some score when score = trader.score -> ()
              | got -> yield $"trader %d{index} scored %d{trader.score} in the game and said %A{got}" ]

    game.run.divergence
    |> Option.orElse (if game.run.faulted then Some "the fault is up" else None)
    |> Option.orElse (if game.run.undelivered then Some "a message was not delivered" else None)
    |> Option.orElse (if game.rounds <> wanted then Some $"the rounds went %A{game.rounds} in %d{game.run.cycles} cycles; the game has %A{wanted}" else None)
    |> Option.orElse (List.tryHead wrongScore)
    |> Option.orElse (if build.threads > build.slots && game.run.putAway = 0 then Some "no trader was put away" else None)

// ---------------------------------------------------------------------------
// On a board: the one core, the market in the bitstream, the random draw's
// two units as hardware, and what the observer says in the host's memory.

/// `scramble` as hardware: a fold, a multiply by a constant, a fold, a
/// multiply, a fold, with a register after each multiply.
let scrambleUnit (prefix: string) (requests: Stream<Expr list>) : Stream<Expr list> =
    let folded (name: string) (by: int) (value: Expr) =
        let whole = wire (prefix + name) 32
        value ==> whole
        whole ^^^ pad 32 (slice 31 by whole)

    let times (name: string) (constant: uint32) (value: Expr) =
        let product = wire (prefix + name) 64
        mul (asUInt value) (lit (uint64 constant) 32) ==> product
        slice 31 0 product

    let word = layoutOfList [ "word", cell ]

    requests
    |> streamMapTo word (fun cells -> [ times "scramble_first" 0x7FEB352Du (folded "scramble_asked" 16 cells.Head) ])
    |> connectAs Connection.Forward
    |> streamMapTo word (fun cells -> [ times "scramble_second" 0x846CA68Bu (folded "scramble_once" 15 cells.Head) ])
    |> connectAs Connection.Forward
    |> streamMapTo (layoutOfList [ "scrambled", cell ]) (fun cells -> [ folded "scramble_twice" 16 cells.Head ])

/// `scale` as hardware: the high half of a product, registered.
let scaleUnit (prefix: string) (requests: Stream<Expr list>) : Stream<Expr list> =
    requests
    |> streamMapTo (layoutOfList [ "draw", cell ]) (fun cells ->
        match cells with
        | [ word; below ] ->
            let product = wire (prefix + "scale_product") 64
            mul (asUInt word) (asUInt below) ==> product
            [ slice 63 32 product ]
        | _ -> failwith "`scale` takes a word and what the draw is below")
    |> connectAs Connection.Forward

/// A game a board plays: who plays, how long, and on how many slots.
type BoardGame =
    { market: Market
      rounds: int
      slots: int }

/// The game the board build plays unless told another.
let boardGame = { market = marketOf 101 1; rounds = 100; slots = 4 }

/// The board's game with other sizes, as a verb's last words give them:
/// none, or the traders, the rounds and the slots.
let boardGameOf (shape: string list) : BoardGame =
    match shape with
    | [] -> boardGame
    | [ traders; rounds; slots ] -> { market = marketOf (int traders) 1; rounds = int rounds; slots = int slots }
    | _ -> failwith "a game's shape is its traders, its rounds and its slots, or nothing for 101, 100 and 4"

type GameIo =
    { start: Expr
      cycles: Expr -> unit
      /// Every round has been said and every score handed on, and all of
      /// it has reached memory.
      finished: Expr -> unit
      fault: Expr -> unit
      undelivered: Expr -> unit
      /// A round a record: the history after it, how many chose one, the
      /// cycle it was said at, and which round it is.
      rounds: BoardTop.Region<Expr * Expr * Expr * Expr>
      /// A trader a record, in the order the scores came: where its
      /// strategies are, its score, the cycle, and which record it is.
      scores: BoardTop.Region<Expr * Expr * Expr * Expr> }

let private roundRecord = pins4 ("history", cell) ("ones", cell) ("cycle", cell) ("round", cell)
let private scoreRecord = pins4 ("table", cell) ("score", cell) ("cycle", cell) ("place", cell)

/// The words of a window that is only read, as a memory's contents: the
/// values, and zeros to the size the window's index reaches.
let romWords (words: int) (fill: uint64[] -> unit) : uint64[] =
    let values = Array.zeroCreate (1 <<< indexWidthOf words)
    fill values
    values

/// What a core of the game reaches, served: the market as block ROM, the
/// observer's memories, and the random draw's two units.
let private serveCore (core: ForthCore<GamePorts>) (market: Market) (serveData: ForthWindow -> unit) =
    let traders = market.traders.Length
    let says = blockRom "says_words" 1 (romWords (traders * tableWords) (fun values -> fillSays values market.traders))
    serveReadWindow core.ports.says (blockReadWindow "says" says)
    let setup = blockRom "setup_words" 32 (romWords (traders * setupWords) (fun values -> fillSetup values market.traders))
    serveReadWindow core.ports.setup (blockReadWindow "setup" setup)
    let names = blockMem "names_words" (indexWidthOf traders) 32
    serveWindow core.ports.names (blockReadWindow "names" names) (memWriteWindow names)
    serveData core.ports.data
    serveSocket core.ports.scramble (scrambleUnit "")
    serveSocket core.ports.scale (scaleUnit "")

/// One core that plays `game`. `start` starts the observer; the count runs
/// until everything it says has reached memory. The market is the
/// bitstream's, so another market is another build.
let designOf (game: BoardGame) : BoardTop.Design =
    let traders = game.market.traders.Length
    let build = gameBuild game.slots traders
    let kind = gameKind traders
    let program = compile kind.kind (traderRoom traders + traderSource + observerSource traders game.rounds game.market.history)

    BoardTop.design
        "ForthMinority"
        (fun n ->
            { start = n.pulseIn "start"
              cycles = n.valueOut ("cycles", unsignedInt 32)
              finished = n.valueOut ("finished", unsignedInt 1)
              fault = n.valueOut ("fault", unsignedInt 1)
              undelivered = n.valueOut ("undelivered", unsignedInt 1)
              rounds = n.region ("rounds", roundRecord, game.rounds, Writes, SharedWithHost)
              scores = n.region ("scores", scoreRecord, traders, Writes, SharedWithHost) })
        (fun io ->
            let core = forthCore build kind program |> instanceNamed "core"
            lit 0UL build.nodeBits ==> core.messages.node

            // The start: two beats to the core's thread creator, its
            // address and then where `main` begins, which is zero.
            let arriving = core.messages.arriving
            let packed = arriving.layout.pack arriving.payload
            let sending = reg "start_sending" 2
            let beats = wireBit "start_beats"
            bnot (eq sending 0UL) ==> beats
            beats ==> arriving.valid
            mux (eq sending 1UL) core.address (lit 0UL kind.kind.cellWidth) ==> packed[0]
            eq sending 2UL ==> packed[1]

            ifElse
                [ io.start, (fun () -> 1UL ==> sending)
                  beats &&& arriving.ready, (fun () -> mux (eq sending 2UL) (lit 0UL 2) (lit 2UL 2) ==> sending) ]

            lit 1UL 1 ==> (streamOfOutputPorts core.messages.leaving).ready

            serveCore core game.market (fun window ->
                let data = distributedMem "data_words" (indexWidthOf variableWords) 32
                serveWindow window (lutReadWindow data) (memWriteWindow data))

            let running = regBit "game_running"
            let finished = regBit "game_finished"
            let cycles = reg "game_cycles" 32
            let tag = layout1 ("tag", 1)

            // What the observer says goes into a region a record a beat,
            // each at the next place, with the cycle it was said at.
            let kept (name: string) (records: int) (region: BoardTop.Region<Expr * Expr * Expr * Expr>) (said: StreamOutputPorts<Expr list>) =
                let place = reg $"{name}_place" 32
                let landed = reg $"{name}_landed" 32
                let beats = streamOfOutputPorts said

                let reached =
                    beats
                    |> streamMapTo (layoutJoin3 (layout1 ("index", indexWidthOf records)) roundRecord tag) (fun fields ->
                        match fields with
                        | [ first; second ] -> slice (indexWidthOf records - 1) 0 place, (first, second, cycles, place), lit 1UL 1
                        | _ -> failwith "what the observer says is two cells")
                    |> region.write tag

                lit 1UL 1 ==> reached.ready

                ifElse
                    [ io.start,
                      (fun () ->
                          0UL ==> place
                          0UL ==> landed)
                      otherwise,
                      (fun () ->
                          If (beats.valid &&& beats.ready) (fun () -> (place + 1UL) ==> place)
                          If reached.valid (fun () -> (landed + 1UL) ==> landed)) ]

                eq landed (uint64 records)

            let roundsIn = kept "rounds" game.rounds io.rounds core.ports.round
            let scoresIn = kept "scores" traders io.scores core.ports.scored

            ifElse
                [ io.start,
                  (fun () ->
                      1UL ==> running
                      0UL ==> finished
                      0UL ==> cycles)
                  running &&& roundsIn &&& scoresIn,
                  (fun () ->
                      0UL ==> running
                      1UL ==> finished)
                  running, (fun () -> (cycles + 1UL) ==> cycles) ]

            io.cycles cycles
            io.finished finished
            io.fault core.fault
            io.undelivered core.undelivered)

let topOf (game: BoardGame) : BoardTop.BoardTop = BoardTop.boardTop kv260 viaHostMemory (designOf game)

/// What a board, or the simulator behind the same registers, made of a
/// game: the rounds as it said them and each trader's score.
type BoardRun =
    { cycles: uint64
      fault: bool
      undelivered: bool
      /// The history after each round, how many chose one, and the cycle
      /// the observer said it at.
      rounds: (int * int * int) list
      scores: Map<int, int> }

/// The records of two regions as a run: four cells a record, low byte
/// first, as the board's memory has them.
let private runOf (cycles: uint64) (fault: bool) (undelivered: bool) (rounds: byte[]) (scores: byte[]) : BoardRun =
    let cellAt (bytes: byte[]) (record: int) (field: int) = int (System.BitConverter.ToUInt32(bytes, 16 * record + 4 * field))

    { cycles = cycles
      fault = fault
      undelivered = undelivered
      rounds = [ for record in 0 .. rounds.Length / 16 - 1 -> cellAt rounds record 0, cellAt rounds record 1, cellAt rounds record 2 ]
      scores = Map.ofList [ for record in 0 .. scores.Length / 16 - 1 -> cellAt scores record 0 / tableWords, cellAt scores record 1 ] }

/// What is wrong with a run of `game`, held to the game in F#.
let wrongWith (game: BoardGame) (run: BoardRun) : string option =
    let played = (game.market, [ 1 .. game.rounds ]) ||> List.scan (fun before _ -> round before)
    let wanted = [ for after in List.tail played -> after.history, after.traders |> Array.filter (fun trader -> trader.choice = 1) |> Array.length ]
    let said = run.rounds |> List.map (fun (history, ones, _) -> history, ones)
    let final = List.last played

    let wrongRound =
        List.zip wanted said |> List.indexed |> List.tryFind (fun (_, (wanted, said)) -> wanted <> said)
        |> Option.map (fun (at, (wanted, said)) -> $"round %d{at + 1} went %A{said}; the game has %A{wanted}")

    let wrongScore =
        [ for index, trader in Array.indexed final.traders do
              match Map.tryFind index run.scores with
              | Some score when score = trader.score -> ()
              | got -> yield $"trader %d{index} scored %d{trader.score} in the game and said %A{got}" ]

    (if run.fault then Some "the fault is up" else None)
    |> Option.orElse (if run.undelivered then Some "a message was not delivered" else None)
    |> Option.orElse (if said.Length <> wanted.Length then Some $"%d{said.Length} rounds were said of %d{wanted.Length}" else None)
    |> Option.orElse wrongRound
    |> Option.orElse (List.tryHead wrongScore)

/// The board design in the simulator, the host's memory behind it.
let runInSimulator (game: BoardGame) (limit: int) : BoardRun =
    let host = BoardTop.simHost (topOf game)
    host.write "start" 1UL

    let rec wait (left: int) =
        if host.sim.Peek "game_finished" = 0UL then
            if left = 0 then
                let rounds = host.sim.Peek "rounds_landed"
                let scores = host.sim.Peek "scores_landed"
                failwith $"the game was not finished after %d{limit} cycles; %d{rounds} rounds and %d{scores} scores had reached memory"

            host.cycle ()
            wait (left - 1)

    wait limit
    let traders = game.market.traders.Length
    let records (name: string) (count: int) = Array.concat [ for at in 0 .. count - 1 -> Array.sub host.memory (host.recordAt name at) 16 ]

    runOf (host.read "cycles") (host.read "fault" <> 0UL) (host.read "undelivered" <> 0UL) (records "ROUNDS" game.rounds) (records "SCORES" traders)

/// A run from the two files a board's host wrote.
let runFromFiles (cycles: uint64) (rounds: string) (scores: string) : BoardRun =
    runOf cycles false false (System.IO.File.ReadAllBytes rounds) (System.IO.File.ReadAllBytes scores)

let private boardPlaysTheGame (game: BoardGame) () : string option =
    let run = runInSimulator game (game.market.traders.Length * (game.rounds + 3) * 4000)
    wrongWith game run

// ---------------------------------------------------------------------------
// For the workbench: the game's core with the debug port, nothing started.

/// A game for the workbench: small, so that a round is quick to watch in
/// the simulator.
let workbenchGame = { market = marketOf 21 3; rounds = 1000; slots = 2 }

/// The game as a model: `setup` makes as many traders as `number` says
/// and `go` plays one round, both run by the observer, which is whichever
/// thread they are typed at. What is between them is in variables, and the
/// model's interface is the words after them.
let private modelSource (game: BoardGame) (start: int) : string =
    let most = game.market.traders.Length

    $"""
\ The Minority Game (Challet and Zhang; NetLogo's model of that name).
\ An odd number of traders each choose 0 or 1 every round, and those on
\ the smaller side score. A trader holds five strategies, each a table
\ over the last six rounds' outcomes, and plays whichever has done best.
\
\ setup makes the traders; go plays one round. Type either at the
\ observer, or press its button.
"""
    + traderRoom game.market.traders.Length
    + traderSource
    + $"""
1 %d{most} 2 %d{start} slider number   \ how many traders play
variable history                 \ the last rounds' outcomes, a bit each
variable minority                \ the side fewer chose last round
variable ones                    \ how many chose 1
variable ticks                   \ rounds played

monitor history
monitor minority
plot ones
button setup
forever button go

: enlist ( i -- choice )
  2* 2* >r
  with self  r@ setup@  r@ 1+ setup@  r@ 2 + setup@  r@ 3 + setup@  this-core spawn trader
  receive ( name choice ) swap r> 2/ 2/ names! ;

: enlist-all ( -- ones ) 0 0 begin dup enlist rot + swap 1+ dup number @ = until drop ;

: tell-all ( history minority -- )
  0 begin
    >r  with over over r@ names@ send  r> 1+ dup number @ =
  until drop 2drop ;

: gather ( -- ones ) 0 number @ begin swap receive + swap 1- dup 0= until drop ;

: minority-of ( ones -- minority ) number @ swap -  number @ 1- 2/  > if 1 else 0 then ;

: setup ( -- )
  %d{game.market.history} history !  0 ticks !
  enlist-all dup ones !  minority-of minority ! ;

: go ( -- )
  history @ minority @ tell-all
  history @ 2* minority @ + history-mask and history !
  gather dup ones !  minority-of minority !
  ticks @ 1+ ticks ! ;

: main ( -- ) ;
"""

/// The program the workbench opens the game with: in the simulator, where
/// a round is slow, with eleven of its traders playing.
let workbenchSource (game: BoardGame) : string = modelSource game (min game.market.traders.Length 11)

/// The game a board's model plays: 101 traders on 4 slots.
let modelGame = { market = marketOf 101 1; rounds = 0; slots = 4 }

/// The program a board's model is built running, every trader playing.
let modelGameSource: string = modelSource modelGame modelGame.market.traders.Length

/// The core's build: the game's, with the debug port and code that can be
/// written.
let workbenchBuild (game: BoardGame) : ForthBuild =
    { gameBuild game.slots game.market.traders.Length with debug = true; codeWords = 1024 }

type WorkbenchIo =
    { debug: OnBoard.ReplIo
      variables: OnBoard.VariablesIo
      undelivered: Expr -> unit
      /// Rounds the observer has said, and the last: the history after
      /// it and how many chose one.
      rounds: Expr -> unit
      history: Expr -> unit
      ones: Expr -> unit
      /// Scores the observer has handed on.
      scores: Expr -> unit }

/// The game's core running `source`, its debug port behind the host's
/// bridge. Nothing runs until the host starts a word; the market is
/// `game`'s, whatever the source does with it.
let workbenchDesign (game: BoardGame) (source: string) : BoardTop.Design =
    let traders = game.market.traders.Length
    let build = workbenchBuild game
    let kind = gameKind traders
    // Every word the source defines is in the core's code from the start,
    // so that a host with the same source has nothing to write.
    let program = compileWith kind.kind source (Repl.definedIn source)
    let cellWidth = kind.kind.cellWidth

    BoardTop.design
        "ForthMinorityWorkbench"
        (fun n ->
            { debug = OnBoard.debugNeeds n cellWidth
              variables = OnBoard.variablesNeeds n cellWidth variableWords
              undelivered = n.valueOut ("undelivered", unsignedInt 1)
              rounds = n.valueOut ("rounds_said", unsignedInt 32)
              history = n.valueOut ("last_history", unsignedInt 32)
              ones = n.valueOut ("last_ones", unsignedInt 32)
              scores = n.valueOut ("scores_said", unsignedInt 32) })
        (fun io ->
            let core = forthCore build kind program |> instanceNamed "core"
            lit 0UL build.nodeBits ==> core.messages.node
            let arriving = core.messages.arriving.layout.pack core.messages.arriving.payload
            lit 0UL 1 ==> core.messages.arriving.valid
            lit 0UL cellWidth ==> arriving[0]
            lit 0UL 1 ==> arriving[1]
            lit 1UL 1 ==> (streamOfOutputPorts core.messages.leaving).ready
            serveCore core game.market (OnBoard.variablesBehind io.variables program cellWidth variableWords)
            OnBoard.debugBehind io.debug build cellWidth core

            let rounds = reg "rounds_said_count" 32
            let history = reg "last_history_said" 32
            let ones = reg "last_ones_said" 32
            let scores = reg "scores_said_count" 32
            let round = streamOfOutputPorts core.ports.round
            let scored = streamOfOutputPorts core.ports.scored
            lit 1UL 1 ==> round.ready
            lit 1UL 1 ==> scored.ready

            If round.valid (fun () ->
                (rounds + 1UL) ==> rounds
                round.payload[0] ==> history
                round.payload[1] ==> ones)

            If scored.valid (fun () -> (scores + 1UL) ==> scores)

            io.debug.fault core.fault
            io.undelivered core.undelivered
            io.rounds rounds
            io.history history
            io.ones ones
            io.scores scores)

let workbenchTop (game: BoardGame) (source: string) : BoardTop.BoardTop =
    BoardTop.boardTop kv260 viaRegisters (workbenchDesign game source)

/// The console at a `workbenchTop` reached through `client`.
let workbenchConsole (client: AxiLiteClient) (game: BoardGame) (source: string) : Repl.Console =
    OnBoard.debugConsoleLaid client (workbenchTop game source) (kindFor game.market.traders.Length) (workbenchBuild game) source (Repl.definedIn source)

let checks: (string * (unit -> string option)) list =
    [ yield "minority game: each round's winners are the smaller side", winnersAreTheMinority
      yield $"minority game: %d{checkTraders} traders as threads on the twin play %d{checkRounds} rounds as the game does", twinPlaysTheGame

      for slots in [ 2; 4 ] do
          for manner, units in [ Prompt, "prompt units"; Slow 2, "units 2 cycles slow" ] do
              yield
                  $"minority game: the observer and 21 traders play 6 rounds on a core of %d{slots} slots as the game does ({units})",
                  corePlaysTheGame 21 6 (gameBuild slots 21) manner

      yield "minority game: the observer and 21 traders play 6 rounds on a core with a slot each as the game does", corePlaysTheGame 21 6 (ForthBuild.allBlock 32) Prompt

      yield
          "minority game: the board design, its market in block RAM and its random draw in hardware, plays 6 rounds of 21 traders as the game does",
          boardPlaysTheGame { market = marketOf 21 3; rounds = 6; slots = 2 } ]

/// What the game costs, printed: a trader's turn on the twin, and a round
/// on a core.
let report () =
    let market = marketOf 501 1
    let started = twinMarketOf market
    let played, _ = twinRound started (minorityOf market.traders)
    let program = started.twin.program
    printfn $"minority game: a trader is %d{program.instructions.Length} instructions; it has %d{program.ownCells} cells of its own, and its data stack reaches %d{program.dataDepth} with them"
    printfn $"  a trader's turn on the twin: %.1f{float (played.cycles - started.cycles) / float market.traders.Length} cycles, over one round of %d{market.traders.Length} traders"

    for traders, slots in [ 101, 2; 101, 4; 101, 8 ] do
        let rounds = 5
        let game = playOnCore (gameBuild slots traders) (marketOf traders 1) rounds Prompt
        let spans = List.pairwise game.saidAt |> List.map (fun (before, after) -> after - before)

        match game.run.divergence, spans with
        | Some difference, _ -> printfn $"  %d{traders} traders on %d{slots} slots: {difference}"
        | None, [] -> printfn $"  %d{traders} traders on %d{slots} slots: no round was said in %d{game.run.cycles} cycles"
        | None, _ ->
            let each = float (List.sum spans) / float spans.Length
            printfn $"  %d{traders} traders on %d{slots} slots: %.0f{each} cycles a round, %.0f{each / float traders} a trader; put away %d{game.run.putAway} times in %d{game.run.cycles} cycles"
