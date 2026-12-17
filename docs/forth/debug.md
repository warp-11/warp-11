# Host and debug port

How a program on the host reaches a design: plain registers for the Mandelbrot example, and for a design with the debug port a bridge that carries messages to a core's debug port, which can write code, start, stop, step and read threads.

Source: `hdl/Warp11.Forth/Mandelbrot.fs` (`MandelbrotIo`), `OnBoard.fs`, `Repl.fs`, `Layer.fs` (the debug port: the block that begins "The debug port: one command at a time, each a message"), `MinorityCores.fs` (`designOf`), `hdl/Warp11/Messages.fs` (`messageBridgeOver`).

The debug port and typed lines run on the iCEBreaker and the KV260. Stop, step and breakpoints are checked in the simulator, in a core with as many threads as slots and in one with more (`LayerChecks.fs`).

## Three kinds of build

|  | Mandelbrot example | REPL design | A model with the debug port |
| --- | --- | --- | --- |
| Cores | 16, each built holding the program | 1, built holding `: main ;`; everything else is typed | The Minority Game: one core (`Minority.workbenchDesign`) or several (`MinorityCores.designOf`), each built holding every word of the model's program |
| Debug port | None (`debug = false`). The code is a read-only memory. | Yes. The code memory can be written: 256 instructions on the iCEBreaker, 1,024 on the KV260. | Yes, on every core. 1,024 instructions. |
| What the host has | A start pulse, counts to read, the picture in its own memory | The bridge's eight registers and `fault` | The bridge's eight registers, `fault`, `undelivered`, and four registers that read and set the program's variables. The one-core design also has four counts of what the observer has said (`rounds_said`, `last_history`, `last_ones`, `scores_said`). |
| Cell | 32 bits | 16 bits | 32 bits |

On the KV260 a design's registers are an AXI-Lite slave at base `0xB0000000`. On the iCEBreaker the same register map is reached over the UART. The host reads the map from the build, so it has no numbers of its own.

## The Mandelbrot example's registers

| Name | Direction | What it is |
| --- | --- | --- |
| `start` | host writes, a pulse | Clears the counts and starts the program's first thread. |
| `cycles`, `cycles_high` | host reads | Cycles since `start`, 64 bits, stopped when the run finishes. |
| `stored` | host reads | Cells of the picture that have reached memory. |
| `finished` | host reads | The program has answered and every cell is stored. |
| `fault` | host reads | A thread overran a stack and was stopped. Stays up. |
| `undelivered` | host reads | A message was for a node, a lane or a thread that is not there. Stays up. |
| `lanes_working`, `lanes_no_row`, `lanes_blocked`, `lanes_row_end` | host reads, measured build only | Lane-cycles spent each way, summed over the run, each with a `_high` half. |
| `farm_held`, `farm_sent` | host reads, measured build only | Cycles a group had a beat leaving that was held, and that was taken, summed over groups. |
| `cores_refusing`, `cores_taking` | host reads, measured build only | Core-cycles with a beat arriving that was not taken, and that was. |
| `stores_waiting`, `writer_held`, `writer_taking` | host reads, measured build only | Core-cycles with a store the writer had not taken, cycles the stream to the picture was held, and cycles it moved a cell. |

```seq
actors: h=Host program | r=Registers | d=The design | m=Host memory
h -> r : write start
r -> d : one cycle of start: counts cleared, picture_running up, the starter sends its two beats
note d : the run
d -> m : 8,000,000 cells written through the AXI master
h -> r : read finished, until it is 1
h -> r : read cycles, cycles_high, stored, fault, undelivered
h -> m : read the picture
```

*All the host does for the Mandelbrot example. It takes no part in the run between the two.*

## The message bridge

`messageBridgeOver` is the host's end of a network of messages: it sends a cell for each register write and holds one arriving cell at a time for the host to read.

| Register | Direction | What it is |
| --- | --- | --- |
| `send_cell` | host writes | The cell to send next. |
| `send` | host writes, a pulse | Send `send_cell`, with more of the message to come. |
| `send_last` | host writes, a pulse | Send `send_cell` as the message's last. |
| `send_ready` | host reads | The last cell sent has gone and another may be sent. |
| `arrived` | host reads | A cell of an arriving message is waiting. |
| `arrived_cell`, `arrived_last` | host reads | The waiting cell, and whether it is its message's last. |
| `take` | host writes, a pulse | The waiting cell has been read; let the next come. |

In a design with one core the bridge is wired straight to the core's debug port with no router: the host is node 0 among the debug ports and the core is node 1. In the REPL design the core's ordinary message ports are tied off, since there is no other node.

In a design with several cores the debug ports are on a grid of their own, apart from the grid the program's messages are on. The host's bridge is node 0 of it and core *k* is node *k* + 1. The host keeps a session for each core and one console over them all.

A core that is telling of a break takes no command until the break has been taken from it. So while the host waits to send a cell, it takes and keeps whatever arrives (`MessageLink.Send`).

## The program's variables

A model's design puts the program's variables in a memory that the first core reaches as its `data` window and the host reaches by four registers (`OnBoard.variablesBehind`), so the host reads and sets them while the core runs. Each variable starts as the program says. When the host and the core write in the same cycle the host's write goes first and the core's waits a cycle.

| Register | Direction | What it is |
| --- | --- | --- |
| `variable_at` | host writes | Which word of the variables the host means. |
| `variable_word` | host writes | The word to write there. |
| `variable_write` | host writes, a pulse | Write `variable_word` at `variable_at`. |
| `variable_read` | host reads | The word at `variable_at` now. |

## The debug port's commands

A command is a message of up to five cells: `[the core's debug address; who to answer; operation; first; second]`. The port takes one command at a time (`debug_state`: 0 reading a command, 1 acting, 2 waiting for a borrowed turn, 3 sending an answer).

A command names a thread by the slot it is in. A core has more threads than slots when its table is larger ([Threads put away](threads-put-away.md)), so the host finds a thread's slot by reading each slot and looking at the thread number in the answer.

| Operation | Name | First | Second | What the core does | Answer |
| ---: | --- | --- | --- | --- | --- |
| 1 | write code | address | instruction | Writes the code memory. | none |
| 2 | start | address |  | Sends its own thread creator `[this core; address]` through `debug_start`, which joins the inbox merge like any message. | none; the new thread says where it is by running a break |
| 3 | resume at | slot | address | Borrows a turn for the slot, rewrites its record with the program counter at the address and the awaiting bit clear, and puts it in the run queue. | none |
| 4 | read | slot | index | Borrows a turn that reads the slot's record and the cells at `index` of its two stacks, and changes nothing. With the top bit of `index` up, the data cell is instead the cell at that place of the thread's own block ([Instructions](instructions.md)). | eight cells: who to answer, program counter, top, data pointer, data cell, return pointer, return cell, state |
| 5 | stop | slot |  | Sets the slot's bit in `debug_stops`. At its next turn the thread is held and drops out of the run queue, which `debug_dropped` records. | none |
| 6 | resume | slot |  | Clears the stop bit, waits out the turns already under way, and if the thread had dropped out borrows a turn to put it back in the run queue. | none |
| 7 | step | slot |  | Arms one turn for the slot past its stop bit (`debug_step_armed`), and rejoins it as resume does. The thread runs one instruction and is held again. | none |
| 8 | run in place of | slot | instruction | Borrows a turn that clears the thread's awaiting bit and puts it in the run queue. At the slot's next turn the given instruction runs in place of the one fetched (`debug_substitutes`). This is how a thread goes on past a break the host wrote over an instruction. | none |
| 9 | freeze setting | 0 or 1 |  | With it on, a cycle of the `freeze` input stops the run queue being popped. A parent wires every core's `breaking` to every core's `freeze`, so one break stops all cores that have the setting on. | none |
| 10 | unfreeze |  |  | Lets a frozen core's run queue go again. | none |

```bits
title: the state cell of a read's answer, in a cell of 16 bits
15 | block | The thread has a block of its own.
14:2 | thread | The number of the thread the slot holds.
1 | alive | The slot holds a thread.
0 | awaiting | The thread is parked: it waits on something outside the core, or it is at a break.
```

**A break.** When a thread runs `break` the core sends, unasked, `[who to answer; 0xB; the thread's name; its program counter]` to whoever sent the last command. A break parks the thread as any external instruction parks one ([The core's turn](core.md)), with nothing to wake it but a command. One break is remembered at a time (`debug_broke`); a second thread that reaches a break before the first has been told of tries again until there is room.

## A typed line

```seq
actors: u=Person | h=Host session | b=Bridge registers | d=Debug port | t=The line's thread
u -> h : 2 3 + .
note h : the line is compiled on the host as a word that ends in break, after everything kept so far
h -> b : write code, a command for each instruction that differs from the core's
b -> d : [core; host; 1; address; instruction] for each
d -> d : code memory written
h -> b : resume at [core; host; 3; slot; address of the line's word]
b -> d : five cells
d -> t : a borrowed turn rewrites the record; the thread joins the run queue
t -> t : runs the line, an instruction a cycle
t -> d : break: the thread parks
d --> b : [host; 0xB; name; program counter]
b --> h : four cells, taken one at a time
h -> b : read [core; host; 4; slot; index] for each cell of the stack
d --> h : eight cells each
h --> u : the stack
```

*One line at the REPL. The thread is kept from line to line with its stack; each line's code is written over the last.*

What a line is decides what the session does with it (`Session.Begin`):

- A line that begins with a colon is a definition. It is laid in the core's code and kept.
- A line that declares (`variable`, `constant`, or a word of a model's interface: `slider`, `monitor`, `plot`, `button`) is added to the source. It lays no code, so it may be typed while a line runs.
- Any other line runs on the session's thread.

The first line that runs also makes the thread: the session lays a word that is only `break`, sends start at it, and waits for the break to learn the new thread's slot. While it does, it turns off the freeze setting of every core that has it on, and turns it on again afterwards. The session knows its thread by number and finds its slot again before each line, since a thread that has slept may have been put away and brought back into another slot.

## Stop, step and breakpoints

```seq
actors: h=Host session | d=Debug port | q=Run queue | t=Thread in slot n
h -> d : stop n (5)
d -> d : debug_stops[n] set
q -> t : next turn for n
note t : debug_stop_held: the turn does nothing and the thread is not put back; debug_dropped[n] set
h -> d : read n (4)
d --> h : where it stopped, its top, its pointers
h -> d : step n (7)
d -> d : debug_step_armed for n; waits four counts for turns under way to settle
d -> q : borrowed turn puts n back
q -> t : turn passes the stop bit once: one instruction runs
note t : held again at the turn after
h -> d : resume n (6)
d -> d : stop bit cleared
d -> q : borrowed turn puts n back
note t : runs as before
```

*Stop, read, step, resume. A borrowed turn is a turn the debug port takes through the core's first stage, ahead of the run queue and behind a woken thread and one being made.*

A breakpoint is set by the host alone: it remembers the instruction at an address and writes `break` over it (operation 1). When a thread stops there, continuing it is operation 8 with the remembered instruction, so the break stays in place for the next thread. Clearing the breakpoint writes the instruction back. A thread stopped at a `break` of the program's own is continued by resuming it at the instruction after (operation 3).

At the console a line that begins with `/` is a debugger command (`Console.Run`). Nothing in it is compiled and it costs the core no instruction. With several cores one is current, and typed lines and commands are for it.

| Typed | What it does |
| --- | --- |
| `/core n` | Makes core *n* the current one. |
| `/threads` | Lists the threads in the core's slots, each with where it is. |
| `/start word` | Lays the word in the core's code if it is not there, and starts a thread on it. Says the thread's slot. |
| `/stop n` | Keeps the thread in slot *n* from running, from its next turn. |
| `/resume n` | Lets a stopped thread run. |
| `/step n [count]` | Lets a stopped thread run one instruction, or `count` of them, and shows it. |
| `/read n` | Shows the thread in slot *n*: where it is and its two stacks. |
| `/break word [count]` | Sets a break at the word's first instruction, or `count` instructions into it. |
| `/clear word [count]` | Takes that break away. |
| `/wait` | Waits up to five seconds for a thread to reach a break, and says which. |
| `/continue [n]` | Lets a thread at a break go on: the one that stopped last, or the one in slot *n*. |
| `/freeze on`, `/freeze off` | Sets every core's freeze setting. |
| `/release` | Lets frozen cores run. |

The Stop, Step, Resume and Break buttons of the workbench window send the same operations ([Getting started](getting-started.md)).

### A stopped thread keeps its slot

Every core has a thread table, and a controller that puts threads away and brings them back when the table holds more threads than the core has slots ([Threads put away](threads-put-away.md)). The controller borrows the same turn the debug port borrows, so a core with the debug port has two borrowers. The rule between them is that a thread the debugger has stopped keeps its slot until it is let go.

- **One borrower at a time.** Each has wires of its own (`debugger_take`, `away_borrow_take` and the rest), and the turn's `debug_take`, `debug_slot`, `debug_kind` and `debug_stop_held` are made of the two. `borrowed_by_away` remembers whose the turn in flight is, so that its end is told to the right one.
- **A command that touches a slot waits for the controller to be idle, and holds it off until the command is done** (`debug_of_slot`, `debugger_busy`, `away_is_idle`): operations 3 to 8. A command that starts a thread does neither, since the thread creator may need the controller to make room for it. A command that writes code does neither.
- **A slot is pinned** (`slot_k_pinned`) while its thread is stopped by the debugger (`slot_k_stopped`) or is at a break (`slot_k_at_break`). The two are kept apart: letting a thread go from a break takes two commands, and the first must not leave it nobody's while it still waits there. The controller passes a pinned slot over when it chooses whom to put away, and gives up a thread it had chosen if that thread becomes pinned first.
- **A thread continued from a break stays pinned until it has run the instruction given it in the break's place.** That instruction waits on the slot, not the thread; a thread put away before it ran would leave it for the next thread into the slot.
- **Where the debugger and the controller would stop the same thread at the same turn, the thread is the debugger's.**
- **Whether a slot holds a thread**, as a read's answer says it, comes from the controller's own record of its slots.
- **A break that many threads reach fills the slots** with stopped threads, and nothing else runs until one is let go.

In a core with no debug port the borrowed turn is the controller's alone.

## The debug port's own state

| Name | Size | Made of | Holds |
| --- | ---: | --- | --- |
| `debug_stops` | slots × 1 | as the build's `tables` setting says | A stop bit a slot. |
| `debug_dropped` | slots × 2 | the same | Whether the slot's thread fell out of the run queue while stopped, and beside it whether the slot held a thread. |
| `debug_state`, `debug_at`, `debug_settle` | 2, 3 and 3 bits | Registers | What the port is doing, which cell of a command is next, and the count a resume or a step waits out. |
| `debug_reply_to`, `debug_operation`, `debug_first`, `debug_second` | 4 cells | Registers | The command being acted on. |
| `debug_out_0` to `debug_out_7`, `debug_out_count`, `debug_out_at` | 8 cells and two counts | Registers | The answer being sent. |
| `debug_broke`, `debug_broke_name`, `debug_broke_pc` | a bit and 2 cells | Registers | The break waiting to be told of. |
| `debug_sub_armed`, `debug_sub_word`, `debug_sub_slot` | a bit, 16 bits and a slot | Registers | The instruction to run in place of a slot's next. |
| `debug_step_armed`, `debug_step_slot` | a bit and a slot | Registers | The slot armed for one turn. |
| `debug_freezing`, `debug_froze` | 2 bits | Registers | The freeze setting, and whether the core is frozen. |
| `slot_k_stopped`, `slot_k_at_break` | 2 bits a slot | Registers | Why a slot is pinned. |
| `borrowed_by_away` | 1 bit | Registers | The turn borrowed last was the controller's. |

## Known problems

As of 2026-12-17, in the simulator:

- A step does not get past a read of a named own cell. The thread stays at that instruction.
- A read of that thread's own cells then returns the wrong cell.
