# Warp 11 Forth — Forth cores for Warp 11

Small Forth cores in the fabric, each fed by a layer that holds its
threads; the compiler that turns Forth text into a program on the host;
and a software twin every thread is checked against at every instruction
it completes. A trial: the plan and its increments are in `notes/FORTH.md`,
the design and every decision in `notes/FORTH_ARCHITECTURE.md`, the
instruction set in `notes/FORTH_INSTRUCTIONS.md`.

```sh
export PATH="$HOME/.dotnet:$PATH"
cd hdl
dotnet run --project Warp11.Forth                           # the living checks
dotnet run --project Warp11.Forth -- emit out/              # every check program's core, one file each
dotnet run --project Warp11.Forth -- emit-layer out/ 64     # the top the figures in notes/FORTH.md are measured on
dotnet run --project Warp11.Forth -- emit-parent out/ 64    # a core in a parent that serves all it reaches
```

## What is here

| file | what |
|---|---|
| `Instructions.fs` | the canonical instruction set: the five kinds, the operation table, the 16-bit encoding |
| `Ports.fs` | `ForthPort` and the list form of a kind — what a core can reach, by name — and the numbered external operations that becomes |
| `Twin.fs` | one thread as a plain function, written from the description and never from the hardware |
| `Compiler.fs` | Forth text to a `ForthProgram`: control flow, the library words, stack depths derived, stack-effect comments held to their counts |
| `Bench.fs` | what stands on a core's ports while the twin alone runs a program |
| `Layer.fs` | the hardware: `forthKind`, `ForthBuild`, `forthCore`, `serveWindow` |
| `LayerBench.fs` | what stands on a core's ports in the Sim, and the twin beside every completed instruction |
| `Programs.fs`, `Cases.fs` | the check programs — gcd, a running sum of squares, every operation — with their inputs and what must come out |
| `LayerChecks.fs`, `Main.fs` | the checks |
| `Minority.fs` | the Minority Game, the first model on threads: the game in plain F#; a trader in Forth that keeps its state in cells of its own; an observer in Forth that spawns the traders, runs each round and gathers what they choose; traders on the twin held to the game; and the whole game on one core with fewer slots than traders, every round and every score the game's |
| `OnCores.fs` | what a model on several cores shares with any other: the cores on a grid, their debug ports on a second, the first core's variables where the host reaches them |
| `MinorityCores.fs` | the Minority Game on several cores: a thread a trader, a unit for the turns, or an actor a core for its traders |
| `Ants.fs`, `AntsCores.fs` | ants that carry food and lay a scent: the model in plain F#, and in Forth with an actor a tile of the world |

## A core

A thread — its program counter, the top of its stack, its two stacks —
lives in a slot of the layer's memories. The core keeps nothing: it runs
one instruction for whichever thread the layer hands it, a turn of three
registered steps fed from a ring of runnable slot numbers. A thread that
reaches outside the core — a socket, a window, a stream — leaves the ring
until the answer is in its answer slot.

```fsharp
type SquaresPorts =
    { sample: StreamInputPorts<Expr list>
      multiply: SocketPorts<Expr * Expr, Expr>
      data: ForthWindow
      sum: StreamOutputPorts<Expr list> }

let squares =
    forthKind "Squares" 32 { data = 15; returns = 15 } (fun k ->
        { sample = k.streamIn "sample" [ "value", signedInt 12 ]
          multiply = k.socketFor "multiply" (Fu.multiplierWrapping (signedInt 32))
          data = k.window "data" 4 (unsignedInt 32) ReadWrite
          sum = k.streamOut "sum" [ "total", unsignedInt 32; "count", unsignedInt 16 ] })

let program =
    compile squares.kind """
variable total
variable count

: square ( n -- n ) dup * ;

: main
  0 total !  0 count !
  begin
    sample in square total @ + dup total !
    count @ 1+ dup count !
    sum out
  again ;
"""

// in a parent's body
let core = forthCore (ForthBuild.allBlock 64) squares program |> instanceNamed "squares"

samples |> streamToInputPorts core.ports.sample
streamOfOutputPorts core.ports.sum |> streamSink sums
serveSocket core.ports.multiply (Fu.inPlace (Fu.multiplierWrapping (signedInt 32)))

let variables = distributedMem "variables" 2 32
serveWindow core.ports.data (lutReadWindow variables) (memWriteWindow variables)

// its messages: with other nodes on a grid of routers, two columns wide, one node a router
let network = messageGrid "grid" 2 1 [ core.messages; other.messages ]

core.fault ==> fault                  // a thread overran a stack and was stopped
core.undelivered ==> undelivered      // a message was for a thread that is not there
```

**The kind** states its cell, how deep each stack may get, how many cells
of messages may wait for one thread, how long a message may be and how
many beats may wait to leave, and its ports as a record. The compiler refuses a program it can prove goes deeper; a
thread that overruns anyway is stopped and `fault` goes up.

**The build** is the application's: `ForthBuild.allBlock 64` is 64 slots
with every memory in block RAM, and any one can be changed
(`{ ForthBuild.allBlock 64 with ring = InLutMemory }`). A program cannot
tell. A board that lacks a storage refuses the build by name. The build
also states how a thread's name divides a cell (`nodeBits`,
`generationBits`); the core's node number is not stated, since whatever
connects the nodes tells it.

**The parent serves what the core reaches**, with the library's own
pieces: a unit in place or shared, a window over any memory, streams.

**In a program**, `sample in` pushes a beat's fields in the order they were
declared and `sum out` pops them; a socket is a word (`*` is the socket
called `multiply`); a window called `patches` is `patches@` and
`patches!`; `variable`s live in the window called `data`, which plain `@`
and `!` reach.

**Threads and messages.** A thread starts when a message reaches the
core's thread creator: its first cell is a word's address, and the cells
after it are the new thread's stack. From Forth that is
`with 1 2 this-core spawn walker`; from outside, the same message
arriving on the core's `messages` (a beat is a cell and a last mark, the
first cell the destination), which is how the first thread starts. A thread ends when its word returns, or at
`end-thread`, and its slot is free.

```forth
: child ( parent n -- )  swap >r  with dup dup 2* r> send  drop ;

: main
  with self 7 this-core spawn child
  receive ( n twice )  echo out ;
```

`self` is the running thread's name, one cell a program passes round and
never takes apart. `with 10 20 friend send` sends one message of two
cells; `receive` takes one whole message and leaves its cells as the
sender wrote them. The comment after `receive` is optional, and tells
the compiler how many cells to count on. A message is one instruction
whatever its length: the thread waits off the core while a sender beside
it reads the cells from its stack. One to a thread that has ended is
dropped, and `undelivered` goes up and stays up.

**A run of a block.** In a build with `runs`, a message's cells may come
straight from the block the thread has in use, and go straight into one:

```forth
with 7  edge 1 18  friend send-run    \ 7, then 18 cells from `edge` on, a step of 1
receive-head ( what )                 \ the message's first cell; the rest waits
edge 1 receive-run drop               \ the rest into the block, from `edge` on
```

`send-run` takes up to seven cells of the stack, then the run's place,
step and count, then the destination. `receive-run` leaves how many
cells there were. A run that is not inside its block stops the thread.
The Ants model sends a tile's edge and an ant this way.

**Several cores.** A core's `messages` is a `MessagePorts` of the
library's (`Warp11/Messages.fs`), and `messageGrid` connects any number of
them, with anything else that has one. A kind declares where its threads
send, and the parent wires an address to each:

```fsharp
// the kind
workers = k.destination "workers"

// the parent
other.address ==> core.ports.workers
```

In a program `with 1 2 workers spawn walker` then starts the thread on
whichever core the parent wired. Every core of a kind is the same module,
whatever its place and whatever it is wired to.

The compiler refuses, naming the line: a stack comment whose counts are not
the body's, an `if` whose sides leave different depths, a loop that does not
leave the stack as it found it, a bare `?dup`, a port the kind does not
declare, recursion.

**Reports.** A build with `reports = 8` (how many may wait) gives the
core a `reports` input, and the core sends whatever is wired there a
message of three cells when a thread starts (1), ends (2) or faults (3),
and when a message is undelivered (4): the code, the thread's name, and
for a fault where it was. A start and an end are never lost; the other
two are sent when there is room.

**The placing unit** (`Placer.fs`) is a node that is sent the message
that starts a thread and passes it to whichever of its cores has the
fewest threads, counted from their reports:

```fsharp
let placing = Placer.placer 16 nodeBits 3 slots |> instanceNamed "placing"

for core, wired in List.zip cores placing.cores do
    core.address ==> wired                    // the cores it places on
    placing.address ==> core.ports.workers    // where their threads spawn
    core.reports |> Option.iter (fun reports -> placing.reports ==> reports)
```

**Hardware on the network.** Anything with a `MessagePorts` is a node.
`multiplyNode` in `LayerChecks.fs` is the example: it is sent a name and
two numbers and answers the name with their product, so a thread uses it
with `with self 6 7 multiplier send  receive`.

**The debug port and the REPL.** A build with `debug = true` and a
stated `codeWords` gives the core a second `MessagePorts`, `debug`, and a
code memory that can be written. Commands are messages: write an
instruction, start a thread at an address, resume a stopped thread at an
address, read a stopped thread. A thread that runs `break` stops, and the
core says so to whoever sent the last command. `messageBridge`
(`Warp11/Messages.fs`) is the host's end as registers, and `Repl.fs` the
host's program: it compiles each line, appends it to the core's code and
runs it on one thread whose stack is kept from line to line.

```sh
dotnet run --project Warp11.Forth -- repl     # a core in the simulator
> 2 3 +
  ok  5
> : twice dup + ;
  ok  5
> twice
  ok  10
```

A line that begins with `/` is for the debugger. It is never compiled and
costs the core nothing:

```
> /break inner            break at inner
> /start outer            thread 1
> /wait                   thread 1 stopped at inner
> /read 1                 thread 1 at inner, waiting
                            data stack: 4
                            return stack: 9
> /continue
```

| command | what it does |
|---|---|
| `/start word` | start a thread on a word; prints its slot |
| `/stop n`, `/resume n` | stop or let go the thread in slot `n` |
| `/step n`, `/step n 10` | run one instruction, or ten, then print the thread |
| `/read n` | where the thread is and both its stacks |
| `/break word`, `/break word 4` | break at a word's first instruction, or four in |
| `/clear word`, `/clear word 4` | take that break away |
| `/threads` | the threads the core holds, each with where it is |
| `/wait` | wait up to five seconds for a thread to reach a break |
| `/continue`, `/continue n` | let the thread that last stopped at a break go on, or thread `n` |
| `/freeze on`, `/freeze off`, `/release` | whether a break stops the whole core, and letting a frozen core go |

In the simulator the design only moves while the host talks to it, so a
break is reported at `/wait` or after the next command. A typed line
whose thread reaches a break says where; `/continue` lets it finish. A
start says nothing back, so a thread is started at a break of the
session's own and reports its slot from there. A parent wires every
core's `breaking` to every core's `freeze`. The commands are methods of
`Repl.Session`, and `Repl.Console` is the typed form.

**Several cores.** The debug ports go on a network of their own, built
with the same `messageGrid`, with the host's bridge as one node. One
`Repl.DebugLink` is shared, with a `Repl.Session` for each core, and the
console has a current core: `/core 1` switches. Typed lines, definitions
and commands go to the current core, so a definition is laid in that
core's code only. A break names its core (`core 1 thread 2 stopped at
walker+4`), and `/continue` continues that thread wherever the prompt is.
`/freeze on`, `/freeze off` and `/release` are for every core.
`LayerChecks.replGridInParent` is the worked parent.

**On a board.** `OnBoard.replDesign` is the same core behind
`messageBridgeOver`, its controls the board's values and pulses, so the
register map and the seam come from the build and the host reaches them
the way the board says. `OnBoard.replBoards` names the boards it is built
for and states each one's sizes: the iCEBreaker at 12 MHz with 16 threads,
the KV260 at 100 MHz with 64.

```sh
dotnet run --project Warp11.Forth -- board icebreaker out/   # the build directory
PROG=1 out/build.sh                                          # build and load
dotnet run --project Warp11.Forth -- repl icebreaker /dev/ttyUSB1
> 1 2 +
  ok  3
```

A board whose registers only its own operating system reaches, the KV260,
runs `warp11_forward` (`runtime/host`), which answers the UART boards'
register protocol on a network port; the prompt is given the board's
address in place of a serial port:

```sh
dotnet run --project Warp11.Forth -- board kv260 out/ && out/build.sh
# install and load the app as build.sh says, then on the board:
#   warp11_forward --board forth_repl_axi_layout.rs
dotnet run --project Warp11.Forth -- repl kv260 192.168.1.20
```

On the KV260: 1,502 LUTs for the whole block design, 172 MHz reached
against the 100 asked.

On the iCEBreaker: 2,542 of 5,280 cells, 18 of 30 block RAMs, 18.1 MHz
against 12. At 24 MHz it misses (19.8 MHz); the long path is a message
arriving, from the inbox through the acceptor to the mailbox, in one cycle.
A session assumes a core fresh from reset (`iceprog -t` resets this board). A line takes about two
seconds, nearly all of it the USB serial adapter's 16 ms a register
access. On a board a break arrives by itself and is printed after the
next command; `/wait` is only for one that has not happened yet.

**A word may call itself.** It needs its stack comment, which is what the
compiler takes the call to consume and leave. How deep it goes is the
program's affair: the compiler no longer derives the stacks' depths for
such a program, and a thread that outgrows the stacks its core was built
with is stopped by the core's fault, as any overrun is.

**A core's first thread is started by its parent**, as any thread is: a
message to the core's `address` whose one cell is where the thread begins,
0 for `main`. A parent that sends none runs nothing. `Benchmarks.inParent`
is the smallest parent that does it; `BENCHMARKS.md` is the log of what
the benchmarks there measured.

**An actor is a thread that keeps cells of its own.** A program declares
them outside any definition, and every thread it makes has them, under
its data stack where nothing the thread pushes or drops reaches:

```forth
own score                 \ one cell
5 own scores              \ a run of five

: turn ( history minority -- )
  score own@ 1+ score own!
  0 scores 2 + own!       \ the third of the run: the place is worked out
  with score own@ tally send ;

: trader ( score -- )
  score own!
  begin receive ( history minority ) turn again ;
```

`score own@` and `score own!` are one instruction each, which carries the
cell's place. A name alone pushes the place, and then `own@` and `own!`
take it from the stack, for a run. The cells start as whatever the
thread's slot last held, so a thread sets its own, from what it was
spawned with or otherwise. They go with the thread when it is put away
and come back with it (see below), being cells of its stack. A program
has up to 63.

A write is a cycle. A read is two with the data stack's own read, or one
where the build states `ownRead = Apart`, which reads each data stack in a
second place and so needs it in LUT memory. On the KV260 part with 32-bit
cells that is 54 to 156 LUTs a core for the first and 169 to 552 for the
second, on cores of 2 to 8 slots with a thread table.

`handler`, `tell` and `become` are gone, and with them the port kinds
`OwnCells` and `OwnWindow`: a thread that takes several kinds of message
is sent a number and branches on it, and memory too large for the stack
is a window the thread reads at a place it was spawned with.
`Minority.fs` is the worked example, a trader of the Minority Game with
15 cells, and beside it the observer, whose list of the traders' names is
a window and whose one variable is in `data`. `dotnet run --project
Warp11.Forth -- minority` prints what a trader's turn costs on the twin
and what a round of 101 traders costs on a core. `-- minority-board <dir>`
writes the build directory for the KV260 (one core, the market in block
ROM, the random draw's units in hardware, the rounds and scores in the
host's memory), `-- minority-sim` runs that design in the simulator,
`runtime/host/src/bin/forth_minority.rs` runs it on the board and
`-- minority-check <cycles> <rounds> <scores>` holds the two files it
writes to the game in F#. And `-- checks <phrase>` runs the checks
whose name has the phrase. The checks share nothing and run on every
processor at once, each printed in its place; `-- one-at-a-time` runs
them in turn, for when one of them is to be watched.

**A model's interface.** A program may say, outside any definition, how
its variables are shown and which of its words are buttons:

```forth
1 501 2 101 slider number   \ a variable with a least, a most, a step and a start
monitor history             \ a variable, shown
plot ones                   \ a variable, drawn against `ticks`
button setup                \ a word
forever button go           \ a word run again and again
```

The compiler records them (`ForthProgram.widgets`, and `variables` with
each one's word of the `data` window and what it starts as) and lays
nothing for them: they are for whoever shows the model, which is
`Warp11.ForthView`. A design that serves `data` with
`OnBoard.variablesBehind` lets the host read and set the variables
while the core runs. `Repl.Session` takes a declaration typed at the
prompt, and `Begin`, `LinePassed` and `LineDone` run a line without
waiting for it, which is what a button that runs `go` forever is.

**More threads than slots.** A build may state `threads` beside `slots`,
with a store for the stacks put away and how long a thread keeps a slot:

```fsharp
let build = { ForthBuild.allBlock 4 with threads = 1024; store = 16384; stay = 1024 }
```

A core may have a thread table and the debug port both. A thread the
debugger has stopped, or that is at a break, keeps its slot until it is
let go, so a break that many threads reach fills the slots and nothing
else runs until one is let go. A read says which thread a slot holds
(`ThreadSeen.number`), and `Session.OwnCells` gives a stopped thread's
own cells by name.

A thread is then known by its number in a table, which is what its name
carries. A thread that is not running has its record and its stacks put
away, and a controller beside the core brings it back into a free slot
when a message comes for it. A thread that never sleeps is put away when
it has had its `stay` and another waits. Programs do not change. A build
without `threads` is the core as it was.
`docs/forth/threads-put-away.md` has how it works and what it costs.

## What is not here yet

The tree and the ring beside the grid; `do … loop`, `execute`, arrays, `m*`, printing
(increment 6).
