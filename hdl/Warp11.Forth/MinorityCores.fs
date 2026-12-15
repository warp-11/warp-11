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

/// A game on several cores: the market, whose traders are the most that
/// may play; how many cores, a power of two; and the slots of each.
type CoresGame =
    { market: Market
      cores: int
      slots: int }

/// The most traders one core holds: trader i lives on core i mod cores.
let berths (game: CoresGame) : int = (game.market.traders.Length + game.cores - 1) / game.cores

/// What a core of the game reaches.
type CoresPorts =
    { /// What the strategies of this core's traders say. Only read.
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
      scale: SocketPorts<Expr list, Expr list> }

let private depthsOf (game: CoresGame) =
    { data = 47
      returns = 15
      mailbox = 2 * max (berths game) game.cores + 4
      message = 8
      outgoing = 128
      incoming = 2 }

let coresKind (game: CoresGame) : ForthKind<CoresPorts> =
    forthKind "MinorityCores" 32 (depthsOf game) (fun k ->
        { says = k.window "says" (berths game * tableWords) (unsignedInt 1) ReadOnly
          setup = k.window "setup" (berths game * setupWords) cell ReadOnly
          names = k.window "names" (berths game + game.cores) cell ReadWrite
          data = k.window dataWindow variableWords cell ReadWrite
          cores = k.window "cores" game.cores cell ReadOnly
          scramble = k.socket "scramble" [ "word", cell ] ("scrambled", cell)
          scale = k.socket "scale" [ "word", cell; "below", cell ] ("draw", cell) })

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
\ core, which makes its own traders; go tells the foremen the round, and
\ each tells its traders and answers with how many chose 1.
"""
    + traderSource
    + $"""
%d{game.cores} constant cores-count
%d{berths game} constant berths

1 %d{most} 2 %d{start} slider number   \ how many traders play
variable history                 \ the last rounds' outcomes, a bit each
variable minority                \ the side fewer chose last round
variable ones                    \ how many chose 1
variable ticks                   \ rounds played
variable crew                    \ a foreman's: how many traders its core has
variable chief                   \ a foreman's: who to answer

monitor history
monitor minority
plot ones
button setup
forever button go

\ ---- a foreman: one a core, with that core's traders ----

: enlist ( i -- choice )
  2* 2* >r
  with self  r@ setup@  r@ 1+ setup@  r@ 2 + setup@  r@ 3 + setup@  this-core spawn trader
  receive ( name choice ) swap r> 2/ 2/ names! ;

: enlist-crew ( -- ones ) 0 0 begin dup crew @ < while dup enlist rot + swap 1+ repeat drop ;

: tell-crew ( history minority -- )
  0 begin dup crew @ < while
    >r  with over over r@ names@ send  r> 1+
  repeat drop 2drop ;

: gather-crew ( -- ones ) 0 crew @ begin dup while swap receive + swap 1- repeat drop ;

: foreman ( chief count -- )
  crew !  chief !
  with self enlist-crew chief @ send
  begin
    receive ( history minority ) tell-crew
    with gather-crew chief @ send
  again ;

\ ---- the observer, on the first core ----

: share ( core -- count ) number @ swap -  dup 1 < if drop 0 else %d{game.cores - 1} + {halvings}then ;

: hire ( core -- ones )
  >r  with self r@ share  r@ cores@ spawn foreman
  receive ( name ones ) swap r> berths + names! ;

: hire-all ( -- ones ) 0 0 begin dup hire rot + swap 1+ dup cores-count = until drop ;

: tell-foremen ( history minority -- )
  0 begin
    >r  with over over r@ berths + names@ send  r> 1+ dup cores-count =
  until drop 2drop ;

: gather ( -- ones ) 0 cores-count begin swap receive + swap 1- dup 0= until drop ;

: minority-of ( ones -- minority ) number @ swap -  number @ 1- 2/  > if 1 else 0 then ;

: setup ( -- )
  %d{game.market.history} history !  0 ticks !
  hire-all dup ones !  minority-of minority ! ;

: go ( -- )
  history @ minority @ tell-foremen
  history @ 2* minority @ + history-mask and history !
  gather dup ones !  minority-of minority !
  ticks @ 1+ ticks ! ;

: main ( -- ) ;
"""

/// Each core's build: a thread table with room for its traders, its
/// foreman, and on the first core the observer; the debug port; code that
/// can be written.
let buildOf (game: CoresGame) : ForthBuild =
    let threads = 1 <<< bitsToHold (berths game + 3)

    { ForthBuild.allBlock game.slots with
        dataStack = InLutMemory
        returnStack = InLutMemory
        ownRead = Apart
        threads = max threads (1 <<< bitsToHold game.slots)
        store = 32 * threads
        stay = 1024
        mailPool = max (4 * threads) (2 * (depthsOf game).mailbox)
        nodeBits = max 4 (bitsToHold (game.cores + 1))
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
        "ForthMinorityCores"
        (fun n ->
            { debug = OnBoard.debugNeeds n cellWidth
              variables = OnBoard.variablesNeeds n cellWidth variableWords
              undelivered = n.valueOut ("undelivered", unsignedInt 1) })
        (fun io ->
            let all = [ for core in 0 .. game.cores - 1 -> forthCore build kind program |> instanceNamed $"core_%d{core}" ]
            let grid = messageGrid "grid" columns 1 [ for core in all -> core.messages ]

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

                let says = blockRom $"says_words_%d{at}" 1 (romWords (room * tableWords) (fun values -> fillSays values living))
                serveReadWindow core.ports.says (blockReadWindow $"says_%d{at}" says)
                let setup = blockRom $"setup_words_%d{at}" 32 (romWords (room * setupWords) (fun values -> fillSetup values living))
                serveReadWindow core.ports.setup (blockReadWindow $"setup_%d{at}" setup)
                let names = blockMem $"names_words_%d{at}" (indexWidthOf (room + game.cores)) 32
                serveWindow core.ports.names (blockReadWindow $"names_%d{at}" names) (memWriteWindow names)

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
let simulatedGame = { market = marketOf 11 3; cores = 2; slots = 2 }

/// The program the simulator's game opens with, every trader playing.
let simulatedSource: string = sourceOf simulatedGame simulatedGame.market.traders.Length

/// The game a board plays on several cores: the 101 traders the one-core
/// builds have, spread over `cores`.
let boardGameOn (cores: int) : CoresGame = { market = marketOf 101 1; cores = cores; slots = 4 }

/// The program a board's cores are built running, every trader playing.
let boardSourceOn (cores: int) : string =
    let game = boardGameOn cores
    sourceOf game game.market.traders.Length
