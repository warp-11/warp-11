# Getting started

From nothing to a model of your own in the window: start it, load a program, type at it, stop and step a thread, and then make two actors and give them a slider, a monitor, a plot and two buttons. Everything here runs in the simulator; no board is needed.

Source: `hdl/Warp11.ForthView/` (the window and its session), `hdl/Warp11.ForthView/examples/counters.fth` (the program of the second half), `hdl/Warp11.Forth/Compiler.fs` (the words).

## What you need

The .NET 10 SDK, and this repository. Commands are run from `hdl/`.

```sh
export PATH="$HOME/.dotnet:$PATH"     # if the SDK is not on the path already
cd hdl
```

## Start the window

```sh
dotnet run --project Warp11.ForthView.Desktop
```

The window is laid out as NetLogo's is. From the top:

- **Core** chooses which kind of core **Load** makes. Five are offered, all in the simulator: the Minority Game's core, which the window opens with; the same game on two cores in three forms, with a thread a trader, with a unit for the turns, and with one actor a core for its traders; and a plain core.
- **Interface** has the model's buttons, sliders, monitors and plots. **Info** shows the comment the program opens with. **Code** is the workbench: the program, and the core's threads.
- **The line at the bottom**, `observer>`, runs what is typed on one thread of the core, the observer. Above it is what the core and the window have said.

The window opens with the Minority Game loaded. Press **setup**, which makes eleven traders, then **go ↻**, which plays a round again and again: `ticks` counts up, the monitors change and the plot draws how many chose 1. In the simulator this game plays about two rounds a second. Press **stop go** and it ends at the next round.

## Load a program

The **Code** tab's left half is the program, and it can be edited there. **Load** makes a fresh core running what the editor holds; nothing runs until a word is started or a line is typed. A program that does not compile says why in the pane at the bottom, with the line, and the core that was there is left as it was.

A program in a file is opened from the command line, in the first core of the list:

```sh
dotnet run --project Warp11.ForthView.Desktop -- my.fth
```

To try plain Forth, choose **a plain core, in the simulator** in the Core list. It loads a sample of three words:

```forth
: square ( n -- n ) dup dup begin 1- dup while >r over + r> repeat drop nip ;

: count-up ( -- ) 0 begin 1+ again ;

: main ( -- ) ;
```

A program is definitions, and it needs a word called `main`, where a core starts; here it is empty, since the window starts words itself. The comment after a word's name, `( n -- n )`, is checked: the compiler refuses a word whose body takes or leaves a different number of cells.

## Type at it

A line typed at `observer>` runs on the observer's thread, and the window answers with `ok` and what is on that thread's stack. The stack stays from one line to the next. There is no `.` word; the stack is always shown.

| Typed | Answered | What happened |
| --- | --- | --- |
| `5 square` | `ok  25` | The line was compiled, written into the core's code and run. |
| `: twice ( n -- n ) dup + ;` | `ok  25` | A line that begins with `:` is a definition and is kept. Nothing ran, so the stack is as it was. |
| `twice` | `ok  50` | The new word, used. |
| `/threads` | `thread 0, waiting for a typed line` | A line that begins with `/` is the debugger's. `/help` lists them. |

## Stop, step and breakpoints

Under the editor are a box for a word and the buttons **Load**, **Start** and **Break**. **Start** makes a new thread that runs the word in the box. **Break** sets a break at that word's first instruction, and reads **Clear break** while one is set there. On the plain core the box already says `count-up`.

1. Press **Break**. The pane says `break at count-up`.
2. Press **Start**. A thread appears under **Threads** on the right, at `count-up`, `at a break`.
3. Choose it. Under **Thread** are its data stack, its return stack as places in the code, and the buttons **Stop**, **Step** and **Resume**.
4. Press **Step** four times. Each runs one instruction:

| After step | The thread is at | Data stack | Return stack |
| --- | --- | --- | --- |
| 1 | `count-up +1` | `0` | empty |
| 2 | `1+` | `0` | `count-up +2` |
| 3 | `1+ +1` | `0  1` | `count-up +2` |
| 4 | `count-up +2` | `1` | empty |

5. Press **Clear break**, then **Resume**. The thread is `running` and its count climbs.
6. Press **Stop**. It stays where it is until **Step** or **Resume**.

A place is a word and how far into it: `count-up +2` is the third instruction of `count-up`. A break is at a word's first instruction, so to stop in the middle of a long word, make the part of interest a word of its own. The same from the line: `/break word`, `/clear word`, `/stop 1`, `/step 1`, `/resume 1`, where the number is the slot.

## Make some actors

An actor is a thread that waits in `receive` and keeps what it knows in cells of its own. `hdl/Warp11.ForthView/examples/counters.fth` has two of them. Open it:

```sh
dotnet run --project Warp11.ForthView.Desktop -- Warp11.ForthView/examples/counters.fth
```

The actor's part of that program:

```forth
4 8 allocator room            \ blocks of 4 cells, 8 of them on the core

own boss                      \ who made this counter
own count                     \ what it has counted so far

: add ( amount -- )  count own@ +  count own! ;

: counter ( boss -- )
  room own-block  boss own!  0 count own!
  with self boss own@ send
  begin
    receive ( amount ) add
    with count own@ boss own@ send
  again ;

: hire ( -- name )  with self this-core spawn counter  receive ( name ) ;
```

| Source | What it does |
| --- | --- |
| `4 8 allocator room` | The core is built with a memory of 8 blocks of 4 cells, handed out by an allocator called `room`. |
| `own boss, own count` | Names for cells of a thread's own block, counted from 0. Each thread that takes a block has its own `boss` and `count`. |
| `room own-block` | This thread takes a block of `room` as its own. The block goes back when the thread ends. |
| `boss own!, count own@` | Write and read a cell of the thread's own block. |
| `with self this-core spawn counter` | Start a thread on this core running `counter`. The cells between `with` and the destination are the new thread's stack: here one cell, `self`, the name of the thread that is spawning. |
| `self` | The running thread's name, one cell. A name is what a message is sent to. |
| `with count own@ boss own@ send` | Send one message. The last cell before `send` is who it goes to; the cells between `with` and that are the message. |
| `receive ( amount )` | Wait for one whole message and leave its cells on the stack. The comment says how many cells the compiler is to count on. |

So `hire` starts a counter, and the counter's first act is to send its own name back; `hire` receives it and leaves it on the stack. From then on the counter waits for a poke, adds the amount to its count, and answers with the count. The pages on [own cells](instructions.md#own-cells-and-the-block-they-are-in), [sending](sending.md) and [receiving](receiving.md) have what each of these costs and how it is done.

## Connect them to the window

A model's interface is words of its program, written outside any definition. The rest of `counters.fth`:

```forth
1 10 1 1 slider amount        \ how much a poke adds
variable first                \ the first counter's name
variable second               \ the second counter's name
variable total                \ what the two counts add up to
variable ticks                \ pokes sent to each counter

monitor total
plot total
button setup
forever button go

: setup ( -- )  hire first !  hire second !  0 total !  0 ticks ! ;

: go ( -- )
  with amount @ first @ send
  with amount @ second @ send
  receive ( count ) receive ( count ) + total !
  ticks @ 1+ ticks ! ;
```

| Source | What the window shows |
| --- | --- |
| `1 10 1 1 slider amount` | A variable called `amount` and a slider that sets it: the least, the most, the step, and what it starts as. |
| `monitor total` | The variable `total`, read four times a second. |
| `plot total` | `total` drawn against the variable `ticks`, a point each time `ticks` moves. |
| `button setup` | A button that runs the word `setup` on the observer. A button called `setup` begins from a fresh core each time, keeping what the sliders are set to. |
| `forever button go` | A button that runs `go` again and again until it is pressed once more, when it ends at the end of a `go`. |

The actors and the window meet in variables. The observer is the thread the buttons and the typed line run on, so it is the observer that hires the counters, and the counters answer to it. `go` sends each counter the slider's amount, receives the two counts and stores their sum where the monitor and the plot read it. `ticks` is the variable a model counts its rounds in, by custom, as NetLogo's is.

Press **setup**, then **go ↻**, and move the slider: the line gets steeper.

![The Interface tab with the counters running: the buttons setup and stop go, ticks at 1130, the slider amount at 3, the monitor total at 4464, and a plot of total that turns steeper where the slider was moved.](../images/forth-start-interface.png)

*The counters running. The slider was moved from 1 to 3 part of the way along.*

A widget can also be added while the model runs. Typed at `observer>`, `monitor ticks` appears on the Interface tab at once; `total @` answers with the total on the stack.

## Look inside an actor

With `go` running, open the **Code** tab, put `add` in the word box and press **Break**. Within a round both counters reach `add` and stop there, and the model waits for them. Choose one:

![The Code tab with a break at add: two threads in the list, both at add and at a break; the chosen one shows data 3, return counter +9, and own cells boss 0 and count 3936.](../images/forth-start-break.png)

*Thread 1 at the break: the poke's amount on its data stack, where it returns to, and its own cells by name.*

Press **Clear break**, then choose each thread and press **Resume**. The observer hears from both and the model goes on.

## What to know

- **A model of your own is loaded into the Minority Game's core for now.** It is the core whose variables the window can read and set, so the Core list still says "the Minority Game's core" while it runs your program. The plain core has no variables: it refuses a program that declares one, and so has no sliders, monitors or plots.
- **The list shows the threads that are in a slot.** That core has two slots, and the counters' model has three threads: the observer and two counters. The one that is put away is not listed until it is brought back ([Threads put away](threads-put-away.md)).
- **Step does not get past a read of a named own cell** (`count own@`), as of 2026-12-17: the thread stays at that instruction, and the own cells shown for it are then not to be trusted. Use **Resume** there. Steps over every other instruction work, as in the table above.
- **`setup` pressed makes a fresh core.** What was typed at the observer since the last load is gone; what the sliders were set to is kept.
- **On a board** the same window reaches a core on a KV260 with `-- --board <address>`. What that needs is in `hdl/Warp11.ForthView/README.md`, and the Minority Game on sixteen cores is on [Agent models: how fast](agent-models.md).

## Where to go next

- [Instructions](instructions.md): every word and what it compiles to, [own cells and allocators](instructions.md#own-cells-and-the-block-they-are-in), [blocks taken by a handle](instructions.md#a-block-for-anything-else), [records](instructions.md#records-and-a-block-in-use), and [the interface words](instructions.md#the-words-of-a-models-interface).
- [Sending](sending.md) and [Receiving and mailboxes](receiving.md): what a message is and what it costs.
- [Threads and scheduling](threads.md): names, spawning and ending.
- [Host and debug port](debug.md): what **Stop**, **Step** and a break are in the core.
- [The foremen as a tree](agent-models.md#the-foremen-as-a-tree): a larger model's actors, with groups of them.
