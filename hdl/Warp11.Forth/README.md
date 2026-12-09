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
the compiler how many cells to count on. A message of n cells is n + 1
instructions: the core collects it whole and sends it back to back. One
to a thread that has ended is dropped, and `undelivered` goes up and
stays up.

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

## What is not here yet

The tree and the ring beside the grid; the debug port, breakpoints and the
REPL (increment 5); `do … loop`, `execute`, arrays, `m*`, printing
(increment 6).
