/// The Minority Game as a model on several cores. The traders are spread
/// over the cores, and each core has a foreman, a thread that tells its
/// own traders the round and gathers what they choose; the observer tells
/// the foremen and gathers from them. So what is done once a trader is
/// done on every core at once, and the observer's part grows with the
/// cores and not with the traders. `notes/MODEL_ON_CORES.md` is the plan.
module Warp11.Forth.MinorityCores

open Warp11
open Warp11.Messages
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer
open Warp11.Forth.Minority

/// What works out a trader's turn.
type Turns =
    /// The trader's own Forth, as on one core.
    | InForth
    /// A unit that is a node among the messages, one beside each core. A
    /// trader sends it the round, what its strategies say and its scores,
    /// and receives the scores, the strategy it now plays and its choice.
    /// The unit keeps nothing between two turns.
    | ByUnit
    /// The foreman's own Forth. A core's traders are not threads: they are
    /// records in one block that the foreman holds, and it takes each one's
    /// turn itself and adds their choices up, so no message is a trader's.
    | ByGroup

/// A game on several cores: the market, whose traders are the most that
/// may play; how many cores, a power of two; the slots of each; and what
/// works out a turn.
type CoresGame =
    { market: Market
      cores: int
      slots: int
      turns: Turns }

/// The most traders one core holds: trader i lives on core i mod cores.
let berths (game: CoresGame) : int = (game.market.traders.Length + game.cores - 1) / game.cores

/// What a core of the game reaches.
type CoresPorts =
    { /// What the strategies of this core's traders say. Only read. A bit
      /// a word where the trader works out its turn; where a unit does, a
      /// word a history, a bit of it a strategy.
      says: ForthWindow
      /// What each of this core's traders starts with. Only read.
      setup: ForthWindow
      /// The names a foreman keeps of its traders, and after them those
      /// the observer keeps of the foremen.
      names: ForthWindow
      /// Variables: the first core's are the model's, which the host
      /// reaches too; every core's foreman keeps its own two in its core's.
      data: ForthWindow
      /// Each core as somewhere to start a thread, by its number.
      cores: ForthWindow
      scramble: SocketPorts<Expr list, Expr list>
      scale: SocketPorts<Expr list, Expr list>
      /// Where a trader sends its turn, where a unit works it out.
      turner: Input option }

/// The cells a trader sends the unit, in order, and those it receives.
let private scoreNames = [ for strategy in 0 .. strategies - 1 -> $"score_%d{strategy}" ]
let private turnOperands = [ "asker"; "won"; "before"; "after"; "seed" ] @ scoreNames
let private turnResults = scoreNames @ [ "seed"; "chosen"; "choice" ]

let private depthsOf (game: CoresGame) =
    { data = 31
      returns = 15
      mailbox =
        2 * max (berths game) game.cores + 4
        + (match game.turns with
           | InForth
           | ByGroup -> 0
           | ByUnit -> turnResults.Length)
      message =
        match game.turns with
        | InForth
        | ByGroup -> 8
        | ByUnit -> turnOperands.Length
      outgoing = 128
      incoming = 2 }

let coresKind (game: CoresGame) : ForthKind<CoresPorts> =
    forthKind "MinorityCores" 32 (depthsOf game) (fun k ->
        { says =
            match game.turns with
            | InForth -> k.window "says" (berths game * tableWords) (unsignedInt 1) ReadOnly
            | ByUnit
            | ByGroup -> k.window "says" (berths game * histories) (unsignedInt strategies) ReadOnly
          setup = k.window "setup" (berths game * setupWords) cell ReadOnly
          names = k.window "names" (berths game + game.cores) cell ReadWrite
          data = k.window dataWindow variableWords cell ReadWrite
          cores = k.window "cores" game.cores cell ReadOnly
          scramble = k.socket "scramble" [ "word", cell ] ("scrambled", cell)
          scale = k.socket "scale" [ "word", cell; "below", cell ] ("draw", cell)
          turner =
            match game.turns with
            | InForth
            | ByGroup -> None
            | ByUnit -> Some(k.destination "turner") })

/// The trader whose turn a unit works out. It keeps what the Forth trader
/// keeps; its turn reads what its strategies said of the round played and
/// say of the one to come, sends those with its scores, and puts away
/// what comes back.
let private unitTraderSource =
    let halvings = String.replicate placeBits "2/ "
    let scores = scoreNames |> List.map (fun name -> name.Replace("_", ""))
    let owned = scores |> List.map (fun name -> $"own {name}") |> String.concat "  "
    let reads = scores |> List.map (fun name -> $"{name} own@") |> String.concat " "
    let writes = scores |> List.rev |> List.map (fun name -> $"{name} own!") |> String.concat " "
    let received = String.concat " " turnResults
    let zeroes = scores |> List.map (fun name -> $"0 {name} own!") |> String.concat " "

    $"""
%d{histories - 1} constant history-mask

own boss                     \ who runs the game
own table                    \ where its strategies start in `says`
own score                    \ rounds this trader was in the minority
own choice                   \ what it last chose
own chosen                   \ the strategy it is using
own seed                     \ its random generator
{owned}    \ what each strategy would have scored so far
own won                      \ scratch: the minority of the round played
own before                   \ scratch: what the strategies said of that round
own after                    \ scratch: what they say of the round to come

: turn ( history minority -- )
  dup won own!
  dup choice own@ = if score own@ 1+ score own! then
  over table own@ + says@ before own!
  swap 2* + history-mask and  table own@ + says@ after own!
  with self  won own@  before own@  after own@  seed own@  {reads}  turner send
  receive ( {received} )
  choice own!  chosen own!  seed own!  {writes}
  with choice own@ boss own@ send ;

: trader ( boss table choice chosen seed -- )
  room own-block
  seed own!  chosen own!  choice own!  {halvings}table own!  boss own!
  0 score own!  {zeroes}
  with self choice own@ boss own@ send
  begin receive ( history minority ) turn again ;
"""

/// A trader's turn as a unit: what `Minority.turn` does to a trader's
/// scores, strategy, generator and choice, from the cells a trader sends.
/// Stages with a register between: the scores credited; the best found
/// and each tie given the generator its draw uses; those scrambled, in
/// two multiplies; the draws taken and the choice read. It keeps nothing.
let private turnWork (requests: Stream<Expr list>) : Stream<Expr list> =
    let named (name: string) (bits: int) (value: Expr) : Expr =
        let held = wire name bits
        value ==> held
        held

    let rest = [ 1 .. strategies - 1 ]
    let countBits = bitsToHold (strategies + 1)
    let fields (formats: (string * int) list) = layoutOfList [ for name, bits in formats -> name, unsignedInt bits ]
    let scoreFields = [ for name in scoreNames -> name, 32 ]
    let rankFields = [ for at in rest do yield! [ $"new_%d{at}", 1; $"tie_%d{at}", 1; $"ties_%d{at}", countBits; $"draw_%d{at}", 32 ] ]
    let carried = [ "asker", 32; "after", strategies ] @ scoreFields

    let folded (name: string) (by: int) (value: Expr) =
        let whole = named name 32 value
        whole ^^^ pad 32 (slice 31 by whole)

    let times (name: string) (constant: uint32) (value: Expr) =
        let product = named name 64 (mul (asUInt value) (lit (uint64 constant) 32))
        slice 31 0 product

    /// A stage that changes the four draws and carries the rest.
    let draws (stage: string) (change: int -> Expr -> Expr) (cells: Expr list) : Expr list =
        let kept, ranked = List.splitAt (carried.Length + 1) cells

        kept
        @ [ for at, group in List.zip rest (List.chunkBySize 4 ranked) do
                match group with
                | [ isNew; isTie; ties; draw ] -> yield! [ isNew; isTie; ties; change at draw ]
                | _ -> failwith $"turn unit, {stage}: a strategy's four cells" ]

    requests
    |> streamMapTo (fields (carried @ [ for step in 0 .. strategies - 1 -> $"seed_%d{step}", 32 ])) (fun cells ->
        match cells with
        | asker :: won :: before :: after :: seed :: scores ->
            let won = named "won_cell" 32 won
            let before = named "before_cell" 32 before
            let after = named "after_cell" 32 after

            [ asker; slice (strategies - 1) 0 after ]
            @ [ for strategy, score in List.indexed scores -> score + pad 32 (eq (slice strategy strategy before) (slice 0 0 won)) ]
            @ [ for step in 0 .. strategies - 1 -> seed + lit (uint64 (uint32 step * stride)) 32 ]
        | _ -> failwith "turn unit: a trader's cells")
    |> connectAs Connection.Forward
    |> streamMapTo (fields (carried @ [ "seed", 32 ] @ rankFields)) (fun cells ->
        let kept, seeds = List.splitAt carried.Length cells
        let scores = kept |> List.skip 2 |> List.mapi (fun strategy score -> named $"credited_%d{strategy}" 32 score)
        let seeds = seeds |> List.mapi (fun step seed -> named $"seed_after_%d{step}" 32 seed)
        let seedAfter (drawn: Expr) = selectIndexed drawn (seeds @ List.replicate ((1 <<< countBits) - seeds.Length) seeds.Head)

        let (_, _, drawn), ranked =
            ((scores.Head, (lit 1UL countBits: Expr), (lit 0UL countBits: Expr)), rest)
            ||> List.mapFold (fun (best, ties, drawn) at ->
                let isNew = named $"is_new_%d{at}" 1 (lt best scores[at])
                let isTie = named $"is_tie_%d{at}" 1 (eq scores[at] best)
                let best = named $"best_%d{at}" 32 (mux isNew scores[at] best)
                let ties = named $"ties_so_far_%d{at}" countBits (mux isNew (lit 1UL countBits) (mux isTie (ties + 1UL) ties))
                let drawn = named $"drawn_%d{at}" countBits (mux isTie (drawn + 1UL) drawn)
                [ isNew; isTie; ties; seedAfter drawn ], (best, ties, drawn))
            |> fun (ranked, state) -> state, List.concat ranked

        kept @ [ seedAfter drawn ] @ ranked)
    |> connectAs Connection.Forward
    |> streamMapTo (fields (carried @ [ "seed", 32 ] @ rankFields)) (draws "the first multiply" (fun at draw -> times $"first_%d{at}" 0x7FEB352Du (folded $"asked_%d{at}" 16 draw)))
    |> connectAs Connection.Forward
    |> streamMapTo (fields (carried @ [ "seed", 32 ] @ rankFields)) (draws "the second multiply" (fun at draw -> times $"second_%d{at}" 0x846CA68Bu (folded $"once_%d{at}" 15 draw)))
    |> connectAs Connection.Forward
    |> streamMapTo (layoutOfList [ for name in "asker" :: turnResults -> name, cell ]) (fun cells ->
        let kept, ranked = List.splitAt (carried.Length + 1) cells
        let after = named "after_held" strategies kept[1]

        let chosen =
            ((lit 0UL countBits: Expr), List.zip rest (List.chunkBySize 4 ranked))
            ||> List.fold (fun chosen (at, group) ->
                match group with
                | [ isNew; isTie; ties; draw ] ->
                    let scaled = named $"scaled_%d{at}" (32 + countBits) (mul (asUInt (folded $"twice_%d{at}" 16 draw)) (asUInt ties))
                    let taken = isTie &&& eq (slice (32 + countBits - 1) 32 scaled) 0UL
                    named $"chosen_%d{at}" countBits (mux (isNew ||| taken) (lit (uint64 at) countBits) chosen)
                | _ -> failwith "turn unit: a strategy's four cells")

        let saysNext = [ for strategy in 0 .. strategies - 1 -> slice strategy strategy after ]
        let choice = selectIndexed chosen (saysNext @ List.replicate ((1 <<< countBits) - strategies) saysNext.Head)

        [ kept[0] ] @ (kept |> List.skip 2 |> List.take strategies) @ [ kept[carried.Length]; pad 32 chosen; pad 32 choice ])

/// The unit as a node among the messages: a message of a trader's cells
/// in, a message to that trader back.
let private turnNode (cellWidth: int) (nodeBits: int) : TypedModule<MessageNodePorts> =
    defModule "MinorityTurnNode" (fun p -> messageNodePorts p cellWidth nodeBits) (fun io ->
        messageServe io (layoutOfList [ for name in turnOperands -> name, cell ]) (layoutOfList [ for name in "asker" :: turnResults -> name, cell ]) turnWork
        |> ignore)

/// The foreman whose traders are threads: it makes them, tells each the
/// round and adds up what they answer.
let private threadsForeman =
    """\ ---- a foreman: one a core, with that core's traders ----

: enlist ( i -- choice )
  2* 2* >r
  with self  r@ setup@  r@ 1+ setup@  r@ 2 + setup@  r@ 3 + setup@  this-core spawn trader
  receive ( name choice ) swap r> 2/ 2/ names! ;

: enlist-crew ( -- ones ) 0 0 begin dup crew own@ < while dup enlist rot + swap 1+ repeat drop ;

: tell-crew ( history minority -- )
  0 begin dup crew own@ < while
    >r  with over over r@ names@ send  r> 1+
  repeat drop 2drop ;

\ The foremen under this one hear before its own traders do: they are
\ on cores that stand idle until then.
: pass-on ( history minority -- history minority )
  left own@ if  with over over left own@ send  then
  right own@ if  with over over right own@ send  then ;

\ A trader answers with its choice and a foreman under this one with its
\ count, a cell each, and they are added as they come.
: gather-crew ( -- ones ) 0 crew own@ under own@ + begin dup while swap receive + swap 1- repeat drop ;

: foreman ( chief count -- )
  room own-block
  crew own!  chief own!
  with self enlist-crew chief own@ send
  receive ( chief left right )  right own!  left own!  chief own!
  0  left own@ if 1+ then  right own@ if 1+ then  under own!
  begin
    receive ( history minority ) pass-on tell-crew
    with gather-crew chief own@ send
  again ;

"""

/// Cells a trader's record takes in its core's block, and each place a
/// trader's fields have.
let private recordCells = 16

/// The trader as a record in its foreman's block: the same rule as the
/// trader that is a thread. What every trader is told is in the foreman's
/// own cells, worked out once; the strategies are written out; and
/// `chosen` is a strategy's bit, so that what it says is an `and`.
let private groupTraderSource (game: CoresGame) =
    let each = [ 0 .. strategies - 1 ]
    let scores = each |> List.map (fun k -> $"field score{k}") |> String.concat "  "

    $"""
%d{recordCells * berths game} 1 allocator crowd  \ one block a core, its traders' records
%d{recordCells} constant record-cells
$%x{stride} constant stride
%d{histories - 1} constant history-mask

record trader
field table                  \ where its strategies start in `says`
field score                  \ rounds this trader was in the minority
field choice                 \ what it last chose
field chosen                 \ the strategy it is using, as a bit
field seed                   \ its random generator
{scores}    \ what each strategy would have scored so far
field best                   \ scratch: the highest strategy score seen
field ties                   \ scratch: how many strategies share it

: first-of ( n -- flag )  seed field@ stride + dup seed field!  scramble swap scale 0= ;

: weigh ( score strategy -- )
  over best field@ < if 2drop else
  over best field@ = if
    nip  ties field@ 1 + dup ties field!  first-of if chosen field! else drop then
  else chosen field! best field! 1 ties field! then then ;
"""

let private groupKeeps =
    """own first                        \ its first trader's record
own end                          \ where its traders' records end
own won                          \ the side that won the round played
own wrong                        \ what turns a strategy's bit into whether it was right
own played                       \ the history the round was played on
own coming                       \ the history of the one to come
"""

/// The foreman that holds its traders itself.
let private groupForeman =
    let each = [ 0 .. strategies - 1 ]
    let credits = each |> List.map (fun k -> $"  score{k} field@ over 1 and + dup score{k} field!  %d{1 <<< k} weigh  2/") |> String.concat "\n"
    let halvings = String.replicate placeBits "2/ "
    let zeroes = each |> List.map (fun k -> $"0 score{k} field!") |> String.concat "  "

    $"""\ ---- a foreman: one a core, with that core's traders as records ----

\ One trader's turn: the trader whose record is in use.
: turn ( -- )
  choice field@ won own@ =  score field@ swap -  score field!
  table field@ played own@ + says@  wrong own@ xor   \ a bit a strategy that was right
  -1 best field!
{credits}
  drop
  table field@ coming own@ + says@  chosen field@ and 0= 1 +  choice field! ;

: take-turns ( -- ones )
  0 crew own@ if
    first own@ begin
      dup use turn  swap choice field@ + swap
      record-cells + dup end own@ =
    until drop
  then ;

: start-round ( history minority -- )
  dup won own!  dup 1 - wrong own!
  over 2* + history-mask and coming own!  played own! ;

: bit-of ( strategy -- bit ) 1 swap begin dup while swap 2* swap 1- repeat drop ;

: enlist ( i -- choice )
  2* 2* >r
  r@ setup@ {halvings}table field!
  r@ 1+ setup@ choice field!
  r@ 2 + setup@ bit-of chosen field!
  r> 3 + setup@ seed field!
  0 score field!  {zeroes}
  choice field@ ;

: enlist-crew ( -- ones )
  0 first own@ 0 begin dup crew own@ < while
    >r  dup use  r@ enlist rot + swap  record-cells +  r> 1+
  repeat drop end own! ;

\ The foremen under this one hear before its own traders do: they are
\ on cores that stand idle until then.
: pass-on ( history minority -- history minority )
  left own@ if  with over over left own@ send  then
  right own@ if  with over over right own@ send  then ;

\ The foremen under this one answer with their counts, a cell each.
: gather-under ( ones -- ones ) under own@ begin dup while swap receive + swap 1- repeat drop ;

: foreman ( chief count -- )
  room own-block
  crew own!  chief own!  crowd allocate first own!
  with self enlist-crew chief own@ send
  receive ( chief left right )  right own!  left own!  chief own!
  0  left own@ if 1+ then  right own@ if 1+ then  under own!
  begin
    receive ( history minority ) pass-on start-round
    with take-turns gather-under chief own@ send
  again ;

"""

let private foremanSource (turns: Turns) =
    match turns with
    | InForth
    | ByUnit -> threadsForeman
    | ByGroup -> groupForeman

/// The model's program: the trader as it is on one core; a foreman, one a
/// core, that makes its core's traders and passes each round on to them;
/// and `setup` and `go`, which the observer runs on the first core.
let sourceOf (game: CoresGame) (start: int) : string =
    let most = game.market.traders.Length
    let halvings = String.replicate (bitsToHold game.cores) "2/ "

    if game.cores < 1 || game.cores <> (1 <<< bitsToHold game.cores) then
        failwith $"a game on %d{game.cores} cores: the cores are a power of two, so that a core's share of the traders is a shift"

    $"""
\ The Minority Game on %d{game.cores} cores (Challet and Zhang; NetLogo's
\ model of that name). An odd number of traders each choose 0 or 1 every
\ round, and those on the smaller side score. A trader holds five
\ strategies, each a table over the last six rounds' outcomes, and plays
\ whichever has done best.
\
\ The traders are spread over the cores. setup starts a foreman on each
\ core, which makes its own traders, and tells each foreman which two
\ foremen are under it. go tells the first foreman the round; a foreman
\ passes it on to the two under it, then tells its traders, and answers
\ the one above with how many chose 1 on its core and under it.
"""
    + traderRoom (berths game + 2)
    + (match game.turns with
       | InForth -> traderSource
       | ByUnit -> unitTraderSource
       | ByGroup -> groupTraderSource game)
    + $"""
%d{game.cores} constant cores-count
%d{berths game} constant berths

1 %d{most} 2 %d{start} slider number   \ how many traders play
variable history                 \ the last rounds' outcomes, a bit each
variable minority                \ the side fewer chose last round
variable ones                    \ how many chose 1
variable ticks                   \ rounds played

record foreman-keeps             \ what a foreman keeps, in a block of its own
own crew                         \ how many traders its core has
own chief                        \ who to answer
own left                         \ a foreman under it, 0 for none
own right                        \ the other under it, 0 for none
own under                        \ how many are under it
{if game.turns = ByGroup then groupKeeps else ""}
monitor history
monitor minority
plot ones
button setup
forever button go

""" + foremanSource game.turns + $"""\ ---- the observer, on the first core ----

: share ( core -- count ) number @ swap -  dup 1 < if drop 0 else %d{game.cores - 1} + {halvings}then ;

: hire ( core -- ones )
  >r  with self r@ share  r@ cores@ spawn foreman
  receive ( name ones ) swap r> berths + names! ;

: hire-all ( -- ones ) 0 0 begin dup hire rot + swap 1+ dup cores-count = until drop ;

\ The foremen are a tree by their cores' numbers: under the foreman of
\ core k are those of cores 2k+1 and 2k+2, and the first answers the
\ observer.
: foreman-of ( core -- name ) berths + names@ ;
: under-of ( core -- name ) dup cores-count < if foreman-of else drop 0 then ;
: over-of ( core -- name ) dup if 1- 2/ foreman-of else drop self then ;

: place ( core -- )
  >r  with r@ over-of  r@ 2* 1+ under-of  r@ 2* 2 + under-of  r@ foreman-of send  r> drop ;

: place-all ( -- ) 0 begin dup place 1+ dup cores-count = until drop ;

: tell-foremen ( history minority -- ) >r >r  with r> r> 0 foreman-of send ;

: gather ( -- ones ) receive ( ones ) ;

: minority-of ( ones -- minority ) number @ swap -  number @ 1- 2/  > if 1 else 0 then ;

: setup ( -- )
  %d{game.market.history} history !  0 ticks !
  hire-all dup ones !  minority-of minority !  place-all ;

: go ( -- )
  history @ minority @ tell-foremen
  history @ 2* minority @ + history-mask and history !
  gather dup ones !  minority-of minority !
  ticks @ 1+ ticks ! ;

: main ( -- ) ;
"""

/// Nodes among the program's messages: the cores, and a unit beside each
/// where a unit works out the turns.
let private nodesOf (game: CoresGame) : int =
    match game.turns with
    | InForth
    | ByGroup -> game.cores
    | ByUnit -> 2 * game.cores

/// Each core's build: a thread table with room for its traders, its
/// foreman, and on the first core the observer; the debug port; code that
/// can be written.
let buildOf (game: CoresGame) : ForthBuild =
    let held =
        match game.turns with
        | InForth
        | ByUnit -> berths game
        | ByGroup -> 0

    let threads = 1 <<< bitsToHold (held + 3)

    { ForthBuild.allBlock game.slots with
        records = InLutMemory
        dataStack = InLutMemory
        returnStack = InLutMemory
        answers = InLutMemory
        ring = InLutMemory
        tables = InLutMemory
        threads = max threads (1 <<< bitsToHold game.slots)
        store = 16 * threads
        stay = 1024
        mailPool = max (4 * threads) (2 * (depthsOf game).mailbox)
        nodeBits = max 4 (bitsToHold (max (game.cores + 1) (nodesOf game)))
        debug = true
        codeWords = 1024 }

/// The traders that live on a core: trader i lives on core i mod cores.
let private livingOn (game: CoresGame) (core: int) : Trader[] =
    [| for index, trader in Array.indexed game.market.traders do
           if index % game.cores = core then yield trader |]

/// A node that is nothing but its ports: the host's end of the debug
/// ports' own grid.
let private hostTap (cellWidth: int) (nodeBits: int) =
    defModule
        "ForthHostTap"
        (fun p ->
            (messagePorts p "network" cellWidth nodeBits,
             streamInputPortsAs p "send" (messageLayout cellWidth),
             streamOutputPortsAs p "receive" (messageLayout cellWidth)))
        (fun (network, send, receive) ->
            streamSource send |> streamSink network.leaving
            streamSource network.arriving |> streamSink receive)

type CoresIo =
    { debug: OnBoard.ReplIo
      variables: OnBoard.VariablesIo
      undelivered: Expr -> unit }

/// The cores on a grid of their own for the program's messages, their
/// debug ports on a second with the host's bridge, and each core's
/// memories and units beside it. Nothing runs until the host starts a
/// word.
let designOf (game: CoresGame) (source: string) : BoardTop.Design =
    let build = buildOf game
    let kind = coresKind game
    let program = compileWith kind.kind source (Repl.definedIn source)
    let cellWidth = kind.kind.cellWidth
    let columns = max 1 (min 4 game.cores)

    BoardTop.design
        (match game.turns with
         | InForth -> "ForthMinorityCores"
         | ByUnit -> "ForthMinorityCoresUnit"
         | ByGroup -> "ForthMinorityCoresGroup")
        (fun n ->
            { debug = OnBoard.debugNeeds n cellWidth
              variables = OnBoard.variablesNeeds n cellWidth variableWords
              undelivered = n.valueOut ("undelivered", unsignedInt 1) })
        (fun io ->
            let all = [ for core in 0 .. game.cores - 1 -> forthCore build kind program |> instanceNamed $"core_%d{core}" ]
            let turners =
                match game.turns with
                | InForth
                | ByGroup -> []
                | ByUnit -> [ for core in 0 .. game.cores - 1 -> turnNode cellWidth build.nodeBits |> instanceNamed $"turner_%d{core}" ]

            // A core and its unit are at one router.
            let grid =
                match turners with
                | [] -> messageGrid "grid" columns 1 [ for core in all -> core.messages ]
                | _ ->
                    for core, turner in List.zip all turners do
                        core.ports.turner |> Option.iter (fun wanted -> turner.address ==> wanted)

                    messageGrid "grid" columns 2 [ for core, turner in List.zip all turners do yield! [ core.messages; turner.messages ] ]

            // The debug ports and the host's bridge, the host node zero.
            let network, tapSend, tapReceive = hostTap cellWidth build.nodeBits |> instanceNamed "tap"
            let toTap, status = streamOfOutputPorts tapReceive |> messageBridgeOver io.debug.controls cellWidth
            toTap |> streamToInputPorts tapSend
            messageGrid "debug" columns 1 (network :: (all |> List.choose (fun core -> core.debug))) |> ignore
            io.debug.sendReady status.sendReady
            io.debug.arrived status.arrived
            io.debug.arrivedLast status.arrivedLast
            io.debug.arrivedCell status.arrivedCell

            match all |> List.choose (fun core -> core.breaking) with
            | [] -> ()
            | breaks ->
                let breaking = wireBit "any_breaking"
                List.reduce (|||) breaks ==> breaking
                for core in all do core.freeze |> Option.iter (fun freeze -> breaking ==> freeze)

            let addresses = [ for core in all -> core.address ]

            for at, core in List.indexed all do
                let living = livingOn game at
                let room = berths game

                let says =
                    match game.turns with
                    | InForth -> blockRom $"says_words_%d{at}" 1 (romWords (room * tableWords) (fun values -> fillSays values living))
                    | ByUnit
                    | ByGroup ->
                        blockRom
                            $"says_words_%d{at}"
                            strategies
                            (romWords (room * histories) (fun values ->
                                for index, trader in Array.indexed living do
                                    for past in 0 .. histories - 1 do
                                        values[index * histories + past] <-
                                            [ 0 .. strategies - 1 ] |> List.sumBy (fun strategy -> uint64 trader.says[strategy, past] <<< strategy)))
                serveReadWindow core.ports.says (blockReadWindow $"says_%d{at}" says)
                let setup = blockRom $"setup_words_%d{at}" 32 (romWords (room * setupWords) (fun values -> fillSetup values living))
                serveReadWindow core.ports.setup (blockReadWindow $"setup_%d{at}" setup)
                let names = distributedMem $"names_words_%d{at}" (indexWidthOf (room + game.cores)) 32
                serveWindow core.ports.names (lutReadWindow names) (memWriteWindow names)

                // Any core as somewhere to start a thread: its address,
                // chosen by its number.
                serveReadWindow
                    core.ports.cores
                    { words = game.cores
                      wordWidth = cellWidth
                      read =
                        fun requests ->
                            requests
                            |> streamMapTo (layout1 ("word", cellWidth)) (fun index ->
                                let wanted = wire $"cores_asked_%d{at}" (indexWidthOf game.cores)
                                index ==> wanted
                                selectIndexed wanted addresses) }

                if at = 0 then
                    OnBoard.variablesBehind io.variables program cellWidth variableWords core.ports.data
                else
                    let data = distributedMem $"data_words_%d{at}" (indexWidthOf variableWords) 32
                    serveWindow core.ports.data (lutReadWindow data) (memWriteWindow data)

                serveSocket core.ports.scramble (scrambleUnit $"core_%d{at}_")
                serveSocket core.ports.scale (scaleUnit $"core_%d{at}_")

            io.debug.fault (all |> List.map (fun core -> core.fault) |> List.reduce (|||))
            io.undelivered (all |> List.fold (fun any core -> any ||| core.undelivered) grid.undelivered))

let topOf (game: CoresGame) (source: string) : BoardTop.BoardTop =
    BoardTop.boardTop kv260 viaRegisters (designOf game source)

/// The console at a `topOf` reached through `client`: a session a core,
/// the first core's first, which is the observer's.
let consoleOf (client: AxiLiteClient) (game: CoresGame) (source: string) : Repl.Console =
    let build = buildOf game
    let kind = (coresKind game).kind
    let link = Repl.DebugLink(Repl.MessageLink(client, OnBoard.bridgeRegs (topOf game source)))
    let address (node: int) = uint64 node <<< (kind.cellWidth - build.nodeBits)
    let laid = Repl.definedIn source

    Repl.Console(link, [ for core in 0 .. game.cores - 1 -> Repl.Session(link, kind, build, source, laid, address (core + 1), address 0, core) ])

/// A game for the simulator: eleven traders on two cores.
let simulatedGame = { market = marketOf 11 3; cores = 2; slots = 2; turns = InForth }

/// The same game with a unit beside each core for the turns.
let simulatedUnitGame = { simulatedGame with turns = ByUnit }

/// The same game with each core's traders as records its foreman holds.
let simulatedGroupGame = { simulatedGame with turns = ByGroup }

/// The program that game opens with, every trader playing.
let simulatedGroupSource: string = sourceOf simulatedGroupGame simulatedGroupGame.market.traders.Length

/// The program that game opens with, every trader playing.
let simulatedUnitSource: string = sourceOf simulatedUnitGame simulatedUnitGame.market.traders.Length

/// The program the simulator's game opens with, every trader playing.
let simulatedSource: string = sourceOf simulatedGame simulatedGame.market.traders.Length

/// The game a board plays on several cores: `traders` of them, 101 being
/// what the one-core builds have, spread over `cores`.
let boardGameOf (traders: int) (cores: int) (turns: Turns) : CoresGame =
    { market = marketOf traders 1; cores = cores; slots = 4; turns = turns }

/// The program a board's cores are built running, every trader playing.
let boardSourceOf (game: CoresGame) : string = sourceOf game game.market.traders.Length
