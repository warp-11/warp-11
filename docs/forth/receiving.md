# Receiving and mailboxes

A message that reaches a core is written into a pool of cells a beat a cycle, then joined to its thread's mailbox by one link. A thread takes a whole message with one `receive`: it parks once, the mailbox machine writes the message onto its data stack a cell a cycle, and the message's last cell wakes it. A message costs the core two turns whatever its length: the turn that parks, and the turn that completes the instruction after the wake.

Source: `hdl/Warp11.Forth/Layer.fs`: the intake is the block that begins "Messages in: those from the network and those this core's own threads send to it", and the mailboxes are the blocks that begin "The mailboxes: one event at a time" and "Receiving. A core's mailboxes are chains of cells in one pool". Numbers are for the Mandelbrot kind (`Mandelbrot.fs`) built with `boardBuild` (`Benchmarks.fs`): cells of 32 bits, 8 thread slots a core, a table of 64 threads, a pool of 64 cells, a limit of 7 cells a thread, 2 unfiled records.

Status: these mailboxes run on the KV260 in the Minority Game's sixteen-core builds (2026-12-15 and 2026-12-16), whose runs are held to the same game written in F# ([Agent models: how fast](agent-models.md)). The checks in `hdl/Warp11.Forth/LayerChecks.fs` run them in the simulator. The Mandelbrot example has not been built for a board with this core, and the areas under [What this costs](#what-this-costs) are of an earlier build.

## The path in

Every message for a core comes through one stream, a message at a time. Three sources are merged onto it by `inbox` (a `messageMerge`, each source taking its turn, a message held whole): the network, the messages this core's own threads send to this core, and, in a build with the debug port, the port's thread starts.

```flow
The grid :: messages_arriving, a cell and a last mark a beat -> arrive_queue :: a queue of 2 beats, so the network's wires end here -> inbox :: merge with send_local and debug_start, a whole message at a time -> Head beat :: the destination, kept in accept_destination -> Beats after it :: go one of three ways
Another node :: accept_elsewhere: taken and dropped -> Undelivered :: undelivered_held, report code 4
Creator bit set :: build_wanted: the thread creator -> A new thread :: see Threads and scheduling
A thread of this core :: land_takes: a cell a cycle into the pool -> unfiled :: a record of the whole message -> Mailbox machine :: joins it to the thread's chain
```

The head beat is taken the cycle it is offered (`accept_head`), whatever the rest of the core is doing. Its cell goes into the register `accept_destination` and `accept_inside` goes up until the message's last beat has been taken. The beats after it are offered as `accept_valid` and are taken only when whoever they are for takes them: `accept_take` is `accept_drops_elsewhere`, `build_take` or `land_takes`. A beat that is not taken waits in the merge, and what is behind it waits in `arrive_queue` and then in the grid.

Because the three sources share one stream, a message that cannot land holds back thread starts and the core's own local sends as well as the network.

## The first beat

The destination is a thread's name. The core reads four fields from `accept_destination`. The widths come from the build: `nodeBits` is 5, a thread's number is the bits to hold 64 threads, which is 6, and `generationBits` is 4.

```bits
title: accept_destination, a 32-bit cell, for a table of 64 threads
31:27 | node | accept_node. Compared with this core's number; a difference raises accept_elsewhere.
26:11 | - | not read
10 | creator | accept_creator. Set: the message is for the core's thread creator and makes a thread. Clear: it is for the thread the number names.
9:4 | number | The thread's number in the core's table. Read from the record at filing as file_number. It does not say which slot the thread is in.
3:0 | generation | How many threads with this number had ended when the name was made. Read from the record at filing as file_generation, not here.
```

The node and the creator bit decide where the beats go. The number and the generation are not looked at until the whole message is in the pool, so landing never waits for a mailbox.

## The pool

A core's mailboxes are chains of cells in one pool that all its threads share. A cell of the pool holds one cell of a message and a mark that says whether it is the message's last. A second memory holds, for each cell, the number of the cell after it. A thread's mailbox is a head, a tail and a count, kept by the thread's number in the core's table ([the thread table](threads.md#the-thread-table)); a message that has landed but is not yet filed is the same three things in a record.

![The pool as linked chains: a thread's mailbox, a message being landed, and the free ring.](../images/forth-receiving-1.svg)

*The pool holds every thread's mailbox as a chain. Filing a landed message is one write: the link from the thread's tail cell to the message's head cell. The cell numbers are examples.*

### The five memories

Two settings of the build place them: `mailboxes` the pool's three (`mailbox`, `mail_links`, `mail_free`), and `tables` the two with a word a thread (`mail_pointers`, `generations`). `boardBuild` puts the pool's three in block RAM and the two tables in LUT memory. Whatever they are made of, each is read the cycle after it is addressed. The pool is `mailPool` = 8 × `slots` = 64 cells, so a cell's number is 6 bits and a count of cells is 7 bits (it must hold 64).

| Memory | Kind | Words | Bits a word | Addressed by | What a word holds |
| --- | --- | ---: | ---: | --- | --- |
| `mailbox` | Block RAM | 64 | 33 | pool cell | A cell of a message (bits 31:0) and its last mark (bit 32). Width is `cellWidth + 1`. |
| `mail_links` | Block RAM | 64 | 6 | pool cell | The pool cell that follows this one in its chain. |
| `mail_free` | Block RAM | 64 | 6 | ring position | A pool cell that has been given back and may be used again. |
| `mail_pointers` | LUT memory | 64 | 22 | thread number | The thread's chain: head, tail, count, whether the thread is waiting for mail, and two marks for a thread that is put away. Width is 2 × 6 + 7 + 1 + 2. |
| `generations` | LUT memory | 64 | 5 | thread number | Whether the number has a thread, and the number's generation count. Written by the turn when a thread starts, ends or faults; read here at filing. |

```bits
title: A word of mail_pointers, 22 bits for a pool of 64 cells
21 | queued | The thread is put away and is in the ring of threads ready to come back. See Threads put away.
20 | away | The thread is in no slot.
19 | waiting | mail_waiting. The thread asked for a message when it had none and is parked in its slot until one comes.
18:12 | count | mail_count. Cells in the thread's mailbox, 0 to 64.
11:6 | tail | mail_tail. The last cell of the chain, where the next message is linked on.
5:0 | head | mail_head. The first cell of the chain, where a receive begins.
```

```bits
title: A word of generations, 5 bits
4 | alive | accept_alive. The number has a thread that can be sent to. Cleared when the thread ends or faults.
3:0 | generation | accept_alive_generation. Raised by one each time a thread with the number ends.
```

The registers beside them, all a core's own: `mail_pool_fresh` (7 bits), `mail_free_head`, `mail_free_tail` (6 bits each), `mail_pool_free_count` (7), `mail_free_fetched` (1), `land_head`, `land_tail` (6 each), `land_count` (7), `mail_state` (2), `mail_kind` (3), `mail_slot` (3), `mail_number` (6), `mail_cell` (33), `mail_walk_at`, `mail_held_tail` (6 each), `mail_held_count` (7), `deliver_place` (6), `deliver_got`, `deliver_wanted` (5 each), `mail_reclaim_at` (6), `mail_reclaim_left` (7), `mail_reclaim_step` (1), `mail_stalled` (1), and for each slot `receive_pointer_k` (6) and `receive_count_k` (5). The whole set is listed on [Memories and registers](memory.md).

## Free cells

A free cell comes from one of two places, and `mail_pool_taken` is the one that will be used next.

- **Cells never used.** `mail_pool_fresh` starts at zero and counts up to the pool's size, 64. While it is below that (`mail_pool_fresh_left`) the next free cell is simply its value, so the pool needs no start-up pass to fill a free list.
- **Cells given back.** After that, free cells come from the ring in `mail_free`. A cell is given back at `mail_free_tail` (`mail_free_pushes`) and taken at `mail_free_head` (`mail_free_pops`). Because the memory answers a cycle late, the ring is read one ahead: the address is the head, or the head plus one in a cycle that pops, and `mail_free_fetched` says the word at `mail_free_read` is a cell that may be used.

`mail_cell_ready` is `mail_pool_fresh_left` or `mail_free_fetched`. With two or more cells in the ring a cell can be taken every cycle. A cell is given back in three cases: a cell of a message being handed to its thread has been read (`mail_frees`, a cell a cycle), the first cell of a message filed for a waiting thread has been read (`mail_hands`), or a chain nobody will read is being walked (`mail_reclaims`). Only one of the three happens in a cycle.

## Landing: a cell a cycle

A beat for a thread of this core lands when four things hold:

```
land_takes = accept_valid
           and not accept_elsewhere and not accept_creator
           and mail_cell_ready
           and (not accept_last or land_record_ready)
```

Landing does not look at the thread, its mailbox or the mailbox machine. In the cycle a beat lands:

- The cell and its last mark are written to `mailbox` at `mail_pool_taken`.
- If it is not the message's first cell (`land_links`, which is `land_count` not zero), `mail_links[land_tail]` is written with the new cell's number.
- `land_tail` becomes the new cell. On the first cell `land_head` does too. `land_count` goes up by one, or back to zero on the last beat.
- On the last beat a record of the message is pushed to the `unfiled` queue.

```bits
title: A record in the unfiled queue, 51 bits (32 + 6 + 6 + 7)
50:19 | destination | file_for. The name the message was sent to; file_number and file_generation are cut from it.
18:13 | head | file_head. The pool cell holding the message's first cell.
12:7 | tail | file_tail. The pool cell holding the message's last cell.
6:0 | count | file_count. Cells in the message, its destination not counted.
```

The `unfiled` queue holds `incoming` records, 2 in the Mandelbrot build. When it is full, `land_record_ready` is down and a message's last beat is not taken, so the message stays in the merge with its other cells already in the pool.

```seq
actors: g=inbox merge | a=Accept registers | p=Pool memories | u=unfiled queue
[cycle 0] g -> a : head beat, the destination. accept_head takes it at once
note a : accept_destination kept, accept_inside up
[cycle 1] g -> a : beat "place", not last
a -> p : land_takes. mailbox[taken] = place, last 0
note a..p : land_head and land_tail = taken, land_count = 1
[cycle 2] g -> a : beat "bits", last
a -> p : land_takes. mailbox[taken] = bits, last 1. mail_links[land_tail] = taken
a -> u : record: destination, head, tail, count 2
note a : accept_inside down, land_count = 0
```

*A lane's result, `[thread; place; bits]`, leaves the network in three cycles: one for the destination and one for each cell. Nothing in these cycles depends on the thread it is for.*

## The mailbox machine

Everything that reads or changes a thread's pointers goes through one small machine, one event at a time. An event is taken only when the machine is idle (`mail_idle`: `mail_state` is 0 and no chain is being reclaimed). There are five kinds, and when two are offered in the same cycle the earlier in this list wins.

| `mail_kind` | Event | Raised by | Thread looked at |
| --- | --- | --- | --- |
| 2 | Reset | `mail_resetting`: a thread ends (`ends`). Its mailbox is given back. | `thread_number`, the thread in the turn |
| 0 | Receive | `receive_parks`: a thread's `receive` instruction asks (`receive_asks`). | `thread_number`, the thread in the turn; its slot is kept in `mail_slot` |
| 3, 4 | Mark away, mark back | `mail_marks`: the controller that puts threads away asks for a thread to be marked as leaving its slot (3) or as back in one (4), and no thread is asking to receive this cycle. See [Threads put away](threads-put-away.md). | `away_thread`, the controller's |
| 1 | File | `mail_files`: a record waits in `unfiled`, no thread and no controller is asking this cycle, and `mail_stalled` is down. | `file_number`, from the record |

| `mail_state` | Name here | What happens in it |
| --- | --- | --- |
| 0 | Idle | An event is taken: its kind and the thread's number go into `mail_kind` and `mail_number`, and the thread's word of `mail_pointers` is addressed. For a file the message's first cell and its link are addressed too. |
| 1 | Looks (`mail_looks`) | The pointers are back from memory. One of the outcomes in the next table is chosen. The thread's first cell and its link are addressed, for a receive. |
| 2 | Walks (`mail_frees`) | One cycle for each cell of the message being handed over. The cell at `mail_walk_at` is back from memory and is given back to the free ring, the pointers are written with the head moved on, and the cell after it is addressed. A cell that is not the message's last is written onto the parked thread's data stack at `deliver_place` (`deliver_writes`). The last cell goes into `mail_cell` and the machine moves on. |
| 3 | Hands over | `mail_cell` is offered to the turn as the thread's answer. The machine waits here until the turn takes the wake (`receive_landed`), then goes idle. |

The machine hands over one message at a time. While it walks a message onto one thread's stack, and until the turn has taken that thread's wake, it takes no other event: another thread's `receive` retries, and filing waits.

### Every outcome of a look

`mail_holds` is `mail_count` not zero. `accept_known` is the number's alive bit set and its generation equal to the record's. `mail_fits` is described under [the limit](#the-limit-and-a-full-mailbox). The outcomes of the controller's two events (`mail_leaves`, `mail_backs`) are on [Threads put away](threads-put-away.md).

| Signal | Kind | Condition | What it writes | Next state |
| --- | --- | --- | --- | --- |
| `mail_gives` | Receive | The mailbox holds a cell. | Nothing in memory this cycle. The walk is set up: `mail_walk_at` = the head, the tail and the count in `mail_held_tail` and `mail_held_count`, `deliver_place` = the thread's parked data pointer plus two, `deliver_got` = 0, `deliver_wanted` = the count its instruction says. | 2 |
| `mail_waits` | Receive | The mailbox is empty. | The pointers again with `waiting` set. | 0 |
| `mail_resets` | Reset | Always. | The pointers as zero. If the old chain held cells, the reclaim walk starts at its head for its count. | 0 |
| `mail_drops` | File | Not `accept_known`: the thread is gone or the name is an old generation's. | The record is taken from `unfiled`. The reclaim walk starts at the message's head for its count. `undelivered_held` goes up and a report is made. | 0 |
| `mail_refuses` | File | Known, and not `mail_fits`. | `mail_stalled` goes up. The record stays at the head of `unfiled`. | 0 |
| `mail_hands` | File | Known, and the thread is `waiting`. | The record is taken and the message's first cell, already read, has its pool cell given back. If it is also the last, it goes into `mail_cell`. If not (`mail_hands_on`), it is written onto the thread's data stack at its parked data pointer plus two, and the walk goes on from its link. The thread's slot is read from `thread_place` (`mail_hands_slot`). Pointers: `waiting` 0, count = the message's count less one, tail = the message's tail, head = the first cell's link. | 3 for a message of one cell, else 2 |
| `mail_join_waits` | File | Known, not waiting, fits, the mailbox holds cells, and a landing cell is writing its own link this cycle (`land_links`). | Nothing. `mail_links` has one write a cycle and the landing cell has it. | 1 again |
| `mail_joins` | File | Known, not waiting, fits, and not `mail_join_waits`. | The record is taken. If the mailbox holds cells, `mail_links[mail_tail]` = the message's head. Pointers: count = old count plus the message's, tail = the message's tail, head = the old head, or the message's head if the mailbox was empty. A thread that is put away and not yet in the ring of threads ready to come back is put in it (`ready_push`). | 0 |

A thread that is `waiting` always has an empty mailbox, because `mail_waits` happens only when the count is zero, so `mail_hands` and `mail_refuses` never meet.

## Filing a message

Filing takes two cycles a message when the machine is free: one to take the event and address the memories, one to look and write. The record's number addresses `generations` and `thread_place` all the time the record is at the head of the queue, so `accept_known` and the thread's slot are ready when the machine looks.

```seq
actors: u=unfiled queue | m=Mailbox machine | p=mail_pointers | l=mail_links
[cycle 0] u -> m : a record is at the head. mail_files: idle, not stalled, no receive asking
m -> p : address file_number
note m : mail_state = 1, mail_kind = 1, mail_number = file_number
[cycle 1] p --> m : head, tail, count, waiting 0
note m : accept_known and mail_fits, so mail_joins
m -> l : mail_links[mail_tail] = file_head (if the mailbox held cells)
m -> p : count + file_count, tail = file_tail, head kept
m --> u : record taken
note m : mail_state = 0
```

*Joining: the message's chain is hung on the end of the thread's chain with one link, and none of its cells is read or moved. If a cell of another message lands in cycle 1 and writes its link, the join waits a cycle in the same state.*

```seq
actors: u=unfiled queue | m=Mailbox machine | p=Pool memories | k=The slot's data stack | t=The turn
[cycle 0] u -> m : a record is at the head. mail_files
m -> p : address mail_pointers[file_number], mailbox[file_head], mail_links[file_head]
[cycle 1] p --> m : waiting 1; the message's first cell, not last; its link
note m : mail_hands and mail_hands_on. The thread's slot is mail_hands_slot, from thread_place
m -> k : deliver_writes: the first cell is written at the slot's receive_pointer + 2
m -> p : give file_head back to the free ring. Pointers: waiting 0, count - 1, head = link. The next cell is addressed
m --> u : record taken
note m : mail_state = 2
[cycle 2] p --> m : the second cell, last
note m : mail_cell = the cell, with deliver_whole above it. mail_state = 3
m -> p : give the cell back. Pointers: count - 1, head = link
[cycle 3] m -> t : receive wants a wake. receive_landed when stage 2 is not held and no earlier port is waking
note t : wake_valid: answers[mail_slot] = mail_cell; the thread enters stage 1
[cycle 4] t -> t : stage 2: the thread's record and the receive instruction are read
[cycle 5] t -> t : stage 3: ReceiveCells 2 runs again with awaiting set and completes: the last cell is the top, the data pointer rises by 2
```

*Handing over: the message is walked from where it landed, in the look that files it and the cycles after. Counted from the source, not read from a trace, the whole of a message of *n* cells is on the thread's stack at the end of cycle *n* + 3 after the machine takes the record, if the turn takes the wake at once. A message of one cell has no walk: `mail_hands` puts its cell in `mail_cell` and the wake is asked for in cycle 2.*

## Receive

`receive ( place bits )` compiles to one external instruction, `ReceiveCells 2`. The names in the comment are the count of the message's cells, and a `receive` with no comment is `ReceiveCells 1`. There is one external operation for each count from 1 to 16 (`messageCellsMost`).

In the turn's third stage the instruction raises `receive_asks`. If the mailbox machine is idle the thread parks (`receive_parks`): its record is written with `awaiting` set, it leaves the turn and is not put back in the run queue. If the machine is busy the thread does not park; it asks again on its next turn (`retries`). How parking and waking work in general is on [The core's turn](core.md#an-instruction-that-parks-and-is-woken).

The turn that parks does two things more, so that the machine can write the message while the thread is away from the turn:

- It writes the thread's top to its data stack where a push would put it, at the data pointer plus one. The message goes above that.
- It keeps, for the slot, the data pointer and the count the instruction says, in `receive_pointer_k` and `receive_count_k`. A thread may wait long for a message, and the machine serves other threads meanwhile.

The machine then hands the whole message over. It walks the message's cells a cycle each. Every cell but the last is written onto the parked thread's data stack, the first at the parked pointer plus two and each after it one place higher, and each pool cell is given back as it is read. The last cell is the answer that wakes the thread. The turn that completes the instruction makes that cell the top and moves the data pointer up by the count (`message_pointer_taken`).

```seq
actors: t=The turn | m=Mailbox machine | p=Pool memories | k=The slot's data stack
[cycle 0] t -> m : stage 3 runs ReceiveCells 2: receive_asks, receive_parks
t -> k : the top is written at the data pointer + 1
note t : record written with awaiting 1; receive_pointer and receive_count kept for the slot; the thread leaves the turn
m -> p : address mail_pointers[thread_number]
[cycle 1] p --> m : head, tail, count
note m : mail_holds, so mail_gives. mail_state = 2. deliver_place = receive_pointer + 2
m -> p : address mailbox[mail_head], mail_links[mail_head]
[cycle 2] p --> m : the first cell, not last; its link
m -> k : deliver_writes: the cell is written at deliver_place
m -> p : give the cell back to the free ring. Pointers: count - 1, head = link. The next cell is addressed
[cycle 3] p --> m : the second cell, last
note m : mail_cell = the cell, with deliver_whole above it. mail_state = 3
m -> p : give the cell back. Pointers: count - 1, head = link
[cycle 4] m -> t : receive wants a wake; receive_landed
note t : wake_valid: answers[mail_slot] = mail_cell; stage 1 takes the thread. mail_state = 0
[cycle 5] t -> t : stage 2: the record, the instruction and the answer are read
[cycle 6] t -> t : stage 3: ReceiveCells 2 runs with awaiting 1 and completes. The last cell is the new top; the data pointer rises by 2
```

*A message of *n* cells by `receive` takes *n* + 5 cycles, 0 to *n* + 4, when the machine is idle and the turn takes the wake at once: six for one cell, seven for two. The cycles are counted from the source, not read from a simulator trace. Other threads use the turn in the cycles between the park and the completing turn.*

The wake in cycle 4 can be later. A wake is taken only when the turn's second stage is not held (`can_take`), and when several ports want to wake a thread in the same cycle the one declared first goes first; the mailbox is the last in that order. The machine stays in state 3, and so takes no other event, until the wake is taken.

While the machine walks, it has the data stack of the thread's slot. That is a `StackLease` in the source, the write side of what the sender has for reading ([Sending](sending.md#the-sender-has-the-threads-stack)): `deliver_writes`, `deliver_slot`, `deliver_at` and `deliver_cell`. Each slot's data stack is a memory of its own, so the machine writes the parked thread's stack in the same cycle that the turn runs another thread on another slot's. A thread that waits in `receive` with no mail may be put away by the controller, and then runs its `receive` again when it is brought back ([Threads put away](threads-put-away.md#bringing-a-thread-back)).

```seq
actors: t=The turn | m=Mailbox machine | p=mail_pointers | u=unfiled queue
[cycle 0] t -> m : stage 3 runs receive: receive_parks. The top is written to the stack; the pointer and the count are kept
m -> p : address mail_pointers[thread_number]
[cycle 1] p --> m : count 0
note m : mail_waits. mail_state = 0
m -> p : the same pointers with waiting 1
note t : the thread stays parked, out of the run queue
== some time later ==
[later] u -> m : a message for the thread is filed: mail_hands, as in the figure above
m -> t : its cells are written onto the thread's stack and its last cell wakes the thread
```

*An empty mailbox costs two cycles of the machine and leaves a mark. The next message filed for the thread is handed to it directly.*

### A message of another length

The count is the instruction's, and the message has a length of its own: the machine walks to the message's last mark whatever the count. So the answer carries one bit above its cell, bit 32 of `mail_cell`, that says the message had as many cells as the instruction says (`deliver_whole`: `deliver_got` plus one against `deliver_wanted`). The check is made at the thread's completing turn. If the bit is clear, or the data pointer would pass the stack's depth, that turn overruns. It is the receiving thread's fault, and it is reported with the thread and the address like any overrun ([Faults](core.md#faults)).

## The first cells, and the rest into a block

A message may be taken in two parts: its first cells onto the stack, and the cells after them into the block the thread has in use. A core has these words when its build says so (`runs`), with [`send-run`](sending.md#a-run-of-a-block).

```
receive-head ( what )
edge 1 receive-run
```

| Word | Operation | Stack | What the machine does |
| --- | --- | --- | --- |
| `receive-head ( what )` | `ReceiveHead 1`; the comment's names are the count, 1 to 7 | pushes the count of cells | As `receive`, and it stops when it has the count (`deliver_stops`). The cells after them stay where they are, at the head of the thread's mailbox. A thread with no mail waits. |
| `edge 1 receive-run` | `ReceiveRun` | the place and the step are dropped, and how many cells there were is pushed | Walks the message at the head of the mailbox to its last mark, a cell a cycle, and writes each to the memory of blocks: the first at `edge` in the block in use, each after it a step on. |

The turn that parks a `receive-run` keeps the place, the step, and the start and the size of the block the thread has in use (`mail_run_place`, `mail_run_step`, `mail_run_block`, `mail_run_limit`). The machine writes the memory of blocks in any cycle the turn is not writing it; in a cycle the turn is, the walk stands still (`mail_run_waits`).

What is left at the head of a mailbox after a `receive-head` is taken by whichever of `receive-run`, `receive` or `receive-head` comes next: it ends at the message's last mark like any message. So a program can read what a message is and then choose how to take the rest:

```
: hear ( -- )
  receive-head ( what )
  dup 0= if drop  edge 1 receive-run drop  else
  1 = if  receive ( x y )  ...  then then ;
```

Each of these stops the thread with a fault at its completing turn:

| What | Why |
| --- | --- |
| A `receive-head` of a message that ends within the cells it takes, or at the last of them | The answer's bit says so (`deliver_whole` is down). A message taken in parts has at least one cell after its first. |
| A `receive-run` with nothing in the mailbox | It does not wait. The cells it is for are there already when a `receive-head` took the ones before them, because a message is filed whole. |
| A `receive-run` with no block in use, or a cell whose place is outside the block | The cells before that one are written, that one and those after it are not, and all of the message is taken from the mailbox. |

## The limit, and a full mailbox

A thread may hold `mailbox` cells of messages, 7 in the Mandelbrot build. The rule is applied when a message is filed, not when it lands:

```
mail_count_after = mail_count + file_count
mail_fits        = the mailbox is empty, or mail_count_after is 7 or fewer
```

A message always fits an empty mailbox, however long it is. Otherwise a message that would take the thread past its limit is refused.

A refusal sets `mail_stalled`, and while it is up **no message is filed for any thread of the core**. The refused record stays at the head of `unfiled` and everything behind it waits. `mail_stalled` comes down in two cases:

- Any thread's `receive` is taken by the machine (`receive_parks`). It need not be the thread that is full. Filing is then tried again, and is refused again if the message still does not fit.
- The record at the head turns out to be for a thread that is no longer there (not `accept_known`, with the machine idle). It is then filed, which drops it.

What follows from a stall, in order: the `unfiled` queue fills (2 records); the last beat of the next message is not taken; that message holds the `inbox` merge; `arrive_queue` fills (2 beats); the core stops taking beats from the grid, and the message behind holds its path through the routers. Cells of messages already landing keep going into the pool until their last beat. The pool's own bound is a separate one: when no free cell is ready (`mail_cell_ready` down), no beat lands.

So a thread that is sent messages while it is not receiving can stop its whole core, and a message that makes a thread on that core is among what the core stops taking. A program is written so that every thread that is sent messages takes them. The Mandelbrot example's first thread, for one, takes one ready for each storer it starts, straight after the `spawn` ([a run, end to end](run.md)).

The limit bounds what one thread may keep of the shared pool. It does not bound what has landed and is not yet filed: up to two whole messages in `unfiled` and one more being landed are in the pool as well.

## Dropping, and getting cells back

A message is dropped in two places.

- **For another node.** A beat whose head named a different node (`accept_elsewhere`) is taken and thrown away as it comes (`accept_drops_elsewhere`). It never reaches the pool. A core's own sends are routed away before the merge when they name another node, and the grid delivers by node number, so this is a guard and not an ordinary path.
- **For a thread that is gone.** The message has already landed. At filing, `mail_drops` takes its record and starts the reclaim walk over its cells.

Either sets `undelivered_held`, which stays up and drives the core's `undelivered` output. In a build with reports, a report with code 4 is queued, naming the destination the message was for (`accept_dropped_for`), if the reports queue has room; a report of this kind is lost when it has none. Reports are described on [Threads and scheduling](threads.md#reports).

### The reclaim walk

A chain nobody will read goes back to the free ring a cell at a time. `mail_reclaim_at` is the cell to give back and `mail_reclaim_left` how many remain; the walk runs while that is not zero (`mail_reclaiming`), and the machine takes no event until it ends. Each cell takes two cycles: in the first (`mail_reclaims`) the cell is pushed onto the free ring and its link is addressed; in the second (`mail_reclaim_step` up) the link is back and becomes `mail_reclaim_at`, and the count goes down. Landing continues during a walk, since it does not use the machine.

## A mailbox given back when its thread ends

A mailbox is kept by the thread's number, and a number may wait long for its next thread, so a thread's mailbox is given back as the thread ends. The end is the machine's reset event: `mail_resetting` is `ends`, and it has the first claim on the machine. A thread's last instruction does not run until the machine is idle (`end_waits`); the thread retries it on its next turn. The look writes the thread's pointers as zero, and if the thread left cells behind, the reclaim walk gives them back.

A message sent to the ended thread that has landed but is not yet filed is caught separately: the end cleared the number's alive bit and raised its generation, so the record's name is not `accept_known` and the message is dropped.

A message that makes a thread does not reset anything, but its first beat is still taken only when the machine is idle (`mail_idle` in `build_wants`).

## What this costs

**In turns.** Two for a `receive` of a message of any length: the park and the completing turn. A `receive` that finds the machine busy takes a turn more for each retry.

**In cycles.** A message leaves the network a beat a cycle. Filing takes two cycles a message. A `receive` of a message of *n* cells takes *n* + 5 cycles when the machine is idle and the turn takes the wake at once. All three are counted from the source.

**In area.** The only measurement is of an earlier build, routed on 2026-12-11: sixteen cores of 32 slots with a pool of 256 cells, every memory in block RAM, and a mailbox machine that handed a thread one cell at each park. The table is the average of its sixteen cores, split by the name of the signal each LUT drives, so it is a guide. Landing, the pool and filing are the same in the current source; the hand-over is not, and the current sizes have not been measured.

| Part of a core | LUTs | Flip-flops | Block RAMs |
| --- | ---: | ---: | ---: |
| Arriving: the two-beat queue and the merge | 7 | 106 | 0 |
| Landing and the pool: cells, links, free ring, unfiled records | 156 | 178 | 3 |
| Mailbox machine: filing and receive | 151 | 54 | 2 |
| Receiving in all | 314 | 338 | 5 |
| One core, for scale | 1,618 | 1,073 | 11 |

## Limits

| Limit | In this build | At the limit |
| --- | --- | --- |
| Cells in a message, its destination not counted | 16 (`messageCellsMost`) | The compiler refuses the `receive`. A message with a run of a block may be as long as the kind's `message` depth, and is taken with `receive-head` and `receive-run`. |
| Cells of messages one thread may hold | 7 (the kind's `mailbox` depth) | A message that would pass it is refused at filing, and no message is filed for any thread of the core until some thread's `receive` is taken ([above](#the-limit-and-a-full-mailbox)). An empty mailbox takes a message of any length. |
| Cells in the pool, for all the core's threads | 64 (`mailPool`) | No beat lands until a cell is given back. |
| Messages landed and not yet filed | 2 (the kind's `incoming` depth) | The last beat of the next message waits in the merge. |
| Messages being handed to a thread | 1 | Another thread's `receive` retries and filing waits. What this costs a core with many threads receiving at once has not been measured. |
| A message for a thread that has ended, or for another node | | It is dropped and `undelivered` goes up. The report of it is lost when the reports queue is full. |
