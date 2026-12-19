# Memories and registers

Everything that holds state: a core's memories, what a word of each holds, which setting of the build decides what each is made of, a core's registers, and what holds state outside the cores in the example designs.

Source: `hdl/Warp11.Forth/Layer.fs` (`ForthBuild`, `forthCore`, the `memoryOf` lines), `Benchmarks.fs` (`boardBuild`), `Mandelbrot.fs`, `MinorityCores.fs`, `Placer.fs`, `hdl/Warp11/Messages.fs`, `hdl/Warp11/Ring.fs`.

The core described here runs on the KV260 as the sixteen cores of the Minority Game. The Mandelbrot example on this core is checked in the simulator and has not been built for a board. A memory of a core is block RAM, LUT memory or, for the blocks, UltraRAM, which the builds with an actor a core have run with on the KV260 since 2026-12-19.

## What decides what a memory is made of

The application does. `ForthBuild` names a storage for each family of a core's memories: `InBlock`, `InLutMemory`, or `InUltra` on a part that has UltraRAM. An UltraRAM block is 288 Kb and cannot be built holding anything, so it is for a core's large memories and not for the program.

| Setting | Memories |
| --- | --- |
| `records` | `records` |
| `answers` | `answers` |
| `dataStack` | `data_buffer_k`, one for each slot |
| `returnStack` | `return_buffer_k`, one for each slot |
| `code` | `code` |
| `ring` | Every ring: `ring`, `free_ring`, `number_ring`, `send_ring`, `ready_ring`, and `block_free_k` for each allocator |
| `mailboxes` | The pool: `mailbox`, `mail_links`, `mail_free` |
| `tables` | Every memory with a word a thread or a word a slot: `mail_pointers`, `generations`, `thread_place`, `thread_saved`, `thread_block`, and the debug port's `debug_stops` and `debug_dropped` |
| `stackStore` | `stack_store` |
| `blocks` | `own_cells` |

Either way a word is read in the cycle after it is addressed (`readOf` puts a register after a LUT memory), so neither a program nor the core's timing changes with the choice.

`ForthBuild.allBlock slots` puts every memory in block RAM. `boardBuild` moves six families to LUT memory: `records`, `dataStack`, `returnStack`, `answers`, `ring` and `tables`. That leaves block RAM for the code, the pool, the store and the blocks. The Minority Game's cores (`MinorityCores.buildOf`) and the ants' (`AntsCores.buildOf`) make the same six choices and put the blocks in UltraRAM, a block a core. With an actor a core they also state a slot for every thread, so the store is not built, and block RAM is left for the code and the pool.

Queues made with `streamFifo` choose for themselves from their depth: registers at 2 beats, LUT memory up to 64, block RAM above. The two models state 64 beats for `send_queue`, and a ring's queue at a node is 64 unless its longest message needs more (`OnCores.waitingFor`).

## The sizes a build states

A memory's size follows from a few numbers. The build (`ForthBuild`) states some and the core's kind (`StackDepths`, and the cell) the rest. The last column is the Mandelbrot example as the source states it: `boardBuild` and the kind in `Mandelbrot.fs`.

| Name | Stated by | What it is | `allBlock slots` | Mandelbrot example |
| --- | --- | --- | ---: | ---: |
| `slots` | build | Threads at work at once. A power of two, two at least. | as given | 8 |
| `threads` | build | Threads the core holds, each known by its number. A power of two, the slots at least. | the slots | 64 |
| `store` | build | Cells for the stacks of threads that are put away. One thread's two stacks at least. | `max 128 (16 * slots)` | 1,024 |
| `mailPool` | build | Cells of messages that wait on the whole core. | `8 * slots` | 64 |
| `generationBits` | build | Bits of a name's generation count. | 4 | 4 |
| `nodeBits` | build | Bits of a name that say the node. | 4 | 5 |
| `reports` | build | Reports that may wait to be sent. None when zero. | 0 | 8 |
| `codeWords` | build | Instructions the code memory holds in a build with the debug port. | 0 | not used |
| cell | kind | Bits in a cell, 16 to 64. |  | 32 |
| `data`, `returns` | kind | The most cells each stack holds. |  | 63, 63 |
| `mailbox` | kind | The most cells of messages one thread may hold. |  | 7 |
| `message` | kind | The most cells in a message a thread sends. |  | 4 |
| `outgoing` | kind | Beats of finished messages that may wait to leave. |  | 128 |
| `incoming` | kind | Messages that may wait to be filed. |  | 2 |

## One core's memories

In the table, `bits(n)` is the bits that tell `n` things apart, one at least (`bitsToHold`), and an address is 13 bits. A memory has a power of two of words, so a count that is not one is rounded up. The last column is the memory in the Mandelbrot example, words × bits.

| Memory | Words | Bits a word | Addressed by | Holds | Mandelbrot example |
| --- | --- | --- | --- | --- | ---: |
| `records` | `slots` | 13 + cell + `bits(data + 1)` + `bits(returns + 1)` + 1 + `generationBits` + `bits(threads)` | slot | The thread in the slot: its program counter, top of stack, two stack pointers, awaiting bit, generation count and number. | 8 × 68 |
| `answers` | `slots` | 1 + a cell, or 1 + a cell for each field of the widest stream the kind takes beats from | slot | What a port, the sender or the mailbox machine hands a parked thread when it wakes. | 8 × 33 |
| `data_buffer_k` | `data + 1` | cell | stack pointer | The data stack of the thread in slot *k*, beneath its top. | 8 of 64 × 32 |
| `return_buffer_k` | `returns + 1` | cell | stack pointer | The return stack of the thread in slot *k*. | 8 of 64 × 32 |
| `code` | the program's length, or `codeWords` in a build with the debug port | 16 | program counter | The program. A read-only memory unless the build has the debug port. | program × 16 |
| `ring` | `slots` | `bits(slots)` | `ring_head`, `ring_tail` | The run queue: slots of threads ready for a turn. | 8 × 3 |
| `free_ring` | `slots` | `bits(slots)` | `free_head`, `free_tail` | Slots given back. | 8 × 3 |
| `number_ring` | `threads` | `generationBits` + `bits(threads)` | `number_head`, `number_tail` | Thread numbers given back, each with the generation count its next thread has. | 64 × 10 |
| `generations` | `threads` | `generationBits` + 1 | thread number | Whether the number has a thread that can be sent to, and its generation count. | 64 × 5 |
| `thread_place` | `threads` | `bits(slots)` + 1 | thread number | Whether the thread is in a slot, and which. | 64 × 4 |
| `mailbox` | `mailPool` | cell + 1 | pool cell | The pool: a cell of a message and its last mark. | 64 × 33 |
| `mail_links` | `mailPool` | `bits(mailPool)` | pool cell | The pool cell that follows this one in its chain. | 64 × 6 |
| `mail_free` | `mailPool` | `bits(mailPool)` | `mail_free_head`, `mail_free_tail` | Pool cells given back. | 64 × 6 |
| `mail_pointers` | `threads` | 2 × `bits(mailPool)` + `bits(mailPool + 1)` + 3 | thread number | A thread's mailbox: head, tail, count, whether the thread is waiting, and two marks for a thread that is put away. | 64 × 22 |
| `send_ring` | `slots` | 1 + 5 + `bits(data + 1)` + cell + `bits(slots)` | `send_ring_head`, `send_ring_tail` | A word for each thread parked in a send. | 8 × 47 |
| `stack_store` | `store` | `bits(store)` + cell | a cell's place | A cell of a stack that is put away, and the place of the cell saved before it. | 1,024 × 42 |
| `thread_saved` | `threads` | `bits(store)` + a record without its thread number | thread number | The record of a thread that is put away, and where its stacks' last cell is in the store. | 64 × 72 |
| `ready_ring` | `threads` | `bits(threads)` | `ready_head`, `ready_tail` | Threads that are put away and have a reason to run. | 64 × 6 |
| `thread_block` | `threads` | 2 × (1 + bits of an allocator's number + bits of a block's start) | thread number | For a thread that is put away: its own block and the block it has in use. | 64 × 6 |
| `own_cells` | the cells of every allocator's blocks | cell | a block's start and a place in it | Every thread's own cells, a block each, and the blocks a program takes for anything else. Only in a program that declares an allocator. | none |
| `block_free_k` | the blocks of allocator *k* | bits of a block's start | `block_free_head_k`, `block_free_tail_k` | Blocks of allocator *k* that were given back. | none |
| `debug_stops`, `debug_dropped` | `slots` | 1, 2 | slot | Only in a build with the debug port. See [Host and debug port](debug.md#the-debug-ports-own-state). | none |
| `send_queue` | `outgoing` | cell + 1 | its own pointers | Beats of finished messages waiting to leave the core. | 128 × 33, block RAM |
| `reports_queue` | `reports` | 3 cells | its own pointers | Reports waiting to be sent: code, about, detail. Only in a build with reports. | 8 × 96, LUT memory |
| `unfiled` | `incoming` | cell + 2 × `bits(mailPool)` + `bits(mailPool + 1)` | its own pointers | Messages landed whole and not yet filed. | 2 × 51, registers |
| `arrive_queue` | 2 | cell + 1 | its own pointers | Two beats between the network and the core. | 2 × 33, registers |

What uses each memory is on the page of its part: the slots, the thread table and the run queue on [Threads and scheduling](threads.md), the store and the controller on [Threads put away](threads-put-away.md), the pool on [Receiving and mailboxes](receiving.md), `send_ring` on [Sending](sending.md), and own cells and blocks on [Instructions](instructions.md).

## Which part reaches which memory

Five parts of a core read and write its memories: the turn, which runs one instruction a cycle in three stages, and four machines beside it. The figure has a lane for each part and a block for each memory. An arrow from a lane to a memory is one use of it, and the words on the arrow say at what step and whether it reads or writes.

![Which part of a core reaches which memory, and at what step](../images/forth-memory-1.svg)

- **Only the slots' stacks are reached by four parts at once.** That is why each slot's stacks are memories of their own: every part that reaches them has its own way in to each, chosen by slot, and what a slot costs is mostly that choosing. A core synthesised with 2, 4, 8 and 16 slots is 3,119, 3,652, 4,582 and 6,457 LUTs, about 235 to 270 a slot, of which the two memories are about 50.
- **Every other memory has one or two parts at it.** The pool is written by landing and read by the mailbox machine, `send_ring` is written by the turn and read by the sender, and what a thread put away needs is the controller's alone.
- **`own_cells` is shared by waiting.** It has one port to read and one to write, the turn's. The sender and the mailbox machine use them in cycles the turn does not ([A run of a block](sending.md#a-run-of-a-block)).
- **No part of one core reaches a memory of another.** What passes between cores is messages.

## What a word of each memory holds

The widths are the Mandelbrot example's.

```bits
title: records: the thread in one slot, 68 bits
67:62 | thread number | Which thread of the table the slot holds.
61:58 | generation | The generation count of the thread's number. Part of the thread's name.
57 | awaiting | The thread parked on an external instruction and its answer is in the answers memory.
56:51 | return pointer | Cells on the return stack, 0 to 63.
50:45 | data pointer | Cells on the data stack, the top among them, 0 to 63.
44:13 | top | The top of the data stack.
12:0 | program counter | The instruction the thread runs next.
```

```bits
title: answers: 33 bits
32 | whole | For a received message: it had as many cells as the receive says. Zero from other ports.
31:0 | cell | The result of a socket or window read, a field of a stream's beat, the last cell of a received message, or for a send the cell under the message.
```

```bits
title: mailbox: one pool cell, 33 bits
32 | last | This cell ends its message.
31:0 | cell | A cell of a message, its destination not kept.
```

```bits
title: mail_pointers: one thread's mailbox, 22 bits
21 | ready | The thread is put away and is in the ring of those ready to come back.
20 | away | The thread is put away.
19 | waiting | The thread asked to receive and nothing was there.
18:12 | count | Cells in the thread's chain, 0 to 64.
11:6 | tail | The chain's last pool cell.
5:0 | head | The chain's first pool cell.
```

```bits
title: generations: 5 bits
4 | alive | The number has a thread that can be sent to.
3:0 | generation | The count a name must carry to reach this thread.
```

```bits
title: send_ring: one thread parked in a send, 47 bits
46 | spawn | The message makes a thread.
45:41 | cells | Cells in the message, its destination not counted.
40:35 | data pointer | The thread's data pointer as it parked.
34:3 | top | The thread's top as it parked.
2:0 | slot | The slot the thread is in.
```

```bits
title: stack_store: one cell put away, 42 bits
41:32 | before | The place in the store of the cell saved before this one. In a place that has been given back, the next free place.
31:0 | cell | A cell of a stack.
```

```bits
title: thread_saved: one thread put away, 72 bits
71:62 | last | The place in the store of the last cell saved of the thread's stacks.
61:0 | record | The thread's record, without its thread number.
```

```bits
title: unfiled: one record, 51 bits
50:19 | destination | The message's first cell as it arrived: node, the thread's number and generation.
18:13 | head | The message's first pool cell.
12:7 | tail | The message's last pool cell.
6:0 | count | Cells in the message.
```

A word of `thread_place` is a bit that says the thread is in a slot, above the slot's number. A word of `number_ring` is a generation count above a thread number. A word of `thread_block` is two parts of the same shape, the block in use above the thread's own block: a bit that says there is one, the allocator it is from, and where it starts.

The widths come from the build: a pool of 64 cells gives 6-bit cell numbers (`bitsToHold 64`) and a 7-bit count (`bitsToHold 65`); stacks of 63 give 6-bit pointers; a table of 64 threads gives 6-bit thread numbers; a store of 1,024 cells gives 10-bit places; an address is 13 bits. The record is 13 + 32 + 6 + 6 + 1 + 4 + 6.

## One core's registers, by what they serve

The larger registers. Names are the source's, so each can be looked at in the simulator as `core_k.name`. Widths in brackets are the Mandelbrot example's. A `k` in a name counts slots, or allocators in the names that begin `block_fresh` and `block_free`.

| Serving | Registers |
| --- | --- |
| The turn | `slot_2`, `slot_3`, `valid_2`, `valid_3`, `record_held` (68), `next_kept_cell` (32), `return_top_kept_cell` (32), `slice_left`, and a read register behind each LUT memory |
| Run queue and free slots | `ring_head`, `ring_tail`, `ring_waiting`, `ring_bypassed`, `free_fresh`, `free_head`, `free_tail`, `free_count`, `free_next` |
| Free numbers | `number_fresh`, `number_head`, `number_tail`, `number_count`, `number_held` |
| Thread creator | `build_active`, `build_slot`, `build_wait`, `build_number`, `build_generation`, `building_cell_2`, `building_cell_3` (32 each) |
| Arriving | `accept_destination` (32), `accept_inside`, the two beats of `arrive_queue`, the inbox merge's `inbox_busy`, `inbox_owner`, `inbox_turn` |
| Landing and the pool | `land_head`, `land_tail`, `land_count`, `mail_pool_fresh`, `mail_free_head`, `mail_free_tail`, `mail_pool_free_count`, the two records of `unfiled` |
| Mailbox machine | `mail_state`, `mail_kind`, `mail_slot`, `mail_number`, `mail_cell` (33), `mail_stalled`, `mail_walk_at`, `mail_held_tail`, `mail_held_count`, `deliver_place`, `deliver_got`, `deliver_wanted`, `mail_reclaim_left`, `mail_reclaim_at`, and for each slot `receive_pointer_k` and `receive_count_k` |
| Sending | `send_state`, `send_slot`, `send_top` (32), `send_pointer`, `send_at`, `send_under`, `send_left`, `send_spawns`, `send_ring_head`, `send_ring_tail`, `send_ring_count`, the route's `send_route_inside` and `send_route_held`, the queue's pointers |
| Blocks and own cells | For each slot `block_at_k`, `block_of_k`, `block_has_k` for the thread's own block and `use_at_k`, `use_of_k`, `use_has_k` for the block in use, loaded from `thread_block` when a thread is brought back. For each allocator `block_fresh_k`, `block_fresh_at_k`, `block_free_head_k`, `block_free_tail_k`, `block_free_count_k`. For a read of an own cell `own_aimed`, `own_asked`, `own_asked_slot`, `own_asked_place`, `own_handed`, `own_handed_cell`. |
| Runs of a block, in a build with `runs` | The sender's `send_run`, `send_run_left`, `send_run_step`, `send_run_place`, `send_run_cell` (a cell), `send_run_bad`, and for the check `send_run_reach`, `send_run_doubled`, `send_run_counted`. The mailbox machine's `mail_run`, `mail_takes_head`, `mail_run_place`, `mail_run_step`, `mail_run_block`, `mail_run_limit`, `mail_run_bad`, `mail_run_count`, and for each slot `receive_head_k`. |
| The controller that puts threads away, in a core with more threads than slots | `away_state`, `away_slot`, `away_thread`, `away_record` (62), `away_chain_at`, `away_saved_before`, `away_index`, `away_data_left`, `away_return_left`, `stay_left`, the ready ring's `ready_head`, `ready_tail`, `ready_count`, the store's `store_fresh`, `store_free_head`, `store_free_count`, and for each slot `slot_k_occupied`, `slot_k_asleep`, `slot_k_ripe`, `slot_k_stuck` and `slot_k_number` |
| The kind's ports | For a socket or the read side of a window `{port}_busy`, `{port}_requesting`, `{port}_asker` and a cell for each operand. For a stream the core takes beats from `{port}_busy` and `{port}_asker`. For a stream the core offers beats on `{port}_claimed`, `{port}_claimant`, `{port}_offering`, `{port}_gone` and a cell for each field. In the Mandelbrot kind those cells are `answer_value_cell` and, for the picture's runs, `picture_place_cell`, `picture_count_cell` and `picture_word0_cell` to `picture_word3_cell` (32 each). |
| Reports | `reports_held`, `report_at`, the queue's pointers |
| Signs | `fault_held`, `undelivered_held` |
| The debug port | See [Host and debug port](debug.md#the-debug-ports-own-state). |

## Outside the cores

What connects the nodes, in any design:

| Part | State | Made of |
| --- | --- | --- |
| A grid router | On every input a skid and a stage, and the route held for the message. On every output a merge's owner and turn. No queue. One bit for the whole grid says a message was dropped. | Registers |
| A leaf group | One beat going down, one beat for each leaf going up, `leaves_g_inside`, `leaves_g_held`, `leaves_g_free` (the free leaf, found a cycle ahead), and for a group of more than eight leaves a beat and a merge's owner and turn for each eight, then the group's merge. | Registers |
| Placing unit | `alive_count_k` and `pending_k` for each core (8 bits each for a table of 64 threads), `choice`. | Registers |
| The host's bridge | `bridge_sending`, `bridge_sending_last`. The cell being sent is the host's register. | Registers |

The Mandelbrot example ([Lanes and the farm](lanes.md)):

| Part | State | Made of |
| --- | --- | --- |
| A lane | The row (`cy`, `first`, `storer`: 96 bits), the walk, the point at the head, the registers that cut a lap, and two gathering cells with their counts. No memory. A lane has twelve of the chip's multiplier blocks. | Registers |
| A lane's message ends | Arriving: two held cells and a counter. Leaving: three held cells and a counter. | Registers |
| A group's queue of rows that wait | `waiting_g`: eight beats in the board's shape, each a cell and its last mark. | LUT memory |
| The queues between two clocks | Only when the lanes have a clock of their own: for each group `asked_g` and `answered_g`, each an `asyncFifo` of 16 beats, a beat a cell and its last mark (33 bits), with its pointers and their synchronisers in registers. Eight queues for four groups. The farm then also has two registered stages where results leave each group. | LUT memory |
| The design's counts | `picture_cycles` (64), `picture_stored` (32), and in a measured build eleven totals of 64 bits. | Registers |
| The picture | 8,000,000 cells of 32 bits as 2,000,000 records of four cells, 128 bits and one write each: 32 megabytes, in the host's memory behind an AXI master. The example asks the board to set aside 256 megabytes. | Host memory |

The Minority Game on several cores has, beside each core, what the core reaches through its windows:

| Part | State | Made of |
| --- | --- | --- |
| `says_words_k` | What the strategies of the core's traders say. Only read. | Block RAM, as a read-only memory |
| `setup_words_k` | What each of the core's traders starts with, in words of 32 bits. Only read. | Block RAM, as a read-only memory |
| `names_words_k` | The names a foreman keeps of its traders and the observer keeps of the foremen. | LUT memory |
| `data_words_k`, and `variable_words` on the first core | Sixteen variables of 32 bits. The first core's are the model's, and the host reads and writes them too ([Host and debug port](debug.md#the-programs-variables)). | LUT memory |

## On the chip

The whole-design figures for the core as it is are of the Minority Game on the KV260 on 2026-12-16: sixteen cores, four slots a core, 501 traders, with a unit beside each core that works out a trader's turn.

| Resource of the KV260's part | Used | Of |
| --- | ---: | ---: |
| LUTs | 98,168 | 117,120 |
| Block RAM tiles | 104 | 144 |
| Multiplier blocks | 544 | 1,248 |

How fast that build runs is on [Agent models: how fast](agent-models.md).
