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

starts |> streamToInputPorts core.spawn   // a beat starts a thread at its address
core.fault ==> fault                      // a thread overran a stack and was stopped
```

**The kind** states its cell, how deep each stack may get, and its ports
as a record. The compiler refuses a program it can prove goes deeper; a
thread that overruns anyway is stopped and `fault` goes up.

**The build** is the application's: `ForthBuild.allBlock 64` is 64 slots
with every memory in block RAM, and any one can be changed
(`{ ForthBuild.allBlock 64 with ring = InLutMemory }`). A program cannot
tell. A board that lacks a storage refuses the build by name.

**The parent serves what the core reaches**, with the library's own
pieces: a unit in place or shared, a window over any memory, streams.

**In a program**, `sample in` pushes a beat's fields in the order they were
declared and `sum out` pops them; a socket is a word (`*` is the socket
called `multiply`); a window called `patches` is `patches@` and
`patches!`; `variable`s live in the window called `data`, which plain `@`
and `!` reach.

The compiler refuses, naming the line: a stack comment whose counts are not
the body's, an `if` whose sides leave different depths, a loop that does not
leave the stack as it found it, a bare `?dup`, a port the kind does not
declare, recursion.

## What is not here yet

Threads started from Forth (`with … spawn`) and several cores (increment
4); the debug port, breakpoints and the REPL (increment 5); `do … loop`,
`execute`, arrays, `m*`, printing (increment 6). Until increment 4 a
thread never ends and the only way to start one is a beat on `spawn`.
