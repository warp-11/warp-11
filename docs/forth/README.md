# Warp 11 Forth

Forth cores in FPGA fabric that run threads and pass messages, beside hardware units that are nodes on the same message network. A program is ordinary Forth with a few words for threads and messages. An actor is a thread that waits for a message and keeps what it knows in cells of its own; a core holds many more threads than it runs at once. Work that Forth is too slow for is a hardware unit a thread sends a message to.

The same source runs in the cycle-accurate simulator and on a board. A window laid out as NetLogo's shows a model's buttons, sliders, monitors and plots, and is also the workbench: an editor, a line to type at, the threads, stop and step.

Source: `hdl/Warp11.Forth/` (the cores, the compiler, the examples), `hdl/Warp11.ForthView/` (the window), `hdl/Warp11/Messages.fs` and `hdl/Warp11/Ring.fs` (the message network and the ring lane).

## Where to start

- [Getting started](getting-started.md): start the window, load a program, stop and step a thread, make two actors and give them a slider, a monitor and a plot.
- [A run, end to end](run.md): the Mandelbrot example, its Forth program and every message it causes.
- [Agent models: how fast](agent-models.md) and [Benchmarks against NetLogo](benchmarks.md): the Minority Game on sixteen cores, measured.

## The whole system

![The Mandelbrot design: the host starts a program on core 0 through a starter node; cores, the placing unit and four groups of lanes exchange messages over a grid of routers; cores store result cells through a picture writer into the host's memory.](../images/forth-readme-1.svg)

*The Mandelbrot example on the KV260. Numbers on the arrows are the steps below. Everything in the fabric that exchanges messages is a node on the grid; the picture leaves by a stream of its own.*

1. The host writes `start`. The starter node sends core 0 a two-beat message that makes a thread at the word `picture`.
2. `picture` spawns 112 `storer` threads through the placing unit, which passes each to the core that holds the fewest threads: seven to a core. It stays on core 0 as the asker.
3. A storer tells the asker it is ready: its own name and its core's lane group. The asker answers each ready by sending that group one row: the row's imaginary part, the place of its first cell and the storer's name. The group gives the row to a lane that is free, or holds it in a short queue until one is.
4. The lane works the row out, three points in flight at once, and sends the storer one message for every 32 points: the place in the picture and the 32 bits.
5. The storer receives four such cells and stores them as one run: the place of the first and the four cells. The cores' runs merge into one stream, and each run is one 128-bit write to the host's memory. When the row is stored the storer says ready again.
6. Each core reports a thread starting and ending to the placing unit, which is how it knows who is least busy.
7. `picture` answers once it has asked for every row. The design counts cycles until that answer has come and the last cell is stored, then raises `finished`.

## How it works, a page a part

| Page | What is on it |
| --- | --- |
| [The core's turn](core.md) | The three stages of a turn, instruction fetch, the arithmetic, what a turn writes, parking and waking. |
| [Instructions](instructions.md) | The 16-bit encodings, the operations, how message words compile, own cells, blocks and records, and the words of a model's interface. |
| [Threads and scheduling](threads.md) | Names, the run queue, slices, creating and ending a thread, the placing unit, reports. |
| [Sending](sending.md) | From `with … send` to beats on the grid. |
| [Receiving and mailboxes](receiving.md) | Landing cells in the pool, filing messages, `receive`, limits and drops. |
| [Threads put away](threads-put-away.md) | More threads than slots: the thread table, the store, and the controller that puts a thread away and brings it back. |
| [The message network](network.md) | Messages as beats, node numbers, the grid's routers, leaf groups, and what each costs. |
| [Lanes and the farm](lanes.md) | The ring lane, the Mandelbrot lap, a lane as a node, groups of lanes. |
| [Memories and registers](memory.md) | Every memory and what a word of it holds, and whether it is LUT memory, block RAM or registers. |
| [Host and debug port](debug.md) | The host's registers, the message bridge, and the debug port's commands. |

## What a build states

A core is built from two things the application states. Its **kind** says what a program can reach and how big a thread is: the bits in a cell, the depth of the two stacks, how many cells of messages may wait for a thread, and the core's ports. Its **build** (`ForthBuild`) says how many threads run at once and what each memory is made of. A program cannot tell one build from another.

These are the sizes of the Mandelbrot example as the source states them, in `Benchmarks.fs` (`boardBuild`, `boardCellWidth`, `boardCores`, `boardSlots`) and `Mandelbrot.fs` (`boardShape`, `kindOf`). The other pages use them where they give a size.

| What | Value | Where it is stated |
| --- | ---: | --- |
| Bits in a cell | 32 | `boardCellWidth` |
| Cores | 16 | `boardCores` |
| Thread slots a core: threads that can run without being brought back first | 8 | `boardSlots` |
| Threads a core's table holds | 64 | `boardBuild.threads` |
| Cells for the stacks of threads that are put away | 1,024 | `boardBuild.store` |
| Data stack and return stack, cells a thread | 63 each | `kindOf`: `data`, `returns` |
| Cells of messages one thread may hold | 7 | `boardShape.mailbox` |
| Cells of messages a whole core may hold | 64 | `mailPool`, 8 a slot |
| Whole messages waiting to be filed | 2 | `boardShape.incoming` |
| Cells in a message a thread sends, destination not counted | 4 | `kindOf`: `message`. A send instruction can name 16 at most. |
| Beats waiting to leave a core | 128 | `kindOf`: `outgoing` |
| Bits of a name that say the node | 5 | `boardBuild.nodeBits` |
| Bits of a name that count reuse of a thread's number | 4 | `generationBits` |
| Cycles a thread may keep the core while another waits | 256 | `slice` |
| Reports that may wait a core | 8 | `boardBuild.reports` |
| Lanes, in groups | 104 in 4 | `boardShape` |
| Storer threads a core | 7 | `boardShape.storers` |
| Cells of the picture in one write | 4 | `cellsAWrite` |
| Picture | 16,000 × 16,000, 50 iterations | `gamePicture` |
| Fixed point: bits after the point | 28 | `boardFractionBits` |
| Clock asked of the board | 100 MHz | the KV260 board value |
| The lanes' own clock | none: one clock | `boardShape.lanesClock`; a shape that states one puts the farm on that clock |

## What runs where

| What | Where it has run |
| --- | --- |
| Cores, threads, messages on the grid, the placing unit, reports | On the KV260, in the Mandelbrot example and in the Minority Game on sixteen cores. |
| More threads than slots, with the thread table and its controller | On the KV260, in the Minority Game. |
| Sending and receiving beside the core | On the KV260, in the Minority Game. |
| Own cells in a block of an allocator, and a record for each kind of actor | On the KV260, in the Minority Game. |
| Blocks taken by a handle (`allocate`, `free`, `block@`, `block!`) and a block in use (`use`, `field@`, `field!`) | In the simulator. The Minority Game's cores on the KV260 are built with them, and that program uses none of these words. |
| Lanes as nodes, in groups, on the cores' clock or one of their own | On the KV260, in the Mandelbrot example. |
| The debug port and typed lines | On the iCEBreaker and the KV260. |
| The window: a model's interface and the workbench | In the simulator, and at a KV260 over the network. |
| The Mandelbrot example on the core as it is now | Not built for a board. Its measurements are of the build of 2026-12-13, whose cores had as many slots as threads. |

Not built: the store of stacks in UltraRAM, more than sixteen cores, a clock faster than 100 MHz for the cores, a view of a model's world in the window, and a word that makes any actor a group of others.

## Writing these pages

Each page is a markdown file in `docs/forth/`, and the site builds them with the rest of the documentation. A sequence diagram, a bit layout or a flow is a fenced block of a few lines of text (`seq`, `bits`, `flow`), drawn on the site by `site/diagrams.js` and readable as text anywhere else; `site/README.md` has the three formats. A change to the source that alters what a page says changes the page in the same piece of work. A measured number says what it was measured on and when.
