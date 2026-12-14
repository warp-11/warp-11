/// The Minority Game (Challet and Zhang; NetLogo's model of that name) as
/// the first model on actors: a trader is an actor, and a round is one
/// message to every trader. Here so far: the game in plain F#, the
/// trader's handler in Forth, and that handler on the twin held to the
/// game. `notes/ACTORS.md` is the plan.
module Warp11.Forth.Minority

open Warp11
open Warp11.Forth.Instructions
open Warp11.Forth.Ports
open Warp11.Forth.Twin
open Warp11.Forth.Compiler
open Warp11.Forth.Bench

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
// A trader as an actor.

/// Places a history takes in a trader's table: one a strategy, rounded up
/// to a power of two so that a place is found by doubling.
let private placeBits = bitsToHold strategies
let private places = 1 <<< placeBits

/// Cells an actor of this kind owns. The compiler refuses a program that
/// names more.
let private cellsOwned = 16

let kind: ForthKind =
    { name = "MinorityTrader"
      cellWidth = 32
      ports =
        [ OwnCells(cellsOwned, unsignedInt 32)
          OwnWindow("says", histories * places, unsignedInt 1, ReadOnly)
          Socket("scramble", [ "word", unsignedInt 32 ], ("scrambled", unsignedInt 32))
          Socket("scale", [ "word", unsignedInt 32; "below", unsignedInt 32 ], ("draw", unsignedInt 32))
          Destination "tally" ] }

let source =
    let doublings = String.replicate placeBits "2* "

    $"""
$%x{stride} constant stride
%d{strategies} constant strategies
%d{histories - 1} constant history-mask

own score                    \ rounds this trader was in the minority
own choice                   \ what it last chose
own chosen                   \ the strategy it is using
own seed                     \ its random generator
%d{strategies} own scores    \ what each strategy would have scored so far
own origin                   \ scratch: where the history just played is in the table
own won                      \ scratch: the minority of that round
own best                     \ scratch: the highest strategy score seen
own ties                     \ scratch: how many strategies share it

: by-places ( n -- n ) {doublings};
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

: turn ( history minority -- )
  won own!
  dup by-places origin own!
  credit-all
  -1 best own!  0 ties own!  consider-all
  choice own@ won own@ = if score own@ 1+ score own! then
  2* won own@ + history-mask and
  by-places chosen own@ + says@
  choice own!
  with choice own@ tally send ;
handler

: main ( -- ) ;
"""

let program = lazy (compile kind source)

let private served: (string * Served) list =
    [ "scramble", (fun operands -> uint64 (scramble (uint32 operands[0])))
      "scale", (fun operands -> uint64 (scale (uint32 operands[0]) (uint32 operands[1]))) ]

/// How one turn on the twin went.
type TwinTurn =
    { trader: Trader
      /// The messages the handler sent, each its destination and cells.
      sent: uint64 list list
      instructions: int }

/// One trader's turn on the twin: its cells and its table put behind the
/// handler, the handler run to its end, and its cells read back.
let twinTurn (history: int) (minority: int) (trader: Trader) : TwinTurn =
    let program = program.Value
    let twin = twinOf kind program
    let bench = Bench(kind, Prompt, [], served)
    let own = bench.Memory ownCells
    let cell (name: string) = program.owned |> List.find (fst >> (=) name) |> snd
    let unsigned (value: int) = uint64 (uint32 value)

    own[cell "score"] <- unsigned trader.score
    own[cell "choice"] <- unsigned trader.choice
    own[cell "chosen"] <- unsigned trader.chosen
    own[cell "seed"] <- uint64 trader.generator

    for strategy in 0 .. strategies - 1 do
        own[cell "scores" + strategy] <- unsigned trader.scores[strategy]

        for past in 0 .. histories - 1 do
            (bench.Memory "says")[past * places + strategy] <- uint64 trader.says[strategy, past]

    let handler = program.handlers |> List.find (fun handler -> handler.word = "turn")

    let rec run (state: TwinState) (instructions: int) =
        if state.ended then
            state, instructions
        elif instructions > 100_000 then
            failwith "the handler did not end"
        else
            bench.Prepare()
            let drive = drive twin state
            let answer = bench.Answer drive
            bench.Commit(drive, answer)
            run (step twin state answer) (instructions + 1)

    let state, instructions = run (startAt twin handler.address [ uint64 history; uint64 minority ]) 0

    { trader =
        { trader with
            score = int own[cell "score"]
            choice = int own[cell "choice"]
            chosen = int own[cell "chosen"]
            generator = uint32 own[cell "seed"]
            scores = [| for strategy in 0 .. strategies - 1 -> int own[cell "scores" + strategy] |] }
      sent = state.sent
      instructions = instructions }

/// The game with every trader's turn taken on the twin.
let private twinRound (market: Market) : Market * string option * int =
    let minority = minorityOf market.traders
    let turns = market.traders |> Array.map (twinTurn market.history minority)

    let wrong =
        turns
        |> Array.indexed
        |> Array.tryPick (fun (index, turn) ->
            match turn.sent with
            | [ [ _; choice ] ] when int choice = turn.trader.choice -> None
            | sent -> Some $"trader %d{index} chose %d{turn.trader.choice} and sent %A{sent}")

    { traders = turns |> Array.map (fun turn -> turn.trader)
      history = historyAfter market.history minority },
    wrong,
    turns |> Array.sumBy (fun turn -> turn.instructions)

let private checkTraders = 101
let private checkRounds = 20

/// Every round on the twin leaves every trader as the game in F# leaves it.
let private twinPlaysTheGame () : string option =
    let rec play (modelled: Market) (onTwin: Market) (left: int) =
        if left = 0 then
            None
        else
            let modelled = round modelled
            let onTwin, wrong, _ = twinRound onTwin

            match wrong with
            | Some problem -> Some $"round %d{checkRounds - left + 1}: {problem}"
            | None ->
                let differs =
                    Array.zip modelled.traders onTwin.traders
                    |> Array.indexed
                    |> Array.tryFind (fun (_, (wanted, got)) ->
                        wanted.score <> got.score || wanted.choice <> got.choice || wanted.chosen <> got.chosen || wanted.scores <> got.scores || wanted.generator <> got.generator)

                match differs with
                | Some(index, (wanted, got)) ->
                    Some
                        $"round %d{checkRounds - left + 1}, trader %d{index}: the game has score %d{wanted.score} choice %d{wanted.choice} strategy %d{wanted.chosen} scores %A{wanted.scores}; the twin has %d{got.score} %d{got.choice} %d{got.chosen} %A{got.scores}"
                | None -> play modelled onTwin (left - 1)

    let market = marketOf checkTraders 1
    play market market checkRounds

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

let private handlerIsListed () : string option =
    match program.Value.handlers with
    | [ { word = "turn"; cells = 2 } ] -> None
    | handlers -> Some $"the program lists %A{handlers}"

let checks: (string * (unit -> string option)) list =
    [ "minority game: each round's winners are the smaller side", winnersAreTheMinority
      "minority game: the program lists `turn` as its handler, taking two cells", handlerIsListed
      $"minority game: %d{checkTraders} traders' handlers on the twin play %d{checkRounds} rounds as the game does", twinPlaysTheGame ]

/// What the handler costs on the twin, printed.
let report () =
    let market = marketOf 501 1
    let _, _, first = twinRound market
    let program = program.Value
    printfn $"minority game: the program is %d{program.instructions.Length} instructions; stacks reach %d{program.dataDepth} data and %d{program.returnDepth} return cells"
    printfn $"  a trader's turn on the twin: %.1f{float first / float market.traders.Length} instructions, over one round of %d{market.traders.Length} traders"
