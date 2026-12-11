# Warp 11 Forth: how it is put together, and what each part costs

Small Forth cores in FPGA fabric. A core holds many threads and runs one
instruction of one thread at a time; threads talk by messages, to threads
on the same core or on any other; a design is as many cores as its
application states, on a network the parent builds. This page is the map,
with the measured size of every block. `README.md` is how to use it,
`BENCHMARKS.md` the running log the numbers here come from.

## The system: 16 cores on the KV260

![The 16-core benchmark design on the KV260](doc/system.svg)

The benchmark design (`Benchmarks.boardDesign`) as Vivado placed and
routed it on 2026-12-09, asked for 100 MHz.

| block | LUTs | flip-flops | other | share of the LUTs |
|---|---|---|---|---|
| 16 cores, 32 threads each | 10,849 | 6,736 | 16 RAMB36, 153 RAMB18 | 60% |
| Message grid, 20 routers | 5,853 | 3,610 | | 32% |
| Processor interconnect (AXI) | 734 | 766 | | 4% |
| Placing unit | 537 | 234 | | 3% |
| Host registers, starter, cycle counter | 53 | 76 | 16 DSP, one multiply a core | under 1% |
| **Whole design** | **18,039** | **11,456** | 92.5 block RAM tiles, 16 DSP | 15.4% of the part |

It reached 132.7 MHz. A core is 678 LUTs on average here, from 556 to 809:
Vivado packs each copy differently.

What to read from it:

- **The network is a third of the logic.** 5,853 LUTs for 18 nodes is 325
  a node, half a core again for every core. A grid with more than one node
  to a router would cut it; that is a parent's choice (`messageGrid`'s
  `perRouter`).
- **Block RAM runs out first.** 64% of the part's block RAM at 16 cores,
  against 15% of its LUTs. Most of a core's eleven memories are small; a
  build can place each in LUTs (`ForthBuild`'s storage fields).
- **The host's side is nothing.** Starting a benchmark and timing it is 53
  LUTs.

How the parts meet:

- **Your computer** runs the F# programs: the REPL and `bench-run`. They
  reach a design's registers through whatever the board has: a serial
  port, or on the KV260 the Rust `warp11_forward` on the board's own Linux,
  which answers the same register protocol on a network port.
- **The host registers** start a thread: a message to the first core's
  thread creator saying where the thread begins. A counter runs from that
  start until the first core answers, so a run is timed in cycles.
- **The grid** (`Warp11/Messages.fs`) carries messages. A message is a run
  of beats, one cell each, the first its destination; a router is a
  registered stage a hop and no queue, and a message holds its path from
  its first beat to its last.
- **The placing unit** (`Placer.fs`) is a node a program spawns to when it
  does not care which core: it sends the spawn on to the least busy one,
  counting threads from the cores' reports.

## One core

![The parts of one core](doc/core.svg)

One core alone, synthesised (not placed): 64 threads, 16-bit cells, every
memory in block RAM. **651 LUTs, 502 flip-flops, 11 block RAMs, about 218
MHz.** The split is by the name of the signal each LUT drives and is
counted before two small LUTs are packed into one, so it adds up to 773;
synthesis shares logic between parts, so read it as a guide.

| part | what it does | LUTs | flip-flops | block RAMs |
|---|---|---|---|---|
| The turn | one instruction of one thread: its record read, the instruction fetched and both stacks read, then decoded, computed and written back | 418 | 57 | 5 |
| Sending | the message a thread is making, and the queue it leaves through | 126 | 152 | 1 |
| Thread creator | turns a spawn message into a thread: a free slot, its first stack cells | 72 | 75 | 1 |
| Mailboxes | a queue of cells a thread, each a chain through one pool the core's threads share, and the count that tells an old name from a new thread in the same slot | 67 | 35 | 3 |
| Run queue | the threads ready for a turn | 38 | 26 | 1 |
| Arriving | a small queue off the network, then which thread or the creator a message is for | 35 | 53 | 0 |
| The kind's ports | the sockets, streams and windows this kind of core has, served by its parent | 17 | 104 | 0 |
| Debug port, a debug build only | stop, step, breakpoints, reading a thread, writing code | +205 | +241 | +2 |

What to read from it:

- **The turn is more than half the core.** Decode, arithmetic and the two
  stacks are where area goes.
- **A thread has one turn in the three stages at a time.** With one thread
  ready, the core runs an instruction every three cycles; with four or
  more, one every cycle. `BENCHMARKS.md` measures both.
- **Sending is the most flip-flops**: a message is built in registers
  before it leaves.
- **Threads are cheap.** Going from 16 threads a core to 64 cost about 30
  LUTs; a thread is a row in the memories.

## A thread, a name, a message

- A **thread** is a slot in a core: a program counter, the top of its
  stack, two stack pointers, kept in the thread records between turns. It
  ends when its first word returns.
- A thread's **name** is one cell: the core's node number at the top, then
  the slot, then a count of how often the slot has been reused, so a
  message to a thread that has ended is dropped and shown rather than
  delivered to its successor.
- **Starting a thread is a message** to a core's thread creator, from a
  thread (`with 1 2 dest spawn walker`), from a placing unit, or from the
  parent. A core's first thread is started that way too.
- **Sending** is `with 10 20 friend send`; **receiving** takes one whole
  message. A core's mailboxes are chains of cells in one pool, so a
  thread that is behind takes what the others are not using, up to its
  kind's `mailbox` depth. A thread at that depth, or a pool with nothing
  left, holds the message where it is, back through the network.

## Where the numbers came from

| numbers | how |
|---|---|
| The system table | Vivado, placed and routed, the KV260's part, `report_utilization -hierarchical` and a count of cells a block |
| The core table | Vivado synthesis, out of context, `hardware/vivado/forth_breakdown.tcl` |
| Clock rates | the placed design's worst slack at the clock asked |

The diagrams carry the same numbers as the tables. When a measurement
moves, `BENCHMARKS.md` is the record and this page follows.
