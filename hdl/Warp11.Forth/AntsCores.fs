/// The ants of `Ants.fs` in Forth, an actor a tile of the world: it holds
/// the tile's patches and whichever ants stand on them, tells the actors
/// beside it what is along their shared edge, and hands an ant that walks
/// off over to the one whose tile it walks onto. A core has one tile. An
/// actor takes its ants in the order it holds them, so a run depends on
/// how the world is cut; each tick is the model's from where it stands.
module Warp11.Forth.AntsCores

open Warp11
open Warp11.Messages
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer
open Warp11.Forth.Ants
open Warp11.Forth.Minority

/// A world on several cores: a power of two of them, a tile each.
type TiledWorld =
    { world: World
      seed: int
      cores: int
      slots: int }

/// A tile: its first patch, how many patches it is each way, and the core
/// beyond each side of it: left, right, below, above.
type Tile =
    { left: int
      bottom: int
      wide: int
      high: int
      beside: int option list }

/// The tiles, by core: as square a split as the cores give, and tiles as
/// near to one size as the world's side gives.
let tilesOf (tiled: TiledWorld) : Tile list =
    let bits = System.Numerics.BitOperations.Log2(uint32 tiled.cores)
    if tiled.cores <> (1 <<< bits) then failwith $"a world on %d{tiled.cores} cores: the cores are a power of two"
    let down = 1 <<< (bits / 2)
    let along = tiled.cores / down
    let side = tiled.world.settings.side
    let cut (parts: int) (part: int) = part * side / parts

    [ for row in 0 .. down - 1 do
          for column in 0 .. along - 1 ->
              let beside (column: int) (row: int) = if column >= 0 && column < along && row >= 0 && row < down then Some(row * along + column) else None

              { left = cut along column
                bottom = cut down row
                wide = cut along (column + 1) - cut along column
                high = cut down (row + 1) - cut down row
                beside = [ beside (column - 1) row; beside (column + 1) row; beside column (row - 1); beside column (row + 1) ] } ]

/// How a tile's patches lie in its block: rows of `stride`, the first and
/// last of a row and the first and last rows being the neighbours' own.
type Lay =
    { stride: int
      patches: int
      /// The ants, four cells each.
      ants: int
      cells: int }

let layOf (tiled: TiledWorld) : Lay =
    let tiles = tilesOf tiled

    let stride = (tiles |> List.map (fun tile -> tile.wide) |> List.max) + 2
    let rows = (tiles |> List.map (fun tile -> tile.high) |> List.max) + 2
    let patches = stride * rows
    let ants = 4 * patches

    { stride = stride
      patches = patches
      ants = ants
      cells = ants + 4 * tiled.world.settings.ants }

/// A patch's place in its tile's block.
let placeOf (lay: Lay) (tile: Tile) (column: int) (row: int) = (row - tile.bottom + 1) * lay.stride + column - tile.left + 1

type AntsPorts =
    { sines: ForthWindow
      /// What lies on this tile: by place, the food on a patch and, above
      /// it, how many neighbours the patch has.
      land: ForthWindow
      /// This tile's first patch, its size, and whether the nest's middle
      /// is on it.
      about: ForthWindow
      /// Four for each core: one more than the core beyond each side, or
      /// none.
      around: ForthWindow
      names: ForthWindow
      data: ForthWindow
      cores: ForthWindow
      multiply: SocketPorts<Expr * Expr, Expr>
      /// Numbers with a point, multiplied.
      times: SocketPorts<Expr list, Expr list>
      scramble: SocketPorts<Expr list, Expr list>
      scale: SocketPorts<Expr list, Expr list> }

/// Cells of the longest message a tile sends: an edge with its corners,
/// and what the message is.
let private messageOf (tiled: TiledWorld) =
    let lay = layOf tiled
    max lay.stride (lay.patches / lay.stride) + 1

/// Cells of messages that may wait for a tile: both exchanges' edges from
/// every side, and every ant at once.
let private mailOf (tiled: TiledWorld) = 8 * messageOf tiled + 5 * tiled.world.settings.ants + 16

let antsKind (tiled: TiledWorld) : ForthKind<AntsPorts> =
    let lay = layOf tiled

    forthKind "AntsCores" 32 { data = 31; returns = 15; mailbox = mailOf tiled; message = max 8 (messageOf tiled); outgoing = 64; incoming = 2 } (fun k ->
        { sines = k.window "sines" 360 cell ReadOnly
          land = k.window "land" lay.patches (unsignedInt 8) ReadOnly
          about = k.window "about" 5 cell ReadOnly
          around = k.window "around" (4 * tiled.cores) cell ReadOnly
          names = k.window "names" tiled.cores cell ReadWrite
          data = k.window dataWindow variableWords cell ReadWrite
          cores = k.window "cores" tiled.cores cell ReadOnly
          multiply = k.socketFor "multiply" (Fu.multiplierWrapping cell)
          times = k.socket "times" [ "a", cell; "b", cell ] ("product", cell)
          scramble = k.socket "scramble" [ "word", cell ] ("scrambled", cell)
          scale = k.socket "scale" [ "word", cell; "below", cell ] ("draw", cell) })

/// `times` as hardware: the product's middle cell, registered.
let private timesUnit (prefix: string) (requests: Stream<Expr list>) : Stream<Expr list> =
    requests
    |> streamMapTo (layoutOfList [ "product", cell ]) (fun cells ->
        match cells with
        | [ a; b ] ->
            let product = wire (prefix + "times_product") 64
            mul (asUInt a) (asUInt b) ==> product
            [ slice (fractionBits + 31) fractionBits product ]
        | _ -> failwith "`times` takes two numbers")
    |> connectAs Connection.Forward

let sourceOf (tiled: TiledWorld) : string =
    let settings = tiled.world.settings
    let lay = layOf tiled

    $"""
\ Ants on %d{tiled.cores} cores (after NetLogo's model of that name,
\ Wilensky 1997). Ants leave a nest, look for food and carry it home,
\ dropping a scent that spreads, fades, and leads others to the food.
\
\ The world is cut into tiles, one a core. A tile's actor holds its
\ patches and the ants on them. setup makes the actors; go has each of
\ them play one tick.

64 1 allocator room              \ what an actor keeps
%d{lay.cells} 1 allocator world          \ a tile's patches and ants

%d{settings.side} constant side
%d{middle settings} constant centre
%d{settings.ants} constant population
%d{lay.stride} constant stride              \ places from a row to the next
%d{lay.patches} constant patches            \ places of each kind
%d{lay.ants} constant ants-at
%d{tiled.cores} constant cores-count
%d{one * settings.diffusion / 800} constant share
%d{one * (100 - settings.evaporation) / 100} constant kept
%d{dropped} constant drop-of-scent
%d{faintest} constant faintest
%d{strongest} constant strongest
$%x{stride} constant step-of-chance

variable ticks                   \ ticks played
variable stored                  \ pieces of food brought home
variable held                    \ ants all the tiles hold
monitor stored
button setup
forever button go

record places                    \ a tile's block: each is a place for every patch
%d{lay.patches} field scent
%d{lay.patches} field shares             \ what a patch gives each neighbour this tick
%d{lay.patches} field food               \ pieces
%d{lay.patches} field ways               \ how many neighbours there are

record keeps                     \ what an actor keeps
own chief
own left   own bottom   own wide   own high
own count                        \ ants on the tile
own placed   own going           \ told who is beside it; told to play a tick
own tick
own brought                      \ food its ants brought home
own at                           \ the ant in hand: where its cells are
own x   own y   own heading   own carrying   own number   own chance
own ahead-column   own ahead-row
own straight   own on-right   own on-left
own one-side   own other-side
own place   own along            \ along an edge: the patch in hand, and the way to the next
own what                         \ the message in hand: what it is
own swapping   own facing
4 own beside                     \ the actors beyond each side: left, right, below, above
2 own needs                      \ messages an exchange brings, by axis
4 own got                        \ those that have come, by exchange and axis
2 own owed                       \ ants said to be coming and not here yet, by axis
4 own sent                       \ ants sent over each side this tick

: whole ( n -- n ) 1 times ;
: square ( n -- n ) dup * ;
: bump ( n place -- ) dup >r own@ + r> own! ;
: place-of ( column row -- place ) bottom own@ - 1 + stride *  swap left own@ - 1 + + ;

\ ---- the edges of a tile ----
\ An exchange is 0 for what each patch gives its neighbours and 1 for the
\ scent that is there after. Left and right go first, and then below and
\ above with the corners that brought.

: start-at ( place along -- ) along own! place own! ;

\ This tile's halo on a side: the patches that are its neighbour's.
: halo-starts ( side -- )
  dup 0= if drop  stride stride start-at else
  dup 1 = if drop  stride wide own@ + 1 + stride start-at else
  2 = if  0 1 start-at  else  high own@ 1 + stride * 1 start-at
  then then then ;

\ This tile's own patches along a side: the neighbour's halo.
: edge-starts ( side -- )
  dup 0= if drop  stride 1 + stride start-at else
  dup 1 = if drop  stride wide own@ + stride start-at else
  2 = if  stride 1 start-at  else  high own@ stride * 1 start-at
  then then then ;

: place-in ( exchange -- ) 0= if shares place own@ + place own! then ;

\ An edge is one message: a side's patches go straight from this tile's
\ block to the block of the tile beyond it. Below and above go with their
\ corners.
: edge-long ( side -- n ) 2 < if high own@ else wide own@ 2 + then ;

\ ---- what tiles tell each other: what it is, and then its cells ----
\ The low two bits are the kind: 0, scent along an edge; 1, an ant; 2,
\ play a tick; 3, who is beside. Then the exchange (an ant: the axis it
\ crossed), the side it is on here, and the ants sent over.

: exchange-of ( -- exchange ) what own@ 2/ 2/ 1 and ;
: side-of ( -- side ) what own@ 2/ 2/ 2/ 3 and ;

: take-edge ( -- )
  1  exchange-of 2* side-of 2/ + got +  bump
  what own@ whole  side-of 2/ owed +  bump
  side-of halo-starts  exchange-of place-in
  place own@ along own@ receive-run drop ;

: ant-at ( n -- place ) 2* 2* ants-at + ;

: take-ant ( -- )
  -1 exchange-of owed + bump
  count own@ ant-at 1 receive-run drop
  count own@ 1 + count own! ;

: hear ( -- )
  receive-head ( what ) what own!
  what own@ 3 and
  dup 0= if drop take-edge else
  dup 1 = if drop take-ant else
  2 = if receive ( tick ) tick own! 1 going own! else
    receive ( a b c d ) beside 3 + own!  beside 2 + own!  beside 1 + own!  beside 0 + own!  1 placed own!
  then then then ;

: come ( exchange axis -- flag )
  dup >r swap 2* + got + own@  r@ needs + own@ =  r> owed + own@ 0= and ;

: await ( exchange axis -- )
  begin 2dup come 0= while hear repeat
  swap 2* + got + 0 swap own! ;

: newly-sent ( -- n )
  swapping own@ if 0 else  facing own@ sent + dup own@ 0 rot own!  then ;

: edge-what ( -- what )
  newly-sent 65536 *  facing own@ 1 xor 8 * +  swapping own@ 2* 2* + ;

: send-edge ( exchange side -- )
  facing own! swapping own!
  facing own@ beside + own@ if
    facing own@ edge-starts  swapping own@ place-in
    with edge-what  place own@ along own@ facing own@ edge-long  facing own@ beside + own@ send-run
  then ;

\ ---- ants ----

: lift ( n -- )
  ant-at at own!
  at own@ field@ x own!  at own@ 1 + field@ y own!  at own@ 2 + field@ chance own!
  at own@ 3 + field@ dup 511 and heading own!  dup 512 and carrying own!  64 times number own! ;

: put ( -- )
  x own@ at own@ field!  y own@ at own@ 1 + field!  chance own@ at own@ 2 + field!
  number own@ 1024 * carrying own@ + heading own@ +  at own@ 3 + field! ;

: draw ( below -- n ) chance own@ step-of-chance + dup chance own!  scramble swap scale ;
: turned ( heading by -- heading ) + dup 0< if 360 + then  dup 360 < if else 360 - then ;
: face ( by -- ) heading own@ swap turned heading own! ;
: here ( -- place ) x own@ whole y own@ whole place-of ;
: leaves ( -- flag ) number own@ tick own@ < ;     \ one ant a tick leaves the nest

\ Whether there is a patch one step ahead, and which.
: ahead ( by -- flag )
  heading own@ swap turned
  dup sines@ x own@ + whole ahead-column own!
  90 turned sines@ y own@ + whole ahead-row own!
  ahead-column own@ side u<  ahead-row own@ side u< and ;

\ What an ant goes by: home, with food, and the scent without.
: score ( by -- n )
  ahead if
    carrying own@ if
      $3fffffff  ahead-column own@ centre - square -  ahead-row own@ centre - square -
    else ahead-column own@ ahead-row own@ place-of field@ then
  else 0 then ;

: uphill ( -- )
  0 score straight own!  45 score on-right own!  -45 score on-left own!
  on-right own@ straight own@ >  on-left own@ straight own@ >  or if
    on-right own@ on-left own@ > if 45 else -45 then face
  then ;

: nest-here ( -- flag ) x own@ whole centre - square  y own@ whole centre - square +  25 < ;
: smells ( -- flag ) here field@  dup faintest < 0=  swap strongest < and ;
: drop-scent ( -- ) here dup field@ drop-of-scent + swap field! ;

\ An ant on a patch with food takes a piece.
: takes ( -- flag )
  here food + dup field@ dup if 1 - swap field! 1 else 2drop 0 then ;

: act ( -- )
  carrying own@ if
    nest-here if  180 face  0 carrying own!  brought own@ 1 + brought own!
    else drop-scent uphill then
  else takes if  180 face  512 carrying own!
  else smells if uphill then then then
  40 draw face  40 draw negate face
  0 ahead if else 180 face then
  0 ahead if
    heading own@ dup sines@ x own@ + x own!  90 turned sines@ y own@ + y own!
  then ;

: acts ( -- ) 0 begin dup count own@ < while  dup lift  leaves if act put then  1 + repeat drop ;

\ The side of the tile the ant in hand is beyond, left or right, or below
\ or above; -1 for neither.
: beyond ( axis -- side )
  dup if at own@ 1 + field@ whole bottom own@ - high own@ else at own@ field@ whole left own@ - wide own@ then
  ( axis from size ) over 0< if 2drop 2* else
  < if drop -1 else 2* 1 + then then ;

: hand-over ( side -- )
  1 over sent + bump
  >r with r@ 2/ 2* 2* 1 +  at own@ 1 4  r> beside + own@ send-run
  \ The last ant takes its place.
  count own@ 1 - dup count own!  ant-at
  dup field@ at own@ field!  1 + dup field@ at own@ 1 + field!
  1 + dup field@ at own@ 2 + field!  1 + field@ at own@ 3 + field! ;

: cross ( axis -- )
  0 begin dup count own@ < while
    dup ant-at at own!
    over beyond dup 0< if drop 1 + else hand-over then
  repeat 2drop ;

\ ---- patches ----

: share-row ( place -- place )
  wide own@ begin
    >r dup field@ share times over shares + field!  1 + r> 1 - dup 0=
  until drop ;

: all-shares ( -- )
  stride 1 + high own@ begin
    >r share-row stride wide own@ - + r> 1 - dup 0=
  until 2drop ;

\ What a patch and those above and below it give.
: column-of ( place -- n ) shares + dup stride - field@  over field@ +  swap stride + field@ + ;

: spread-row ( place -- place )
  dup 1 - column-of one-side own!  dup column-of other-side own!
  wide own@ begin
    >r
    dup 1 + column-of  one-side own@ over +  other-side own@ dup one-side own! +  swap other-side own!
    ( place given ) over shares + field@ dup >r -
    over field@ +  over ways + field@ r> * -
    kept times over field!
    1 + r> 1 - dup 0=
  until drop ;

: spread ( -- )
  stride 1 + high own@ begin
    >r spread-row stride wide own@ - + r> 1 - dup 0=
  until 2drop ;

\ ---- a tile's actor ----

: play ( -- )
  acts
  0 cross  all-shares
  0 0 send-edge  0 1 send-edge  0 0 await
  1 cross
  0 2 send-edge  0 3 send-edge  0 1 await
  spread
  1 0 send-edge  1 1 send-edge  1 0 await
  1 2 send-edge  1 3 send-edge  1 1 await ;

: lay-land ( -- )
  0 begin
    0 over field!  0 over shares + field!
    dup land@  2dup 15 and swap food + field!
    over ways + >r 2/ 2/ 2/ 2/ r> field!
    1 + dup patches =
  until drop ;

: make-ants ( -- )
  population count own!
  0 begin dup population < while
    dup number own!  dup ant-at at own!
    dup $%x{uint32 tiled.seed * 0x10001u} xor scramble chance own!  360 draw heading own!
    %d{middle settings * one + one / 2} dup x own! y own!  0 carrying own!  put
    1 +
  repeat drop ;

: need ( side -- ) dup beside + own@ if 1 swap 2/ needs + bump else drop then ;

: tile ( chief -- )
  room own-block  0 begin 0 over own! 1 + dup 48 = until drop  chief own!
  world allocate use
  0 about@ left own!  1 about@ bottom own!  2 about@ wide own!  3 about@ high own!
  lay-land  4 about@ if make-ants then
  with self chief own@ send
  begin placed own@ 0= while hear repeat
  0 need 1 need 2 need 3 need
  begin
    begin going own@ 0= while hear repeat  0 going own!
    play
    with brought own@ count own@ chief own@ send
  again ;

\ ---- the observer, on the first core ----

: hire ( core -- ) >r with self r@ cores@ spawn tile  receive ( name ) r> names! ;
: next-to ( core side -- name ) swap 2* 2* + around@ dup if 1 - names@ then ;

: place-tile ( core -- )
  >r with 3  r@ 0 next-to  r@ 1 next-to  r@ 2 next-to  r@ 3 next-to  r> names@ send ;

: setup ( -- )
  0 ticks !  0 stored !
  0 begin dup hire 1 + dup cores-count = until drop
  0 begin dup place-tile 1 + dup cores-count = until drop ;

: go ( -- )
  0 begin  >r with 2 ticks @ r@ names@ send r>  1 + dup cores-count = until drop
  0 0 cores-count begin  >r receive ( brought here ) rot + >r + r> r> 1 - dup 0= until drop
  held ! stored !
  ticks @ 1 + ticks ! ;

: main ( -- ) ;
"""

let buildOf (tiled: TiledWorld) : ForthBuild =
    let mail = mailOf tiled
    let pool = 1 <<< bitsToHold mail

    { ForthBuild.allBlock tiled.slots with
        records = InLutMemory
        dataStack = InLutMemory
        returnStack = InLutMemory
        answers = InLutMemory
        ring = InLutMemory
        tables = InLutMemory
        blocks = InUltra
        // A tile's actor and, on the first core, the observer's thread: a
        // slot for each, and none put away.
        threads = tiled.slots
        store = 16 * max 4 tiled.slots
        mailPool = pool
        nodeBits = max 4 (bitsToHold (tiled.cores + 1))
        debug = true
        runs = true
        codeWords = 2048 }

/// What `land` says of a tile, by place.
let private landOf (tiled: TiledWorld) (tile: Tile) (words: uint64[]) =
    let lay = layOf tiled
    let side = tiled.world.settings.side

    for row in tile.bottom .. tile.bottom + tile.high - 1 do
        for column in tile.left .. tile.left + tile.wide - 1 do
            let edges (at: int) = (if at = 0 then 1 else 0) + (if at = side - 1 then 1 else 0)
            let ways = (3 - edges column) * (3 - edges row) - 1
            words[placeOf lay tile column row] <- uint64 (tiled.world.food[row * side + column] + 16 * ways)

let designOn (network: OnCores.Network) (tiled: TiledWorld) (source: string) : BoardTop.Design =
    let build = buildOf tiled
    let kind = antsKind tiled
    let lay = layOf tiled
    let tiles = tilesOf tiled
    let connect (all: ForthCore<AntsPorts> list) = OnCores.networkOf (OnCores.forMessagesOf kind.depths.message network) "grid" tiled.cores 1 [ for core in all -> core.messages ]

    OnCores.designOf network "ForthAnts" tiled.cores build kind variableWords source connect (fun all serveData at core ->
        let tile = tiles[at]
        let rom (name: string) (bits: int) (words: int) (fill: uint64[] -> unit) (window: ForthWindow) =
            serveReadWindow window (blockReadWindow $"{name}_%d{at}" (blockRom $"{name}_words_%d{at}" bits (romWords words fill)))

        rom "sines" 32 360 (fun words -> sines |> Array.iteri (fun degree sine -> words[degree] <- uint64 (uint32 sine))) core.ports.sines
        rom "land" 8 lay.patches (landOf tiled tile) core.ports.land

        rom "about" 32 5 (fun words ->
            let nest = middle tiled.world.settings
            let holds = nest >= tile.left && nest < tile.left + tile.wide && nest >= tile.bottom && nest < tile.bottom + tile.high
            [ tile.left; tile.bottom; tile.wide; tile.high; (if holds then 1 else 0) ] |> List.iteri (fun index word -> words[index] <- uint64 word)) core.ports.about

        rom "around" 32 (4 * tiled.cores) (fun words ->
            for core, tile in List.indexed tiles do
                tile.beside |> List.iteri (fun side beside -> words[4 * core + side] <- beside |> Option.map (fun core -> uint64 (core + 1)) |> Option.defaultValue 0UL)) core.ports.around

        let names = distributedMem $"names_words_%d{at}" (max 1 (indexWidthOf tiled.cores)) 32
        serveWindow core.ports.names (lutReadWindow names) (memWriteWindow names)
        OnCores.serveCores at all core.ports.cores
        serveData core.ports.data
        serveSocket core.ports.multiply (Fu.inPlace (Fu.multiplierWrapping cell))
        serveSocket core.ports.times (timesUnit $"core_%d{at}_")
        serveSocket core.ports.scramble (scrambleUnit $"core_%d{at}_")
        serveSocket core.ports.scale (scaleUnit $"core_%d{at}_"))

let topOn (network: OnCores.Network) (tiled: TiledWorld) (source: string) : BoardTop.BoardTop =
    BoardTop.boardTop kv260 viaRegisters (designOn network tiled source)

let topOf (tiled: TiledWorld) (source: string) : BoardTop.BoardTop = topOn OnCores.Grid tiled source

let consoleOn (network: OnCores.Network) (client: AxiLiteClient) (tiled: TiledWorld) (source: string) : Repl.Console =
    OnCores.consoleOf client (topOn network tiled source) tiled.cores (buildOf tiled) (antsKind tiled).kind source

let consoleOf (client: AxiLiteClient) (tiled: TiledWorld) (source: string) : Repl.Console = consoleOn OnCores.Grid client tiled source

/// A world of `side` patches a side and `ants` of them, on `cores` cores.
let tiledOf (settings: Settings) (seed: int) (cores: int) : TiledWorld =
    { world = worldOf settings seed; seed = seed; cores = cores; slots = 4 }

// ---------------------------------------------------------------------------
// Held to the model in F#, in the simulator.

/// A tiled world in the simulator: set it up; play a tick, and say how many
/// cycles it took, with something to do after each of them; and what is
/// wrong with the cores' world set beside the model's, read from the
/// cores' own memories.
type Simulated =
    { setup: unit -> unit
      play: (unit -> unit) -> int
      /// The ants' numbers in the order they take their turns: tile by
      /// tile, and on a tile as its actor holds them.
      order: unit -> int[]
      wrongBeside: World -> string list
      sim: Sim
      session: Repl.Session }

let simulateOn (network: OnCores.Network) (tiled: TiledWorld) : Simulated =
    let lay, tiles = layOf tiled, tilesOf tiled
    let side = tiled.world.settings.side
    let source = sourceOf tiled
    let top = topOn network tiled source
    let sim = Sim(top.top, checkAsserts = true)
    sim.Reset()
    let client = Warp11.SimAxi.client sim
    let session = (consoleOf client tiled source).Session
    let get, _ = OnBoard.variablesReach client top

    let value (name: string) =
        let _, at, _ = session.Program.variables |> List.find (fun (variable, _, _) -> variable = name)
        int (get at)

    // An actor's own cells are in the core's first block and its tile in
    // the block of the allocator after it.
    let room = session.Program.allocators.Head
    let cellOf (core: int) (place: int) = int (uint32 (sim.PeekMem($"core_%d{core}_own_cells", place)))
    let onTile (core: int) (place: int) = cellOf core (room.cells * room.blocks + place)
    let countAt = session.Program.owned |> List.find (fst >> (=) "count") |> snd

    // Asking the session whether a line is done moves the design on, so a
    // tick is timed by the model's own count of them, looked at where it is
    // kept.
    let _, ticksAt, _ = session.Program.variables |> List.find (fun (name, _, _) -> name = "ticks")
    let played () = sim.PeekMem("variable_words", ticksAt)

    let rec finish (tries: int) =
        if (session.LinePassed()).IsNone then
            if tries = 0 then failwith (sprintf "a line was not done; fault %d, undelivered %d" (sim.Peek "fault") (sim.Peek "undelivered"))
            for _ in 1..50 do sim.Tick()
            finish (tries - 1)

    let setup () =
        session.Begin "setup" |> ignore
        finish 100_000

    let play (after: unit -> unit) =
        let before = played ()
        session.Begin "go" |> ignore

        let rec go (cycles: int) =
            if played () <> before then
                cycles
            elif cycles > 5_000_000 then
                failwith (sprintf "a tick was not done after %d cycles; fault %d, undelivered %d" cycles (sim.Peek "fault") (sim.Peek "undelivered"))
            else
                sim.Tick()
                after ()
                go (cycles + 1)

        let cycles = go 0
        finish 100
        cycles

    let wrongBeside (world: World) =
        [ for core, tile in List.indexed tiles do
              for row in tile.bottom .. tile.bottom + tile.high - 1 do
                  for column in tile.left .. tile.left + tile.wide - 1 do
                      let place, at = placeOf lay tile column row, row * side + column
                      let scent, food = onTile core place, onTile core (2 * lay.patches + place)
                      if scent <> world.scent[at] then yield $"the scent at %d{column}, %d{row} is %d{scent}, and the model's is %d{world.scent[at]}"
                      if food <> world.food[at] then yield $"the food at %d{column}, %d{row} is %d{food}, and the model's is %d{world.food[at]}"

          let found =
              [ for core in 0 .. tiled.cores - 1 do
                    for ant in 0 .. cellOf core countAt - 1 ->
                        let cell (at: int) = onTile core (lay.ants + 4 * ant + at)
                        let rest = cell 3
                        rest >>> 10, { x = cell 0; y = cell 1; heading = rest &&& 511; carrying = rest &&& 512 <> 0; generator = uint32 (cell 2) } ]
              |> List.sortBy fst

          if List.map fst found <> [ 0 .. world.ants.Length - 1 ] then
              yield $"the tiles hold ants %A{List.map fst found}"
          else
              for number, ant in found do
                  if world.ants[number] <> ant then yield $"ant %d{number} is %A{ant}, and the model's is %A{world.ants[number]}"

          if value "stored" <> world.stored then yield sprintf "%d pieces are stored, and the model has %d" (value "stored") world.stored ]

    let order () =
        [| for core in 0 .. tiled.cores - 1 do
               for ant in 0 .. cellOf core countAt - 1 -> onTile core (lay.ants + 4 * ant + 3) >>> 10 |]

    { setup = setup; play = play; order = order; wrongBeside = wrongBeside; sim = sim; session = session }

let simulate (tiled: TiledWorld) : Simulated = simulateOn OnCores.Grid tiled

/// The tile each patch of the world is on, by patch.
let tileByPatch (tiled: TiledWorld) : int[] =
    let side = tiled.world.settings.side
    let on = Array.zeroCreate (side * side)

    for core, tile in List.indexed (tilesOf tiled) do
        for row in tile.bottom .. tile.bottom + tile.high - 1 do
            for column in tile.left .. tile.left + tile.wide - 1 do
                on[row * side + column] <- core

    on

/// So many ticks on the cores, each held to the model in F#: before a tick
/// the order the cores' ants will take their turns in is read from them,
/// the model plays one tick from the world as it stands in that order, and
/// after the tick every patch and every ant on the cores is the model's.
/// The cycles of each tick and the world after them, or what went wrong at
/// which tick.
let playBesideOn (network: OnCores.Network) (tiled: TiledWorld) (ticks: int) : Result<int list * World, string> =
    let cores = simulateOn network tiled
    let tiles = tileByPatch tiled
    cores.setup ()

    let rec go (world: World) (spent: int list) =
        match cores.wrongBeside world with
        | first :: rest -> Error $"after %d{world.ticks} ticks %d{rest.Length + 1} things are wrong: {first}"
        | [] when world.ticks = ticks -> if cores.sim.Peek "fault" = 1UL then Error "a core faulted" else Ok(List.rev spent, world)
        | [] ->
            let order = cores.order ()
            let cycles = cores.play ignore
            go (tickIn order (fun patch -> tiles[patch]) world) (cycles :: spent)

    go tiled.world []

let playBeside (tiled: TiledWorld) (ticks: int) : Result<int list * World, string> = playBesideOn OnCores.Grid tiled ticks

/// Tiles of sizes that an edge's messages do not divide, close enough that
/// ants cross them, find food and bring it home within the run.
let private tilesPlayTheModel (network: OnCores.Network) (cores: int) () : string option =
    match playBesideOn network (tiledOf { netLogos with side = 11; ants = 12 } 1 cores) 24 with
    | Error wrong -> Some wrong
    | Ok(_, world) when world.stored = 0 -> Some "no food came home, so the run shows less than it should"
    | Ok _ -> None

let checks: (string * (unit -> string option)) list =
    [ for cores in [ 1; 4 ] do
          yield $"ants: %d{cores} tiles in Forth, a core each, play every tick as the model in F# does from where they stand: each patch's scent and food, and each ant", tilesPlayTheModel OnCores.Grid cores

      yield "ants: 4 tiles on a ring in place of the grid play every tick as the model in F# does", tilesPlayTheModel OnCores.ringOfCores 4 ]
