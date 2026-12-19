# Threads put away

A core can hold many more threads than it has slots. A thread that is not running has its record and its stacks put away in memory that is not on the core's turn, and a controller beside the core brings it back into a free slot when it has a reason to run. Every core has the thread table. The controller, the store and the saved records are built only in a core whose table holds more threads than it has slots: with a slot for every thread nothing is ever put away, and a core built so is smaller (2,665 LUTs against 3,526 with four slots, 2,364 against 3,034 with two; the Minority Game's core with an actor a core, synthesised out of context for the KV260 on 2026-12-19).

Source: `hdl/Warp11.Forth/Layer.fs`: the `ThreadTable` record and what is built from it (`threads`), `StackLease`, and the block that begins "The controller beside the core". `LayerBench.fs` has the twin that follows a thread as it moves, and `LayerChecks.fs` the checks.

## Two sizes, and what the build states

| Setting of the build | What it is |
| --- | --- |
| `slots` | Threads that can be at work at once. A slot is a record, a data stack and a return stack; each slot's two stacks are memories of their own (`data_buffer_k`, `return_buffer_k`). |
| `threads` | Threads the core can hold, a power of two, the slots at least. A thread is known by its number, which is what its name carries, so its name does not change as it moves. |
| `store` | Cells the core has for the stacks of threads that are put away. It holds one thread's two stacks at least. |
| `stay` | Cycles a thread has its slot, at most, before it is marked as having had its stay. A thread so marked may be put away while it still has work, for one that waits. |

`ForthBuild.allBlock slots` gives a table of as many threads as slots (the next power of two, two at least), a store of `max 128 (16 * slots)` cells and a `stay` of 1,024. With as many threads as slots nothing is ever put away, and what this page describes is not built.

## A core, drawn

![One core: the turn runs the thread in one of a few slots, taking the next from the run queue; a controller beside it copies threads between the slots and a store; the thread table, the pool of messages, the ring of threads ready to come back and the store are not on the turn's path.](../images/forth-threads-put-away-1.svg)

*One core, drawn with more threads than slots. Every core is built this way.*

## Who runs

There are two questions, answered by two different parts.

### Which thread runs this cycle

This is among the threads that are in slots, and it is the turn's own answer ([Threads and scheduling](threads.md#the-run-queue)).

- **The turn runs one thread at a time, an instruction a cycle.** The thread in the third stage keeps the core for as long as nothing else wants it.
- **A thread that is ready and waiting is in the run queue**, a ring of slot numbers taken first in first out. When one waits there, the thread that is running gives way once it has had its slice (`slice`, 256 cycles by default) and goes to the back of the queue.
- **Three things go ahead of the queue**, and the running thread gives way to them at once: a thread a port has just woken with its answer, a thread being made, and a turn the controller borrows. A thread that waited for a multiply or a memory read is therefore back at work a few cycles after the answer comes.
- **A thread that must wait leaves the core by itself.** Waiting on a port, it is in no queue until the port wakes it. Sending, it waits in the sender's ring until its message is out. Waiting in `receive` with no mail, it is asleep until a message is filed for it, which wakes it the same way.

### Which threads have a slot

This is the controller's answer, and it is only asked when there are more threads than slots.

- **A thread keeps its slot until another needs one.** Nothing is put away while a slot is free.
- **Threads that are away and have a reason to run wait in the ready ring**, first in first out. A thread gets there when a message is filed for it while it is away, or when it is put away with work still to do.
- **When a slot is free** the controller brings back the first thread of the ready ring. A thread being made takes a free slot ahead of it.
- **When no slot is free** and a thread is waiting for one, the controller puts a thread away: one that is asleep if there is one, since it has nothing to do; failing that, one that has had its stay and is not in the middle of anything.

So a thread that only ever waits for messages costs a slot only while it handles one, and threads that compute without end share the slots in turns of about `stay` cycles at most. The two times are different sizes on purpose: giving way in the run queue costs nothing, so `slice` is short; being put away costs a copy out and a copy back, so `stay` is long.

## What the table and the controller are made of

None of these memories is read on the turn's path; the turn only writes some of them, as a thread starts, ends or takes a block. The sizes are worked out for a core of 4 slots, 1,024 threads, a pool of 1,024 cells, a store of 16,384 cells and 32-bit cells with stacks 63 deep.

| Memory | Words × bits | Addressed by | Holds |
| --- | ---: | --- | --- |
| `mail_pointers` | 1,024 × 34 | thread | A thread's mailbox (head, tail, count, and whether it waits for mail), and two marks above it: the thread is away, and it is in the ring of those ready. |
| `generations` | 1,024 × 5 | thread | Whether the number has a thread, and its generation count. |
| `thread_place` | 1,024 × 3 | thread | Whether the thread is in a slot, and which. Read when a message is handed to a thread asleep in its slot, to wake the right one. |
| `thread_block` | 1,024 words, as wide as the program's allocators need | thread | Where the thread's own block is, and the block it has in use. |
| `number_ring` | 1,024 × 14 | its own head and tail | Numbers given back, each with the generation count its next thread has. A number never used is given before one given back. |
| `thread_saved` | 1,024 × 76 | thread | The record of a thread that is away, without its number (62 bits), and where its stacks' last cell is in the store (14 bits). |
| `ready_ring` | 1,024 × 10 | its own head and tail | Threads that are away and have a reason to run. |
| `stack_store` | 16,384 × 46 | a cell's place | A cell of a stack that is put away, and the place of the cell saved before it. Free cells are a list threaded through the same places. |

Three settings of the build say what each is made of: `tables` places `mail_pointers`, `generations`, `thread_place`, `thread_block` and `thread_saved`; `ring` places `number_ring` and `ready_ring`; `stackStore` places `stack_store`. Each is block RAM or LUT memory. A build with a few dozen threads a core wants the tables in LUT memory, where a word a thread is a handful of LUTs, and the store in block RAM.

Beside the memories the controller keeps a few registers for each slot: whether a thread is in it and which (`slot_k_occupied`, `slot_k_number`), whether that thread is asleep (`slot_k_asleep`), whether it has had its stay (`slot_k_ripe`), and whether a fault has stopped it there (`slot_k_stuck`).

```bits
title: A word of mail_pointers, for a pool of 1,024 cells
33 | queued | the thread is away and in ready_ring
32 | away | the thread is in no slot
31 | waiting | the thread is asleep in its slot, in receive with no mail
30:20 | count | cells of messages waiting
19:10 | tail | the last of them in the pool
9:0 | head | the first
```

Only the mailbox machine writes this word, one event at a time, so whether a thread is in a slot, away, or on its way back is settled in one place and a message can never be handed to a slot its thread has left.

### Who has a slot's stacks

Each slot's data stack and return stack are memories of their own, so that one slot's stacks can be worked on beside the core while the turn uses another's. Three machines do that, each for a thread that is not in the turn:

| Machine | What it has | Signals | While |
| --- | --- | --- | --- |
| The controller | Both stacks of a slot, to read and to write | `away_owns`, `away_slot`, `away_stack_at`, `away_cell` | It copies a thread's cells out to the store or back in. |
| The sender | The data stack of a slot, to read | `send_holds`, `send_slot`, `send_stack_at`, `send_read` | It puts the message of the thread parked there into the queue that leaves the core ([Sending](sending.md)). |
| The mailbox machine | The data stack of a slot, to write | `deliver_writes`, `deliver_slot`, `deliver_at`, `deliver_cell` | It writes a message onto the stack of the thread parked there in `receive` ([Receiving and mailboxes](receiving.md)). |

The last two are a `StackLease` each in the source, and `readApart` and `writeApart` take a list of leases beside the controller's own takeover. For each slot's memory, the place and the cell are a lease's while it holds that slot, the controller's while it owns that slot, and the turn's otherwise. So two machines can have two different slots in the same cycle. A thread parked in a send, or having a message written to its stack, keeps its slot: the controller takes only a thread that is asleep with no mail or one it stops at its turn, as the next section says.

## Putting a thread away

The controller puts a thread away only when a slot is needed and none is free: a thread in `ready_ring` has no slot, or a thread is being made. It chooses a thread that is asleep if there is one, and failing that one that has had its stay.

```flow
A slot is needed :: ready_ring holds a thread or a thread is being made, and no slot is free -> Asleep? :: the lowest slot whose thread is in receive with no mail -> Mailbox machine :: marks it away, if it is still asleep with no mail -> A borrowed turn :: the slot's record is read through the turn's stages -> Copy :: its stacks' cells into the store -> Done :: its record into thread_saved; the slot is free
No thread asleep :: the lowest slot whose thread has had its stay -> Stopped :: as it next comes to its turn, with no instruction half done -> Mailbox machine :: marks it away and ready -> Copy :: as above -> Done :: as above
```

- **A thread asleep** is in `receive` with its mailbox empty. The mailbox machine is asked to mark it away, and does so only if that is still true (`mail_leaves`); a message that came first leaves it where it is (`away_stayed`). Once marked, a message for it joins its mailbox and puts it in `ready_ring`.
- **A thread that has had its stay** has work to do, so it is stopped (`away_stopped`) as it arrives at the third stage and goes into `ready_ring` at once. It is not stopped at a turn that takes an answer it waited for: from a socket, a window or a stream, from the sender that had its message, or from the mailbox machine that wrote a message onto its stack. Nor is it stopped while it holds a claim, which is a stream out whose fields it has put: a claim is kept by slot, and the thread may come back in another.
- **The stay is counted for the whole core.** One counter (`stay_left`) counts `stay` cycles over and over, and each time it runs out every thread then in a slot is marked as having had its stay (`slot_k_ripe`). A thread is therefore marked within about `stay` cycles of taking its slot, and often sooner.
- **The copy** is two cycles a cell: the cell is read from the slot's stack memory, which is the controller's for as long as it copies, and written to the store with the place of the cell before it. The data stack goes first and the return stack after, so the cells come back last first.
- **The store must have room** for one thread's two stacks at their deepest (`store_roomy`); until it has, nothing is put away and the thread that wants a slot waits.
- **Some threads are passed over**: one a fault has stopped in its slot, and, in a build with the debug port, one the debugger has stopped or that is at a break ([Host and debug port](debug.md)).
- **A thread that never sleeps** still gets its turns: with more such threads than slots, each has a slot until its stay is marked and is put away for the next.

Nothing is put away while a slot is free, so two threads on two slots never move.

## Bringing a thread back

```flow
ready_ring :: its first thread, and a free slot taken -> Mailbox machine :: marks it back -> thread_saved :: its record and where its cells are; thread_block, where its blocks are -> Copy :: the cells into the slot's stacks, each given back to the store -> A borrowed turn :: the record written to the slot, the slot into the run queue
```

The thread carries on from the instruction it was at. One that was asleep runs its `receive` again and finds the message that woke it. The borrowed turn is the one the debug port would take, and the controller uses its path (`debug_take`, `debug_resumed`). A core that has the debug port as well shares that turn between the two: [Host and debug port](debug.md).

A thread being made needs a slot too, and goes ahead of a thread being brought back.

## What a thread keeps: its own cells

An actor is a thread that waits in `receive`, and what it keeps from one message to the next is in cells a program declares with `own`. They are a block of a memory on the core (`own_cells`) that the thread takes from an allocator (`own-block`), and they stay there when the thread is put away: the controller copies the data stack and the return stack and knows nothing of the block. A slot's registers say where its thread's block is (`block_at_k`, `block_has_k`, `block_of_k`), and are loaded from `thread_block` by the thread's number when the thread is brought back. The block a thread has in use is kept the same way (`use_at_k`, `use_has_k`, `use_of_k`). How a program takes a block and reads and writes it is on [Instructions](instructions.md).

So what a swap copies is what the thread has on its two stacks at the moment it is put away, which for an actor asleep in `receive` is little.

## What it costs

Measured in the simulator on 2026-12-16, on the Minority Game with 501 traders on sixteen cores of four slots, about 31 traders a core ([Agent models: how fast](agent-models.md)). The figures are for one core over one tick of the game:

| A core, a tick | Measured |
| --- | ---: |
| Cycles a tick | 3,706 |
| Times a thread is put away, and as many brought back | 58.2 |
| Cells a swap copies | 0.9 |
| The controller's cycles for a thread out and back | 21.9 |
| The controller busy | 34% of the tick |
| The core idle, waiting on a swap | 211 cycles |

Of the 21.9 cycles, about 15 are the steps that do not depend on how much the thread holds: the borrowed turn, the mailbox machine's mark and the saved record. The rest is the copy, two cycles a cell each way. The copying happens beside the turn, which runs the threads in the other slots meanwhile.

In area, a core alone has been synthesised only in the build of 2026-12-14, before `send` and `receive` were one instruction each and before own cells were a block. Out of context for the KV260's part, with 32-bit cells, stacks 63 deep in LUT memory and the other memories block RAM:

| Core | LUTs | Flip-flops | Block RAM tiles | Slowest path |
| --- | ---: | ---: | ---: | ---: |
| 2 slots, 256 threads, a store of 4,096 cells | 1,961 | 1,290 | 14 | 5.12 ns |
| 4 slots, 1,024 threads, a pool of 1,024 cells, a store of 16,384 | 2,604 | 1,548 | 31.5 | 4.85 ns |
| 8 slots, 256 threads, a store of 4,096 cells | 3,211 | 1,780 | 14 | 4.64 ns |

The LUTs and flip-flops grow with the slots, because each slot's stacks are memories of their own, steered between the turn, the controller and the two leases. The tiles are the store and the tables, which the build sizes. Whole designs of sixteen cores as they are now are on [Agent models: how fast](agent-models.md).

## How it is checked

The bench's twin follows each thread by its number. When the core puts a thread away, the record it has taken must be the twin's. When it brings one back, the record and every cell of both stacks in the slot must be the twin's (`sameThread` in `LayerBench.fs`). Every instruction is compared as well. The layer's checks of threads and messages run on five builds: four with as many threads as slots, where nothing need move, and one with 64 threads on 4 slots. Beside those:

- Twelve threads keep a count of their visits on their own stacks while a token goes round them; on 4 slots they are put away and brought back all the way round.
- Six tokens at once round the same twelve, so that threads with work are stopped and put away; no thread misses a visit.
- A thread is made while three sit asleep and a fourth runs: a sitter is put away to make room, and each sitter is still reached by its name.
- Two threads on two slots are never put away.
- Threads that keep cells of their own in a block, beside threads that ask a socket without end, on nine builds: stacks and blocks in block RAM and in LUT memory, slices of 0, 1 and 2, and tables of 16 threads on 2 and 4 slots, where a thread is put away and brought back and finds its cells.
- Seventy threads come and go through a table of sixty-four numbers, and a child made after them is reached by its name.
- With the debug port, five threads that never sleep take turns on two slots; two that reach a break keep their slots, and let go, all five take turns again.
- The whole Minority Game on one core: an observer and 21 traders, each trader a thread with cells of its own, play six rounds on 2 slots and on 4. After every round the history and the count are the game's as written in F#, and at the end so is every trader's score.

## Status

**On a board.** The thread table, the controller and the store run on the KV260 in the Minority Game: one core of 4 slots holding 101 traders (2026-12-14), and sixteen cores of 4 slots holding 501 traders between them (2026-12-16), the sixteen with own cells in a block. Every run was held to the same game written in F#. The figures are on [Agent models: how fast](agent-models.md).

**Not built.**

- **Making a thread straight from its message**, as a stack already put away. A thread is made a beat a turn in a slot.
- **The store in UltraRAM.** It is block RAM or LUT memory, by the build.
- **A quicker copy.** Two cycles a cell each way, one thread at a time.
- **A better choice of whom to put away.** The lowest slot that qualifies is taken, not the one longest idle.
- **A sign that the store is full.** A full store makes threads wait, and nothing says so.
- **A thread that is put away, seen by the debugger.** The debug port reads the threads that are in slots; one in the store has no slot to be read from.
