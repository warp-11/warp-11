# Threads and scheduling

A thread has a number in its core's thread table and, while it is at work, a slot of the core's memories. The core holds no thread of its own: each turn it is handed a slot, runs instructions for the thread in it, and writes the slot back. This page says what a slot holds, how a slot gets its turn, and how threads are made and ended.

Source: `hdl/Warp11.Forth/Layer.fs` (the run queue, the free slots, the thread creator, reports, the slice), `hdl/Warp11.Forth/Placer.fs` (the placing unit), `hdl/Warp11.Forth/Cluster.fs` (how they are wired), `hdl/Warp11.Forth/Ports.fs` (`NameLayout`).

The sizes on this page are those `boardBuild` states in `hdl/Warp11.Forth/Benchmarks.fs`: 32-bit cells, stacks 63 deep, 16 cores, 8 slots a core, a table of 64 threads a core, 5 node bits and 4 generation bits.

## What a thread is

A core has 8 slots here, numbered 0 to 7 (`build.slots`, a power of two because the rings wrap by overflow, and two at least). A thread in a slot has these things. The first five are the slot's, addressed by the slot number; the rest are the thread's, addressed by its number in the table:

| Part | Memory | Kind in `boardBuild` | What it holds |
| --- | --- | --- | --- |
| Record | `records`, 8 words of 68 bits | LUT memory | The program counter, the top of the data stack, both stack pointers, whether the thread waits for an answer, the generation count its number has, and its number. |
| Data stack | `data_buffer_0` to `data_buffer_7`, a memory a slot, each 64 words of 32 bits | LUT memory | Every cell of the data stack under the top (a depth of 63). A memory a slot, so that a machine beside the core can have one thread's stack while the turn works on another's. |
| Return stack | `return_buffer_0` to `return_buffer_7`, each 64 words of 32 bits | LUT memory | The return stack (a depth of 63). |
| Answer | `answers`, 8 words of 33 bits | LUT memory | What a port handed back when it woke the thread: a cell, or a cell for each field of the kind's widest stream in, and one bit above. For a received message the cell is the message's last, and the bit says the message had as many cells as the `receive` says. |
| Blocks | `block_at_k`, `block_has_k`, `block_of_k` and `use_at_k`, `use_has_k`, `use_of_k`, a set a slot | Registers | Where the thread's own block is, and the block it has in use. |
| Mailbox | `mail_pointers`, a word a thread: 64 words of 22 bits, into a pool of 64 cells the core's threads share | LUT memory | Head, tail and count of the thread's chain of waiting cells, whether the thread is waiting on `receive`, and two marks for a thread that is put away. See [Receiving and mailboxes](receiving.md). |
| Generation | `generations`, a word a thread: 64 words of 5 bits | LUT memory | The number's generation count and one bit that says a thread with that number is alive. Read when a message is filed. |
| Place | `thread_place`, a word a thread: 64 words of 4 bits | LUT memory | Whether the thread is in a slot, and which. |
| Own cells | A block of `own_cells`, the memory the program's allocators give blocks of | Block RAM | The cells a program declares with `own`. The thread takes the block with `own-block`, and the block goes back to its allocator when the thread ends. They are not part of either stack. See [Instructions](instructions.md) and [Threads put away](threads-put-away.md#what-a-thread-keeps-its-own-cells). |

The record is 62 bits and the thread's number above them: `recordWidth = baseWidth + numberBits`, where `baseWidth = addressWidth + cellWidth + dataBits + returnBits + 1 + generationBits` = 13 + 32 + 6 + 6 + 1 + 4. With a table of 64 threads the number is 6 bits and the record 68.

```bits
title: A thread's record (a word of records), for a table of 64 threads
67:62 | thread | the number of the thread in the slot (thread_number)
61:58 | generation | the count the thread's number had when the thread was made; one is added when the thread ends
57 | awaiting | the thread parked on a port and its instruction runs again with the answer
56:51 | return pointer | cells on the return stack
50:45 | data pointer | cells on the data stack under the top
44:13 | top | the top of the data stack
12:0 | pc | the address of the next instruction
```

## A thread's name

A thread is named by one cell. The same cell is a message's destination, so naming a thread and addressing a message to it are one thing. `self` pushes the running thread's name (`own_name`).

```bits
title: A thread's name in a 32-bit cell (NameLayout), for a table of 64 threads
31:27 | node | the number of the thread's core among the messages
26:11 | - |
10 | creator | zero for a thread
9:4 | number | the thread's number in its core's table; it does not say which slot the thread is in
3:0 | generation | the number's generation count when the thread was made
```

The core itself has an address with the creator bit set and zero under it (`own_core`, also the core's `address` output). A message sent there makes a thread. `this-core` pushes it.

```bits
title: A core's own address: its thread creator
31:27 | node | the core's number among the messages
26:11 | - |
10 | creator | one: the message is for the thread creator and no thread
9:0 | zero | not read by the creator
```

The widths are checked when the core is built: generation, number, creator bit and node together (4 + 6 + 1 + 5 = 16 bits) must fit a cell.

## The thread table

Every core has a thread table. A build states `threads` beside `slots` (`ForthBuild.threads`, a power of two, the slots at least). A thread is known by its number in the table and not by the slot it is in, so its name does not change if it moves.

`ForthBuild.allBlock slots` gives a table of as many threads as slots (the next power of two, two at least), a store of `max 128 (16 * slots)` cells and a `stay` of 1,024. With as many threads as slots nothing is ever put away. A build that states more threads than slots holds them by putting a thread that is not running away and bringing it back, which a controller beside the core does: [Threads put away](threads-put-away.md). The least a core may have is two slots and a table of two threads.

What the table is made of:

| What | How it is kept |
| --- | --- |
| The number field of a name | The thread's number, as wide as the table needs. |
| A slot's record | The thread's number above the generation count (`thread_number`). |
| `mail_pointers`, `generations` | A word a number. |
| Where a thread is | `thread_place`, a word a number: whether the thread is in a slot, and which. Read when a message is filed, so the thread that waits for it is woken, and its stack written, in the right slot. |
| Where a thread's blocks are | `thread_block`, a word a number: the thread's own block and the block it has in use. Written when the thread takes one, and read into the slot's registers when the thread is brought back. |
| Free numbers | `number_ring` and `number_fresh`. A number never used is given before one given back, and the ring gives back the longest gone first, each with the generation count its next thread has. So a name is as old as it can be before its number has a new thread. |
| Making a thread | Needs a free slot and a free number (`number_there`); the number and its count are kept in `build_number` and `build_generation`. |
| A thread's mailbox given back | When the thread ends: the end is also the mailbox machine's reset event, and waits for the machine to be idle (`end_waits`). |
| The stacks | Each slot's two stacks are memories of their own (`data_buffer_k`, `return_buffer_k`), all read at the place and the slot's taken. The controller has a slot's two stacks while it copies them. A machine that sends or delivers a message has the data stack of the thread parked in a slot (`StackLease`): [Threads put away](threads-put-away.md#who-has-a-slots-stacks). |
| Threads that are put away | `thread_saved`, `ready_ring` and `stack_store`: [Threads put away](threads-put-away.md#what-the-table-and-the-controller-are-made-of). |

None of the table's memories is read on the turn's path. A core with the debug port has the table and the controller as every core has, and the debug port and the controller share the borrowed turn: [Host and debug port](debug.md).

## What the generation count is for

A number is used again after its thread ends, so a name kept by another thread could reach whoever has the number next. The generation count prevents that. When a thread ends, its number's count goes up by one. A message is delivered only if the generation in its destination equals the number's count and the number's alive bit is set. Otherwise it is dropped when it is filed, `undelivered` goes up, and the core reports it. The check is described on [Receiving and mailboxes](receiving.md).

With 4 bits the count wraps after 16 threads with one number, so a name that old can match again. The source does not guard against that. What it does is put that off for as long as it can: a number never used is given before one given back, and the numbers given back are used the longest gone first.

## The states a thread can be in

| State | Where the slot number is | What moves it on |
| --- | --- | --- |
| Running | `slot_3`, with `turn` up | It stays while `stays` is up. It leaves when it parks, ends, faults, must retry, or gives way. |
| Staged | `slot_2`, with `valid_2` up | It moves to the third stage in the first cycle the running thread does not stay (`stage_2_advances`). |
| Ready | In the `ring` memory | It is popped when nothing with more right to the turn wants it and the second stage is free. |
| Parked on a port | The port's `{port}_asker` register; the record has `awaiting` set | The port finishes, `wake_valid` goes up with the slot and the answer, and the thread takes the next turn ahead of the ring. |
| Parked in a send or a spawn | In the memory `send_ring`, then in the sender's `send_slot`; the record has `awaiting` set | The sender has put the message's last beat into the core's queue and read the cell under the message, which wakes the thread as its answer. The thread keeps its slot meanwhile. See [Sending](sending.md). |
| Parked in `receive` while a message is written to its stack | The mailbox machine's `mail_slot`; the record has `awaiting` set | The machine has written every cell but the last and wakes the thread with the last. See [Receiving and mailboxes](receiving.md). |
| Waiting on `receive` with no mail | The waiting bit of its `mail_pointers` word, and `slot_k_asleep` for its slot; the record has `awaiting` set | A message filed for it is written onto its stack and its last cell wakes it. Meanwhile the controller may put the thread away to free its slot. |
| Put away | In no slot: its record in `thread_saved`, its stacks' cells in `stack_store` | A message filed for it, or work it still had, puts its number in `ready_ring`, and the controller brings it back into a free slot. See [Threads put away](threads-put-away.md). |
| Stopped by a fault | Nowhere. The slot is kept (`slot_k_stuck`) and its number's alive bit is cleared. | Nothing. `fault` stays up and the slot is not freed. |
| Stopped by the debug port | Nowhere; its bit in `debug_stops` is set and it has fallen out of the ring | A resume or a step from the host. See [Host and debug port](debug.md). Only in builds with the debug port. |
| Free | In the `free_ring` memory, or never used and at or above `free_fresh` | The thread creator takes it for a new thread, or the controller for a thread it brings back. |

## The run queue

Threads that are ready wait in a ring of slot numbers: the memory `ring` (8 words of 3 bits, LUT memory in this build) with the registers `ring_head`, `ring_tail` and `ring_waiting` (a count of 0 to 8). A slot is pushed at the tail and popped at the head, so threads take turns in the order they became ready.

```flow
Push at ring_tail :: ring_push writes slot_3 -> ring :: 8 slot numbers -> Read at ring_head_next :: a cycle ahead, into ring_read -> ring_head_slot :: the slot the first stage takes on ring_pop
```

### Who pushes

Only the third stage pushes, and what it pushes is always `slot_3`. `ring_push` is up when any of these is true:

| Term of `push` | What happened |
| --- | --- |
| `completes && !ends && !stays` | The thread ran an instruction, has more to run, and does not keep the stage. This is giving way. |
| `retries` | The thread could not run its instruction this turn and tries again after the others: a port it asked was busy (`asks && !parks`), which for a `receive` is the mailbox machine at work on another event; a put was not open, because another thread has put fields of that stream out; or it wants to end and the reports queue is full or the mailbox machine is not idle (`end_waits`). A send never retries. |
| `starts && building_last_3` | A new thread whose message was only the word's address has been made. |
| `build_stacks && building_last_3` | The last cell of a new thread's message has been pushed on its stack. |
| `debug_rejoined` | A borrowed turn has set a thread going: the controller has brought one back into the slot, or the debug port has resumed one it had stopped. |

A thread that parks is not pushed. It comes back through the wake path, which has the turn ahead of the ring.

### Who pops

`ring_pop` is up when the ring holds a slot, the core is not frozen, the second stage can take a thread (`can_take`), and none of a woken thread, a thread being made, or a borrowed turn wants the stage that cycle. The first stage's choice is in that order: `wake_valid`, then `build_take`, then `debug_take`, then the ring. `debug_take` is the borrowed turn, which the controller uses to look at a thread it puts away and to set going one it brings back, and which the debug port shares where a build has it.

### The bypass register

The ring is read a cycle ahead of its use, at `ring_head_next`. A slot pushed into the very word being read would be missed, so when `ring_push` is up and `ring_tail` equals `ring_head_next` the pushed slot is also held in `ring_bypassed` and `ring_bypass` selects it in place of the memory's word. That is the case of a thread pushed into an empty ring.

## Time slicing

A thread that has run an instruction keeps the third stage and runs the next in the following cycle while `stays` is up: `stays = completes && !ends && !gives_way`. A thread arriving at the third stage loads `slice_left` with `slice - 1` (255 here, where `slice` is 256), and it counts down an instruction a cycle to zero (`slice_spent`).

`gives_way` is up when any of these is true:

| Term of `gives_way` | Meaning | When it takes effect |
| --- | --- | --- |
| `valid_2 && slice_spent` | A thread from the ring is staged behind, and the slice is used up. | After at most 256 instructions. |
| `valid_2 && (building_2 \|\| debugging_2 \|\| woke_2)` | What is staged is a woken thread, a beat of a thread being made, or a borrowed turn. | At once. |
| `wake_wants` | A port is ready to wake its thread. | At once. |
| `build_wants` | A beat of a message that makes a thread is waiting. | At once. |
| `debug_wants`, `debug_frozen` | The controller or the debug port wants a borrowed turn, or the debug port has frozen the core. | At once. |

Three things follow. A thread with nothing staged behind it runs on past its slice for as long as nothing waits. A thread from the ring that is staged waits in the second stage (`stage_2_held`) until the slice is spent. A thread that gives way goes to the tail of the ring, so every ready thread runs before it runs again.

A thread also leaves on its own when its instruction parks it, when it must retry, and when it ends. With `slice` set to zero a thread never stays for a next instruction, and every thread in the ring gets one instruction a turn. Whatever the slice, a thread that has addressed the memory for an own cell keeps the stage for the one cycle that reads it.

The three stages and what a change of thread costs in cycles are on [The core's turn](core.md).

## Free slots

A slot is taken, for a thread being made or one being brought back, from one of two places. Slots never used are counted out by `free_fresh`, which starts at zero and stops at 8. Slots that threads have left are in the ring `free_ring` (8 words of 3 bits, LUT memory), written at `free_tail` when a thread ends or the controller has put one away (`slot_released`).

The free ring is read one ahead. Whenever `free_next_valid` is down and `free_count` is not zero, the word at `free_head` is fetched into `free_next` (`free_fetch`, then `free_fetching` for the cycle the word arrives). The slot offered is `free_slot`: `free_next` when it is valid, otherwise the low bits of `free_fresh`. So a slot that has been given back is used before a slot that has never been used. `free_there` says one or the other exists; a message that makes a thread waits while it is down.

A slot stopped by a fault is not put in the free ring.

A new thread needs a free number as well as a free slot. Free numbers are kept the same way, a count of those never used (`number_fresh`) and a ring of those given back (`number_ring`), with the difference set out under [the thread table](#the-thread-table): a number never used goes before one given back. `number_there` says one or the other exists.

## Making a thread

A program writes `with 1 2 this-core spawn worker`. The compiler turns that into a message of three cells after its destination (see [Sending](sending.md)):

```flow
Destination :: a core's address, creator bit set -> Word address :: where worker starts, in the low 13 bits -> 1 :: first cell handed over -> 2 :: last cell, marked last
```

The thread creator is part of the core's intake. A beat for this node whose destination has the creator bit set is a creator beat (`build_wanted`). Each such beat borrows one turn of the three stages for the new slot (`build_take`): the first sets the record, every later one pushes a cell on the new thread's data stack. After a beat is taken `build_wait` is set to 3 and counts down, so the next beat is taken four cycles after the one before. That gap lets the record written by one beat be read back by the next.

```seq
actors: a=Intake (accept_*) | c=Thread creator (build_*) | t=The turn, three stages | r=Reports
a -> a : the first beat is the destination, kept in accept_destination; its creator bit is set
== beat 1: the word's address ==
[cycle 0] a -> c : build_wanted. A slot is free (free_there), a number is free (number_there), the mailbox machine is idle, build_wait is 0
[cycle 0] c -> t : build_take with build_first. The slot is free_slot, kept in build_slot; the number and its count are kept in build_number and build_generation; build_active goes up; build_wait becomes 3
[cycle 1] t -> t : stage 2: slot_2, building_2, building_first_2, the cell in building_cell_2; the slot's old record is read
[cycle 2] t -> t : stage 3: starts. The record is written: pc is the cell's low 13 bits, the top, the data pointer and the return pointer zero, the thread's number and the count its number came with
[cycle 2] t -> t : generations is written for the number: alive, that count. thread_place is written: the number is in this slot. thread_block is written: the thread has no block
== beat 2: the cell 1 ==
[cycle 4] a -> c : build_wait is back to 0; build_take for the same slot (build_active)
[cycle 6] t -> t : stage 3: build_stacks. The old top goes to the data stack, the cell becomes the top, the data pointer goes up by one
== beat 3: the cell 2, marked last ==
[cycle 8] a -> c : build_take only if the reports queue has room (reports_roomy); build_active goes down
[cycle 10] t -> t : stage 3: build_stacks with building_last_3. ring_push puts the slot at the tail of the run queue
[cycle 10] t -> r : report_started: code 1 and the new thread's name go into the reports queue
```

*A thread made from a message of a word address and two cells. Cycle numbers count from the first `build_take` and are the earliest possible: a woken thread takes the turn ahead of a creator beat (`build_take` needs `wake_valid` down and `can_take` up). A mailbox is given back when its thread ends, so a new thread's number has an empty one.*

What can hold a creating message, in the order the conditions are written in `build_wants`:

- For the first beat, no slot is free (`free_there` down), no number is free (`number_there` down) or the mailbox machine is busy (`mail_idle` down). When no slot is free and a number is, the controller puts a thread away to make one, if a thread can be put away ([Threads put away](threads-put-away.md#putting-a-thread-away)).
- For any beat, fewer than four cycles have passed since the last (`build_wait`).
- For the last beat, the reports queue is not roomy. A start is never lost, so the beat waits for room.

While a creating message waits, it holds the core's intake: the beats behind it, for any thread of the core, wait too.

A message that carries more cells than the new thread's data stack holds sets `fault` (`pushes && !build_stacks`); if the cell that does not fit is the last, the thread is not put in the ring and no start is reported.

## Making a thread through the placing unit

A program that does not care which core runs a thread sends the same message to the placing unit: `with self workers spawn storer` in the Mandelbrot program, where `workers` is a destination the design wires to the placing unit's `address`. The placing unit is one node among the messages (node 1 in a cluster; the starter is node 0). It keeps two counts a core and passes the message on to the core with the smallest sum.

| Register | Width | Meaning | Changes when |
| --- | --- | --- | --- |
| `alive_count_{core}` | 8 bits, `bitsToHold (2 * threads + 1)` for the table's 64 threads | Threads alive on the core, as its reports say. | Up on a report of a start, down on a report of an end. |
| `pending_{core}` | 8 bits | Threads sent to the core whose start has not been reported yet. | Up when a message is passed on to the core; down on a report of a start, if not zero. |
| `choice` | 4 bits for 16 cores | The core with the smallest `alive + pending`, the lowest numbered among equals. | Every cycle, from the counts of the cycle before. |

The smallest is found by halves: the least of the lower half of the cores against the least of the upper half, and so on down, so the depth of the comparison grows with the logarithm of the number of cores. The upper half wins only when its load is strictly less. The result is registered in `choice`.

The placing unit keeps no queue. A message for `address` goes straight through it: the first cell is replaced with the chosen core's address (`selectIndexed choice io.cores`, each core's `address` output wired in by the cluster) and every later beat passes unchanged. Because a start reported directly by a core is counted too, a thread made with `this-core spawn` is seen by the placing unit.

```seq
actors: p=Program thread on core A | g=Grid | u=Placing unit | b=Core B, the choice | t=New thread on core B
p -> g : [placing unit's address; storer's address; the asker's name]
g -> u : the message arrives; bit 0 of its first cell is 0, so it is not a report
u -> u : the first cell is replaced with core B's address (choice); pending_B goes up by one
u -> g : [core B's address, creator bit set; storer's address; the asker's name]
g -> b : the message arrives at core B
b -> t : the thread creator makes the thread, a beat a turn
b --> g : report [reports address; 1; the new thread's name; 0]
g --> u : bit 0 of the first cell is 1: a report. It is always taken, a beat a cycle
u -> u : code 1 about core B's node: alive_B goes up by one, pending_B goes down by one
== later ==
t -> b : the thread returns from its first word, or runs end-thread
b --> g : report [reports address; 2; the thread's name; 0]
g --> u : code 2 about core B's node: alive_B goes down by one
```

*A thread placed by the placing unit. The pending count covers the time between passing a message on and hearing the start, so several spawns close together are spread over the cores and do not all go to the same one.*

The placing unit's two destinations differ only in the lowest bit: `address` has zero under the node number and `reports` has one. Which core a report is about is read from the node bits of its third cell, the thread's name.

## Reports

A core whose build asks for reports (`build.reports`, 8 here) sends one message for each of four events to whatever the parent wires to its `reports` input. In a cluster that is the placing unit.

```flow
Reports address :: the placing unit's node, 1 beneath -> Code :: what happened -> About :: a thread's name -> Detail :: the pc for a fault, otherwise zero; marked last
```

| Code | Event | About | If the queue is full |
| --- | --- | --- | --- |
| 1 | A thread started (`report_started`). | The new thread's name. | Never lost. The last beat of the creating message waits until the queue is roomy: fewer than `reports - 2` waiting, 6 here. |
| 2 | A thread ended (`ends`). | The thread's name, with the generation it had. | Never lost. The thread's last instruction does not run (`end_waits`); the thread goes to the back of the ring and tries again. |
| 3 | A thread was stopped by a fault (`report_faulted`): any of the causes under [A fault](#a-fault). | The thread's name; the detail is its pc. | Lost. `fault` still goes up. |
| 4 | A message was dropped (`accept_dropped`). | The destination the message had. | Lost. `undelivered` still goes up. |

An event is written into `reports_queue` (8 entries of three cells) as code, about and detail. On the way out the queue's head is sent as four beats, the reports address first (`report_at` counts them). Reports leave through the same merge, queue and route as the threads' own messages, described on [Sending](sending.md).

The placing unit keeps the low two bits of the code and acts only on 1 and 2, so a fault and a dropped message do not change its counts.

## A thread ending

A thread ends in one of two ways: it returns with nothing on its return stack, which is the return from the word it was started at, or it runs `end-thread`. Both raise `leaves_thread`. When that instruction completes, `ends` is up for a cycle and these happen together:

| What | Where |
| --- | --- |
| The slot number is written to the free ring. | `free_ring` at `free_tail`; `free_count` goes up. |
| The thread's number is given back, with the count its next thread will have. | `number_ring` at `number_tail`; `number_count` goes up. |
| The generation in the record goes up by one. | `records` at `slot_3`. |
| The number is marked not alive, with the new count. | `generations` at `thread_number`. |
| The number is marked as in no slot. | `thread_place` at `thread_number`. |
| The thread's mailbox is given back. | The mailbox machine's reset event (`mail_resetting`): see [Receiving and mailboxes](receiving.md). |
| The thread's own block, if it has one, is given back to its allocator. | The allocator's ring of free blocks; `block_has_k` is cleared. |
| A report of code 2 is queued. | `reports_queue`. |
| The thread is not pushed to the run queue and does not stay. | `ring_push`, `stays`. |

If the reports queue is full, or the mailbox machine is not idle, the instruction does not run (`end_waits`) and the thread retries on its next turn.

Cells still in the thread's mailbox are given back when it ends: the reset writes its pointers as zero and walks any chain it left back to the free ring. A message that arrives for the ended thread is dropped when it is filed, because the number's alive bit is clear and its count has moved on.

### A fault

An instruction does not complete (`overruns`) when it would do any of these:

- move a stack pointer past its depth or below zero;
- send a message of more cells than the stack holds;
- take a message in `receive` that has another length than the `receive` says, or that does not fit the stack;
- read or write an own cell when the thread has no block, or at a place outside the block;
- take a block from an allocator that has none left, or a second own block;
- use or give back a handle that is not a block of this core, or name a place outside a handle's block.

The record is not written, the number's alive bit is cleared with the count unchanged, `fault` goes up and stays up, and a report of code 3 is queued if there is room. The slot is not freed, so whoever looks into the fault finds the thread as it was.

## What the parts cost

These areas are of the routed KV260 build of 2026-12-11, whose cores had 32 slots and as many threads. The parts have not been measured in the core as it is now.

| Part | LUTs | Flip-flops |
| --- | ---: | ---: |
| The run queue, a core | 39 | 35 |
| The thread creator and the free slots, a core | 32 | 112 |
| The thread records, a core | 288 | 124 |
| Reports, a core | 71 | 14 |
| The placing unit for 16 cores | 706 | |

What a core with more threads than slots costs is on [Threads put away](threads-put-away.md#what-it-costs).

## Status

- **On a board.** Threads, the thread table, the run queue, slices and the thread creator run on the KV260 in the Minority Game's sixteen cores ([Agent models: how fast](agent-models.md)).
- **In the simulator only, for the core as it is.** The placing unit and reports. Both ran on the KV260 in the Mandelbrot builds up to 2026-12-13, with an earlier core.
