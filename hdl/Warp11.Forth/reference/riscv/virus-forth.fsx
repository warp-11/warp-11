// Virus on a Network (virus.fsx) on one Forth core, two ways, each held
// to the model tick by tick: one thread that sweeps a table of the nodes'
// records, one thread with the table and a list of who is infected, and a
// thread a node with messages only where something happens
// (the observer tells only the infected to take a turn; an infected node
// sends EXPOSE along the links its draws say to; a tick is over when
// every turn and every EXPOSE has been answered). The core is the
// Minority Game's one-core build, in the simulator beside its twin; the
// windows and the random draw's two units answer in the cycle they are
// asked. Prints the cycles each took and, a line a tick, how many were
// infected and the cycles of that tick. Build Warp11.Forth first.
//   dotnet fsi virus-forth.fsx <nodes> <ticks> [table | list | threads]
#load "virus.fsx"
open Warp11
open Warp11.Forth
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer
open Warp11.Forth.LayerBench
open Warp11.Forth.Minority
open Virus

let nodes = int fsi.CommandLineArgs[1]
let ticks = int fsi.CommandLineArgs[2]
let only = if fsi.CommandLineArgs.Length > 3 then fsi.CommandLineArgs[3] else ""
let network = networkOf nodes
let played = play network ticks
let starts = startsOf network

type VirusPorts =
    { starts: ForthWindow
      links: ForthWindow
      setup: ForthWindow
      scramble: SocketPorts<Expr list, Expr list>
      scale: SocketPorts<Expr list, Expr list>
      said: StreamOutputPorts<Expr list>
      final: StreamOutputPorts<Expr list> }

let depths = { data = 47; returns = 15; mailbox = 4 * nodes + 16; message = 8; outgoing = 128; incoming = 2 }

let kind : ForthKind<VirusPorts> =
    forthKind "VirusOnANetwork" 32 depths (fun k ->
        { starts = k.window "starts" (nodes + 1) cell ReadOnly
          links = k.window "links" starts[nodes] cell ReadOnly
          setup = k.window "setup" (2 * nodes) cell ReadOnly
          scramble = k.socket "scramble" [ "word", cell ] ("scrambled", cell)
          scale = k.socket "scale" [ "word", cell; "below", cell ] ("draw", cell)
          said = k.streamOut "said" [ "infected", cell ]
          final = k.streamOut "final" [ "node", cell; "state", cell ] })

let constants =
    $"""
$%x{stride} constant stride
%d{nodes} constant nodes
%d{ticks} constant ticks-wanted
%d{spreadPerMille} constant spread-chance
%d{recoverPercent} constant recover-chance
%d{resistPercent} constant resist-chance
"""

/// One thread and a table: a record a node in one block, every infected
/// node's turn and then everyone's new state.
let tableSource =
    $"""16 2 allocator room
%d{4 * nodes} 1 allocator table
4 constant record-cells
{constants}
own first                    \ the first node's record
own end                      \ where the records end

record member
field seed                   \ its random generator
field state                  \ 0 susceptible, 1 infected, 2 resistant
field next                   \ what it will be when the tick is settled
field exposed                \ a neighbour's draw reached it this tick

: random ( n -- r ) seed field@ stride + dup seed field!  scramble swap scale ;

: checked ( -- state )
  100 random recover-chance < if
    100 random resist-chance < if 2 else 0 then
  else 1 then ;

: spread-all ( i -- i )
  dup 1+ starts@ over starts@
  begin 2dup > while
    1000 random spread-chance < if
      dup links@ 2* 2* exposed + >r  1 first own@ r> block!
    then
    1+
  repeat 2drop ;

: turn-of ( i -- i )
  state field@ dup next field!
  1 = if spread-all checked next field! then ;

: sweep ( -- )
  first own@ 0 begin
    over use  turn-of
    swap record-cells + swap 1+ dup nodes =
  until 2drop ;

: settle ( -- infected )
  state field@ 0= exposed field@ and if 1 else next field@ then
  dup state field!  0 exposed field!
  1 = 1 and ;

: settle-all ( -- infected )
  0 first own@ begin
    dup use  settle rot + swap
    record-cells + dup end own@ =
  until drop ;

: fill ( -- infected )
  0 first own@ 0 begin
    over use
    dup 2* setup@ dup state field!  1 = 1 and
    over 2* 1+ setup@ seed field!
    0 exposed field!
    >r rot r> + -rot
    swap record-cells + swap 1+ dup nodes =
  until 2drop ;

: tell-states ( -- )
  first own@ 0 begin
    over use  dup state field@ final out
    swap record-cells + swap 1+ dup nodes =
  until 2drop ;

: main ( -- )
  room own-block
  table allocate dup first own!  %d{4 * nodes} + end own!
  fill
  ticks-wanted begin >r
    said out
    sweep settle-all
  r> 1- dup 0= until 2drop
  tell-states ;
"""

/// One thread, the table, and a list of who is infected: a tick touches
/// the infected and whoever their draws reach.
let listSource =
    $"""16 2 allocator room
%d{4 * nodes} 1 allocator table
%d{3 * nodes} 1 allocator listing
4 constant record-cells
{constants}
own first                    \ the first node's record
own roll                     \ three lists: the infected, who stays or becomes so, who was reached
own count                    \ how many are infected
own stays                    \ how many will be
own reaches                  \ how many were reached this tick

record member
field seed                   \ its random generator
field state                  \ 0 susceptible, 1 infected, 2 resistant
field next                   \ what an infected node will be when the tick is settled
field exposed                \ a neighbour's draw reached it this tick

: random ( n -- r ) seed field@ stride + dup seed field!  scramble swap scale ;

: checked ( -- state )
  100 random recover-chance < if
    100 random resist-chance < if 2 else 0 then
  else 1 then ;

: reach ( neighbour -- )
  dup 2* 2* >r
  first own@ r@ state + block@ 0=
  first own@ r@ exposed + block@ 0= and
  if
    1 first own@ r> exposed + block!
    roll own@ nodes 2* reaches own@ + block!
    reaches own@ 1+ reaches own!
  else r> 2drop then ;

: spread-all ( i -- )
  dup 1+ starts@ swap starts@
  begin 2dup > while
    1000 random spread-chance < if dup links@ reach then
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

: keep ( i -- ) roll own@ nodes stays own@ + block!  stays own@ 1+ stays own! ;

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
    roll own@ over nodes 2* + block@
    dup 2* 2* first own@ + use
    1 state field!  0 exposed field!
    keep
    1+
  repeat drop
  0 reaches own! ;

: adopt ( -- )
  0 begin dup stays own@ < while
    dup >r  roll own@ r@ nodes + block@  roll own@ r> block!
    1+
  repeat drop
  stays own@ count own! ;

: fill ( -- )
  0 count own!
  first own@ 0 begin
    over use
    dup 2* setup@ dup state field!
    1 = if dup roll own@ count own@ block!  count own@ 1+ count own! then
    dup 2* 1+ setup@ seed field!
    0 exposed field!
    swap record-cells + swap 1+ dup nodes =
  until 2drop ;

: tell-states ( -- )
  first own@ 0 begin
    over use  dup state field@ final out
    swap record-cells + swap 1+ dup nodes =
  until 2drop ;

: main ( -- )
  room own-block
  table allocate first own!  listing allocate roll own!
  0 reaches own!
  fill
  ticks-wanted begin >r
    count own@ said out
    turns settle adopt
  r> 1- dup 0= until drop
  tell-states ;
"""

/// A thread a node, and the observer, which is main.
let threadsSource =
    $"""16 %d{1 <<< bitsToHold (nodes + 1)} allocator room
%d{nodes} 1 allocator naming
%d{2 * nodes} 1 allocator listing
{constants}
own boss                     \ a node's: who runs the model
own index                    \ a node's: which node it is
own seed                     \ a node's: its random generator
own state                    \ a node's: 0 susceptible, 1 infected, 2 resistant
own turned                   \ a node's: the tick it last took a turn in
own sent                     \ a node's: the EXPOSEs it sent this turn
own book                     \ everyone's: the block of the nodes' names
own roll                     \ the observer's: who is infected, then who will be
own tick                     \ the observer's: the tick being played
own count                    \ the observer's: how many are infected
own next-count               \ the observer's: how many will be
own turns                    \ the observer's: turns not yet answered
own exposures                \ the observer's: EXPOSEs not yet answered

: random ( n -- r ) seed own@ stride + dup seed own!  scramble swap scale ;

: checked ( -- state )
  100 random recover-chance < if
    100 random resist-chance < if 2 else 0 then
  else 1 then ;

: expose ( tick at -- tick ) links@ book own@ swap block@ >r  with 1 over r> send ;

: spread-all ( tick -- tick )
  0 sent own!
  index own@ 1+ starts@ index own@ starts@
  begin 2dup > while
    1000 random spread-chance < if
      rot over expose -rot
      sent own@ 1+ sent own!
    then
    1+
  repeat 2drop ;

: turn ( tick -- )
  spread-all
  checked state own!
  turned own!
  with 1 index own@ sent own@ state own@ 1 = boss own@ send ;

: exposed ( tick -- )
  turned own@ = 0=  state own@ 0= and
  dup if 1 state own! then
  >r with 0 index own@ -1 r> boss own@ send ;

: node ( boss index book -- )
  room own-block
  book own!  index own!  boss own!
  index own@ 2* setup@ state own!
  index own@ 2* 1+ setup@ seed own!
  0 turned own!
  with 3 index own@ self 0 boss own@ send
  begin
    receive ( kind tick )
    over 0= if nip turn else
      over 1 = if nip exposed else
        2drop with 2 index own@ state own@ 0 boss own@ send
      then
    then
  again ;

: enlist ( i -- )
  with self over book own@ this-core spawn node
  receive ( kind index name zero ) drop
  book own@ rot block!
  drop
  dup 2* setup@ 1 = if roll own@ count own@ block!  count own@ 1+ count own! else drop then ;

: enlist-all ( -- ) 0 begin dup enlist 1+ dup nodes = until drop ;

: tell-turns ( -- )
  0 begin dup count own@ < while
    roll own@ over block@  book own@ swap block@ >r
    with 0 tick own@ r> send
    1+
  repeat drop ;

: note ( index flag -- )
  if roll own@ nodes next-count own@ + block!  next-count own@ 1+ next-count own! else drop then ;

: gather ( -- )
  count own@ turns own!  0 exposures own!
  begin turns own@ exposures own@ or while
    receive ( kind index a b )
    >r exposures own@ + exposures own!
    r> note
    turns own@ swap - turns own!
  repeat ;

: adopt ( -- )
  0 begin dup next-count own@ < while
    dup >r  roll own@ r@ nodes + block@  roll own@ r> block!
    1+
  repeat drop
  next-count own@ count own!  0 next-count own! ;

: play ( -- )
  ticks-wanted begin >r
    tick own@ 1+ tick own!
    count own@ said out
    tell-turns gather adopt
  r> 1- dup 0= until drop ;

: collect ( -- )
  0 begin  book own@ over block@ >r  with 2 0 r> send  1+ dup nodes = until drop
  nodes begin >r
    receive ( kind index state zero ) drop final out drop
  r> 1- dup 0= until drop ;

: main ( -- )
  room own-block
  naming allocate book own!  listing allocate roll own!
  0 tick own!  0 count own!  0 next-count own!
  enlist-all play collect ;
"""

let runOf (name: string) (source: string) =
    let program = compile kind.kind source
    let outside = Outside(kind.kind, [], served)
    starts |> Array.iteri (fun at value -> (outside.Memory "starts")[at] <- uint64 value)
    network.neighbours |> Seq.concat |> Seq.iteri (fun at node -> (outside.Memory "links")[at] <- uint64 node)

    for node in 0 .. nodes - 1 do
        (outside.Memory "setup")[2 * node] <- uint64 network.firstState[node]
        (outside.Memory "setup")[2 * node + 1] <- uint64 network.firstGenerator[node]

    let saidAt = ResizeArray<int>()
    let cycle = ref 0

    let finished () =
        cycle.Value <- cycle.Value + 1
        if (outside.Delivered "said").Length > saidAt.Count then saidAt.Add cycle.Value
        (outside.Delivered "final").Length >= nodes

    let run = runLayer (gameBuild 4 nodes) kind program [ 0 ] outside Prompt (ticks * 60_000 + 400_000) finished
    let said = [ for beat in outside.Delivered "said" -> int beat[0] ]
    let states = Array.create nodes -1

    for beat in outside.Delivered "final" do
        states[int beat[0]] <- int beat[1]

    let wrong =
        run.divergence
        |> Option.orElse (if run.faulted then Some "the fault is up" else None)
        |> Option.orElse (if run.undelivered then Some "a message was not delivered" else None)
        |> Option.orElse (if said <> played.counts then Some $"the counts went %A{said}; the model has %A{played.counts}" else None)
        |> Option.orElse (if states <> played.states then Some "the nodes did not end as the model's" else None)

    let verdict = wrong |> Option.defaultValue "as the model"
    printfn $"{name}: %d{run.cycles} cycles, %d{run.completed} instructions, %d{run.putAway} threads put away; {verdict}"

    for (count, from), until in List.pairwise (List.zip said (List.ofSeq saidAt)) |> List.map (fun ((c, a), (_, b)) -> (c, a), b) do
        printfn $"tick {name} %d{count} %d{until - from}"

if only = "" || only = "table" then runOf "table" tableSource
if only = "" || only = "list" then runOf "list" listSource
if only = "" || only = "threads" then runOf "threads" threadsSource
