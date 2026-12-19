# Agent models: how fast

How many rounds a second an agent model runs, on Warp 11 and on the tools people already use for such models. One model so far, the Minority Game, measured on NetLogo, as plain F#, and on a KV260 with every trader a thread of a Forth core, on one core and on sixteen.

Source: `hdl/Warp11.Forth/Minority.fs` (the game in F#, the trader and the observer in Forth, the one-core board design), `hdl/Warp11.Forth/MinorityCores.fs` (the game on several cores, and the unit), `hdl/Warp11.Forth/reference/netlogo-minority.sh` and `netlogo-minority.xml` (the NetLogo run), `runtime/host/src/bin/forth_minority.rs` (the one-core board run). The log with every run is `hdl/Warp11.Forth/BENCHMARKS.md`. The latest figures alone, as seconds, are on [Benchmarks against NetLogo](benchmarks.md).

## Where this stands

Thirty-two Forth cores on the KV260 run the Minority Game with 501 traders at 28,918 rounds a second, all of it in Forth (measured 2026-12-19): 25.9 times NetLogo on a laptop processor, and 3.1 times the same game written directly in F# on one thread of it. Sixteen cores with a hardware unit beside each run it at 27,737 (2026-12-16). Every core is a soft core at 100 MHz that runs one instruction a cycle.

- **On a board.** The game on one core; the same core as a model behind a window; the game on sixteen cores, with the whole of a trader's turn in Forth and with a hardware unit beside each core that works the turn out; the game with an actor a core on sixteen cores and on thirty-two; and Ants on sixteen. The figures on this page are from the KV260 unless they say otherwise.
- **In the simulator only.** The counts of [where a tick goes](#where-a-tick-goes), and sixteen cores with a trader each.
- **Not built.** A clock faster than 100 MHz, more than thirty-two cores, 1,501 traders on a board, and [Ants](#ants-a-world-in-tiles) on more than sixteen cores.

## The Minority Game

An odd number of traders each choose 0 or 1 every round, and those on the smaller side score. A trader holds 5 strategies, each a table over the last 6 rounds' outcomes, and plays whichever has done best. These are NetLogo's defaults for the model (`memory` 6, `strategies-per-agent` 5), and its default population is 501.

### Rounds a second

| What runs it | 101 traders | 501 traders | 1,501 traders |
| --- | ---: | ---: | ---: |
| NetLogo 7.0.3, headless, one thread of an i7-11800H | 5,580 | 1,116 | 324 |
| The game as plain F#, one thread of the same processor | 33,700 | 9,200 | 2,940 |
| Warp 11: one Forth core on the KV260, 100 MHz, traders as threads | 2,820 | 569 | not built |
| Warp 11: sixteen Forth cores on the KV260, 100 MHz, the turn in Forth | not measured | 7,640 | not built |
| Warp 11: the same sixteen cores, each trader's turn worked out by a unit beside its core | not measured | 27,700 | not built |

The last row is the build of 2026-12-16, which is the design this page describes. The one-core row is of the build of 2026-12-14 and the row for the turn in Forth of a build of 2026-12-15; neither has been built again since, and what they lack is said in [One core](#one-core) and [What the sixteen cores were measured at](#what-the-sixteen-cores-were-measured-at). With 101 traders the sixteen cores have not been measured with this design; on an earlier core, on 2026-12-15, they ran 23,140 rounds a second with the turn in Forth and 44,300 with the unit.

### Time for one trader's turn

The same figures as the time a round takes divided by the traders in it.

| What runs it | 101 traders | 501 traders | 1,501 traders |
| --- | ---: | ---: | ---: |
| NetLogo 7.0.3 | 1.77 µs | 1.78 µs | 2.06 µs |
| Plain F# | 0.29 µs | 0.22 µs | 0.23 µs |
| Warp 11, one Forth core | 3.51 µs (351 cycles) | 3.51 µs (351 cycles) | not built |
| Warp 11, sixteen Forth cores, the turn in Forth | not measured | 0.26 µs | not built |
| Warp 11, sixteen Forth cores and a unit a core | not measured | 0.072 µs | not built |

### What is and is not the same in the three

- **The same rule.** Each trader credits the strategies that would have won, takes up its best with ties broken at random, scores if it was on the smaller side, and chooses again. The Forth trader and the F# game are held to each other cell for cell; NetLogo's model is the one the F# game was written from.
- **Not the same random numbers.** NetLogo draws from its own generator, and the F# game and the Forth trader from a generator a trader keeps. So the three do not play the same sequence of rounds, only rounds of the same work.
- **NetLogo's model does more each tick.** It is run as it ships: besides the game, a tick moves every turtle, recolours it, works out the mean and the standard deviation of the scores, and adds a point to a plot. Headless, nothing is drawn. The F# game and the Forth program do the game alone and say each round's history and count.
- **The board's figure is the whole machine's.** It counts every cycle from one round to the next, messages and all.

## One core

The observer and the traders are threads of one core of 4 slots, with a table of 128 threads for 101 traders and of 512 for 501. A trader that is not running is put away ([Threads put away](threads-put-away.md)). The observer makes every trader, then each round sends every trader the history and the minority, gathers their choices and says how the round went. The market is block ROM in the bitstream, so another market is another build; the random draw's two units are hardware; and what the observer says goes to the host's memory.

| Build, three runs of 100 rounds each | Cycles | Time | Cycles a round | Held to the F# game |
| --- | ---: | ---: | ---: | --- |
| `forth-minority`, 101 traders | 3,585,724 to 3,587,509 | 35.9 ms | 35,392 to 35,410 | every round and every score |
| `forth-minority-501`, 501 traders | 17,799,995 to 17,806,134 | 178.0 to 178.1 ms | 175,671 to 175,691 | every round and every score |

These runs are of the build of 2026-12-14, in which a trader's own cells were the bottom of its stack; the source now has them in a block, and one core has not been measured with that. With 101 traders that build is 5,390 LUTs (4.6% of the part), 16.5 block RAM tiles and 10 DSPs, and reached 131.3 MHz where 100 was asked. With 501 it is 5,590 LUTs and 43 block RAM tiles, and reached 134.0 MHz. A trader's turn costs the same 351 cycles at either size, so on one core the rounds a second fall as the traders rise.

### The same core behind a window

The game also runs on the board as a model: `setup` and `go` typed or pressed from a window on another computer, its variables read and set through the host's registers, the debug port beside them. The window is `hdl/Warp11.ForthView`:

```sh
dotnet run --project Warp11.ForthView.Desktop -- --board <address>                 # one core, 101 traders
dotnet run --project Warp11.ForthView.Desktop -- --board <address> 16 501 unit     # sixteen cores
```

What the board needs for it is in `hdl/Warp11.ForthView/README.md`. The one-core build (`forth-minority-model`, 3,999 LUTs, 17.5 block RAM tiles, 127 MHz reached, measured 2026-12-15) plays 2,825 ticks a second with 101 traders while `go` runs forever, the same as the build with no window, and 5,680 with 51. Stopped at tick 8,642, and again with 51 traders at tick 11,360, the history and the count of ones are the F# game's.

## Sixteen cores

`hdl/Warp11.Forth/MinorityCores.fs`. The model's program is one Forth source that every core is built holding, and the design around it is the same for any number of cores that is a power of two.

- **A trader a thread.** Trader *i* lives on core *i* mod 16, so with 501 traders a core has 31 or 32. A core has four slots and a table of 64 threads; the traders that are not running are put away.
- **A foreman a core.** A foreman is a thread that makes its core's traders, tells them each round and adds up what they choose. Nothing one thread does grows with the traders in the whole model.
- **The observer** is the thread on core 0 that `setup` and `go` are typed at. It holds the model's variables (`number`, `history`, `minority`, `ones`, `ticks`), which the host reaches through its registers.
- **Two grids.** The cores, and the unit beside each where there is one, are nodes of a grid for the program's messages, a core and its unit at one router. The cores' debug ports are on a second grid with the host.
- **Beside each core:** what its traders' strategies say and what each trader starts with, as block ROM in the bitstream; the names its foreman keeps, in LUT memory; and the random draw's two hardware units, which a turn in Forth uses.

At `setup` the observer starts a foreman on every core in turn. A foreman makes its traders on its own core (`this-core spawn trader`), keeps each one's name, and answers the observer with its own name and how many of its traders chose 1. The observer then tells each foreman where it is in the tree.

### The foremen as a tree

The foremen are a tree by their cores' numbers: under the foreman of core *k* are those of cores 2*k*+1 and 2*k*+2, and the foreman of core 0 answers the observer. The observer sends a round to one foreman and waits for one count.

```flow
Observer :: on core 0; sends the round to one foreman and waits for one count -> Foreman of core 0 :: passes the round to the foremen of cores 1 and 2, then tells its own traders -> Foremen of cores 1 and 2 :: each passes it to the two under it, 2k+1 and 2k+2, then tells its own traders -> And so on :: all sixteen have heard in four steps
A trader :: takes its turn and sends its choice, one cell, to its foreman -> Its foreman :: adds its traders' choices and the counts of the foremen under it as they come, and sends one count up -> Foreman of core 0 :: sends the count of all 501 to the observer
```

A foreman passes the round down before it tells its own traders, so the cores under it start while it is still telling. At `setup` the observer tells each foreman whom it answers and who is under it (`place`, three cells).

The tree is the model's own Forth and needs nothing of the core: a group is an actor with others under it. This program knows its message's shape and keeps the names under a foreman in cells of the foreman's own. A word that makes any actor a group, for any message, is not built: a `receive` states how many cells it takes, so one forwarder cannot pass on messages of every length.

### The turn worked out by a unit

A trader's turn is either all Forth (`InForth`) or worked out by a unit (`ByUnit`); the build states which. With the unit the trader stays a Forth thread and the program's flow is the same: the foreman tells it the round, it takes its turn, it answers with its choice. What leaves Forth is the arithmetic of the turn. Beside each core is a unit, a node of the same grid, that holds nothing between one turn and the next.

```seq
actors: f=Foreman | t=Trader | u=Unit beside the core
f -> t : the round: [history; minority]
note t : scores if its last choice was the minority; reads what its strategies said of the round played and say of the round to come
t -> u : ten cells: its name, the minority, the two words read, its seed, its five scores
note u : five stages, a turn in each
u -> t : eight cells: the five scores, the seed, the strategy it now plays, its choice
note t : keeps the eight in its own cells
t -> f : its choice, one cell
```

*One trader's turn with the unit. A `send` and a `receive` are one instruction each whatever the message's length: the thread parks, and a sender or the mailbox machine beside the core has its stack meanwhile ([Sending](sending.md), [Receiving and mailboxes](receiving.md)).*

Inside, the unit is five stages one after another, each holding one turn, so several traders' turns can be in it at once: credit the strategies that would have won and step the generator once for each draw a tie could want; find the best score and count the ties; two stages of multiplying that scramble the draws; and scale each to pick among the ties and read the choice. A unit adds about 1,550 LUTs and 24 DSPs a core, by the difference between the builds with and without it on 2026-12-15.

### Own cells in a block

What a trader keeps from one round to the next is cells of its own, 14 of them where the unit works out its turn: who its foreman is, where its strategies are, its score, its choice, its strategy, its seed, the five strategies' scores, and three of scratch. They are a block of a memory on its core, which the trader takes as it begins (`16 64 allocator room` declares 64 blocks of 16 cells a core; `room own-block` takes one). The block stays where it is when the thread is put away, so only what is on the trader's stack is copied ([Instructions](instructions.md), [Threads put away](threads-put-away.md)). The memory is block RAM, which answers a cycle late, so the core asks for a named cell while the instruction before runs.

A foreman's five cells (how many traders it has, whom it answers, the two foremen under it and how many they are) are a record of their own, `foreman-keeps`, in a block from the same allocator.

### Every message of a tick

| Message | Cells | How many a tick, 501 traders |
| --- | --- | ---: |
| The round, observer to the foreman of core 0 | history, minority | 1 |
| The round, a foreman to a foreman under it | history, minority | 15 |
| The round, a foreman to one of its traders | history, minority | 501 |
| A turn, a trader to its core's unit | ten | 501 |
| The turn's answer, the unit to the trader | eight | 501 |
| A choice, a trader to its foreman | one | 501 |
| A count, a foreman to the one above it, the first to the observer | one | 16 |

That is 2,036 messages a tick. With the turn in Forth the two rows for the unit are not there.

### What the sixteen cores were measured at

501 traders on the KV260 at 100 MHz, four slots a core, one run each.

| | The turn in Forth | The turn by a unit a core |
| --- | ---: | ---: |
| Built and run | 2026-12-15 | 2026-12-16 |
| Ticks a second | 7,643 | 27,737 |
| Cycles a tick | 13,084 | 3,605 |
| Against NetLogo | 6.8 times | 24.9 times |
| Against plain F# on one thread | 0.83 | 3.01 times |
| Against one Forth core | 13.4 times | 48.7 times |
| Held to the F# game at tick | 23,222 | 88,045 |
| LUTs, of 117,120 | 70,212 (59.9%) | 98,168 (83.8%) |
| Block RAM tiles, of 144 | 96 | 104 |
| DSPs, of 1,248 | 160 | 544 |
| Timing at 100 MHz | met; 110.5 MHz reached | met with 0.105 ns to spare |

The right column is the design on this page (build `forth-minority-cores-16-501-unit-records`). It was also set up again with 51 traders and held to the F# game at tick 281,332. The left column is the only measurement on a board of the turn in Forth with 501 traders, and it is of an earlier program: the observer told each foreman itself and own cells were the bottom of a thread's stack. It has not been built for a board with the tree or with own cells in a block; in the simulator on 2026-12-17 the turn in Forth with the program as it stands takes 12,311 cycles a tick, which would be 8,120 rounds a second at 100 MHz ([where they go](#with-the-turn-in-forth)).

### Where a tick goes

Counted in the simulator on 2026-12-17, on the source as it stands: sixteen cores, 501 traders, the turn by the unit, four slots a core, five ticks after three to warm up. The simulator's tick is 3,602 cycles; the board's is 3,605.

**When things happen.** Cycles after the observer begins `go`, a mean over the ticks:

| What has happened | Cycle |
| --- | ---: |
| The observer has sent the round to the foreman of core 0 | 31 |
| A foreman has begun to tell its traders | 74 on core 0, 95 to 166 on the others |
| A foreman has told its last trader | 2,330 to 2,689 |
| A foreman has its last choice or count | 3,284 to 3,501, core 0 the last |
| The observer has the count | 3,545 |

Every core is at work on its own traders within 166 cycles. A foreman is then telling for most of the tick, because it shares its core's turns with the traders it has already told: their turns and its telling go on together.

**What a core does with the tick's cycles,** a mean over the sixteen cores:

| What the core does | Cycles a tick | Lowest and highest core |
| --- | ---: | --- |
| An instruction completes | 2,485 | 2,433 to 2,633 |
| A thread has the turn and parks | 337 | 329 to 359 |
| A thread has the turn and its instruction is turned away, to be tried again | 59 | 53 to 66 |
| No thread has the turn while the controller moves a stack | 213 | 197 to 233 |
| No thread has the turn while one is on its way to it | 64 | 58 to 77 |
| It has nothing to run | 446 | 239 on core 0, 354 to 531 on the others |

**Whose work the turns are.** The first three rows are 2,880 cycles a core, which is 92 for each of its traders:

| What | Cycles of the core a trader |
| --- | ---: |
| The trader, from the round arriving to its choice sent | 62 |
| Its foreman telling it the round | 17.5 |
| Its foreman gathering its choice | 12 |
| The round going down the tree, the counts coming up, and the observer | 1 |

Of the trader's 62, about 8 are turns in which it parks: for the two words of its strategies it reads, the send to the unit, the `receive` of the unit's answer, the send of its choice, and the `receive` of the next round. The turn itself is 47 instructions.

**Threads put away.** With 31 or 32 traders on four slots, a core puts a thread away 58 times a tick and brings one back as often. Because own cells are in a block, either copies 0.9 cells on average. The controller spends about 11 cycles on each, 22 for a thread out and back, which is 36% of the tick; it works beside the core, and the core stands waiting on it for the 213 cycles in the table. Of those, 185 are in the controller's steps that do not depend on how much is copied.

**With a core for every trader.** In the simulator on the same day, sixteen cores and 15 traders, so that nothing is put away and no trader shares a core with another: a tick is 482 cycles with the unit and 772 with the turn in Forth. A trader's own part is about 56 cycles of its core with the unit and about 335 in Forth. With the unit, the last foreman to hear begins to tell its trader 166 cycles into the tick, the foreman of core 0 has the last count at cycle 410 and the observer has it at 425. With a core a trader the tick is the tree.

### With the turn in Forth

Counted the same way on 2026-12-17 with no unit: sixteen cores, 501 traders, four slots a core, five ticks after three to warm up. A tick is 12,311 cycles, 3.4 times the tick with the unit.

The cores are busy with instructions. A core completes an instruction in 90% of the tick's cycles, where with the unit it does in 69%. It stands idle for 5%, mostly while the cores that have 32 traders finish after those that have 31. The controller that puts threads away is at work for 160 cycles a core a tick, and the foremen have all heard within 166 cycles, so neither the store nor the tree is what a tick waits for.

| Cycles of a core for one trader's turn | Cycles | Words |
| --- | ---: | --- |
| Crediting the five strategies | 111 | `credit-all`, `credit` |
| Choosing the best, ties broken at random | 144 | `consider-all`, `consider`, `random`, `>` |
| Adding one, as a word that is called | 30 | `1+` |
| The rest of the turn: where the history is in the tables, the score, the next choice, the answer | 44 | `turn`, `by-places` |
| Waiting for the round and taking it | 11 | `trader` |
| The foreman telling the trader and gathering its choice | 27 | `tell-crew`, `gather-crew` |
| All | 367 | |

A trader's own part is 340 cycles, against 56 with the unit, and 285 of them are the two passes over its five strategies. Each pass is a loop: about 7 instructions an iteration are the loop itself, and `1+` is a call, a literal and an add that returns. With 31 or 32 traders a core, 367 cycles each is the tick.

Sixteen cores at one instruction a cycle complete about 1,430 million instructions a second between them. That is why the game in Forth alone runs at 0.88 of the plain F# game on one thread of a laptop processor, and why the arithmetic of the turn is a unit.

### One actor for a core's traders

A trader need not be a thread. In this form (`MinorityCores.ByGroup`) a core's foreman holds its traders itself, as records in one block of its core, and takes each one's turn in a loop. No message is a trader's: a foreman is told the round, passes it on, works, adds its traders' choices to the counts from the foremen under it, and answers with one count. The rule is the same Forth rule, reading a trader's fields from the block in use (`field@`), with what every trader is told worked out once a round and kept in the foreman's own cells.

On the KV260 on 2026-12-19, with no unit, the cores on a ring, each core's blocks in UltraRAM and a slot for each of its threads, 501 traders:

| Cores | Slots a core | Rounds a second | Cycles a round | Against NetLogo | Against plain F# on one thread | LUTs, of 117,120 |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 16 | 4 | 16,880 | 5,924 | 15.1 times | 1.8 times | 48,416 (41%) |
| 32 | 2 | 28,918 | 3,458 | 25.9 times | 3.1 times | 86,822 (74%) |
| 32 | 4 | 28,922 | 3,458 | 25.9 times | 3.1 times | 94,930 (81%) |

Each was counted over three seconds of `go` forever by the host's clock, one run, and held to the F# game where it stopped: at tick 51,307, 87,800 and 88,221, and again with 51 traders. Builds `forth-minority-cores-16-501-group-ring-lean`, `forth-minority-cores-32-501-group-ring-2slots` and `-4slots`.

Counted in the simulator on 2026-12-17 with no unit, sixteen cores at four slots on the grid. The history and the count of ones were the F# game's after each of 12 rounds with 501 traders.

| Traders | Cycles a tick | Rounds a second at 100 MHz | Against NetLogo | Against plain F# on one thread |
| ---: | ---: | ---: | ---: | ---: |
| 501 | 6,231 | 16,050 | 14.4 times | 1.7 times |
| 1,501 | 18,870 | 5,300 | 16.4 times | 1.8 times |

That is 2.0 times the rate of a thread a trader with the turn in Forth (12,311 cycles), and 0.58 of the rate with a unit a core (3,602).

- **A trader costs its core 167 cycles:** 154 for its turn and 13 for the loop over the records.
- **The actor's own part is about 50 cycles of its core a tick,** whatever the number of traders: taking the round, passing it on, gathering the counts and answering.
- **Nothing is put away,** since a core has one actor, or two on the first core.
- **The cores are the limit.** Eight cores with the same 501 traders take 11,792 cycles, 1.9 times as long.
- **With one trader a core** a tick is 572 cycles, of which about 400 are the round going down the tree and the counts coming back.

## Ants: a world in tiles

The second model is after NetLogo's Ants (Wilensky 1997), written from its description: ants leave a nest, find food, carry it home and drop a scent that spreads over the patches, fades, and leads others to the food. It is the first here with a world. The source is `Ants.fs`, the model in plain F#, and `AntsCores.fs`, the same model in Forth. It runs in the simulator and, on sixteen cores, on the KV260.

The world is cut into tiles, one a core, and a tile is one actor. The actor holds its patches and the ants that stand on them, in one block of its core. A tick is:

```flow
Act :: each ant in turn takes food if it stands on some, or smells, turns and steps; one with food drops scent where it stands -> Hand over :: an ant that stepped off the tile is sent to the actor whose tile it is on
Give :: what each patch gives its neighbours is worked out, and the tiles' edges are exchanged -> Spread :: each patch keeps, gathers and fades -> Show :: the new scent along the edges is exchanged, for the next tick's ants to smell
```

- **What a patch is asked for is decided by the actor that holds it.** Two ants that find one piece of food stand on the same tile, and the one whose turn comes first takes it, so no message is needed to settle it.
- **The order of the ants' turns is the tile's.** An actor takes its ants in the order it holds them, which changes as ants cross between tiles, and an ant smells scent dropped earlier in the tick only on its own tile. So a run depends on how the world is cut, as a run of NetLogo's depends on the order it asks its ants in.
- **Each tick is held to the F# model.** Before a tick the order of the cores' ants is read from them; the model plays one tick from the same world in that order; after the tick every patch's scent and food and every ant on the cores is the model's. A run that goes its own way is still checked at every tick, from where it stands.
- **Edges go in two steps,** left and right and then below and above, so that a corner reaches the tile diagonally across without a message of its own.
- **An edge is one message.** Its patches go from the tile's block to the block of the tile beyond it without passing over a stack: the sender beside the core reads them and the mailbox machine of the other core writes them (`send-run` and `receive-run`, on [Sending](sending.md#a-run-of-a-block) and [Receiving](receiving.md#the-first-cells-and-the-rest-into-a-block)). An ant that crosses is sent the same way, its four cells from where they lie to where they will lie.

The F# model is NetLogo's in behaviour. Over 300 runs of each, the tick at which the nearest, the middle and the furthest pile of food ran out was 209, 436 and 906 in NetLogo and 205, 414 and 903 in F# (medians).

With NetLogo's own settings, 125 ants on 71 by 71 patches, measured on 2026-12-17 and, for the Forth cores, 2026-12-18:

| What runs it | Ticks a second |
| --- | ---: |
| NetLogo 7.0.3, headless, one thread of an i7-11800H, the first 1,000 ticks | 1,610 |
| Plain F#, one thread of the same processor, the first 1,000 ticks | 14,000 |
| Sixteen Forth cores in the simulator, at 100 MHz, the first 2 ticks | 1,764 |
| Sixteen Forth cores on the KV260, the first 800 ticks | 1,510 |
| The same, the first 1,700 ticks | 1,680 |
| The same, the first 6,300 ticks | 2,100 |

On the board on 2026-12-19 (build `forth-ants-16-ring-lean`, the cores on a ring, 58,790 LUTs, 91.5 block RAM tiles) a tick is 66,200 cycles while the ants are finding food and carrying it, and less once it is gone. Every run ended with the tiles holding all 125 ants, and by tick 1,769 all 301 pieces of food were home. A run on the board is not held to the F# model tick by tick as one in the simulator is. So sixteen cores in Forth alone run Ants at about NetLogo's rate, and a ninth of plain F#'s.

In the first ticks every ant is on the nest's tile, and that tile sets the length of the tick: 56,700 cycles.

| Step of a tick | Cost, cycles of the tile's core | The nest's tile in the first ticks |
| --- | --- | ---: |
| Ants act | 540 to 620 an ant; 59 one that has not left the nest | 7,600 |
| Looking for ants that have left the tile, both ways | 105 an ant | 13,300 |
| What each patch gives | 24 a patch | 7,700 |
| Spreading and fading | 77 a patch | 25,000 |
| The two exchanges of edges | about 350 a side each, an edge of 18 to 20 patches | 2,800 |
| The observer's part | | 600 |

Measured in the simulator: the costs an ant and a patch on 2026-12-17, when taking food was a pass of its own and not part of an ant's turn, on one and four tiles of a world 23 patches a side with 10 and 30 ants out; the edges and the last column on 2026-12-18, the second tick on sixteen cores with 125 ants on 71 by 71. The ticks after the ants have spread out have not been measured at that size. On four cores with 12 ants on 23 by 23 a tick is 19,200 cycles, over 30 ticks.

The Minority Game with an actor a core builds for the KV260 on thirty-two cores, and Ants on sixteen. Built on 2026-12-19, placed and routed with the timing met at 100 MHz, and not yet run on a board: the cores on a ring, each core's blocks in UltraRAM, its small memories in LUT memory, and no controller for putting threads away, since each core has a slot for every thread.

| Design | LUTs, of 117,120 | Block RAM tiles, of 144 | UltraRAM blocks, of 64 | Clock reached |
| --- | ---: | ---: | ---: | ---: |
| The Minority Game, an actor a core, 16 cores of 4 slots | 48,416 (41%) | 56 | 16 | 106.1 MHz |
| The same, 32 cores of 2 slots | 86,822 (74%) | 112 | 32 | 103.5 MHz |
| The same, 32 cores of 4 slots | 94,930 (81%) | 112 | 32 | 101.1 MHz |
| Ants, 16 cores of 4 slots | 58,790 (50%) | 91.5 | 16 | 104.9 MHz |

Ants on thirty-two cores of two slots is 107,919 LUTs when synthesised (92%) and asks for 192 block RAM tiles, so it does not fit. On thirty-two cores in the simulator a tick of Ants is 48,600 cycles and of the Minority Game 3,702.

A core built to send and receive runs of a block is 430 LUTs more than one that is not: 4,082 against 3,652, the Minority Game's core synthesised out of context for the KV260 on 2026-12-18.

## How each was measured

| What | How |
| --- | --- |
| NetLogo | `reference/netlogo-minority.sh`: the Minority Game from NetLogo's models library, through BehaviorSpace with no window. For each population: `setup`, 2,000 ticks to warm the Java runtime up, then 10,000 ticks whose seconds NetLogo's own `timer` reports. Three times over, the middle one taken (101 traders: 2.018, 1.792, 1.788 s; 501: 8.82, 8.983, 8.962 s; 1,501: 30.89, 30.892, 31.003 s). Java 25 from the path, one thread. |
| Plain F# | `dotnet run -c Release --project Warp11.Forth -- minority-software`: 2,000 rounds first, then 10,000 timed, one run. |
| Warp 11, one core | `-- minority-board <directory>` writes the build; `forth_minority` on the board arms the host's memory, starts the game, waits and writes the rounds and the scores to files; `-- minority-check` holds them to the F# game. The design counts its own cycles, and every round's record carries the cycle it was said at. The app is loaded afresh for each run. |
| Warp 11, sixteen cores | `-- minority-cores-board <directory> <cores> <traders> [unit]` writes the build; `dotnet fsi reference/minority-cores-board.fsx <address> <cores> <traders> [unit]` loads it and runs it through the window's session from another computer: `setup`, `go` forever for three seconds, released, and the history and the count of ones held to the F# game at the tick it stopped on. Ticks a second is the `ticks` variable read before and after the three seconds, by the host's clock; cycles a tick is 100 MHz divided by it. |
| Where a tick goes | `dotnet fsi reference/minority-cores-profile.fsx <cores> <traders> <turns> <ticks> [slots]` and `minority-cores-swaps.fsx` with the same words, `<turns>` being `forth` or `unit`, in the simulator on the design a board build has. The first says for every core and every cycle whether an instruction completed and in which word, a thread was turned away or parked, the controller was moving a stack, or the core had nothing to run; the second what putting threads away and bringing them back cost. |

## What limits it now

- **One core's turns.** A core runs one instruction a cycle, and a trader costs its core 92 cycles a tick, 30 of them its foreman's. With 31 or 32 traders that is 2,880 of a tick's 3,602 cycles.
- **Threads put away.** A core has four slots for its foreman and 31 or 32 traders, so a thread is put away 58 times a tick and the core stands 213 cycles of the tick waiting on the controller. Another number of slots has not been measured with this design.
- **The part.** Sixteen cores with their units are 83.8% of the KV260's LUTs. The cores are a power of two, and thirty-two do not fit it.
- **The clock.** The sixteen-core build has 0.105 ns to spare at 100 MHz.
- **The tree, once the cores are not the limit.** With a core for every trader the tick is the round going down the tree and the count coming back up it.
- **A thread a trader.** Every trader is a thread that is told the round, takes its turn and answers. [One actor for a core's traders](#one-actor-for-a-cores-traders) does without, in the simulator; a hardware unit that works over such a block is not built.
