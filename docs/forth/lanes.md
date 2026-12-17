# Lanes and the farm

The heavy arithmetic of the Mandelbrot example is not done by Forth. It is done by 104 hardware lanes, each a ring that keeps three points going round its multipliers. A lane is a node among the messages: it is sent a row and sends back the row's cells.

Source: `hdl/Warp11/Ring.fs` (the ring lane, a library), `hdl/Warp11.Forth/Mandelbrot.fs` (`ringLane`, `laneNode`, `ringFarm`), `hdl/Warp11/Messages.fs` (`messageServe`, `messageLeaves`). Toy and check for the library lane: `RingCountdown` in `hdl/Warp11.Designs`.

The lanes and the farm have run on the KV260, on the cores' clock and on a faster clock of their own. Those builds are of 2026-12-12 and 2026-12-13, before the cores gained a thread table, and the example has not been built for a board since. The lanes, the farm and the message library have not changed since the last of them. Every measurement on this page is from 2026-12-11 to 2026-12-13, on the board or in the simulator as stated.

## What a ring lane is

A ring lane repeats one calculation on each element of a job until the element is finished. The calculation is a lap: combinational stages cut by registers and joined end to start. An element waits in the calculation's own registers and nowhere else, so as many elements go round at once as there are register stages, and the logic between the registers has work every cycle.

A lane is written as a `Ring.Lane` record: what a job is, what an element is, what steps along from one element of a job to the next, how an element starts, and the lap as `Ring.stage`, `Ring.cut`, `Ring.also` and `Ring.finish`. `Ring.lane` makes a unit of it: a job in, and for every cell of the job's results `(the job, which cell, the cell)` out, the cells in order. The lane has one register stage at its head and one for every register a `cut` asked for: `Ring.slots lane = lane.lap.cuts + 1`. The board's Mandelbrot lane has one cut of two registers (`boardDepth.products`), so three points are in flight.

![The Mandelbrot ring lane: the head registers, three products, two registers, the finish, and back to the head](../images/forth-lanes-1.svg)

*The Mandelbrot lane. A point is at the head, in cut 1 or in cut 2, so three points go round. A lap takes three cycles and is one iteration.*

## The Mandelbrot lap

A point goes round as four values: `x`, `y`, `cx` and its count `n`. The row's `cy` is held still in the lane's job registers for the whole row. Numbers are 32-bit fixed point with 28 bits after the point (`boardFractionBits`).

```flow
Stage :: from the head: the whole 64-bit products x·x, y·y and x·y, signed -> Cut :: two registers on the three products, on cx and on n -> Finish :: each product cut to 32 bits and held at the largest or smallest number when it does not fit -> Escape test :: escaped when xx + yy is not less than 4 -> Next :: x = xx − yy + cx, y = 2·xy + cy, n = n + 1
```

**Where the lap is cut.** The registers in a lap are stated by `LaneDepth`: `products`, how many registers a product passes before it is used, and `kept`, whether the three products, once held to the numbers that fit, are registered again before they are summed. The board's lane (`boardDepth`) has two product registers and no register on the kept products, which is the flow above: three points at work in a lane at once. A deeper lap keeps a faster clock and has a point at work for each register and one more; six product registers with the kept products registered has eight. A lane does one lap of one point each cycle at any depth, so depth does not change how long a row takes in cycles. `Shape.depth` states it for a design; `MANDEL_DEPTH=products,kept` sets it on `mandel-sim` and `mandel-board`.

The point is finished when it has escaped or when `n + 1` equals the limit. Its result is one bit: up when it did not escape. An iteration is a lap, and a point that leaves takes one lap more to find that it has, which is what `lapsOf` counts.

## A lane's registers

Widths are for the board picture: 16,000 columns, a limit of 50, results of one bit, so a cell holds 32 results and a row is 500 cells. Names are prefixed with the lane's instance name.

| Register | Bits | What it holds |
| --- | ---: | --- |
| `busy` | 1 | The lane has a row. Its request stream is ready only while this is down. |
| `cy`, `first`, `storer` | 3 × 32 | The row: its imaginary part, the place in the picture of its first cell, and the thread its cells are for. Held for the row's length. |
| `next_cx` | 32 | The walk: the real part of the next point to issue. Starts at the picture's left edge and steps by the picture's step. |
| `unissued` | 14 | Points of the row not yet issued. Starts at 16,000. |
| `issue_at` | 6 | Where the next point's result will go: 5 bits of place in a cell, and above them which of the two cells. |
| `gathering` | 2 | Cells that have had all their points issued and have not yet been sent: 0, 1 or 2. |
| `which` | 32 | Which cell of the row is sent next, 0 to 499. |
| `send_side` | 1 | Which of the two gathering cells is sent next. |
| `live`, and its delay of 2 | 1 + 2 | The place at the head, and at each cut, holds a point. |
| `x`, `y`, `cx`, `n` | 32, 32, 32, 6 | The point at the head. |
| `place`, and its delay of 2 | 6 + 12 | The head point's `issue_at`, carried round with it. |
| `xx_whole_1/2`, `yy_whole_1/2`, `xy_whole_1/2` | 6 × 64 | The cut: the three products, two registers each. |
| `cx_1/2`, `n_1/2` | 2 × 32, 2 × 6 | The cut: what goes round beside the products. |
| `bits_0`, `bits_1` | 2 × 32 | The two cells gathering results. |
| `in_0`, `in_1` | 2 × 6 | Results in each gathering cell so far, 0 to 32. |

All of this is registers. A lane has no memory. Synthesis moves some of the cut's registers into the multiplier blocks, so the routed count of flip-flops ([553 a lane](#area)) is lower than the sum of this table.

## Issuing and gathering

**A new point takes a finished one's place in the same cycle.** Each cycle one place comes out of the lap. `issues` is up when the lane is `busy`, has points `unissued`, is not already gathering two cells, and that place is empty or its point has just `finished`. The new point is loaded into the head with `x`, `y` and `n` zero and its `cx` from the walk. Otherwise an unfinished point's next values are loaded, or the head is empty.

**Two cells gather at once.** Points finish in any order: one leaves after two laps and its neighbour stays for fifty. A cell therefore gathers its 32 bits by place until all are in. If only one cell gathered, the ring would run nearly empty while the last slow points of each cell finished. With two, points of the next cell are already going round. A point's `place` says which cell and which bit; a finished point sets that bit in `bits_0` or `bits_1` and adds one to `in_0` or `in_1`.

**A full cell leaves.** `full` is up when the cell on `send_side` holds 32 results. The lane then offers `(the row, which, bits)`, and `sends` when that is taken: the cell is cleared, `send_side` flips and `which` moves on. Cells leave in order. After cell 499 `busy` drops and the lane is ready for a row.

### What a lane's place is doing each cycle

A measured build (`Shape.measured`, `Ring.laneWatched`) counts, for the one place that passes the head each cycle, exactly one of four things.

| Name | When | What it means |
| --- | --- | --- |
| `working` (counted as `lanes_working`) | A point was issued, or an unfinished one goes round again. | The multipliers have work. |
| `noJob` (counted as `lanes_no_row`) | `busy` is down. | The lane is waiting to be sent a row. |
| `blocked` (counted as `lanes_blocked`) | Busy, the place empty, points still to issue. | Both gathering cells are waiting: for their last points, or for a full cell to be taken. In practice, the lane is waiting for results to leave. |
| `jobEnd` (counted as `lanes_row_end`) | Busy, the place empty, nothing left to issue. | The row's last points are finishing. |

## The lane as a message node

`laneNode` is the module `MandelbrotLaneNode`: `messageServe` around one lane placed with `Fu.stage`. See [a unit as a node](network.md#a-unit-as-a-node) for the two adapters.

```flow
messages_arriving :: 4 beats a request -> messageCells "arriving" :: address dropped, cy and first kept, valid at storer -> ring lane :: 500 cells a row -> streamMapTo placed :: storer, first + which, bits -> cellsMessage "leaving" :: 3 cells held, a beat a cycle -> messages_leaving :: 3 beats a result
```

| Message | Beats | Cells, in order |
| --- | --- | --- |
| A request: a row to work out | 4 | The address of the group (any free lane) or of one lane; `cy`; `first`, the place in the picture of the row's first cell; `storer`, the name of the thread the cells are for. |
| A result: one cell of the picture | 3 | `storer`, which is the message's destination; `first + which`, the cell's place in the picture; `bits`, the 32 points of the cell. |

The lane adds `first` and `which` itself, so a result says where it belongs and the thread that stores it needs to know nothing about rows. A row of the board picture is 500 result messages, 1,500 beats.

```seq
actors: a=Asker, core 0 | g=Grid | l=Leaf group | n=A lane | s=The storer's core
a -> g : request: group address, cy, first, the storer's name (4 beats)
g -> l : across the grid to the group's router, then into the group's queue
note l : the leaf bits are zero: the lane the group found free; with none free the request waits in the queue
l -> n : the 4 beats
note n : messageCells keeps cy and first, and offers the row when storer arrives. The lane takes it: busy.
note n : points are issued and go round. The first cell fills.
n -> l : result 0: storer, first + 0, bits (3 beats)
note l : the group's merge up gives the way to one lane's message at a time
l -> g : result 0
g -> s : to the storer's core, whose node number is at the top of storer
note s : the cells land in the pool and are filed to the storer thread's mailbox
n -> l : result 1
l -> g : result 1
g -> s : result 1
note n..s : and so on to result 499
note n : busy drops. The lane is ready, and the group gives it the next row.
```

*One row. The lane answers the thread named in the request's last cell, which the lane calls `storer`. In the Mandelbrot program the asking thread on core 0 sends every request, to the group a storer named when it said it was ready, and that storer has no other row asked for. What the storer's core does with a result is on [receiving and mailboxes](receiving.md); the asker and the ready are on [a run, end to end](run.md).*

A request's first beat is taken only while the lane is not busy (the begin rule of `messageCells`), so a lane at work does not look ready to the group's pick.

## The farm

`ringFarm nodeBits depth picture lanes groups waiting measured` is the module `MandelbrotRingFarm{lanes}In{groups}Waiting{waiting}`. It splits the lanes into equal groups. Each group is a `messageLeaves` called `leaves_{group}` over lane instances `lane_{group}_{at}`, and is one node on the grid, with ports `group_{group}` and its address on `address_{group}`: the group's number with zero beneath, which means any free lane. How a group picks a lane and merges its lanes' results is on [the network page](network.md#leaves-several-units-sharing-one-place).

**Rows that wait.** `waiting` is the most rows that can be asked of one group while every lane of it has a row. When it is not zero, a queue called `waiting_{group}` (a `streamFifo`, four beats for each such row, rounded up to a power of two) stands between the group's port on the grid and its leaves, so a row that has no lane yet waits there and not in the network, where it would hold up whatever came behind it. `designOf` works the number out: a core sends to one group, so a group is asked for as many rows at once as there are storers on its cores, and `waiting` is that less the group's lanes. On the board 28 storers ask each group of 26 lanes, so two rows can wait and the queue is eight beats.

| On the board (`boardShape`) | Value |
| --- | ---: |
| Lanes | 104 |
| Groups | 4 |
| Lanes a group | 26 |
| A lane's node number | 10 bits: 5 of group, 5 of leaf |
| Multiplier blocks a lane | 12 |
| Multiplier blocks in all | 1,248, every one on the KV260 |

The design wires `farm.addresses[k % groups]` to core *k*'s destination `lanes`, so core *k* sends its rows to group *k* mod 4. A design with more groups than cores is refused. The farm raises `undelivered` when a message names a lane that is not there.

## The farm on a clock of its own

The lanes can run on a faster clock than the cores. `boardShape` does not ask for it: its `lanesClock` is `None` and every register is on the one clock. A shape with `lanesClock = Some hertz` is the same design with the farm in the clock domain `lanes` (`lanesDomain`). `MANDEL_LANES_HZ` sets it on `mandel-sim` and `mandel-board`.

`ringFarmAcross` is a module with the same message ports as `ringFarm`, so the grid and the cores cannot tell. Inside it the farm itself (`ringFarmOwn`: the lanes, each group's leaves and its queue of rows that wait) is pinned in the `lanes` domain, and everything that passes between the two clocks is crossed by name:

| What crosses | How |
| --- | --- |
| A group's messages, each way | `asyncFifo`, 16 beats (`crossingBeats`): `asked_{group}` towards the lanes, `answered_{group}` back. Eight queues for four groups. |
| A group's node number | `synchronizeGray`, as a value that does not change once the design is running. |
| `undelivered` | `synchronize`, one bit. |
| A measured farm's six totals | Kept on the lanes' clock, in lane cycles, counting while the design's `running` is up; read across through `synchronizeGray` once they have stopped changing. They are not safe to read while a run is going. |

```flow
Grid :: a row for group g, cores' clock -> asked_g :: queue between the clocks, 16 beats -> waiting_g :: rows with no lane yet, lanes' clock -> leaves_g :: the lane that was free -> Lane :: the row's points, a lap a lane cycle
Lane :: a cell of 32 results, lanes' clock -> leaves_g :: 26 lanes' cells taken in turn, in two steps -> Registered stages :: both ways, before the queue -> answered_g :: queue between the clocks, 16 beats -> Grid :: to the storer's core, cores' clock
```

On its own clock the farm also registers what leaves each group, both ways, before the queue to the other clock; on one clock it does not. The board's second clock is a second fabric clock from the processor (`withDomainClock` on the board, in `topOf`), with its own reset, and the two clocks are declared asynchronous to each other so that timing is not analysed between them. The processor's clock source divides to about 166.66, 200, 250 or 333 MHz; 300 MHz is not available. In the simulator `BoardTop.simHostClocked` steps each clock at its own period.

### What clock the lanes keep

One lane synthesised, placed and routed alone meets 3.333 ns at every depth tried (2026-12-12):

| Product registers | Kept products registered | Slack at 3.333 ns |
| --- | --- | ---: |
| 2 (the board's lane) | no | +0.246 ns |
| 2 | yes | +0.418 ns |
| 4 | no | +0.397 ns |
| 4 | yes | +0.467 ns |
| 6 | yes | +0.528 ns |

A lane alone in an empty chip says little about 104 of them with their groups. Two full builds for the KV260 with the lanes on their own clock have met timing, both with the cores at 100 MHz (2026-12-13):

| Lanes' clock | Lane | Lanes' clock slack | Cores' clock slack |
| --- | --- | ---: | ---: |
| 166.66 MHz | the board's lane | +0.157 ns | +1.050 ns |
| 249.997 MHz | 6 product registers and the kept products registered | +0.045 ns | +0.935 ns |

The 250 MHz build is 88,477 LUTs, 120 block RAM tiles and 1,248 multiplier blocks. At that clock the slowest paths are not in a lane's arithmetic but in the group. That is why a group finds its free lane a cycle ahead, why it merges 26 lanes' results in two steps, and why the farm on its own clock registers what leaves a group. The 166.66 MHz build was made with an earlier `messageLeaves` that had neither of the first two.

### On the KV260

The 16,000 by 16,000 picture, three runs of each build (2026-12-12 on one clock, 2026-12-13 on two). Every picture checked was bit-exact and nothing was undelivered. Cycles are the cores', at 100 MHz.

| Lanes' clock | Core cycles | Time | Lanes working | Lanes blocked | The lanes never idle would take |
| --- | ---: | ---: | ---: | ---: | ---: |
| 100 MHz, one clock | 61,621,908 to 61,690,259 | 0.617 s | 99.8 to 99.9% | under 0.01% | 61.56 million |
| 166.66 MHz | 37,065,596 to 37,080,975 | 0.371 s | 99.6 to 99.7% | 0.2 to 0.3% | 36.94 million |
| 249.997 MHz, the deepest lane | 25,022,538 to 25,038,854 | 0.250 s | 98.3 to 98.4% | 1.5% | 24.63 million |

From one clock to the lanes at 250 MHz is 2.47 times. At 250 MHz the cores take 0.96 beats a cycle on average and refuse 0.07.

### What falls behind when the lanes are faster

With the lanes at 250 MHz the cores are what limits a picture whose rows finish quickly. In the simulator (2026-12-12) a picture of nearly all fast rows, 8,192 by 448, takes 97,705 core cycles against 178,223 on one clock: in the steady part the lanes always have rows, are blocked a third of the time, and the cores take 3.8 to 3.95 beats a cycle. Sixteen cores take about 1.2 results a cycle between them, about one result in 13 cycles of a core. The board's picture has enough slow rows that this costs only the 1.5% above.

## Measured

### Area

One lane by part, from a placed and routed build of the example of 2026-12-11. In that build the farm was one node and handed rows out itself; the lane is the same as the board's lane now.

| Part of one lane | LUTs | Flip-flops | Multiplier blocks |
| --- | ---: | ---: | ---: |
| The three products, with their hold at the limits | 269 | 162 | 12 |
| Gathering results into two cells | 105 | 76 | 0 |
| Issuing points and placing results | 38 | 38 | 0 |
| Walking cx, and cx beside each point | 34 | 94 | 0 |
| Count, busy, live and the rest | 31 | 87 | 0 |
| The row held for its length | 0 | 96 | 0 |
| One lane | 477 | 553 | 12 |

A lane's two message adapters are about 105 LUTs (synthesis of 13 lanes as nodes on a leaf group, 2026-12-11).

The farm whole, as it is built for a clock of its own (`ringFarmOwn`: 104 of the board's lanes with their adapters, the four leaf groups and their queues), is 60,846 LUTs and 79,356 registers after synthesis, out of context and not placed (2026-12-13). That is about 585 LUTs a lane, all in.

### Time, in the simulator

A picture of 1,024 by 1,600 with the board's 104 lanes in four groups and 16 cores, one clock (2026-12-17): 168,112 cycles, the lanes working 85.3% of the time, with no row 10.0% and blocked 4.3%. With every multiplier at work every cycle the picture would take 143,387 cycles. Its rows are 32 cells, so a lane spends more of its time between rows than on the board, where a row is 500 cells and the lanes work 99.8% of the time or more. With the lanes at 250 MHz the same picture took 99,642 core cycles, the lanes working 57.6% of their own cycles; that was measured on 2026-12-13, with cores that had as many slots as threads, when the one-clock figure was 170,552.

## Limits of the two-clock builds

- The 250 MHz build met its clock with 0.045 ns to spare, so its margin is small.
- The queues between the clocks have no maximum-delay constraint on their pointers.
- Only two lane depths have been built for the board with the lanes on their own clock: the board's lane at 166.66 MHz and the deepest at 250 MHz. A lanes' clock of 333 MHz has not been built.
