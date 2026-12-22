// Virus on a Network (virus.fsx) on several Forth cores, held to the
// model tick by tick. The cores are on the message grid with a placing
// unit, as the benchmarks' cluster is; each has the whole network's tables
// in block ROM and the random draw's two units as hardware beside it.
//
// "table": a worker thread a core with its nodes' records and a list of
// who is infected; a draw that reaches a node on another core is a message
// to that core's worker. The observer keeps the ticks in step as
// virus-cores.c does: it tells every worker the tick, each says how many
// messages it sent and how many of its nodes were infected, and the
// observer asks what each has taken until as many were taken as sent.
//
// Prints the cycles from the observer's start to its answer and, a line a
// tick, how many were infected and the cycles from that tick's count to
// the next. Build Warp11.Forth first.
// "threads": a thread a node and a foreman a core, which tells its
// infected nodes to take their turns; a draw that reaches a node is a
// message to it, through its core's foreman when it is on another core.
// The same keeping in step, between the observer and the foremen.
//
//   dotnet fsi virus-cores-forth.fsx <nodes> <ticks> <index | place> <cores> <table | threads>
#load "virus.fsx"
open Warp11
open Warp11.Forth
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer
open Warp11.Forth.Minority
open Virus

let nodes = int fsi.CommandLineArgs[1]
let ticks = int fsi.CommandLineArgs[2]
let split = fsi.CommandLineArgs[3]
let cores = int fsi.CommandLineArgs[4]
let form = fsi.CommandLineArgs[5]
let each = nodes / cores
let network = networkFor nodes split cores
let played = play network ticks
let starts = startsOf network
let linkEnds = starts[nodes]

type VirusPorts =
    { starts: ForthWindow
      /// A link's far end: its place among its core's nodes.
      links: ForthWindow
      /// A link's far end: its core.
      owners: ForthWindow
      setup: ForthWindow
      scramble: SocketPorts<Expr list, Expr list>
      scale: SocketPorts<Expr list, Expr list>
      workers: Input
      /// What the observer says: 1 and how many are infected as a tick
      /// begins, then 0 and the answer.
      said: StreamOutputPorts<Expr list> }

let depths = { data = 47; returns = 15; mailbox = 1024; message = 8; outgoing = 128; incoming = 2 }

let kind : ForthKind<VirusPorts> =
    forthKind "VirusOnCores" 32 depths (fun k ->
        { starts = k.window "starts" (nodes + 1) cell ReadOnly
          links = k.window "links" linkEnds cell ReadOnly
          owners = k.window "owners" linkEnds cell ReadOnly
          setup = k.window "setup" (2 * nodes) cell ReadOnly
          scramble = k.socket "scramble" [ "word", cell ] ("scrambled", cell)
          scale = k.socket "scale" [ "word", cell; "below", cell ] ("draw", cell)
          workers = k.destination "workers"
          said = k.streamOut "said" [ "what", cell; "value", cell ] })

let constants =
    $"""
$%x{stride} constant stride
%d{cores} constant cores
%d{each} constant each
%d{2 * each} constant each2
%d{3 * each} constant each3
%d{ticks} constant ticks-wanted
%d{spreadPerMille} constant spread-chance
%d{recoverPercent} constant recover-chance
%d{resistPercent} constant resist-chance
"""

/// A worker a core with a table and a list, and the observer, which is
/// main. Messages are three cells: what it is and two more.
///   to a worker: 0 tick 0 (take the tick) | 1 node tick (a draw reached
///   your node) | 2 0 0 (how many have you taken?) | 3 0 0 (finish) |
///   4 core name (that core's worker)
///   to the observer: 3 share name | 0 infected sent | 1 taken 0 | 2 sum 0
let tableSource =
    $"""48 2 allocator room
%d{4 * each} 1 allocator table
%d{4 * each} 1 allocator listing
4 constant record-cells
{constants}
own boss                     \ a worker's: the observer
own share                    \ which core's nodes are its
own base                     \ the number of its first node
own first                    \ its first node's record
own roll                     \ four lists: infected, staying or becoming so, reached, come early
own count                    \ how many of its nodes are infected
own stays                    \ how many will be
own reaches                  \ how many were reached this tick
own earlies                  \ how many messages came before their tick
own tick                     \ the tick being played
own sent                     \ messages sent to other cores this tick
own taken                    \ messages of this tick taken
own taken-early              \ messages of the next tick taken
own what                     \ the observer's: scratch
own value                    \ the observer's: scratch
own all-sent                 \ the observer's: every worker's sent
own all-infected             \ the observer's: every worker's infected
own history                  \ the observer's: the counts, folded
16 own peers                 \ every core's worker, by share

record member
field seed
field state
field next
field exposed

: random ( n -- r ) seed field@ stride + dup seed field!  scramble swap scale ;

: checked ( -- state )
  100 random recover-chance < if
    100 random resist-chance < if 2 else 0 then
  else 1 then ;

: reach ( local -- )
  dup 2* 2* >r
  first own@ r@ state + block@ 0=
  first own@ r@ exposed + block@ 0= and
  if
    1 first own@ r> exposed + block!
    roll own@ each2 reaches own@ + block!
    reaches own@ 1+ reaches own!
  else r> 2drop then ;

: tell ( at -- )
  dup owners@ dup share own@ = if
    drop links@ reach
  else
    peers + own@ >r links@ >r
    with 1 r> tick own@ r> send
    sent own@ 1+ sent own!
  then ;

: spread-all ( local -- )
  base own@ + dup 1+ starts@ swap starts@
  begin 2dup > while
    1000 random spread-chance < if dup tell then
    1+
  repeat 2drop ;

: turns ( -- )
  0 begin dup count own@ < while
    roll own@ over block@
    dup 2* 2* first own@ + use
    spread-all
    checked next field!
    1+
  repeat drop ;

: keep ( local -- ) roll own@ each stays own@ + block!  stays own@ 1+ stays own! ;

: settle ( -- )
  0 stays own!
  0 begin dup count own@ < while
    roll own@ over block@
    dup 2* 2* first own@ + use
    next field@ dup state field!
    1 = if keep else drop then
    1+
  repeat drop
  0 begin dup reaches own@ < while
    roll own@ over each2 + block@
    dup 2* 2* first own@ + use
    1 state field!  0 exposed field!
    keep
    1+
  repeat drop
  0 reaches own!
  0 begin dup stays own@ < while
    dup >r  roll own@ r@ each + block@  roll own@ r> block!
    1+
  repeat drop
  stays own@ count own! ;

: take-tick ( now -- )
  tick own@ if settle then
  tick own!
  taken-early own@ taken own!  0 taken-early own!
  0 begin dup earlies own@ < while roll own@ over each3 + block@ reach 1+ repeat drop
  0 earlies own!
  0 sent own!
  turns
  with 0 count own@ sent own@ boss own@ send ;

: exposed-by ( local tick -- )
  tick own@ = if
    taken own@ 1+ taken own!  reach
  else
    taken-early own@ 1+ taken-early own!
    roll own@ each3 earlies own@ + block!  earlies own@ 1+ earlies own!
  then ;

: fill ( -- )
  0 count own!
  first own@ 0 begin
    over use
    dup base own@ + 2* setup@ dup state field!
    1 = if dup roll own@ count own@ block!  count own@ 1+ count own! then
    dup base own@ + 2* 1+ setup@ seed field!
    0 exposed field!
    swap record-cells + swap 1+ dup each =
  until 2drop ;

: weighed ( number -- weight ) state field@ dup 1 = if drop else 2 = if 2* else drop 0 then then ;

: finish ( -- )
  settle
  0 first own@ 0 begin
    over use
    dup base own@ + 1+ weighed
    >r rot r> + -rot
    swap record-cells + swap 1+ dup each =
  until 2drop
  >r with 2 r> 0 boss own@ send ;

: worker ( boss share base -- )
  room own-block
  base own!  share own!  boss own!
  table allocate first own!  listing allocate roll own!
  0 tick own!  0 reaches own!  0 earlies own!  0 taken-early own!  0 taken own!
  fill
  with 3 share own@ self boss own@ send
  begin
    receive ( kind a b )
    rot
    dup 0= if drop drop take-tick else
    dup 1 = if drop exposed-by else
    dup 2 = if drop 2drop with 1 taken own@ 0 boss own@ send else
    dup 3 = if drop 2drop finish else
    drop swap peers + own!
    then then then then
  again ;

: tell-all ( kind a -- )
  value own!  what own!
  0 begin
    dup peers + own@ >r
    with what own@ value own@ 0 r> send
    1+ dup cores =
  until drop ;

: gather ( -- )
  0 all-infected own!  0 all-sent own!
  cores begin >r
    receive ( kind count sent )
    all-sent own@ + all-sent own!
    all-infected own@ + all-infected own!
    drop
  r> 1- dup 0= until drop ;

: all-taken ( -- flag )
  2 0 tell-all
  0 cores begin >r
    receive ( kind taken zero ) drop nip +
  r> 1- dup 0= until drop
  all-sent own@ = ;

: play ( -- )
  ticks-wanted begin >r
    tick own@ 1+ tick own!
    0 tick own@ tell-all
    gather
    1 all-infected own@ said out
    history own@ dup 2* 2* 2* 2* 2* swap - all-infected own@ + history own!
    begin all-taken until
  r> 1- dup 0= until drop ;

: main ( -- )
  room own-block
  0 tick own!  0 history own!
  0 share own!  0 base own!
  begin
    with self share own@ base own@ workers spawn worker
    share own@ 1+ share own!  base own@ each + base own!
    share own@ cores =
  until
  cores begin >r
    receive ( kind share name ) swap peers + own! drop
  r> 1- dup 0= until drop
  0 begin
    0 begin
      over peers + own@ >r
      with 4 over dup peers + own@ r> send
      1+ dup cores =
    until drop
    1+ dup cores =
  until drop
  play
  3 0 tell-all
  0 cores begin >r
    receive ( kind sum zero ) drop nip +
  r> 1- dup 0= until drop
  history own@ xor 0 swap said out ;
"""


/// A thread a node, a foreman a core, and the observer, which is main. A
/// node is told to take a turn by its foreman, which keeps the list of
/// its core's infected; a draw that reaches a node on the same core is a
/// message to that node, and one that reaches a node elsewhere is a
/// message to that core's foreman, which passes it on. Whoever is reached
/// tells its own foreman. Messages have what they are in their last cell.
///   to a node, two cells: tick 0 (take a turn) | tick 1 (a draw reached
///   you) | 0 2 (say your state)
///   to a foreman, four: node tick caught 0 (a node of yours was reached) |
///   node sent infected 1 (a turn is over) | node tick 0 2 (pass it on) |
///   node name 0 3 (a node of yours began) | tick 0 0 4 | 0 0 0 5 (how
///   many have you taken?) | 0 0 0 6 (finish) | core name 0 7 (that core's
///   foreman) | number state 0 8 (a node's state)
///   to the observer, four: share name 0 3 | infected sent 0 0 | taken 0 0 1
///   | sum 0 0 2
let threadsSource =
    $"""32 512 allocator room
%d{each} 1 allocator naming
16 2 allocator peering
%d{3 * each} 1 allocator listing
{constants}
own boss                     \ a node's foreman; a foreman's observer
own index                    \ a node's: its place among its core's nodes
own number                   \ a node's: its number in the whole network
own share                    \ which core's nodes these are
own book                     \ the block of this core's nodes' names
own peers                    \ the block of every core's foreman's name
own seed                     \ a node's: its random generator
own state                    \ a node's: 0 susceptible, 1 infected, 2 resistant
own turned                   \ a node's: the tick it last took a turn in
own sent                     \ draws that reached someone, this turn or this tick
own tick                     \ the tick being played
own base                     \ a foreman's: the number of its first node
own roll                     \ a foreman's three lists: infected, to be, reached early
own count                    \ how many of its nodes are infected
own next-count               \ how many will be
own early-count              \ how many were reached before their tick
own turns                    \ answers still awaited
own taken                    \ reachings of this tick that were told
own taken-early              \ reachings of the next tick that were told
own what                     \ the observer's: scratch
own value                    \ the observer's: scratch
own all-sent                 \ the observer's: every foreman's sent
own all-infected             \ the observer's: every foreman's infected
own history                  \ the observer's: the counts, folded

: random ( n -- r ) seed own@ stride + dup seed own!  scramble swap scale ;

: checked ( -- state )
  100 random recover-chance < if
    100 random resist-chance < if 2 else 0 then
  else 1 then ;

\ ---- a node ----

: tell ( at -- )
  dup owners@ dup share own@ = if
    drop links@ book own@ swap block@ >r
    with tick own@ 1 r> send
  else
    peers own@ swap block@ >r links@ >r
    with r> tick own@ 0 2 r> send
  then
  sent own@ 1+ sent own! ;

: turn ( now -- )
  tick own!  0 sent own!
  number own@ dup 1+ starts@ swap starts@
  begin 2dup > while
    1000 random spread-chance < if dup tell then
    1+
  repeat 2drop
  checked state own!
  tick own@ turned own!
  with index own@ sent own@ state own@ 1 = 1 boss own@ send ;

: reached ( now -- )
  dup turned own@ = 0=  state own@ 0= and
  dup if 1 state own! then
  >r >r with index own@ r> r> 0 boss own@ send ;

: node ( foreman local base share book peers -- )
  room own-block
  peers own!  book own!  share own!
  over + number own!
  index own!  boss own!
  number own@ 2* setup@ state own!
  number own@ 2* 1+ setup@ seed own!
  0 turned own!
  with index own@ self 0 3 boss own@ send
  begin
    receive ( now kind )
    dup 0= if drop turn else
    dup 1 = if drop reached else
    2drop with number own@ 1+ state own@ 0 8 boss own@ send
    then then
  again ;

\ ---- a foreman ----

: list-next ( local -- ) roll own@ each next-count own@ + block!  next-count own@ 1+ next-count own! ;

: told ( local now caught -- )
  swap tick own@ = if
    taken own@ 1+ taken own!
    if list-next else drop then
  else
    taken-early own@ 1+ taken-early own!
    if roll own@ each2 early-count own@ + block!  early-count own@ 1+ early-count own! else drop then
  then ;

: turn-over ( local sent infected -- )
  >r sent own@ + sent own!
  r> if list-next else drop then
  turns own@ 1- dup turns own!
  0= if with count own@ sent own@ 0 0 boss own@ send then ;

: pass-on ( local now -- ) swap book own@ swap block@ >r  with dup 1 r> send drop ;

: take-tick ( now -- )
  tick own!
  0 begin dup next-count own@ < while
    dup >r  roll own@ r@ each + block@  roll own@ r> block!
    1+
  repeat drop
  next-count own@ count own!
  0 begin dup early-count own@ < while
    dup >r  roll own@ r@ each2 + block@  roll own@ r> each + block!
    1+
  repeat drop
  early-count own@ next-count own!  0 early-count own!
  taken-early own@ taken own!  0 taken-early own!
  0 sent own!
  count own@ turns own!
  0 begin dup count own@ < while
    roll own@ over block@  book own@ swap block@ >r
    with tick own@ 0 r> send
    1+
  repeat drop
  count own@ 0= if with 0 0 0 0 boss own@ send then ;

: finish ( -- )
  0 sent own!  each turns own!
  0 begin  book own@ over block@ >r  with 0 2 r> send  1+ dup each = until drop ;

: state-in ( number state -- )
  dup 1 = if drop else 2 = if 2* else drop 0 then then
  sent own@ + sent own!
  turns own@ 1- dup turns own!
  0= if with sent own@ 0 0 2 boss own@ send then ;

: serve ( x a b kind -- )
  dup 0= if drop told else
  dup 1 = if drop turn-over else
  dup 2 = if 2drop pass-on else
  dup 4 = if 2drop drop take-tick else
  dup 5 = if 2drop 2drop with taken own@ 0 0 1 boss own@ send else
  dup 6 = if 2drop 2drop finish else
  dup 7 = if 2drop swap peers own@ swap block! else
  2drop state-in
  then then then then then then then ;

: foreman ( boss share base -- )
  room own-block
  base own!  share own!  boss own!
  naming allocate book own!  peering allocate peers own!  listing allocate roll own!
  0 next-count own!  0 early-count own!  0 count own!
  0 begin
    with self over base own@ share own@ book own@ peers own@ this-core spawn node
    receive ( index name zero kind ) 2drop
    book own@ rot block!
    dup base own@ + 2* setup@ 1 = if dup list-next then
    1+ dup each =
  until drop
  0 tick own!  0 taken own!  0 taken-early own!  0 turns own!
  with share own@ self 0 3 boss own@ send
  begin
    receive ( x a b kind )
    serve
  again ;

\ ---- the observer ----

: tell-all ( kind a -- )
  value own!  what own!
  0 begin
    peers own@ over block@ >r
    with value own@ 0 0 what own@ r> send
    1+ dup cores =
  until drop ;

: gather ( -- )
  0 all-infected own!  0 all-sent own!
  cores begin >r
    receive ( count sent zero kind ) 2drop
    all-sent own@ + all-sent own!
    all-infected own@ + all-infected own!
  r> 1- dup 0= until drop ;

: all-taken ( -- flag )
  5 0 tell-all
  0 cores begin >r
    receive ( taken a b kind ) 2drop drop +
  r> 1- dup 0= until drop
  all-sent own@ = ;

: play ( -- )
  ticks-wanted begin >r
    tick own@ 1+ tick own!
    4 tick own@ tell-all
    gather
    1 all-infected own@ said out
    history own@ dup 2* 2* 2* 2* 2* swap - all-infected own@ + history own!
    begin all-taken until
  r> 1- dup 0= until drop ;

: main ( -- )
  room own-block
  peering allocate peers own!
  0 tick own!  0 history own!
  0 share own!  0 base own!
  begin
    with self share own@ base own@ workers spawn foreman
    share own@ 1+ share own!  base own@ each + base own!
    share own@ cores =
  until
  cores begin >r
    receive ( share name zero kind ) 2drop
    swap peers own@ swap block!
  r> 1- dup 0= until drop
  0 begin
    0 begin
      over peers own@ swap block@ >r
      with dup peers own@ over block@ 0 7 r> send
      1+ dup cores =
    until drop
    1+ dup cores =
  until drop
  play
  6 0 tell-all
  0 cores begin >r
    receive ( sum a b kind ) 2drop drop +
  r> 1- dup 0= until drop
  history own@ xor 0 swap said out ;
"""

/// The program, and the threads a core's table holds for it: a worker and
/// the observer, or a core's nodes with room for two foremen landing on
/// one core.
let source, threadsEach =
    match form with
    | "table" -> tableSource, 4
    | "threads" -> threadsSource, 512
    | other -> failwith $"no form called '{other}'"

let build = { gameBuild 4 (threadsEach - 1) with nodeBits = 5; reports = 8; mailPool = 2048 }

type TopIo =
    { start: Expr
      valid: Expr
      what: Expr
      value: Expr
      fault: Expr
      undelivered: Expr }

let program = compile kind.kind source

let top =
    defModule
        "VirusCores"
        (fun p ->
            { start = p.inPort "start" 1
              valid = p.outPort "said_valid" 1
              what = p.outPort "said_what" 32
              value = p.outPort "said_value" 32
              fault = p.outPort "fault" 1
              undelivered = p.outPort "undelivered" 1 })
        (fun (io: TopIo) ->
            let cluster = Cluster.cluster build kind program cores (fun ports -> ports.said) [] io.start (lit 0UL 32)

            let rom (name: string) (words: int) (fill: uint64[] -> unit) (at: int) =
                blockReadWindow $"{name}_%d{at}" (blockRom $"{name}_words_%d{at}" 32 (romWords words fill))

            for at, core in List.indexed cluster.cores do
                cluster.workers ==> core.ports.workers
                serveReadWindow core.ports.starts (rom "starts" (nodes + 1) (fun values -> starts |> Array.iteri (fun i v -> values[i] <- uint64 v)) at)

                serveReadWindow
                    core.ports.links
                    (rom "links" linkEnds (fun values -> network.neighbours |> Seq.concat |> Seq.iteri (fun i node -> values[i] <- uint64 (node % each))) at)

                serveReadWindow
                    core.ports.owners
                    (rom "owners" linkEnds (fun values -> network.neighbours |> Seq.concat |> Seq.iteri (fun i node -> values[i] <- uint64 (node / each))) at)

                serveReadWindow
                    core.ports.setup
                    (rom
                        "setup"
                        (2 * nodes)
                        (fun values ->
                            for node in 0 .. nodes - 1 do
                                values[2 * node] <- uint64 network.firstState[node]
                                values[2 * node + 1] <- uint64 network.firstGenerator[node])
                        at)

                serveSocket core.ports.scramble (scrambleUnit $"core%d{at}_")
                serveSocket core.ports.scale (scaleUnit $"core%d{at}_")

            let said = cluster.answers.Head
            let cells = said.layout.pack said.payload
            said.valid ==> io.valid
            cells[0] ==> io.what
            cells[1] ==> io.value
            cluster.fault ==> io.fault
            cluster.undelivered ==> io.undelivered)

let clock = System.Diagnostics.Stopwatch.StartNew()
let sim = Sim(top.def, checkAsserts = true)
sim.Reset()
eprintfn $"the design is built for the simulator in %.0f{clock.Elapsed.TotalSeconds} s"
sim.Poke("start", 1UL)
sim.Tick()
sim.Poke("start", 0UL)

let limit = 40_000 * ticks + 2_000_000
let saidAt = ResizeArray<int * int>()
let mutable cycle = 0
let mutable answer = None

while answer.IsNone && cycle < limit do
    sim.Tick()
    cycle <- cycle + 1

    if sim.Peek "said_valid" = 1UL then
        if sim.Peek "said_what" = 1UL then
            saidAt.Add(cycle, int (sim.Peek "said_value"))
        else
            answer <- Some(uint32 (sim.Peek "said_value"))

    if cycle % 100_000 = 0 then eprintfn $"%d{cycle} cycles, %d{saidAt.Count} ticks, %.0f{clock.Elapsed.TotalSeconds} s"

let counts = [ for _, count in saidAt -> count ]

let wrong =
    (if sim.Peek "fault" = 1UL then Some "the fault is up" else None)
    |> Option.orElse (if sim.Peek "undelivered" = 1UL then Some "a message was not delivered" else None)
    |> Option.orElse (if sim.ViolationCount > 0 then Some "one of the design's own claims failed" else None)
    |> Option.orElse (if counts <> played.counts then Some $"the counts went %A{counts}; the model has %A{played.counts}" else None)
    |> Option.orElse (
        match answer with
        | Some value when value = played.answer -> None
        | got -> Some $"the answer was %A{got}; the model's is %d{played.answer}"
    )

let verdict = wrong |> Option.defaultValue "as the model"
printfn $"{form} {split} %d{cores} cores, %d{nodes} nodes: %d{cycle} cycles; {verdict}"

for (from, count), (until, _) in List.pairwise (List.ofSeq saidAt) do
    printfn $"tick {form}-{split} %d{count} %d{until - from}"
