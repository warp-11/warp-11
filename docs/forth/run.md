# A run, end to end

The Mandelbrot example from the host writing `start` to the last cell of the picture reaching memory: the program, every kind of message it causes, and what a run was measured to cost.

Source: `hdl/Warp11.Forth/Mandelbrot.fs` (`sourceOf`, `designOf`, `boardShape`), `Cluster.fs`, `Placer.fs`, the region writer in `hdl/Warp11/Regions.fs`, and the host's program `runtime/host/src/bin/forth_mandelbrot.rs`.

**Status.** The program and the design on this page are the source as it stands. With the current core the example has run in the simulator only, where the stored picture is software's, cell for cell. It was last built for the KV260 and run there on 2026-12-13, with the same program on an earlier core; [the board's measurements](#what-a-run-was-measured-to-cost) are of those builds.

## The program

Every core is built holding the same program. For the board's picture (16,000 rows of 16,000 points, 500 cells a row, sixteen cores with seven storers each) `sourceOf` produces this:

```
33554 constant step
-268435456 constant top
500 constant row-cells
: storer ( asker -- )
  >r begin
    with self lanes r@ send
    125 begin
      with receive ( place bits )
        receive ( place bits ) nip receive ( place bits ) nip receive ( place bits ) nip
      picture store
    1 - dup 0= until drop
  again ;
: ask ( cy first -- cy first )
  receive ( storer group ) >r >r with over over r> r> send
  swap step + swap row-cells + ;
: picture
  top 0
  112 begin >r with self workers spawn storer ask r> 1 - dup 0= until drop
  15888 begin >r ask r> 1 - dup 0= until drop
  2drop 1 answer out
  begin receive ( storer group ) 2drop again ;
: main ;
```

| Word | What it is |
| --- | --- |
| `step`, `top` | The distance between rows and the first row's imaginary part, as fixed point numbers with 28 fraction bits. |
| `row-cells` | 500: cells in a row, 16,000 points at 32 a cell. |
| `workers` | A destination: the placing unit's address, wired by the design. |
| `lanes` | A destination: the address of this core's lane group. Core *k* is wired to group *k* mod 4. |
| `picture store` | Writes the run of cells since `with`: the place of the first, then the cells. The port takes up to four ([Instructions](instructions.md)). |
| `answer out` | A stream out of one field. The design takes it as the sign that the program has asked for every row. |
| `main` | Empty. Nothing runs until the host starts `picture`. |

Two kinds of thread result, and each has one job.

- **The asker** is `picture`, once, on core 0. It decides who gets work. It holds the next row's imaginary part and the place of its first cell on its stack, and each `ask` hands that row to whichever storer has said it is ready.
- **A storer** receives cells and writes them. It says it is ready by sending the asker its own name and its core's lane group, then stores one row's 500 cells as they come, four to a write, and says it is ready again. It never ends.

The asker sends the row to the group the storer named, with the storer's name as the place for the results. A lane of that group has just finished that storer's last row, so that is where a lane is free. Because a storer has one row asked for at a time, the cells in its mailbox are that row's, in order, and the four that belong in one write arrive one after another. Nothing but results is ever sent to a storer.

The number of storers is the design's to state (`boardShape`: 7 a core, 112 in all). It is what keeps the lanes fed: 112 rows asked for at once for 104 lanes, so a lane that finishes finds a row waiting. A thread waiting in `receive` is parked and takes no turns. A core of the board's build has eight thread slots (`boardBuild`), which hold a core's seven storers and, on core 0, the asker beside them.

> **Why `picture` takes one ready after each spawn.** A thread that is sent messages and does not receive them fills its mailbox: seven cells, which is three readys. Its core then refuses everything that arrives, the threads being started on it among them ([Receiving and mailboxes](receiving.md)). A `picture` that spawned all 112 storers before its first `receive` would stop for good: the storers' readys fill the asker's mailbox, core 0 refuses the spawns still to come, and the asker never reaches its `receive`.

## Starting: from the host to 112 storers

```seq
actors: h=Host | s=Starter, node 0 | g=Grid | p=Placing unit, node 1 | c0=Asker on core 0 | ck=Core k | l=Lane group k mod 4
h -> s : start register written
s -> g : [core 0's address; address of picture]
g -> c0 : two beats to the thread creator
note c0 : a thread is made with its program counter at picture and joins the run queue
c0 --> p : report [reports address; 1 started; name; 0]
== 112 times ==
c0 -> g : with self workers spawn storer: [placing unit; address of storer; the asker's name]
g -> p : three beats
note p : the first cell is replaced by the address of the core with the fewest threads alive or on their way; that core's pending count goes up
p -> g : [core k's address; address of storer; the asker's name]
g -> ck : three beats to the thread creator
note ck : thread made at storer with the asker's name on its stack
ck --> p : report started: alive up, pending down
ck -> g : with self lanes r@ send: ready [the asker; the storer's name; group k mod 4's address]
g -> c0 : three beats; filed to the asker's mailbox
c0 -> c0 : ask: receive a ready, from this storer or an earlier one
c0 -> g : [the group named; cy; first; the storer named]
g -> l : four beats: the storer's first row
note c0 : cy and first move on one row
== when the 112th is spawned ==
note c0 : picture goes on asking, a row for each ready, 15,888 times more
```

*Starting. Dashed arrows are reports, which the core sends by itself. The placing unit counts a thread as pending from the moment it forwards the message until the core reports it started, so spawns sent one after another spread over the cores. The ready the asker takes after a spawn need not be from the storer it has just made.*

## One row: ready, request, work, 500 results, 125 writes

```seq
actors: s=Storer on core k | g=Grid | a=Asker on core 0 | l=Lane group k mod 4 | n=A free lane | w=Picture writer
s -> g : ready [the asker; the storer's name; the group's address]
g -> a : three beats; filed to the asker's mailbox
a -> a : receive ( storer group ); the two cells go to the return stack while cy and first are copied
a -> g : with cy first storer group send: [the group's address; cy; first; the storer's name]
note a : cy and first move on one row; the asker goes back to receive
g -> l : four beats, into the group's queue for rows that wait
l -> n : the first lane that is ready for a message takes it
note n : the row is held for its length. Points are issued left to right, three in flight; each lap is one iteration
== for each of the row's 500 cells, in order ==
n -> l : [storer; first + which; 32 bits]
l -> g : the group's merge takes one lane's message at a time
g -> s : three beats land in core k's pool; the message is filed to the storer's mailbox
== in the storer, 125 times ==
s -> s : receive: place and bits of the first cell of four
s -> s : receive nip, three times: the bits of the next three
s -> w : picture store: the place and four cells; the thread parks until the run is taken
w -> w : merged with the other cores' runs, written to the host's memory as one 128-bit record
== after the row's last cell ==
note n : the lane is free and takes the next row waiting at the group, if there is one
note s : the storer says ready again
```

*One row. The lane sends a result as soon as a cell's 32 points have all finished; it gathers two cells at once so the ring stays full while the slowest points of a cell finish. With 28 storers asking each group of 26 lanes, up to two rows wait at a group, so a lane that finishes does not wait for the ready and the request to cross the grid. The lane itself is on [Lanes and the farm](lanes.md).*

> **Why a group has a queue for rows that wait.** Every request leaves one core. A row asked of a group whose lanes all have rows would otherwise wait in the network, and the asker's later requests, for other groups too, would wait behind it. The asker's queue of messages to send then fills, the asker stops at `send` and no longer receives, its mailbox fills, core 0 refuses the lanes' results for its own storers, and a group's one stream of results stops behind the refused message. Nothing moves again. The queue (`ringFarm`'s `waiting`) is sized for the rows that can wait at a group: the storers on the group's cores less the group's lanes, four beats each. On the board that is two rows, eight beats.

## Every message of the run

| Message | Beats, first to last | How many | Path |
| --- | --- | ---: | --- |
| Start | `[core 0, creator bit; address of picture]` | 1 | starter, grid, core 0 |
| Spawn a storer | `[placing unit; address of storer; asker]` | 112 | core 0, grid, placing unit, grid, core *k* |
| Report | `[placing unit, reports; code; thread's name; detail]` | 113 | core, grid, placing unit |
| Ready | `[asker; storer; the storer's lane group]` | 16,112 | core *k*, grid, core 0 |
| A row to work out | `[lane group, leaf 0; cy; first; storer]` | 16,000 | core 0, grid, the group's queue, a lane |
| A cell of results | `[storer; place; bits]` | 8,000,000 | lane, group, grid, core *k* |

The reports are 113 threads starting: `picture` and every storer. No thread ends, so there are no reports of an end. A storer says ready once when it starts and once after each row it stores, which is 112 and 16,000; the asker answers 16,000 of them with a row and drops the last 112 in its closing loop, so that they are not messages for a thread that is gone. The results are almost all of the traffic: 24,000,000 beats against 64,000 for the requests and 48,336 for the readys. They become 2,000,000 writes to memory, which are not messages. Layouts of the destination cell are on [The message network](network.md); a thread's name is on [Threads and scheduling](threads.md).

## The storer's loop and the asker's, step by step

The body of the inner loop in `storer` runs once for every four cells.

| Source | What happens | Instructions |
| --- | --- | ---: |
| `receive ( place bits )`, four times | Each is one instruction, `ReceiveCells 2`, and one park. The mailbox machine takes the thread's oldest message from the pool, writes its first cell onto the thread's stack, and wakes the thread with the second. | 4 |
| `nip`, three times | Drops the place of the second, third and fourth cells. The first cell's place is the place of the run. | 3 |
| `picture store` | Four instructions pop the four cells into the port's registers, a literal and one more give it the count, and the last takes the place, offers the run and parks the thread until the design has taken it. | 7 |
| `1 - dup 0= until` | Counts the row's 125 writes down and goes round. | as written |

`ask` runs once for every row of the picture, all in the one asker.

| Source | What happens |
| --- | --- |
| `receive ( storer group )` | One instruction and one park: the storer's name, and its group's address on top. |
| `>r >r with over over r> r>` | The two cells wait on the return stack while `cy` and `first` are copied above the mark; then the storer's name and the group's address come back, the address on top. |
| `send` | The address is the destination; `cy`, `first` and the storer's name are the message's cells. It is one instruction, `SendCells 3`: the asker parks while a sender beside the core reads the four cells from its stack into the core's queue, and is woken when they are in. |
| `swap step + swap row-cells +` | The next row: one step down, 500 cells on. |

Counted from the source, a `receive` of a message of two cells takes seven cycles when the mailbox machine is idle, and a send of three cells ten ([Receiving and mailboxes](receiving.md), [Sending](sending.md)). How many cycles either loop takes has not been measured. Parking and waking are on [The core's turn](core.md).

## From the core to memory

Outside the cores the run is the design's (`designOf`). Each core's `picture` port is a stream of six fields: the place, the count and four cells. Each stream passes a register, the sixteen merge into one, and the merged stream is written to the `picture` region.

```flow
picture port :: place, count, 4 cells; one a core -> a register :: one a core -> merge :: 16 streams into 1 -> index :: the place with its low two bits dropped -> region writer :: one record a write -> host memory :: 128 bits a record
```

| Fact | What it is |
| --- | --- |
| The region's record | Four cells, 128 bits: exactly one beat of the KV260's memory port. The region has a quarter as many records as the picture has cells: 2,000,000, which is 32 MB. |
| The record's index | The place of the run's first cell without its low two bits. The design ignores the count. That is the picture's contract with the program: a store is four cells at a place that divides by four, which is why a row's cells must be a multiple of four. |
| The region writer | A record's address, its owner and its data leave the merge in the same cycle: the address goes to the AXI burst master, and the data waits in a queue two deep for the master to take it. A record of one beat can move every cycle. |

## Finishing

The design, not the program, decides when the run is over (`designOf`). A register `picture_stored` counts cells landing in the picture region, four for each write. `program_answered` is set when any core's `answer` stream has a beat. While `picture_running` is up, `picture_cycles` counts; when the program has answered and `picture_stored` equals the picture's cells, `picture_finished` goes up and the count stops. The program answers when the asker has asked for the last row, while the last rows are still being worked out. No thread ends: the storers wait in `receive` for a row that does not come, parked, and the asker drops the readys that arrive after its last row.

The host writes `start`, reads `finished` until it is 1, then reads the count of cycles and the picture from its memory ([Host and debug port](debug.md)). It takes no part in the run between the two.

## What a run was measured to cost

### On the KV260

The picture is 16,000 by 16,000 points at up to 50 iterations, a bit kept for each point. These runs are of the builds of 2026-12-12 and 2026-12-13: the program above on an earlier core, which had 32 thread slots and no thread table, a send that was an instruction a cell and a `receive` that parked once for each cell. The example has not been built for a board with the current core.

| Lanes' clock | Core cycles, three runs | Time | Lanes working | The lanes never idle would take |
| --- | ---: | ---: | ---: | ---: |
| 100 MHz, every register on one clock | 61,621,908 to 61,690,259 | 0.616 to 0.617 s | 99.8 to 99.9% | 61,562,696 |
| 166.66 MHz | 37,065,596 to 37,080,975 | 0.371 s | 99.6 to 99.7% | 36.94 million |
| 249.997 MHz, with a lane cut by more registers | 25,022,538 to 25,038,854 | 0.250 s | 98.3 to 98.4% | 24.63 million |

The cores, the grid and the writer are at 100 MHz in every row, and the cycles are theirs. Every picture checked was software's bit for bit, and nothing was undelivered. Routed, the build on one clock is 94,908 LUTs, 120 block RAM tiles and 1,248 DSPs with its counters for measuring in it, and the build with the lanes at 250 MHz is 88,477 LUTs, 120 tiles and 1,248 DSPs. The three runs on one clock differ by up to 68,000 cycles, and the cause is not known.

**Two clocks.** `boardShape` has every register on one clock. The same design can put the lanes on a faster clock of their own (`lanesClock`), with the cores, the grid and the writer left at 100 MHz. On the board's picture that takes the run from 0.617 s to 0.250 s, 2.47 times. How it is built, what clock the lanes keep and what falls behind when they are faster is on [Lanes and the farm](lanes.md).

### In the simulator

With the current core, whose build has 8 thread slots and a table of 64 threads (`boardBuild`), on 2026-12-17:

| Picture | Lanes and cores | Cycles | The lanes never idle would take | Lanes working |
| --- | --- | ---: | ---: | ---: |
| 128 by 48 | 4 lanes in 2 groups, 2 cores, 2 storers a core | 15,783 | 14,555 | not counted |
| 1,024 by 1,600 | the board's: 104 lanes in 4 groups, 16 cores, 7 storers a core | 168,112 | 143,387 | 85.3% |

In both every cell of the picture was software's, no thread faulted and nothing was undelivered. The simulator's pictures have shorter rows than the board's, so the message path matters more in them; their cycles are not comparable with the board's.

**Short rows cost the asker.** In the 1,024 by 1,600 picture a row is 32 cells, and every row passes through one thread on core 0. In the rows where points finish in a few laps the readys come faster than the asker answers them: the lanes stood without a row for 10.0% of their cycles and blocked for 4.3%, and a core had a beat arriving that it did not take in 39,161 core-cycles, about one for every four cycles of the run. The picture's writer was never held. Which of the asker's own speed and its core refusing arrivals while its mailbox is full costs more has not been separated. The board's rows are 500 cells.

Two things were measured in the simulator on the earlier core only, on 2026-12-12. With eight and with ten storers a core the same picture finished within 1% of seven a core (169,175 and 169,867 cycles against 170,552): a storer that gets lanes slowly simply stores fewer rows. And a picture of long rows, 8,192 by 448 with 256 cells a row, took 178,223 cycles where the lanes never idle would take 149,831, with no lane blocked; that picture is only the top strip and a storer gets four rows, so the lanes had no row about 15% of the time while the run started and ended.

### Measuring a run

```sh
dotnet run --project Warp11.Forth -- mandel-sim                                # the small picture: 128 by 48, 4 lanes, 2 cores
dotnet run --project Warp11.Forth -- mandel-sim 1024 1600 104 16 7 4 measured  # columns, rows, lanes, cores, storers a core, groups
dotnet run --project Warp11.Forth -- mandel-board <directory> [measured]       # the build directory for the KV260
dotnet run --project Warp11.Forth -- mandel-check <file>                       # a picture a board stored, held to software's
```

A measured build counts what the lanes, the cores and the writer do each cycle, and the host reads the counts as registers ([Host and debug port](debug.md)). `MANDEL_SLICE` set to a number of cycles makes `mandel-sim` print every count, and the threads alive on each core, for each slice of the run. `MANDEL_LANES_HZ` puts the lanes on a clock of their own. On the board, `forth_mandelbrot` starts the run, waits for `finished` and writes the picture to a file for `mandel-check`.

## Against the all-HDL example

The repository also has Mandelbrot with no cores in it: the all-HDL example (`hdl/Warp11.Mandelbrot`), 104 barrel lanes behind a farm, live on the same board. This section counts the code each example has to carry itself, outside the library. Lines are lines of code: blank lines and comment lines are left out.

| What the code is for | All-HDL example | This example | Where, in this example |
| --- | ---: | ---: | --- |
| The calculation: one lane | 317 | 42 | the ring lane's three stages |
| Handing out work and gathering results, in hardware | 138 | 78 | a lane as a message node, the farm in groups with their queues |
| Handing out work and gathering results, as a program | none | 31 | the Forth program, 21 lines of Forth in 31 of F# |
| Results to memory and the host's registers | 165 | 79 | stores merged into the region, the count of cells, finishing |
| Sizes, shapes and the board | 34 | 80 | the picture, the shapes, the kind's ports, the board |
| **In the fabric, together** | **654** | **310** |  |
| Counting what the lanes and cores do | none in the live design | 22 | the measured build's counters |
| Software's picture, simulator runs, checks | 452 | 81 |  |
| The program on the host, in Rust | 440 | 110 | `forth_mandelbrot.rs` |

The lines were counted on 2026-12-12. The farm's wrapper between two clocks and the statement of a lane's depth, about 45 lines of hardware, are not in the counts.

What was counted. For the all-HDL example: the parts of `Mandel.fs` and `Chunked.fs` that the design built by `-- bitstream` reaches, with `Harness.fs` and `Main.fs` as its checks and `runtime/mandel-daemon` as its host program. For this example: `Mandelbrot.fs`, and the picture's record in `Benchmarks.fs`. The host programs do different jobs: the daemon serves a live view over a network, and `forth_mandelbrot` starts one run and writes the picture to a file.

### What each example leans on

Less code in an example means more in the library, so the library each one stands on is part of the comparison.

|  | All-HDL example | This example |
| --- | --- | --- |
| The lane | The `barrel` for its threads. The cone, the per-thread register files, the coordinate generator and the row buffer are the example's own. | `Ring.fs`: the ring, its cuts, issuing a row's points and gathering a cell are the library's. The example states the three stages of one lap. |
| Work and results | `Fu`: `copies`, `fuStagesWith`, `fuStagesUnorderedWith`, which farm a unit over a stream in no order. | `Messages.fs` (`messageServe`, `messageLeaves`, the grid), `Cluster.fs`, the placing unit, and the Forth core: its instructions, ports, compiler, software twin, layer, placing unit and cluster are about 4,100 lines of code in `hdl/Warp11.Forth`. |
| Memory and the host | `BoardTop`'s counted path with scatter: each beat carries where it goes. | `BoardTop`'s regions: a record at an index, through the shared region writer. |

### What is written by hand

|  | All-HDL example | This example |
| --- | --- | --- |
| Registers declared in the example | 42 | 6 |
| Memories declared in the example | 5: four per-thread register files and the row buffer | none |
| State machines | 1: the row buffer's drain, three states | none |
| How a result finds its place | A lane's pixels finish out of order. A row buffer in each lane puts them back in order and packs sixteen to a beat; the beat carries its index in the frame, worked out from the chunk it came from. | A lane's cells leave in order, each a message with its place in the picture. The storer takes four in a row and stores them at the first one's place. |
| Who decides which lane does what | The farm stage, in hardware: the next chunk goes to a lane that is ready. | The Forth program: the asking thread sends the next row for each storer that says it is ready; the group gives it to a free lane. |
| What a change of that policy touches | The farm call in `mandelScatterDefOn`, or a different farm in the library, and a new bitstream. Keeping the frame in order, for one, is a different library stage and was measured to cost 41.5%. | The 21 lines of Forth, and a new bitstream because the program is built into the cores. A policy can reach past the program: storing four cells a write is the core's picture port, and one asker needs the queue at each lane group. |
| What only this one has | The view is a set of registers, so the host can ask for any frame; each point's iteration count is kept. | Counters of what every lane and core did with each cycle, in the measured build. |

### Why the two are not like for like

This example's column is of the board builds of 2026-12-12 and 2026-12-13, as above.

|  | All-HDL example | This example |
| --- | --- | --- |
| Picture | 1,400 × 800, up to 256 iterations, 8 bits kept for each point | 16,000 × 16,000, up to 50 iterations, 1 bit kept for each point |
| Lane | barrel: eight points in turn through one pipelined cone, twelve multipliers | ring: three points in flight round one lap, twelve multipliers |
| Lanes and clock | 104 at 166.67 MHz, everything on the one clock | 104. On one clock, 100 MHz. With the lanes on a clock of their own, 249.997 MHz for the lanes and 100 MHz for the cores |
| Measured on the KV260 | 724,095 cycles, 4.345 ms a frame | One clock: 61,621,908 to 61,690,259 cycles, 0.617 s. Lanes at 250 MHz: 25,022,538 to 25,038,854 core cycles, 0.250 s |
| Share of the lanes' best reached | 90.8%: the lanes never idle would take 657,167 cycles. The rest is each lane's barrel draining at the end of every chunk, and the write port holding lanes back | One clock: 99.8%, the lanes never idle would take 61,562,696 cycles. Lanes at 250 MHz: 98.4%, they would take 24.63 million core cycles |
| Fabric used | 80,522 LUTs, 52.5 block RAM tiles, 1,248 DSPs (routed 2026-11-09) | One clock: 94,908 LUTs, 120 block RAM tiles, 1,248 DSPs (routed 2026-12-12, measured build). Lanes at 250 MHz: 88,477 LUTs, 120 tiles, 1,248 DSPs (routed 2026-12-13) |

The pictures differ in size, depth and what is kept, the lanes are of different kinds, and the clocks differ, so the speeds say nothing about each other. What does compare is how near each comes to what its own lanes could do if they never waited: 90.8% for the all-HDL example, and for this one 99.8% on one clock and 98.4% with the lanes at 250 MHz. The fabric does compare: with the same multipliers in the lanes, the sixteen cores, the grid and the placing unit cost this example about 14,000 more LUTs and 67 more block RAM tiles than the all-HDL example's farm and row buffers.

In short: this example carries about half the hand-written hardware of the all-HDL one (310 lines against 654, 6 registers against 42, no memories or state machines of its own) and states its scheduling in 21 lines of Forth where the other fixes it in a hardware farm. It pays for that with a much larger library beneath it and more of the chip.
