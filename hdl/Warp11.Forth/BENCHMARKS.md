# Warp 11 Forth: the measurements

A running log. Every row says what was measured, on what, and when, so a
later row can be set against it. Add rows; do not rewrite old ones.

## How the area is measured

Vivado synthesis, out of context, for the KV260's part, 16-bit cells:

```sh
dotnet run --project Warp11.Forth -- emit-costs out/
vivado -mode batch -nojournal -nolog -source hardware/vivado/forth_breakdown.tcl \
    -tclargs ForthLayer16 out/CorePlain.v
```

These are synthesis estimates, not placed designs. The split by part
counts each LUT and flip-flop by the first word of the signal it drives.
Synthesis shares logic between parts, so the split is a guide; the totals
are the measurement. LUTs in the split are counted before two small ones
are packed into one, which is why they add up to more than the total.

## Against two RISC-V soft cores, one thread (2026-12-19)

The question was what one Forth thread does beside a RISC-V soft core on
the same work. Four of the benchmarks were written in C, as a C programmer
would write them, and run on two cores in Verilator:

```sh
reference/riscv/run.sh <build directory>     # the cycles, about seven minutes with the next sections'
reference/riscv/area.sh <build directory>    # the cores' area and clock, about three more
```

- **Hazard3** (v1.1.1, the RP2350's core): three stages, the two-port
  form, the one-entry branch predictor on, no CSRs.
- **PicoRV32** (`ef203c2`): not pipelined; no counters and no traps for
  misaligned or illegal instructions.
- Each is built twice: RV32I, and RV32IM with a single-cycle multiplier
  (PicoRV32's with its divider and barrel shifter too).
- The compiler is gcc 13.4 at `-O2`, the one inside Vivado 2025.2.
- A core's memory answers as a block RAM does, the cycle after it is
  asked, and the count is cycles from reset to the program's answer.
  Every answer is the F# model's.
- The Forth column is one thread on one core, the board's counts of
  2026-12-09 with the resident thread, 32-bit cells. It was not run again
  for this.

| program | Warp 11 Forth, one thread | Hazard3 | PicoRV32 |
|---|---:|---:|---:|
| Recursive `fib 34`, as the compiler gives it | 166,094,370 | 176,646,724 | 831,775,271 |
| Recursive `fib 34`, every call made | the same | 313,733,808 | 1,374,892,264 |
| BYTE sieve, 8,190 flags, ten passes | 4,941,555 | 1,408,968 | 6,509,586 |
| Mandelbrot 32x24, 32 iterations | 634,998 | 462,066 | 1,894,475 |
| The same with no multiplier in the core | | 16,436,041 | 81,766,064 |
| Minority Game, 101 traders, 100 rounds, as one loop: cycles a trader a round | 340 a thread a trader, 167 an actor a core | 123 | 525 |
| The same with no multiplier in the core | | 172 | 775 |

Instructions are counted on PicoRV32 by the condition its own counter
uses; Hazard3 runs the same program, so the same ones.

| program | instructions | cycles an instruction, Hazard3 | PicoRV32 |
|---|---:|---:|---:|
| `fib 34`, as the compiler gives it | 164,871,395 | 1.07 | 5.04 |
| `fib 34`, every call made | 267,596,479 | 1.17 | 5.14 |
| BYTE sieve | 1,256,813 | 1.12 | 5.18 |
| Mandelbrot, RV32IM | 395,813 | 1.17 | 4.79 |
| Minority Game, RV32IM | 1,019,302 | 1.22 | 5.21 |

Each core alone, placed and routed out of context for the KV260's part at
a 3.0 ns target, no memory counted:

| core | LUTs | flip-flops | DSPs | clock reached |
|---|---:|---:|---:|---:|
| Hazard3, RV32I | 1,151 | 419 | 0 | 246.4 MHz |
| Hazard3, RV32IM | 1,517 | 576 | 8 | 144.8 MHz |
| PicoRV32, RV32I | 780 | 442 | 0 | 395.7 MHz |
| PicoRV32, RV32IM | 1,360 | 823 | 4 | 345.9 MHz |

What the rows say:

- **Calls are where Forth is level or ahead.** A call of `fib` is 9
  instructions in Forth and 14.5 for RISC-V when every call is made, and
  Hazard3 takes 1.9 times the cycles. Left to itself gcc unrolls the
  recursion (1,300 bytes of code where 124 would do), and then Hazard3 is
  6% behind one Forth thread.
- **Loops over memory are where it is behind.** The sieve takes Forth 3.5
  times Hazard3's cycles: every flag read or written leaves the core and
  comes back, where a load or a store is one cycle of the pipeline.
- **Arithmetic is behind by less.** Mandelbrot takes Forth 1.37 times
  Hazard3's cycles. For each iteration the picture counts (8,823 of
  them) Forth takes 72 cycles and Hazard3 52, in 45 instructions: the
  fixed-point multiply that is one Forth instruction and a hardware unit
  is a `mul`, a `mulh`, shifts and two comparisons in C.
- **The trader's turn follows the same line.** As a loop over records the
  C game is 123 cycles a trader a round on Hazard3; the Forth actor that
  loops over its traders' records is 167, and a thread a trader is 340.
- **PicoRV32 is behind Forth on everything**, by 1.3 times on the sieve
  and 5 to 8 times on `fib`: about five cycles an instruction on this
  memory. It is the smallest of the four builds and has the fastest clock.
- **Without a multiplier both RISC-V cores fall far behind** on
  Mandelbrot: 26 times Forth's cycles on Hazard3, the multiply being a
  library call.

Reading it fairly:

- The counts are cycles. The Forth cores have only run at 100 MHz, in
  whole designs that reached between 102 and 134; the RISC-V clocks above
  are of a core alone and no design was built around one. Hazard3 with
  its multiplier is the slowest of them at 144.8 MHz.
- The areas are not like for like. A RISC-V core above has no memory, no
  threads and no messages; the Forth core that holds two threads and
  sends and receives messages is 2,364 LUTs synthesised
  (`notes/FORTH_NEXT.md`, 2026-12-19). A RISC-V core does threads and
  messages in software, which is the next section.
- Forth's multiplies are units beside the core: the saturating fixed-point
  one for Mandelbrot, `scramble` and `scale` for the trader. RISC-V's are
  its own instructions.
- The trader's Forth figures are from `docs/forth/agent-models.md`,
  counted in the simulator on 2026-12-17 on sixteen cores with 501
  traders: the trader's own part with a thread a trader (340, of which
  about 11 are waiting for the round), and its turn and its share of the
  loop with an actor a core (167). The C game is one loop on one core with
  no message in it, so the actor a core is the nearer of the two.
- The sieve's flags are a memory a bit wide beside the Forth core, and
  bytes in the RISC-V program's own memory.
- Hazard3 can hand a product on a cycle sooner (`MUL_FASTER`). Tried
  once, not in the script: Mandelbrot the same 462,066 cycles, the
  Minority Game under 1% fewer, at 1,525 LUTs and 137.0 MHz.

## Threads and messages in software on the same cores (2026-12-19)

The same two cores with the threads and the messages done in software,
which is what a RISC-V core has in place of the layer round a Forth core.
Two ways, both in `reference/riscv/` and both run by `run.sh`:

- **A stack a thread** (`threads.h`, `switch.S`): the shape of the Forth
  programs, a thread a loop round a `receive` that waits. A thread keeps
  the core until it waits; a switch saves and brings back the thirteen
  registers a call keeps; a message is two cells from a pool the threads
  share; threads that can run take the core in the order they became able
  to.
- **A function an actor** (`actors.h`): an actor is a record and a
  function called for each message to it, which returns before the next
  message is taken from the one queue. No actor has a stack, so nothing is
  switched, and what an actor must remember between messages is in its
  record.

The ring is made the way the Forth `ring` makes it and the game is the
Forth program's: an observer and a thread or an actor a trader, the same
messages in the same order. Every answer is the F# model's.

A hop of the ring, in cycles, from the difference between 1,000 hops and
101,000 (RV32I; the ring multiplies nothing):

| | Warp 11 Forth | Hazard3, a stack a thread | Hazard3, a function an actor | PicoRV32, a stack a thread | PicoRV32, a function an actor |
|---|---:|---:|---:|---:|---:|
| 16 threads | 23.0 | 124 | 38 | 714 | 196 |
| 503 threads | 27.0 | 124 | 40 | 714 | 204 |
| Instructions a hop | 15 | 114 | 34 to 36 | 114 | 34 to 36 |
| 16 threads and 1,000 hops, making the ring counted | 23,736 | 127,392 | 38,146 | 733,320 | 196,753 |

The Minority Game, 101 traders and 100 rounds, cycles for the whole game
(RV32IM):

| how the game is written | Warp 11 Forth, one core | Hazard3 | PicoRV32 |
|---|---:|---:|---:|
| A thread a trader, told and answering by message | 3,683,595 | 3,595,222 | 18,359,866 |
| A function an actor, the same messages | | 2,601,480 | 11,874,711 |
| One loop over the traders' records, no message | | 1,242,843 | 5,305,922 |
| The first row as cycles a trader a round | 365 | 356 | 1,818 |

Memory the C programs take, code and tables and everything they keep:
the game with a thread a trader 94.7 KB (32 KB of it the strategies' tables
at a byte an entry, 52 KB the stacks at 512 bytes a thread), as functions
41.2 KB, as one loop 36.5 KB; a ring of 503 threads 139.9 KB at 256 bytes
a stack, and 4.5 KB as functions.

What the rows say:

- **A hop between threads costs Hazard3 5.4 times Forth's cycles.** It is
  114 instructions, 30 of them the switch putting registers away and
  bringing them back, where the Forth thread runs 15 and its layer does
  the rest beside it.
- **Without stacks it is 1.65 times**: 38 cycles a hop against 23.
- **The game with a thread a trader takes Hazard3 and one Forth core the
  same cycles to within 3%**: 3,595,222 against 3,683,595. What Forth
  gains on the threads and the messages it gives back on the turn, which
  is 340 cycles of its core against 123 of Hazard3's.
- **Written as functions, the game on Hazard3 is 1.4 times as fast as on
  the Forth core.**
- **Messages are most of the game either way.** On Hazard3 the game by
  messages is 2.1 times the plain loop's cycles as functions and 2.9 times
  with a stack a thread.
- **PicoRV32 takes 5.0 times the Forth core's cycles** with a thread a
  trader and 3.2 times as functions.

Reading it fairly:

- The Forth game is `-- minority-sim` on the source as it stands, run for
  this on 2026-12-19: the one-core board design in the simulator, four
  slots, 101 traders put away and brought back, the random draw's two
  units in hardware; 36,514 cycles a round, every round and score the F#
  game's. The board's runs of 2026-12-14, when a trader's own cells were
  the bottom of its stack, were 3,585,724 to 3,587,509; that design was
  5,390 LUTs, 16.5 block RAM tiles and 10 DSPs. Today's source has not
  been built for one core.
- The Forth ring figures are the board's of 2026-12-09: sixteen rings of
  16 threads, a ring a core, for 23.0; one ring of 503 threads over
  sixteen cores for 27.0, a hop between cores costing about what a hop
  inside one does. A RISC-V ring here is on one core.
- The software threads do less than the Forth layer's. Nothing takes the
  core from a thread that does not wait, an ended thread's stack is not
  given back, no stack's depth is checked, and a message is always two
  cells. Each stack was sized by hand and checked by doubling it: the same
  cycles and answers.
- The thread code is plain C and was not tuned. A core with sixteen
  registers (RV32E) would have fewer to put away at a switch; not tried.
- This is one core. Several, with a network between them, are two
  sections on.

### LUTs, every core through the one flow (2026-12-19)

Each core alone through `reference/riscv/area.tcl`: placed and routed out
of context for the KV260's part at a 3.0 ns target. The Forth cores are
the module the build directory has (`-- minority-board`, and
`-- minority-cores-board <dir> 16 501 group ring slots2`), with their
memories in them; the RISC-V cores have none.

| core | LUTs | flip-flops | block RAM tiles | DSPs | clock reached |
|---|---:|---:|---:|---:|---:|
| Forth, the one-core game's: 4 slots, a table of 128 threads, threads put away | 3,398 | 1,920 | 18 | 0 | 170.8 MHz |
| Forth, an actor a core's: 2 slots, nothing put away, the debug port | 2,592 | 1,686 | 2.5 and 1 UltraRAM | 0 | 151.6 MHz |
| Forth, the same without the debug port (2026-12-20) | 2,147 | 1,339 | 2.5 and 1 UltraRAM | 0 | 151.2 MHz |
| Forth, and without blocks or own cells (2026-12-20) | 1,753 | 1,182 | 2 | 0 | 190.5 MHz |
| Hazard3, RV32IM | 1,517 | 576 | 0 | 8 | 144.8 MHz |
| Hazard3, RV32I | 1,151 | 419 | 0 | 0 | 246.4 MHz |
| PicoRV32, RV32IM | 1,360 | 823 | 0 | 4 | 345.9 MHz |
| PicoRV32, RV32I | 780 | 442 | 0 | 0 | 395.7 MHz |

- **For the game with a thread a trader, at the same cycles, Hazard3 is
  45% of the Forth core's LUTs**: 1,517 against 3,398. Its program wants
  94.7 KB of memory, 21 block RAM tiles' worth, against the 18 in the
  Forth core; the Forth game's two units for the random draw are 10 DSPs
  outside the core, where Hazard3's multiplier is its own 8.
- **For a hop between threads the Forth core is ahead for its LUTs**: 5.4
  times fewer cycles for 2.2 times the LUTs. Against actors written as
  functions it is behind: 1.65 times fewer cycles for those 2.2 times.
- **The lean Forth core is 1.7 times Hazard3's LUTs** (2,592 against
  1,517) and its trader as an actor a core is 167 cycles against 123 for
  the C loop. It was 2,364 LUTs synthesised; placed and routed it is 2,592.
- Not in any row: a way onto a network of cores for a RISC-V core, which
  is 184 LUTs a core in the next section. The Forth cores' message ports
  are in theirs.

## Sixteen and thirty-two Hazard3 cores on the ring (2026-12-20)

The same game on several RISC-V cores that send each other messages. Each
core has a port on its bus (three registers and a queue of 16 cells,
written in the DSL in `reference/riscv/network.fsx`) and the ports are
nodes of the library's `messageRing`, with a queue of 16 at each node for
what it is to take. A message is as the Forth cores have it, where it goes
and then its cells, and goes onto the ring whole. A core has 16 KB of
block RAM (`core_memory.v`) and a program of its own with its share of
the market in it, about 13.5 KB on sixteen cores. The program
(`minority-cores.c`) is the Forth game's form with an actor a core: a
core's traders are its own loop over their records, core 0 is the observer
as well, and each round is one message to every other core and one count
back. 501 traders, 31 or 32 a core on sixteen.

In Verilator `run.sh` runs it for 20 rounds and for 120 and takes the
difference (4,496 cycles a round on sixteen cores, 3,086 on thirty-two);
both answers are the F# game's.

| | cycles a round | LUTs | DSPs |
|---|---:|---:|---:|
| 16 Forth cores, an actor a core, the ring (board, 2026-12-19) | 5,924 | 48,416 | 0 |
| 16 Hazard3 cores, RV32IM (board, 2026-12-20) | 4,492 | 27,948 | 128 |
| 32 Forth cores of 2 slots (board, 2026-12-19) | 3,458 | 86,822 | 0 |
| 32 Hazard3 cores, RV32IM (simulator; not built) | 3,086 | 54,397, the cores and the network added up | 256 |

**Built for the KV260** (`hardware/build/riscv-minority-cores-16`, from
`reference/riscv/board.sh`): the sixteen cores, the network, and the
host's registers for the rounds to play, start, the cycles the game took
and its answer. Placed and routed at 100 MHz asked: **113.6 MHz reached**
(WNS +1.201 ns), 27,948 LUTs (23.9%), 13,758 flip-flops, 64 block RAM
tiles (four a core), 128 DSPs. What Vivado built was run whole in
Verilator first, through its registers
as the host reaches them: 20 rounds, then 120 without loading it again,
95,871 and 545,511 cycles by the design's own count, both answers right.
**On the KV260, 2026-12-20** (`reference/riscv/board_run.sh <address>
<board directory> 20 1000 100000`, one load of the app, the games one
after another): every count the simulator's to the cycle, every answer the
F# game's, nothing undelivered.

| rounds | cycles on the board | the simulator's | time at 100 MHz |
|---:|---:|---:|---:|
| 20 | 95,871 | 95,871 | 0.96 ms |
| 1,000 | 4,486,457 | 4,486,457 | 44.9 ms |
| 100,000 | 449,244,673 | 449,244,673 | 4.49 s |

That is 22,260 rounds a second, against 16,880 for the sixteen Forth
cores, 9,200 for the game in plain F# on one thread of the desktop and
1,116 for NetLogo. The simulator's 10,000 rounds are 44,917,757 cycles;
the board was not asked for that length.

The DSL cannot hold Verilog it did not write. `board.fsx` is a design
with a module that only stands where the cores go, and `board.sh` takes
that module out of the emitted Verilog and puts `hazard3_cores.v` in. So
the Warp 11 simulator cannot run this design, and nothing in the library
knows of it.

**Since 2026-12-22 there is a second form with nothing standing in**
(`board_ported.sh`, `board_ported.fsx`): the cores are the port of Hazard3
to the DSL (`hdl/Warp11.Hazard3`, `notes/HAZARD3_PORT.md`), the design is
written whole, and the Warp 11 simulator runs it. Its counts are the ones
above to the cycle, on the KV260 as in Verilator (449,244,673 cycles for
100,000 rounds); what was measured is in that note, increment 8.

What joins the cores, placed and routed out of context (`area.sh`): 2,939
LUTs and 1,393 flip-flops for sixteen, 5,853 and 2,785 for thirty-two,
about 184 LUTs a core for its port and its node of the ring.

What the rows say:

- **Sixteen Hazard3 cores take 76% of the sixteen Forth cores' cycles**,
  in a design of 58% of the LUTs.
- **At thirty-two they take 89% of the cycles.** Core 0 tells the other 31
  one after another before it starts on its own traders and gathers from
  them one after another when it is done: 1,118 of its round's 3,086
  cycles are not its 16 traders' turns. The Forth game tells its cores
  down a tree.
- **The messages are about 560 cycles of a sixteen-core round**: 30 sent
  and 30 taken beside 32 turns of 123 cycles on the busiest core.

Reading it fairly:

- The Forth designs have a debug port a core and a second network for
  them, and the window's bridge; the RISC-V design has seven registers.
  A lean Forth core alone is 2,592 LUTs through `area.tcl`, Hazard3 with
  its multiplier 1,517.
- The Forth cores' program is loaded by the host. A RISC-V core's is in
  its memory's first contents, so another program or another market is
  another build.
- The port is polled: a core that is waiting reads the status register in
  a loop, and a core in its traders' turns takes nothing until it is done.
  That suits this game and would not suit a core with threads to run.
- The game with a thread a trader was not spread over cores. On one core
  it took the Forth core's cycles to within 3%.

## A network model, as a table and as messages (2026-12-20)

The question was whether an agent a thread with messages earns its place
on a model where agents do reach particular other agents. NetLogo's Virus
on a Network, its settings as they ship: 150 nodes with six links each,
three infected to begin with; an infected node has a 2.5% chance a tick of
infecting each neighbour and a 5% chance of recovering, and 5% of those
that recover become resistant. The rule is made the same whatever order
the nodes are taken in (`reference/riscv/virus.fsx`): a generator a node,
and who is infected by a tick settled from how the nodes stood at its
start. 300 ticks, in which between 3 and 69 of the 150 are infected, 30 on
average. Every form's count at every tick and every node's state at the
end are the F# model's.

The forms:

- **A table swept**: every node's record looked at twice a tick.
- **A table and a list**: a list of who is infected, so a tick touches
  them and whoever their draws reach.
- **Messages**: the observer keeps the list and tells only the infected to
  take a turn; an infected node sends a message along each link its draw
  says to; a tick is over when every turn and every such message has been
  answered. Once as a thread a node, and on Hazard3 also as actors that
  are functions.

One Hazard3 (RV32IM, `run.sh`) and one Forth core (the Minority Game's
one-core build: four slots, a table of 256 threads; `dotnet fsi
reference/riscv/virus-forth.fsx 150 300`, the core in the simulator beside
its twin). The cycles a tick are fitted against how many are infected as
it starts.

| | cycles, 300 ticks | a tick, whoever is infected | and for each node infected |
|---|---:|---:|---:|
| Hazard3, a table and a list | 1,706,123 | 377 | 178 |
| Hazard3, a table swept | 2,278,170 | 3,631 | 133 |
| Hazard3, actors as functions, messages | 3,001,462 | 381 | 322 |
| Forth, a table and a list | 3,439,032 | 693 | 361 |
| Forth, a thread a node, messages | 3,487,562 | 578 | 368 |
| Hazard3, a thread a node, messages | 4,067,703 | 503 | 433 |
| Forth, a table swept | 5,082,351 | 8,744 | 274 |

What the rows say:

- **Not looking at everyone is what wins when few are active, and a list
  does that as well as messages do.** On Hazard3 the table with a list is
  the fastest form at every number infected: 1.8 times actors as
  functions and 2.4 times a thread a node over the run.
- **Against a table swept, messages win only while few are active**: on
  Hazard3 below 17 infected of the 150 as functions and below 10 as
  threads.
- **On the Forth core a thread a node costs what the table with a list
  does**, 3,487,562 cycles against 3,439,032. Its threads and messages are
  cheap enough that the program written as actors is as fast as the one
  written as a table; it is not faster.
- **The Forth core's sweep is slow**: 8,744 cycles to look at 150 records
  twice, 29 a record a pass, where Hazard3 takes 12. That is why a thread
  a node beats the swept table on Forth up to 87 infected, and it is the
  same weakness as the sieve's.
- **Hazard3's best form takes half the cycles of the Forth core's best.**

Reading it fairly:

- One model, one network, one run. A model whose agents are nearly all
  active every tick is the Minority Game's case, where the table won.
- One core. Several are below.
- On the Forth core the windows (the links, the nodes' first states) and
  the random draw's two units answer in the cycle they are asked, as in
  the Minority Game's checks. On a board the units take cycles more.
- The Forth thread form puts threads away 20,085 times in the run, 151
  threads on four slots; that is in its count.
- Each program is the first that was right. None was tuned, in Forth or
  in C.

### The same model over sixteen cores (2026-12-20)

The one-core runs could not say what messages between cores are worth.
The model again with 2,400 nodes, 150 a core, 48 infected to begin with
and 100 ticks, in which between 48 and about 620 are infected. Three
programs, each right at every tick and at the end:

- **Hazard3, a table and a list a core** (`virus-cores.c`, in `run.sh`):
  a draw that reaches a node on another core is a message to that core,
  over the polled port. Core 0 keeps the ticks in step: it tells every
  core the tick, each says how many messages it sent and how many of its
  nodes were infected, and core 0 asks what each has taken until as many
  were taken as sent.
- **Forth, a table and a list a core**: the same, a worker thread a core.
- **Forth, a thread a node**: a foreman a core tells its infected nodes to
  take their turns; a draw that reaches a node is a message to it, through
  its core's foreman when it is on another core. The same keeping in step,
  between the observer and the foremen.

The Forth cores are on the message grid with a placing unit, each with the
network's tables in block ROM and the random draw's two units as hardware
(`dotnet fsi reference/riscv/virus-cores-forth.fsx 2400 100 <index |
place> 16 <table | threads>`, about forty minutes each in the simulator).

The nodes are given to the cores two ways: by their numbers, which leaves
6% of links with both ends on one core, and by where they are, which
leaves 92%.

| | by number: cycles, 100 ticks | a tick, fixed | each node infected | by place: cycles, 100 ticks | a tick, fixed | each node infected |
|---|---:|---:|---:|---:|---:|---:|
| Hazard3, a table and a list a core | 900,267 | 3,258 | 17.4 | 1,235,206 | 4,161 | 26.4 |
| Forth, a table and a list a core | 1,270,848 | 2,793 | 29.9 | 1,964,588 | 4,850 | 47.6 |
| Forth, a thread a node | 1,261,446 | 2,829 | 29.5 | 1,938,995 | 4,982 | 46.4 |

What the rows say:

- **Across cores too, a thread a node costs the Forth cores what the
  table does**, within 1.3% on either split, with 2,400 threads on
  sixteen cores. It is not faster.
- **Hazard3 is ahead of both by 1.4 times with the nodes by number and
  1.6 by place.** On one core it was 2.0: keeping the ticks in step is a
  larger share here, and that is where the Forth cores are ahead, 2,800
  cycles a tick against 3,258.
- **With few infected the three are nearly level**: a tick with 40 to 120
  infected is 4,614 cycles on Hazard3 and 4,945 to 4,999 on Forth.
- **Messages between cores are not what limits any of them.** By place
  fifteen in sixteen fewer links cross cores, and every program is slower
  that way, by 1.4 to 1.5 times: the infection stays where it began, a few
  cores have most of the infected, and a tick is as long as the busiest
  core's.
- **A core's own work goes twelve times as fast on sixteen Forth cores as
  on one** (361 cycles a node infected to 29.9) and ten times on Hazard3
  (178 to 17.4).

Reading it fairly:

- No LUTs were measured for these designs. By the cores measured above, a
  Forth core that puts threads away is about 3,400 LUTs, a lean one about
  2,600, and Hazard3 with its port and its node of the ring about 1,700.
- The Forth cores are on the grid here and the Hazard3 cores on the ring.
- One model, one network a split, one run each, in the simulators. The
  observer is one thread in every form; with many more cores its share
  would grow.

## The Minority Game on the KV260, sixteen cores (2026-12-15, 2026-12-16)

`-- minority-cores-board <dir> 16 <traders> [unit]`, run with
`dotnet fsi reference/minority-cores-board.fsx <address> 16 <traders> [unit]`:
setup, `go` forever for three seconds, ticks a second from the `ticks`
variable read before and after by the host's clock, then the history and
the count of ones held to the F# game at the tick it stopped on. One run
each. Sixteen cores at 100 MHz, four slots a core; cycles a tick is
100 MHz divided by the ticks a second. NetLogo's rate for 501 traders is
1,120 rounds a second (10,000 ticks in 8.962 s), for 101 it is 5,580.

| date | build | traders | ticks a second | cycles a tick | against NetLogo | held at tick | LUTs | block RAM tiles | clock |
|---|---|---|---|---|---|---|---|---|---|
| 12-15 | turns in Forth | 101 | 23,136 | 4,322 | 4.1 | 70,485 | 63,102 | 128 | 108.1 MHz reached |
| 12-15 | turns by a unit a core | 101 | 44,301 | 2,257 | 7.9 | 135,049 | 88,174 | 128 | 101.7 MHz reached |
| 12-15 | turns in Forth | 501 | 7,207 | 13,875 | 6.4 | 21,966 | 66,918 | 96 | 110.2 MHz reached |
| 12-15 | turns by a unit a core | 501 | 16,469 | 6,072 | 14.7 | 50,238 | 91,358 | 96 | 103.3 MHz reached |
| 12-15 | turns in Forth, sending and receiving beside the core | 501 | 7,643 | 13,084 | 6.8 | 23,222 | 70,212 | 96 | 110.5 MHz reached |
| 12-15 | by a unit, sending and receiving beside the core | 501 | 20,084 | 4,979 | 17.9 | 60,935 | 95,067 | 96 | 104.3 MHz reached |
| 12-16 | the same, the foremen a tree (`forth-minority-cores-16-501-unit-tree`) | 501 | 22,797 | 4,387 | 20.4 | 70,006 | 95,067 | 96 | WNS +0.415 ns |
| 12-16 | the same, a trader's own cells in a block (`-unit-blocks`) | 501 | 26,875 | 3,721 | 24.0 | 81,859 | 94,201 | 104 | WNS +0.143 ns |
| 12-16 | the same, the foreman's cells in a block too, blocks by handle and a block in use in the core (`-unit-records`) | 501 | 27,737 | 3,605 | 24.8 | 88,045 | 98,168 | 104 | WNS +0.105 ns |

Each build was also set up again with 51 traders and held to the game
once more. The builds with a unit have 544 DSPs, the others 160. As
seconds for 10,000 rounds the last row is 0.3605 s against NetLogo's
8.962 s, 24.9 times (24.8 above is against the rate rounded to 1,120).
`docs/forth/agent-models.md` has the model as it stands and where a
tick goes; `docs/forth/benchmarks.md` has the latest row alone. This
log is where the build-by-build record is kept.

## The Minority Game on the KV260, one core (2026-12-14)

`hardware/build/forth-minority`, written by `-- minority-board`: one core
of 4 slots with a thread table of 128, the observer and 101 traders its
threads, 100 rounds. The market is block ROM, the random draw's two units
are hardware (10 DSPs), and what the observer says goes to the host's
memory. Placed and routed at 100 MHz asked: **131.3 MHz reached** (WNS
+2.382 ns), 5,390 LUTs (4.6%), 16.5 block RAM tiles, 10 DSPs.

| run | cycles | time at 100 MHz | a round | |
|---|---|---|---|---|
| 1 | 3,587,146 | 35.9 ms | 35,406 | every round and score the F# game's |
| 2 | 3,585,724 | 35.9 ms | 35,392 | the same |
| 3 | 3,587,509 | 35.9 ms | 35,410 | the same |

About 2,820 rounds a second, 351 cycles a trader a round. The same
design in the simulator (`-- minority-sim`, 461 seconds of it) is
3,589,277 cycles, 35,427 a round: within 0.1% of the board. No fault,
nothing undelivered. The app was loaded afresh for each run, since the
game's threads do not end. The count differs by a few hundred cycles in
3.6 million between runs; the only thing in the design whose timing is
not its own is the write to the host's memory.

### The game as a model, behind a window (2026-12-15)

`hardware/build/forth-minority-model` (`-- minority-model-board`): the
same core with the debug port and its variables behind the host's
registers, `setup` and `go` run from `Warp11.ForthView` on another
computer. WNS met at 100 MHz (127.0 MHz reached), 3,999 LUTs, 17.5
block RAM tiles, 10 DSPs. `go` forever: 2,825 ticks a second with 101
traders, 5,680 with 51. Stopped at tick 8,642 (101 traders) and at
tick 11,360 (51), the history and the count are the F# game's.

### 501 traders, and NetLogo beside it (2026-12-14)

`hardware/build/forth-minority-501` (`-- minority-board <dir> 501 100 4`):
the same core with a table of 512. WNS met at 100 MHz (134.0 MHz
reached), 5,590 LUTs, 43 block RAM tiles, 10 DSPs. Three runs of 100
rounds: 17,804,688 / 17,799,995 / 17,806,134 cycles, 178 ms, 175,680
cycles a round, 569 rounds a second; every round and score the F#
game's each time. A trader's turn is 351 cycles, as with 101.

Rounds a second beside what else runs the model, on an i7-11800H
(`reference/netlogo-minority.sh`; `-- minority-software`):

| | 101 traders | 501 | 1,501 |
|---|---|---|---|
| NetLogo 7.0.3, headless, one thread | 5,580 | 1,120 | 324 |
| the game as plain F#, one thread | 33,700 | 9,200 | 2,940 |
| one Forth core on the KV260, 100 MHz | 2,820 | 569 | not built |

NetLogo's model as it ships does more a tick than the game (it moves
and recolours every turtle, takes the scores' mean and deviation, adds
a plot's point), and draws its own random numbers.
`docs/forth/agent-models.md` is the page.

## The Minority Game on one core (2026-12-14)

`dotnet run --project Warp11.Forth -- minority`, in the simulator. The
observer and 101 traders are threads of one core with a thread table of
128, stacks in LUT memory, own cells read apart, `stay` 1,024; units
answer in the cycle they are asked. Five rounds; a round is from one
`round out` to the next.

| slots | cycles a round | a trader | times a thread was put away, whole run |
|---|---|---|---|
| 2 | 39,917 | 395 | 1,064 |
| 4 | 36,664 | 363 | 1,310 |
| 8 | 36,524 | 362 | 1,582 |

A trader's turn alone is 334.6 cycles on the twin (165 instructions of
program, 15 own cells). So a round is the traders' turns one after
another, which is all one core can do at an instruction a cycle, and
about 28 cycles a trader beside them on 4 slots and 60 on 2: the round's
message, the answer, the observer's loop, and waiting for a trader to be
brought back. More slots than 4 buy nothing on one core. Every round's
history and count, and every trader's score at the end, are the F#
game's.

## A ring of actors beside the ring of threads (2026-12-14)

The token goes round sixteen actors as it goes round sixteen threads: a
handler takes one off the count and sends it to the next actor
(`actorRing` in `Benchmarks.fs`; `-- bench ring` runs all three). One
core, 16-bit cells, the simulator. A hop is the difference between runs
of 2,000 and 1,000 hops, so the setup is not in it.

| | cycles for 1,000 hops | cycles a hop | instructions a hop | slots |
|---|---|---|---|---|
| Thread ring, 16 threads | 22,718 | 22.0 | 15 | 16 |
| Actor ring, the next actor kept in an own cell | 34,282 | 34.0 | 11 | 4 |
| Actor ring, the next worked out from the actor's own name | 38,126 | 38.1 | 18 | 4 |

The thread ring is as it was (22,718 on the source before actors too; the
board design's `ring` word 22,721, the figure of 2026-12-11).

*The rows of actors were taken out of the core the same day (commit
`aed0a03` has them, with `actorRing` and `actorRingLoaded`), so the actor
rows of these two tables cannot be run again from the present source.
They stand as the figures that threads which sleep off the core are to be
set against (`notes/SLEEPING_THREADS.md`).*

Where an actor's 34 cycles go, from a trace: 4 for the message to be sent
and land, 16 from its filing to the handler's first instruction, 11
instructions, and 3 waiting on the read of its own cell. A thread's 22
are 15 instructions and 7 around them: its message is handed straight to
a thread that is waiting, and no thread is made. The ring of actors holds
4 slots' stacks where the ring of threads holds 16.

### The rings under load: throughput, not latency (2026-12-14)

Several tokens round the ring at once (`threadRingLoaded`,
`actorRingLoaded`; `-- bench ring` runs 16 tokens of 400 hops for each).
Cycles a hop are the difference between runs of 400 and 200 hops a token,
over the hops in that difference. One core, 16-bit cells, the simulator.
The threads have 32 slots; one more thread counts the tokens that run
out. For the actors the first thread does that and keeps a slot.

| tokens in flight | threads | actors on 2 slots | on 4 | on 8 | on 16 |
|---|---|---|---|---|---|
| 1 | 19.0 | 34.0 | 34.0 | 34.0 | 34.0 |
| 2 | 14.0 | 26.5 | 22.5 | 22.5 | 22.5 |
| 4 | 14.1 | 25.0 | 16.1 | 16.1 | 16.1 |
| 8 | 15.5 | 25.0 | 15.8 | 14.1 | 14.1 |
| 16 | 16.4 | 25.0 | 15.7 | 14.1 | 14.1 |

Sixteen tokens of 400 hops, 6,400 hops in all: 105,163 cycles for the
threads, 90,444 for the actors on 8 slots.

With 16 tokens on 8 slots the core's third stage is empty 0.4% of the
time: the core is full, and 14.1 cycles a hop is 11 instructions, 2
turns for the thread creator's two beats and 1 for the turn that parks
on the own cell. The start's other cycles are spent beside the turn.
Twelve of the sixteen actors wait in the ring on average. On 4 slots, 3
of them for handlers, no slot is free 56% of the time and the third
stage is empty 11%. The threads' relay loop here is a little shorter
than the benchmark's above, which is why one token is 19 cycles and not
22.

### The rings on a thread table (2026-12-14)

Threads that are put away when not running (`notes/SLEEPING_THREADS.md`):
the same two rings on a core with a table of 64 threads and fewer slots
(`tabled slots benchmark`; `-- bench ring` runs the 4-slot ones). Stacks
in LUT memory, a `stay` of 1,024 cycles. One core, 16-bit cells, the
simulator; a hop is the difference between two runs.

| cycles a hop | no table | table, 2 slots | 4 | 8 | 16 | 32 |
|---|---|---|---|---|---|---|
| one token round 16 threads | 22.0 | 49.2 | 45.5 | 38.2 | 22.0 | 22.0 |
| 16 tokens round 16 threads | 16.4 (32 slots) | 20.2 | 15.5 | 15.6 | 16.1 | 16.4 |

With as many slots as threads nothing is put away and the figures are
the plain core's. With one token nearly every hop puts one thread away
and brings another back, about ten cycles each. Under load the copying
is done beside running threads and 4 slots do what 32 did.

## Cells land in the pool, messages are filed after (2026-12-11)

An arriving cell is written to a free cell of the pool at once and linked
after the one before; a whole message waits as a record and is joined to
its thread's mailbox with one link (`Layer.fs`, *Receiving*). Before is
the pool as first built, the tables of the next section.

| | before | after |
|---|---|---|
| Flood, 16 threads, cycles a message | 14.3 | 13.4 |
| Flood, 1 thread | 19.9 | 19.8 |
| Bursts, limit 7, cycles the source waited | 15,680 | 12,120 |
| Bursts, limit 30 or 62, records 2 | 4,160 | 0 |
| Neighbour, the fourth slow, limit 7 / 62 / 126 | 75.9 / 75.7 / 74.9 | 75.3 / 74.7 / 59.3 |
| Crossing, the first slow, limit 7 / 126 | 101.9 / 75.0 | 101.1 / 73.9 |
| Thread ring, 16 threads, 1,000 hops, one core, cycles | 23,736 | 22,721 |
| Mandelbrot 1024×96, 32 lanes on 2 cores, 8 storers a core | 30,678 | 25,373 |
| Mandelbrot 1024×96, 8 lanes on 4 cores | 60,998 | 60,446 |
| The fixed-point benchmark core, LUTs / flip-flops / block RAMs | 910 / 472 / 12 | 1,074 / 583 / 13 |

The 416 checks hold and print the same figures. A burst no longer makes
its sender wait once a thread may hold it. A flood is hardly faster: a
`receive` is still an event of the one mailbox machine for each cell,
and that is now what a core's rate is. The core is 164 LUTs larger than
the pool as first built, 262 larger than the fixed queues.

## Messages under load, in the simulator (2026-12-11)

`-- bench-messages [name]`, 43 seconds for all four (`Traffic.fs`). A
source is a hardware node that sends three-beat messages to the threads
that tell it their names, faster than a thread could. 32 slots a core,
pool 256, mailbox limit 7 and incoming queue 2 unless a column says.

**Flood**: one source to the threads of one core.

| threads | cycles a message | intake at work | intake stopped | source waiting |
|---|---|---|---|---|
| 1 | 19.9 | 60% | 25% | 85% |
| 2 | 17.4 | 74% | 8% | 83% |
| 4 | 14.4 | 79% | 0% | 79% |
| 8 | 14.3 | 79% | 0% | 79% |
| 16 | 14.3 | 79% | 0% | 79% |

**Neighbour**: three quick threads, and a fourth on the same core with a
source of its own.

| the fourth | a thread's limit | cycles a message, the three | intake stopped | most cells held |
|---|---|---|---|---|
| quick too | 7 | 19.4 | 5% | 11 |
| spins 50 | 7 | 75.9 | 75% | 25 |
| spins 50 | 62 | 75.7 | 74% | 204 |
| spins 50 | 126 | 74.9 | 73% | 256 |

**Bursts**: sixteen messages at a time to one thread, with half as long
again to take them as it needs.

| a thread's limit | incoming | cycles the source waited | over the time unheld | most cells held |
|---|---|---|---|---|
| 7 | 2 | 15,680 | 38.4% | 7 |
| 7 | 64 | 0 | 0.0% | 7 |
| 30 | 2 | 4,160 | 10.4% | 24 |
| 30 | 64 | 0 | 0.0% | 24 |
| 62 | 2 | 4,160 | 10.6% | 24 |
| 62 | 64 | 0 | 0.0% | 24 |

**Crossing**: a source to a quick thread on the last of five cores,
sharing three links of the grid with a source to a thread on the first.

| the thread on the first | a thread's limit | cycles a message, to the last | its source waiting | first core's intake stopped |
|---|---|---|---|---|
| quick too | 7 | 20.1 | 84% | 8% |
| spins 50 | 7 | 101.9 | 97% | 82% |
| spins 50 | 126 | 75.0 | 93% | 63% |

What to read from it:

- **A core takes a message every 14.3 cycles at best**, however many
  threads share the work; its intake is at work 79% of the time and is
  never stopped. One thread alone takes one every 19.9.
- **A thread that stays slow costs its neighbours four times over, at any
  limit.** The pool lets it fall further behind before the intake stops;
  it does not stop it falling.
- **The arriving queue is what takes a burst.** With 64 cells the source
  never waits; a larger limit alone leaves it waiting.
- **A slow thread on one core slows messages to another core five times**
  where they share links: a message holds its way from first beat to last.

## Area: the mailboxes as a shared pool (2026-12-11)

The fixed queue a thread became chains through one pool (`mailPool`, eight
cells a slot unless stated). The fixed-point benchmark core, 32 slots,
pool 256, synthesised out of context before and after:

| | LUTs | flip-flops | block RAMs | slack at 3 ns |
|---|---|---|---|---|
| A fixed queue a thread | 812 | 427 | 11 | -2.160 |
| A shared pool | 910 | 472 | 12 | -1.876 |

98 LUTs, 45 flip-flops and one block more: the links, the chain of cells
given back, and wider pointers. Every check and the Mandelbrot simulator
runs take the same cycles as before. The table below predates it.

## Area: one core, by part (2026-12-09)

64 threads, 16-bit cells, every memory in block RAM, stacks 15 deep,
mailboxes 7 deep, messages up to 4 cells, outgoing queue 128, incoming
queue 2. The kind has three ports (a multiply socket and two streams).

**Totals: 651 LUTs, 502 flip-flops, 10 RAMB18 and 1 RAMB36, about 218 MHz.**

| part | LUTs before packing | flip-flops | block RAMs |
|---|---|---|---|
| Datapath: decode, arithmetic, both stacks, the thread records | 418 | 57 | 5 |
| Sending: the message being made, the outgoing queue | 126 | 152 | 1 |
| Receiving: mailboxes, generations, undelivered | 67 | 35 | 3 |
| Arriving: incoming queue, inbox, acceptor | 35 | 53 | 0 |
| Thread creator and the free slots | 72 | 75 | 1 |
| Run queue | 38 | 26 | 1 |
| The kind's three ports | 17 | 104 | 0 |
| **Sum** | **773** (651 packed) | **502** | **11** |

## Area: what each option adds (2026-12-09)

| build | LUTs | flip-flops | block RAMs | clock estimate |
|---|---|---|---|---|
| The core above | 651 | 502 | 11 | about 218 MHz |
| With the debug port and 1024 code words | 856 | 743 | 13 | about 206 MHz |
| With reports (8 waiting), measured 2026-12-08 | +32 | +18 | | |

The debug port's own logic is about 200 LUTs before packing and 241
flip-flops; the rest of its cost is spread over the creator, the inbox and
the run queue.

## Area: the other units

| unit | LUTs | flip-flops | block RAMs | measured |
|---|---|---|---|---|
| Placing unit, three cores | 119 | 42 | 0 | 2026-12-09 |
| One router of a grid (four routers: 811 LUTs, 625 flip-flops) | about 200 | about 160 | 0 | 2026-12-08 |

## Area: on the iCEBreaker (2026-12-09)

The REPL design: one core with the debug port, 16 threads, 256 code
words, behind the UART register map. Placed and routed by nextpnr.

| cells | block RAMs | clock reached | clock asked |
|---|---|---|---|
| 2,542 of 5,280 | 18 of 30 | 18.1 MHz | 12 MHz |

At 24 MHz asked it reaches 19.8 MHz and fails.

## Area: on the KV260 (2026-12-09)

The REPL design: one core with the debug port, 64 threads, 1,024 code
words, behind AXI-Lite. Placed and routed by Vivado, the whole block
design, the interconnect to the processor included.

| LUTs | flip-flops | block RAM tiles | clock reached | clock asked |
|---|---|---|---|---|
| 1,502 of 117,120 | 1,343 | 7 of 144 | 172 MHz | 100 MHz |

## Speed: what is known so far

| what | figure | measured |
|---|---|---|
| Instructions a cycle, three or more threads, one core | 0.83 | 2026-12-08, simulator |
| Instructions a cycle, one thread | 0.277 | 2026-12-08, simulator |
| Two-cell messages a cycle a core, sent and received | 0.051 | 2026-12-08, simulator |

## Benchmarks

```sh
dotnet run --project Warp11.Forth -- bench              # all of them
dotnet run --project Warp11.Forth -- bench ring         # the ones whose name has "ring"
dotnet run --project Warp11.Forth -- bench-emit out/    # each one's Verilog, for the area
```

The programs are in `Benchmarks.fs`, each with a software model of its
answer. Cycles and instructions are exact, from the simulator, counted
from reset to the answer. Milliseconds are the cycles at 172 MHz, the
clock the KV260's REPL design reached placed and routed; the benchmark
designs themselves are only synthesised, and estimate about 217 MHz.
LUTs, flip-flops and DSPs are each benchmark's whole design, synthesised.
One core, 16-bit cells, every memory in block RAM, no debug port.

### 2026-12-09: the baseline

| benchmark | threads | cycles | ms at 172 MHz | instructions | instructions a cycle | LUTs | flip-flops | DSPs |
|---|---|---|---|---|---|---|---|---|
| Thread ring, 16 threads, 1,000 hops (the ring then left standing) | 16 | 39,351 | 0.229 | 12,392 | 0.315 | 540 | 364 | 0 |
| Thread ring, 16 threads, 1,000 hops, taking itself down after | 16 | 48,313 | 0.281 | 15,380 | 0.318 | | | 0 |
| Mandelbrot 32x24, 32 iterations, one thread | 1 | 1,526,600 | 8.876 | 480,652 | 0.315 | 530 | 338 | 1 |
| Mandelbrot 32x24, 32 iterations, a thread a row | 25 | 526,389 | 3.060 | 481,062 | 0.914 | 569 | 386 | 1 |
| Recursive `fib 24`, one thread | 1 | 4,051,325 | 23.554 | 1,350,439 | 0.333 | 514 | 336 | 0 |
| Recursive `fib 21` on each of four threads | 5 | 1,275,345 | 7.415 | 1,275,265 | 1.000 | 550 | 366 | 0 |

What the rows say:

- **One thread runs an instruction every 3.2 cycles.** A thread has one
  turn in the three-stage pipeline at a time, so a core with one runnable
  thread is two thirds idle. The ring has one runnable thread at a time
  too, which is why it shows the same 0.315.
- **A hop of the ring is 39 cycles and 12 instructions**: about 4.4
  million hops a second at 172 MHz. The ring that takes itself down, so
  the core is left clean for the next run, tests each count twice and is
  48 cycles a hop; that is the one the board runs.
- **A Mandelbrot iteration is 54 instructions.** One thread: 173 cycles an
  iteration, 87 thousand pixels a second. A thread a row: 60 cycles an
  iteration, 251 thousand pixels a second, 2.9 times the one thread, on one
  shared multiplier. The same picture in dedicated hardware here runs at 258
  million pixels a second on 104 lanes.
- **`fib 24` is 1.35 million instructions in 23.6 ms**: 57 million
  instructions a second from one thread at 172 MHz.
- **Four threads fill the core**: an instruction every cycle, 172 million
  a second, three times the one thread.

Fixed point is twelve bits after the point in a 16-bit cell, the multiply
a socket served in place by a unit that holds at the largest number
rather than wrapping.

### 2026-12-09: on the KV260, 16 cores

One bitstream (`-- bench-board <dir>`): 16 cores of 32 threads on a 4x4
grid with a placing unit, 16-bit cells, node numbers of five bits, a
multiplier a core, every benchmark compiled in as a word the host starts
a thread at. A counter in the fabric runs from the start to the answer,
so the board's count is in cycles and can be set against the simulator's
exactly. Run with `-- bench-run <address>`; the same design in the
simulator is `-- bench-sim [name-part]`.

Placed and routed at 100 MHz asked: **132.7 MHz reached** (WNS +2.464 ns),
18,039 LUTs (15.4%), 11,456 flip-flops, 92.5 of 144 block RAM tiles (64%),
16 DSPs, the processor's interconnect included.

| benchmark | cores used | predicted cycles | cycles on the board | ms at 100 MHz | ms at 132.7 MHz |
|---|---|---|---|---|---|
| Recursive `fib 24`, one thread | 1 | 4,051,328 | 4,051,328 | 40.513 | 30.530 |
| Recursive `fib 21` on each of four threads | 1 | 1,275,348 | 1,275,348 | 12.753 | 9.611 |
| Thread ring, 16 threads, 1,000 hops | 1 | 48,316 | 48,316 | 0.483 | 0.364 |
| Mandelbrot 32x24, 32 iterations, one thread | 1 | 1,526,603 | 1,526,603 | 15.266 | 11.504 |
| Mandelbrot, a thread a row, one core | 1 | 526,392 | 526,392 | 5.264 | 3.967 |
| Mandelbrot, a thread a row, placed over the cores | 16 | 131,449 | 131,449 | 1.314 | 0.991 |

Every count on the board is the predicted count, and every answer is
right, three runs in a row with nothing reset between them. The board ran
at 100 MHz; the last column is what the same cycles take at the clock the
build reached, not a run at that clock.

The predictions: the ring and the two threaded Mandelbrots were simulated
on this design; the others are the one-core simulation plus three cycles
for the start message crossing the grid, a rule the threaded Mandelbrot on
one core confirmed (526,389 + 3).

What the rows say:

- **The simulator predicts the board to the cycle.** Optimising against
  the simulator is safe.
- **Sixteen cores run Mandelbrot 4.0 times faster than one core** with the
  same 24 threads, and 11.6 times faster than one thread. A core is full
  at four runnable threads, so 24 rows need six cores' worth; the rest of
  the gap to sixteen is rows of unequal length and the placing.
- **The first build of this design missed 100 MHz** (92 MHz). The placing
  unit chose the least busy of 16 cores through a chain 34 logic levels
  long. It is now a tree held in a register. Outside the placing unit the
  design had room to 138 MHz.

### 2026-12-09: on the KV260, 16 cores, 32-bit cells, the standard sizes

A second bitstream, for setting against what others publish: cells of 32
bits, so the 34th Fibonacci number, a picture 16,000 across and a ring of
503 threads fit. Fixed point is 28 bits after the point; the multiply's
result is registered, a cycle more a multiply; the sieve's flags are a
block RAM on the first core; the thread records, answers and run queue are
in LUTs; the counter is 64 bits and stops when any core answers.

Placed and routed at 100 MHz asked: **133.1 MHz reached** (WNS +2.485 ns),
27,908 LUTs (23.8%), 20,692 flip-flops, 104.5 of 144 block RAM tiles (73%),
64 DSPs.

| benchmark | cores used | predicted cycles | cycles on the board | time at 100 MHz | rate |
|---|---|---|---|---|---|
| Recursive `fib 24`, one thread | 1 | 4,051,328 | 4,051,328 | 40.5 ms | 3.7 M calls a second |
| Recursive `fib 34`, one thread | 1 | none | 498,283,088 | 4.98 s | 3.7 M calls a second |
| Recursive `fib 21` on each of four threads | 1 | 1,275,348 | 1,275,348 | 12.8 ms | 11.1 M calls a second |
| Recursive `fib 30` on each of 64 threads, placed | 16 | none | 96,933,521 | 0.969 s | 178 M calls a second |
| BYTE sieve, 8,190 flags, ten passes | 1 | 12,150,760 | 12,150,760 | 121.5 ms | 82 passes a second |
| Thread ring, 16 threads, 1,000 hops | 1 | 48,316 | 48,316 | 0.483 ms | 2.07 M hops a second |
| Thread ring, 503 threads placed, 50 million hops | 16 | none | 2,550,247,965 | 25.5 s | 1.96 M hops a second |
| Mandelbrot 32x24, 32 iterations, one thread | 1 | 1,679,348 | 1,679,348 | 16.8 ms | 46 k pixels a second |
| Mandelbrot 32x24, a thread a row, one core | 1 | 571,169 | 571,169 | 5.71 ms | 134 k pixels a second |
| Mandelbrot 32x24, a thread a row, placed | 16 | 144,289 | 144,289 | 1.44 ms | 532 k pixels a second |
| Mandelbrot 16,000 square, 50 iterations, placed | 16 | none | 23,266,816,792 | 232.7 s | 1.10 M pixels a second |

Every answer is the software model's, the 256 million pixels of the large
picture included. Every count that had a prediction is the prediction.
The four without one are too long to simulate.

What the rows say:

- **Fibonacci scales with the cores exactly**: 64 threads over 16 cores
  make 178 million calls a second, sixteen times one full core.
- **A hop between cores costs about what a hop inside one does**: 51
  cycles a hop for 503 threads over 16 cores, 48 for 16 threads on one.
- **`fib 24`, `fib 21` on four threads and the ring take the cycles they
  took at 16 bits**; cell width does not change a count.
- A prediction must be simulated on its own: the one-thread Mandelbrot
  simulated straight after the ring came out 13 cycles long, the ring's
  threads still ending.

### 2026-12-09: sixteen threads, and sixteen rings

A third bitstream: the one above with a set of sieve flags on every core
and four more benchmarks. 119.9 MHz reached at 100 asked (WNS +1.656 ns),
28,460 LUTs, 112 of 144 block RAM tiles, 64 DSPs. Run twice, the counts
the same both times, every answer right.

| benchmark | cycles on the board | time at 100 MHz | rate |
|---|---|---|---|
| `fib 34` on each of 16 threads, one a core | 498,283,681 | 4.98 s | 59 M calls a second |
| `fib 34` on each of 64 threads, four a core | 664,379,633 | 6.64 s | 178 M calls a second |
| BYTE sieve, ten passes, on each of 16 threads, one a core | 12,151,750 | 121.5 ms | 1,317 passes a second |
| 16 rings of 16 threads, a ring a core, 3 million hops each | 141,002,061 | 1.41 s | 34.0 M hops a second |
| BYTE sieve, one thread (now behind one more call) | 12,150,763 | 121.5 ms | 82 passes a second |

Erlang/OTP 28 on this desktop (Core i7-11800H, the machine idle), three
runs each: one ring of 503 threads and 50 million hops 13.4 to 13.6 s with
16 schedulers and 13.0 s with one; 16 rings of 16 threads and 3 million
hops each 7.9 to 8.4 s with 16 schedulers, 9.3 s with eight, 12.0 s with
one.

### 2026-12-09: the resident thread

A thread now keeps the core and runs an instruction a cycle (`slice`, 256
cycles while another waits; it gives way at once to a thread a port has
woken or one being made, and leaves when it must wait or ends). The next
thread waits in the stage behind, so a switch costs no empty cycle.

One core, 16-bit cells, the simulator:

| benchmark | cycles before | cycles now | |
|---|---|---|---|
| Recursive `fib 24`, one thread | 4,051,325 | 1,350,447 | 3.00 times |
| Recursive `fib 21` on each of four threads | 1,275,345 | 1,275,295 | the same |
| Thread ring, 16 threads, 1,000 hops | 48,313 | 23,733 | 2.04 times |
| Mandelbrot 32x24, one thread | 1,526,600 | 565,296 | 2.70 times |
| Mandelbrot 32x24, a thread a row | 526,389 | 515,600 | 1.02 times |

One core synthesised: 670 LUTs (651 before), 545 flip-flops (502), about
201 MHz (218).

On the KV260, 16 cores, 32-bit cells: **127.1 MHz reached** at 100 asked
(WNS +2.132 ns; the build before reached 119.9), 29,925 LUTs (28,460
before), 112 block RAM tiles, 64 DSPs. Every answer right; every count
that had a prediction is the prediction.

| benchmark | cycles before | cycles now | time at 100 MHz | |
|---|---|---|---|---|
| Recursive `fib 24`, one thread | 4,051,328 | 1,350,450 | 13.5 ms | 3.00 times |
| Recursive `fib 34`, one thread | 498,283,088 | 166,094,370 | 1.66 s | 3.00 times |
| `fib 34` on each of 16 threads, one a core | 498,283,681 | 166,094,765 | 1.66 s | 3.00 times |
| `fib 34` on each of 64 threads, four a core | 664,379,633 | 664,378,849 | 6.64 s | the same |
| `fib 30` on each of 64 threads, placed | 96,933,521 | 96,932,736 | 0.969 s | the same |
| `fib 21` on each of four threads, one core | 1,275,348 | 1,275,298 | 12.8 ms | the same |
| BYTE sieve, ten passes, one thread | 12,150,763 | 4,941,555 | 49.4 ms | 2.46 times |
| BYTE sieve on each of 16 threads, one a core | 12,151,750 | 4,941,934 | 49.4 ms | 2.46 times |
| Thread ring, 16 threads, 1,000 hops, one core | 48,316 | 23,736 | 0.237 ms | 2.04 times |
| Thread ring, 503 threads placed, 50 million hops | 2,550,247,965 | 1,350,228,875 | 13.5 s | 1.89 times |
| 16 rings of 16 threads, 3 million hops each | 141,002,061 | 69,001,480 | 0.690 s | 2.04 times |
| Mandelbrot 32x24, one thread | 1,679,348 | 634,998 | 6.35 ms | 2.64 times |
| Mandelbrot 32x24, a thread a row, one core | 571,169 | 558,981 | 5.59 ms | 1.02 times |
| Mandelbrot 32x24, a thread a row, placed | 144,289 | 54,613 | 0.546 ms | 2.64 times |
| Mandelbrot 16,000 square, 50 iterations, placed | 23,266,816,792 | 23,424,429,453 | 234.2 s | 0.99 times |

What the rows say:

- **A thread alone runs an instruction a cycle**: three times what it did.
- **A full core is what it was.** Four threads filled a core before.
- **A hop of a ring is 24 cycles**, from 48.
- **Whatever leaves the core costs a round trip**: the sieve's flags and
  Mandelbrot's multiply keep a lone thread from the full three times.
- **The large Mandelbrot is no faster**: 320 rows at a time over 16 cores
  is 20 threads a core, full either way.

### 2026-12-10: the arithmetic in hardware

The question was how a processor is orders of magnitude faster. Core for
core the desktop is about a thousand times faster on Mandelbrot, from its
clock, several instructions a cycle, several numbers an instruction and
nearly every instruction doing arithmetic; a soft core does not win that.
What the board is good at is not running instructions: Forth for the
control and the messages, hardware for the work.

Two ways a thread hands the arithmetic over, in one bitstream, both
giving the picture's 256 million counts to the bit:

- **`escape`, a socket**: a point in, its count out, a unit a core. The
  thread's row loop is what it was, with one word where the iteration was.
- **A row farm, a node among the messages**: 64 lanes; a thread sends
  `[the farm; itself; a row]` and receives the row's sum, a new row each
  time a sum comes back.

Each lane and unit takes two cycles an iteration, three 32-bit saturating
multiplies. Placed and routed at 100 MHz asked: **111.5 MHz reached** (WNS
+1.034 ns), 61,735 LUTs (53%), 112 block RAM tiles, **1,024 of 1,248
DSPs** (64 before).

| Mandelbrot 16,000 square, 50 iterations | cycles | time at 100 MHz | against Forth alone |
|---|---|---|---|
| Forth does the arithmetic, 320 threads at a time | 23,424,429,453 | 234.2 s | |
| Each point by a hardware unit, a unit a core | 946,457,087 | 9.46 s | 25 times |
| Each row by the hardware farm, 64 lanes | 204,085,458 | 2.04 s | 115 times |
| Four desktop cores, C++ (published) | | 0.89 s | |

In the simulator, the small picture at the same limit on one core: 32,966
cycles a point at a time, 6,801 through a farm of four lanes.

What the rows say:

- **The size of the job handed over decides the speed.** A core waits for
  each point it asks a socket for; a thread can have 76 rows with the farm
  at once.
- **The farm is the lanes' speed**: 64 lanes, two cycles an iteration. A
  third more lanes fit the DSPs left if the per-point units go; one cycle
  an iteration would halve it again. Neither is done.
- The Forth for the farm is three short words: ask, take, and the loop.

### Rates, from the first gathering (kept as history)

The table below was made before the standard sizes were run, from the
16-bit build's smaller problems, each cell a rate. It is kept as it was.

#### Set against what others have published, as rates

Gathered 2026-12-09. Only the Warp 11 rows were run here. Every source
uses its own problem size, so each cell is a rate, with the run it came
from in brackets: calls a second for the recursive Fibonacci (a run of
`fib n` makes `2 fib(n+1) - 1` calls), passes a second over the BYTE
sieve's 8,190 flags, hops a second round a ring of threads, pixels a
second for Mandelbrot. An empty cell is a figure nobody published or that
was not found.

| system | language | hardware | date | recursive Fibonacci, calls a second | sieve, passes a second | thread ring, hops a second | Mandelbrot, pixels a second |
|---|---|---|---|---|---|---|---|
| **Warp 11 Forth, one thread** | Forth | one soft core on the KV260, 100 MHz | 2026-12-09 | **3.7 M** (`fib 24`, 40.5 ms) | not run |  | **50 k** (32x24, 32 iterations) |
| **Warp 11 Forth, one core, several threads** | Forth | one soft core on the KV260, 100 MHz | 2026-12-09 | **11.1 M** (four threads, `fib 21` each) | not run | **2.07 M** (16 threads, 1,000 hops) | **146 k** (24 threads) |
| **Warp 11 Forth, 16 cores** | Forth | 16 soft cores on the KV260, 100 MHz | 2026-12-09 | not run | not run | not run | **584 k** (24 threads placed over the cores) |
| Warp 11 dedicated hardware | F# hardware description, no processor | 104 lanes on the KV260, 166.67 MHz | 2026 |  |  |  | 258 M (1400x800, 256 iterations) |
| C, gcc -O3 | C | Intel Xeon 3.1 GHz, one thread | 2024-12 | 2,036 M (`fib 47`, 4.72 s) |  |  |  |
| Java, OpenJDK 23 | Java | Intel Xeon 3.1 GHz, one thread | 2024-12 | 781 M (`fib 47`, 12.3 s) |  |  |  |
| Go 1.23 | Go | Intel Xeon 3.1 GHz, one thread | 2024-12 | 539 M (`fib 47`, 17.8 s) |  |  |  |
| Erlang/OTP 27 | Erlang | Intel Xeon 3.1 GHz, one thread | 2024-12 | 344 M (`fib 47`, 28.0 s) |  |  |  |
| Node.js 23 | JavaScript | Intel Xeon 3.1 GHz, one thread | 2024-12 | 277 M (`fib 47`, 34.7 s) |  |  |  |
| Lua 5.4 | Lua, interpreted | Intel Xeon 3.1 GHz, one thread | 2024-12 | 47 M (`fib 47`, 204 s) |  |  |  |
| CPython 3.12 | Python, interpreted | Intel Xeon 3.1 GHz, one thread | 2024-12 | 23 M (`fib 47`, 423 s) |  |  |  |
| C++, Benchmarks Game | C++ | a four-core desktop, four threads | 2025-01 |  |  |  | 288 M (16,000 square, 50 iterations, 0.89 s) |
| C (f2c, optimised) | C | Intel 486DX2/66 | 1996 | 2.3 M (`fib 34`, 7.96 s) | 193 (1,000 passes, 5.19 s) |  |  |
| bigForth 386 | Forth, native code | Intel 486DX2/66 | 1996 | 1.7 M (`fib 34`, about 10.9 s) | 103 (about 9.7 s) |  |  |
| Gforth 0.4.9 | Forth, threaded code | Intel 486DX2/66 | 1996 | 0.61 M (`fib 34`, about 30.2 s) | 38 (about 26.2 s) |  |  |
| 68000 assembly, BYTE | assembly | Motorola 68000, 8 MHz | 1981 |  | 8.9 (10 passes, 1.12 s) |  |  |
| PL/1, BYTE | PL/1 | Z80, 4 MHz | 1981 |  | 0.71 (10 passes, 14 s) |  |  |

What the table says:

- **One thread of one core is about a 486DX2/66 and a half** on the
  recursive Fibonacci: 3.7 million calls a second against the 2.3 million
  of optimised C there. It is a sixth of today's interpreted Python on a
  server processor and one five-hundred-and-fiftieth of C on it.
- **A full core, four threads, is half of interpreted Python.** Sixteen
  cores of four threads would be 178 million calls a second if it scales
  as Mandelbrot did; that has not been run.
- **Mandelbrot on 16 cores is one five-hundredth of four desktop cores**,
  and of this project's own dedicated hardware on the same board.
- **Nothing was found to set the thread ring against.** The Benchmarks
  Game's ring was 503 threads and its pages are gone; one old forum post
  has Erlang and Go at about 75 s each for a ring whose size could not be
  confirmed.
- **The sieve column has no Warp 11 figure yet**: the sieve is not
  written.

Reading it fairly:

- The Fibonacci figures for the server processor come from a table whose
  run-time column has no unit; seconds is assumed.
- The 1996 Forth figures are worked out from factors relative to C, read
  from a table that did not extract cleanly; check them at the source
  before quoting.
- The Mandelbrot rows differ in size and in the most iterations a pixel
  may take (32 here, 50 in the Benchmarks Game, 256 in the dedicated
  hardware), so pixels a second flatters the smaller limit.
- The J1 Forth core, the nearest relative, published no figure for these
  problems: its paper gives 80 MHz on a Spartan-3E and about 100 million
  Forth instructions a second, a call and most words in one cycle. One
  thread here is 33 million instructions a second at 100 MHz, and four
  threads 100 million.

Sources: the J1 paper (excamera.com/files/j1.pdf); "Performance of Forth
systems", Anton Ertl (complang.tuwien.ac.at/forth/performance.html); the
recursive Fibonacci table at github.com/drujensen/fib; the Benchmarks
Game's Mandelbrot pages (benchmarksgame-team.pages.debian.net); "Byte
Sieve", Wikipedia.

## The table to look at: the standard sizes, set against what others have published

Gathered 2026-12-09. The Warp 11 rows and the Erlang/OTP 28 rows were run
here; the rest is published. Each column is one fixed workload, so the
cells are times and can be set side by side; less is better. "For 16
runs" is that many copies of the workload at once, one a thread. An empty
cell is a figure nobody published or that was not found.

| system | language | hardware | date | `fib 34`, recursive | BYTE sieve, 10 passes | thread ring, 503 threads, 50 million hops | 16 rings of 16 threads, 3 million hops each | Mandelbrot, 16,000 square, 50 iterations (ours: counts summed, no picture stored) (ours: counts summed, no picture stored) |
|---|---|---|---|---|---|---|---|---|
| **Warp 11 Forth, one thread** | Forth | one soft core on the KV260, 100 MHz | 2026-12-09 | **1.66 s** | **0.049 s** |  |  |  |
| **Warp 11 Forth, 16 threads, one a core** | Forth | 16 soft cores on the KV260, 100 MHz | 2026-12-09 | **1.66 s for 16 runs** | **0.049 s for 16 runs** | **13.5 s** | **0.69 s** | **234.2 s** |
| **Warp 11 Forth with 104 ring lanes, the picture stored** | Forth and hardware | 16 soft cores and the lanes on the KV260, 100 MHz | 2026-12-10 |  |  |  |  | **1.11 s, the picture in the host's memory** |
| **Warp 11 Forth, rows by a hardware farm of 64 lanes** | Forth and hardware | 16 soft cores and the farm on the KV260, 100 MHz | 2026-12-10 |  |  |  |  | **2.04 s** |
| **Warp 11 Forth, points by a hardware unit a core** | Forth and hardware | 16 soft cores, a unit each, on the KV260, 100 MHz | 2026-12-10 |  |  |  |  | **9.46 s** |
| **Warp 11 Forth, 64 threads, four a core** | Forth | 16 soft cores on the KV260, 100 MHz | 2026-12-09 | **6.64 s for 64 runs** |  |  |  |  |
| Erlang/OTP 28, 16 schedulers | Erlang | Core i7-11800H, 8 cores, this desktop | 2026-12-09 |  |  | 13.4 s | 7.9 s |  |
| Warp 11 Forth before the resident thread | Forth | the same, one instruction a turn | 2026-12-09 | 4.98 s | 0.122 s | 25.5 s | 1.41 s | 232.7 s |
| Erlang/OTP 28, one scheduler | Erlang | Core i7-11800H, this desktop | 2026-12-09 |  |  | 13.0 s | 12.0 s |  |
| C++, Benchmarks Game | C++ | four desktop cores | 2025-01 |  |  |  |  | 0.89 s |
| Rust, Benchmarks Game | Rust | four desktop cores | 2025-02 |  |  |  |  | 0.95 s |
| C, gcc -O3 | C | Intel Xeon 3.1 GHz, one thread | 2024-12 | 0.009 s * |  |  |  |  |
| Java, OpenJDK 23 | Java | Intel Xeon 3.1 GHz, one thread | 2024-12 | 0.024 s * |  |  |  |  |
| Go 1.23 | Go | Intel Xeon 3.1 GHz, one thread | 2024-12 | 0.034 s * |  |  |  |  |
| Erlang/OTP 27 | Erlang | Intel Xeon 3.1 GHz, one thread | 2024-12 | 0.054 s * |  |  |  |  |
| Node.js 23 | JavaScript | Intel Xeon 3.1 GHz, one thread | 2024-12 | 0.067 s * |  |  |  |  |
| Lua 5.4 | Lua, interpreted | Intel Xeon 3.1 GHz, one thread | 2024-12 | 0.39 s * |  |  |  |  |
| CPython 3.12 | Python, interpreted | Intel Xeon 3.1 GHz, one thread | 2024-12 | 0.81 s * |  |  |  |  |
| C (f2c, optimised) | C | Intel 486DX2/66 | 1996 | 7.96 s | 0.052 s † |  |  |  |
| bigForth 386 | Forth, native code | Intel 486DX2/66 | 1996 | about 10.9 s | about 0.097 s † |  |  |  |
| Gforth 0.4.9 | Forth, threaded code | Intel 486DX2/66 | 1996 | about 30.2 s | about 0.26 s † |  |  |  |
| 68000 assembly, BYTE | assembly | Motorola 68000, 8 MHz | 1981 |  | 1.12 s |  |  |  |
| Pascal, BYTE | Pascal | PDP-11 | 1981 |  | 2.6 s |  |  |  |
| PL/1, BYTE | PL/1 | Z80, 4 MHz | 1981 |  | 14 s |  |  |  |

\* Worked out from a published `fib 47` run by the ratio of calls made; its
time column has no unit and seconds is assumed.
† Worked out from a published run of 1,000 passes.

- **Messages are where this is level, and ahead.** One ring of 503 threads
  takes 13.5 s here and 13.4 s in Erlang on a desktop processor. Sixteen
  rings at once take 0.69 s here and 7.9 s in Erlang: 70 million hops a
  second against 6 million.
- **Sixteen runs take the time of one.** Sixteen `fib 34` or sixteen
  sieves, one a core, finish when one would. Sixty-four `fib 34`, four a
  core, take 6.64 s: a core is full at four threads, and was before.
- **`fib 34`**: one thread is 4.8 times as fast as optimised C on a
  486DX2/66 and half of interpreted Python on a server processor.
- **The sieve**: one thread is level with optimised C on the 486DX2/66,
  twice bigForth there.
- **Mandelbrot is the arithmetic's, not the cores'.** With Forth doing
  every multiply, sixteen cores take 234.2 s where four desktop cores take
  0.89 s. With a thread asking a hardware unit for each point it is 9.46 s;
  with a thread asking a hardware farm for each row, by message, it is
  2.04 s: 115 times the Forth, and 2.3 times the desktop's time. The
  answer is the same 256 million points to the bit each way. The picture here is worked out in
  32-bit fixed point and the Benchmarks Game's in floating point, so a few
  points may differ; the comparison is of time.
- **Mandelbrot with its picture stored: 1.11 s**, against 0.89 s for four
  desktop cores. This is the first row of ours that does the published
  work: every one of the 256 million points is a bit in the host's memory,
  and the stored picture is software's, cell for cell. The lanes alone
  would take 0.62 s; the rest is the messages and the stores.
- **The Mandelbrot column is not yet the published benchmark.** Every Warp
  11 row there adds the escape counts up and reports one number; no
  picture is stored. The Benchmarks Game's program writes the picture, a
  bit a point. The desktop rows do that work and ours do not, so the
  column flatters ours until a run stores its picture.
- The Erlang program is `reference/threadring.erl`, written here to be
  the same problem: a count passed round and made one lower each hop, the
  holder saying so when it runs out.
- The 1996 figures marked "about" are worked out from factors relative to
  C read from a table that did not extract cleanly; check them at the
  source before quoting.
- The board ran at 100 MHz. The build reached 127 MHz, which was not run.
- The "before" row is the same benchmarks on the build of earlier the same
  day, a thread giving up the core after every instruction.

## 2026-12-10: Mandelbrot as its own example, the picture stored

The farm and the per-point units are out of the benchmark build. The
Mandelbrot with hardware is an example of its own (`Mandelbrot.fs`), and it
stores its picture.

- **A lane is a ring**: the arithmetic cut by three registers and joined
  end to start, three points of a row going round, an iteration a lap, the
  multipliers at work every cycle. A finished point sets its bit and the
  next column takes its place.
- **Forth stores the picture.** A lane sends each cell of 32 points back as
  a message, `[who; which cell; bits]`; a thread a row stores it with
  `picture!`, a window onto a region in the host's memory.
- 104 lanes, 16 cores of 32 threads, 128 rows at work at once.

Placed and routed at 100 MHz asked: **123.7 MHz reached** (WNS +1.914 ns),
87,055 LUTs (74%), 104 block RAM tiles, **1,248 of 1,248 DSPs**.

| Mandelbrot 16,000 square, 50 iterations, the picture stored | cycles | time at 100 MHz |
|---|---|---|
| run 1 | 110,922,256 | 1.109 s |
| run 2 | 111,053,653 | 1.111 s |
| run 3 | 110,977,503 | 1.110 s |
| the lanes never idle (worked out) | 61,562,696 | 0.616 s |

All 8,000,000 cells of the picture read back from the board's memory are
software's; the cells were marked beforehand and none was left unstored;
two runs' pictures are the same file. No fault, nothing undelivered.

- **The lanes work a little over half the time.** In the simulator, at
  1,024 columns on 8 lanes, the same design ran at 96% of the lanes' best.
  The board's picture has 8 million messages leaving the farm through one
  port and 8 million stores through one writer, and those are where the
  other half goes. Not measured apart yet.
- Not done: four cells a message and a store (a quarter of both), the
  lanes on a faster clock of their own, the run at the clock reached.
