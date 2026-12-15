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
// A trader as a thread.

/// Places a history takes in a trader's table: one a strategy, rounded up
/// to a power of two so that a place is found by doubling.
let private placeBits = bitsToHold strategies
let private places = 1 <<< placeBits

/// Words of `says` one trader's strategies take.
let private tableWords = histories * places

/// A core kind for `traders` of them: what every strategy says, a trader
/// after another, behind a window that is only read.
let kindFor (traders: int) : ForthKind =
    { name = "MinorityTrader"
      cellWidth = 32
      ports =
        [ Window("says", traders * tableWords, unsignedInt 1, ReadOnly)
          Socket("scramble", [ "word", unsignedInt 32 ], ("scrambled", unsignedInt 32))
          Socket("scale", [ "word", unsignedInt 32; "below", unsignedInt 32 ], ("draw", unsignedInt 32))
          Destination "tally" ] }

/// The trader, and after it whatever `main` the program is to have. A
/// trader is spawned with who to tell its name, where its strategies are
/// in `says`, its choice, its strategy and its generator; it answers each
/// round with where its strategies are and what it chooses next.
let private traderSource (main: string) =
    let doublings = String.replicate placeBits "2* "

    $"""
$%x{stride} constant stride
%d{strategies} constant strategies
%d{histories - 1} constant history-mask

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
  with table own@ choice own@ tally send ;

: trader ( parent table choice chosen seed -- )
  seed own!  chosen own!  choice own!  table own!
  0 score own!  forget
  with self over send drop
  begin receive ( history minority ) turn again ;

{main}
"""

let private served: (string * Served) list =
    [ "scramble", (fun operands -> uint64 (scramble (uint32 operands[0])))
      "scale", (fun operands -> uint64 (scale (uint32 operands[0]) (uint32 operands[1]))) ]

let private unsigned (value: int) = uint64 (uint32 value)

/// What a trader is spawned with, after who to tell its name.
let private spawnedWith (index: int) (trader: Trader) : uint64 list =
    [ uint64 (index * tableWords); unsigned trader.choice; unsigned trader.chosen; uint64 trader.generator ]

/// Every trader's strategies into the words of `says`.
let private fillSays (says: uint64[]) (traders: Trader[]) =
    for index, trader in Array.indexed traders do
        for strategy in 0 .. strategies - 1 do
            for past in 0 .. histories - 1 do
                says[index * tableWords + past * places + strategy] <- uint64 trader.says[strategy, past]

// ---------------------------------------------------------------------------
// On the twin: every trader a thread of its own, kept from round to round.

let private twinProgram = lazy (compileWith (kindFor 1) (traderSource ": main ( -- ) ;") [ "trader" ])

/// A market's traders as threads on the twin, each waiting in `receive`.
type TwinMarket =
    { twin: Twin
      bench: Bench
      threads: TwinState[]
      history: int
      /// Cycles the twin has spent, every thread's together.
      cycles: int }

/// Run a thread until it waits for a message it has not got, handing it
/// `mail` a cell at a time.
let private untilItWaits (twin: Twin) (bench: Bench) (state: TwinState) (mail: uint64 list) : TwinState * int =
    let rec run (state: TwinState) (mail: uint64 list) (cycles: int) =
        if state.ended then
            failwith "a trader ended"
        elif cycles > 100_000 then
            failwith "a trader did not come back to `receive`"
        else
            match drive twin state, mail with
            | Receiving, [] -> state, cycles
            | Receiving, cell :: rest -> run (step twin state { quietAnswer with result = cell; more = not rest.IsEmpty }) rest (cycles + 1)
            | drive, _ ->
                bench.Prepare()
                let answer = bench.Answer drive
                bench.Commit(drive, answer)
                run (step twin state answer) mail (cycles + 1)

    run state mail 0

let private twinMarketOf (market: Market) : TwinMarket =
    let kind = kindFor market.traders.Length
    let program = compileWith kind (traderSource ": main ( -- ) ;") [ "trader" ]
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
    int (int32 (uint32 state.dataStack[place + at]))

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
            | [ [ _; table; choice ] ] when int table = index * tableWords && int choice = chose -> None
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
// On a core: more traders than the core has slots, so that a trader is
// put away between rounds and brought back with its cells for the next.

/// Rounds a trader's mailbox holds at once, which is all of them: `main`
/// sends a trader every round as soon as it knows the trader's name.
let private coreRounds = 3

let private coreDepths = { data = 47; returns = 15; mailbox = 4 * coreRounds; message = 8; outgoing = 128; incoming = 2 }

/// `main` for a market whose rounds are known: it spawns each trader,
/// waits for its name, and sends it every round's history and minority.
let private coreMain (market: Market) (rounds: (int * int) list) =
    let sends = String.concat "\n" [ for history, minority in rounds -> $"  with %d{history} %d{minority} r@ send" ]

    let spawns =
        String.concat
            "\n"
            [ for index, trader in Array.indexed market.traders ->
                  let cells = spawnedWith index trader |> List.map string |> String.concat " "
                  $"  with self {cells} this-core spawn trader  receive rounds" ]

    $": rounds ( trader -- )\n  >r\n{sends}\n  r> drop ;\n\n: main ( -- )\n{spawns} ;\n"

/// `traders` of them on `build`, three rounds: what each tells the tally,
/// round after round, is what the game in F# has it choose.
let private corePlaysTheGame (traders: int) (build: ForthBuild) () : string option =
    let market = marketOf traders 3

    let played =
        (market, [ 1..coreRounds ])
        ||> List.scan (fun before _ -> round before)

    let rounds = [ for before in List.take coreRounds played -> before.history, minorityOf before.traders ]
    let kind = kindFor traders
    let program = compile kind (traderSource (coreMain market rounds))
    let outside = Outside(kind, [], served)
    fillSays (outside.Memory "says") market.traders
    let tally = nameCell (build.names kind.cellWidth) { node = benchNode + 1; creator = false; slot = 0; generation = 0 }
    outside.Bind("tally", tally)
    let wanted = traders * coreRounds
    let since = ref 0

    let finished () =
        if (outside.Delivered messagesOut).Length >= wanted then since.Value <- since.Value + 1
        since.Value > 200

    let run = runLayer build (forthKindOf kind coreDepths) program [ 0 ] outside Prompt 2_000_000 finished
    let told = outside.Delivered messagesOut

    let wrong =
        [ for index in 0 .. traders - 1 do
              let said = told |> List.filter (fun message -> message.Length = 3 && int message[1] = index * tableWords) |> List.map (fun message -> int message[2])
              let chose = [ for after in List.tail played -> after.traders[index].choice ]
              if said <> chose then yield $"trader %d{index} told the tally %A{said}; the game has it choose %A{chose}" ]

    run.divergence
    |> Option.orElse (if run.faulted then Some "the fault is up" else None)
    |> Option.orElse (if run.undelivered then Some "a message was not delivered" else None)
    |> Option.orElse (if told.Length <> wanted then Some $"%d{told.Length} messages reached the tally in %d{run.cycles} cycles; %d{wanted} were to" else None)
    |> Option.orElse (List.tryHead wrong)
    |> Option.orElse (if build.threads > build.slots && run.putAway = 0 then Some "no trader was put away" else None)

let private stacksInLuts (build: ForthBuild) = { build with dataStack = InLutMemory; returnStack = InLutMemory }

let private coreBuilds =
    [ "sixteen slots, no table", ForthBuild.allBlock 16
      "a table of 16 on 2 slots, a read of its own", { stacksInLuts (ForthBuild.allBlock 2) with threads = 16; store = 1024; stay = 200; mailPool = 256; ownRead = Apart }
      "a table of 16 on 4 slots, the stack's read", { ForthBuild.allBlock 4 with threads = 16; store = 1024; stay = 200; mailPool = 256 } ]

let checks: (string * (unit -> string option)) list =
    [ yield "minority game: each round's winners are the smaller side", winnersAreTheMinority
      yield $"minority game: %d{checkTraders} traders as threads on the twin play %d{checkRounds} rounds as the game does", twinPlaysTheGame

      for label, build in coreBuilds do
          yield $"minority game: 12 traders on a core play %d{coreRounds} rounds as the game does ({label})", corePlaysTheGame 12 build ]

/// What a trader costs on the twin, printed.
let report () =
    let market = marketOf 501 1
    let started = twinMarketOf market
    let played, _ = twinRound started (minorityOf market.traders)
    let program = started.twin.program
    printfn $"minority game: the program is %d{program.instructions.Length} instructions; a trader has %d{program.ownCells} cells of its own, and its data stack reaches %d{program.dataDepth} with them"
    printfn $"  a trader's turn on the twin: %.1f{float (played.cycles - started.cycles) / float market.traders.Length} cycles, over one round of %d{market.traders.Length} traders"
