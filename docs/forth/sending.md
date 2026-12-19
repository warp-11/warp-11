# Sending

A thread sends a message with one instruction. The instruction parks the thread with the message still on its data stack. A sender beside the core then reads the cells from that stack and puts them, a beat a cycle, into the queue that leaves the core, and wakes the thread when the message is out. A message costs the core two turns whatever its length: the turn that parks, and the turn that completes the instruction after the wake. `spawn`, which makes a thread, is sent the same way.

Source: `hdl/Warp11.Forth/Layer.fs` (the block that begins "Sending. A thread that sends parks with its message on its stack", `StackLease` and `BlockLease`), `hdl/Warp11.Forth/Compiler.fs` (`send`, `send-run` and `spawn`), `hdl/Warp11.Forth/Ports.fs` (`SendCells`, `SpawnCells`, `SendRun`, `messageCellsMost`), `hdl/Warp11/Messages.fs` (`messageMerge`, `messageRoute`). Widths are for the Mandelbrot kind (`Mandelbrot.fs`) built with `boardBuild` (`Benchmarks.fs`): 32-bit cells, 8 slots a core, stacks of 63 cells, a queue of 128 beats.

Status: the sender runs on the KV260 in the Minority Game's sixteen-core builds (2026-12-15 and 2026-12-16), whose runs are held to the same game written in F# ([Agent models: how fast](agent-models.md)). The checks in `hdl/Warp11.Forth/LayerChecks.fs` run it in the simulator. The Mandelbrot example has not been built for a board with it.

## What the program writes

```
with 10 20 friend send
```

`with` marks the depth of the data stack and compiles to nothing. The words after it push the message's cells and then its destination. `send` counts what was pushed since `with` and compiles to one external instruction. The count is in the instruction: there is one external operation for each count from 1 to 16 (`messageCellsMost`), so a message has at most 16 cells after its destination.

| Source | Instructions | Data stack before, top at the right | After |
| --- | --- | --- | --- |
| `with 10 20 friend send` | `SendCells 2` | `x 10 20 friend` | `x` |
| `with 1 2 this-core spawn worker` | the literal of `worker`'s address, then `SpawnCells 2` | `x 1 2 core address` | `x` |

A `SendCells` of *n* cells drops *n* + 1 cells: the message and its destination. A `SpawnCells` of *n* cells drops *n* + 2: the cells handed over, the core that makes the thread, and the word's address. The core takes the drop from which operation the instruction names (`message_drop`), not from the instruction's two move bits. `SpawnCells` has a count from 0 to 15. What the core that receives a spawn does with it is on [Making a thread](threads.md#making-a-thread).

## The order of a message's cells

The message is never copied into registers. It stays where the program pushed it until the sender reads it. The top of the data stack is in the thread's record, and the cells under it are in the slot's stack memory, the cell under the top at the place the data pointer names. For `with 10 20 friend send` with the data pointer at *p*:

| Where | Cell | On the wire |
| --- | --- | --- |
| The top, in the record | `friend` | Beat 1: the destination. |
| Stack place *p* − 1 | `10` | Beat 2. |
| Stack place *p* | `20` | Beat 3, marked last. |
| Stack place *p* − 2 | `x` | Not sent. Read last: it is the answer that wakes the thread and becomes its new top. |

So the message on the wire is `[friend; 10; 20]`: the destination, then the cells in the order they were written. The receiver's `receive ( a b )` gets 10 and then 20.

A spawn has the word's address on top and the core that makes the thread under it, and they leave in the other order. For `with 1 2 this-core spawn worker`:

| Where | Cell | On the wire |
| --- | --- | --- |
| Stack place *p* | the core's address, creator bit set | Beat 1: the destination. |
| The top, in the record | the address of `worker` | Beat 2. Marked last when no cells are handed over. |
| Stack place *p* − 2 | `1` | Beat 3. |
| Stack place *p* − 1 | `2` | Beat 4, marked last. |
| Stack place *p* − 3 | `x` | Not sent. The answer, and the new top. |

## The instruction parks

In the turn's third stage the instruction asks, and `send_parks` goes up in the same cycle. Nothing can refuse it, so a send never retries. As with any park, the thread's record is written as it was with `awaiting` set, and the thread is in no queue until it is woken ([The core's turn](core.md#an-instruction-that-parks-and-is-woken)). Nothing on the stack changes.

In that cycle one word is written to the memory `send_ring` at `send_ring_tail`: everything the sender needs to find the message.

```bits
title: A word of send_ring, 47 bits with 8 slots
46 | spawn | The instruction is a SpawnCells: the maker is under the top and leaves first.
45:41 | count | Cells in the message, from the instruction: 1 to 16, or 0 to 15 for a spawn.
40:35 | data pointer | The thread's data pointer as it parked.
34:3 | top | The top of the stack: the destination, or for a spawn the word's address.
2:0 | slot | The slot the thread is parked in.
```

The width is `1 + messageCountBits + dataBits + cellWidth + slotBits`, which is 1 + 5 + 6 + 32 + 3. The ring has a word a slot. A slot is in it once at most, because a parked thread runs no instruction, so the ring never fills. It is a memory placed by the build's `ring` setting, with the registers `send_ring_head`, `send_ring_tail` (3 bits each) and `send_ring_count` (4 bits).

## The sender

The sender is a machine of seven states (`send_state`, 3 bits). It takes one parked thread's message at a time, in the order the threads parked.

| `send_state` | Name here | What happens in it | Next |
| --- | --- | --- | --- |
| 0 | Idle | Waits for `send_ring_count` to be other than zero. | 6 |
| 6 | Fetches | The word at `send_ring_head` is back from memory, a cycle after the head settled. Its fields are loaded: `send_slot`, `send_top`, `send_pointer`, `send_left` (the count) and `send_spawns`. Two places are worked out: `send_at`, the place of the message's deepest cell (the pointer less the count, plus one; for a spawn the pointer less the count), and `send_under`, the place of the cell under the message (one less than that). The head moves on. | 2, or 1 for a spawn |
| 1 | Aims at the maker | A spawn only. The stack is read at `send_pointer`, where the core that makes the thread is. One cycle. | 2 |
| 2 | Destination beat | Offers the message's first beat: `send_top`, or for a spawn the cell just read. For a send the stack's read is aimed at `send_at`; for a spawn it stays on the maker. | 4, or 3 for a spawn |
| 3 | Address beat | A spawn only. Offers `send_top`, the word's address, with the stack's read aimed at `send_at`. It is the last beat when the count is zero, and the read is then aimed at `send_under`. | 4, or 5 after a last beat |
| 4 | Cells | Offers the cell the stack's read brought, `send_read`. Each beat taken moves `send_at` up one and `send_left` down one, and aims the read at the next cell. The beat with `send_left` at 1 is marked last; when it is taken the read is aimed at `send_under`. | 5 after the last beat |
| 5 | Wakes | `send_read` is the cell under the message. The sender asks for a wake of the thread in `send_slot` with that cell as its answer, and waits until the turn takes it (`send_landed`). | 0 |

A beat is offered as `send_out_cell` and `send_out_last` while the state is 2, 3 or 4, and moves when `send_out_ready` is up (`send_moves`). With the way clear that is a beat a cycle.

The woken thread runs the same instruction again with `awaiting` set, and that turn completes it: the top becomes the answer and the data pointer drops by `message_drop`.

```seq
actors: t=The turn | g=send_ring | s=Sender (send_state) | k=The slot's data stack | m=send_merge, send_queue
[cycle 0] t -> g : stage 3 runs SendCells 2: send_parks. Slot, top, data pointer, count 2 and spawn 0 are written at send_ring_tail
note t : the record is written with awaiting 1; the thread leaves the turn
[cycle 1] g -> s : send_ring_count is not zero: send_state 0 to 6
[cycle 2] g -> s : the ring's word arrives. send_slot, send_top, send_pointer, send_left, send_at and send_under are loaded
[cycle 3] s -> m : beat 1: send_top, the destination, not last
s -> k : send_holds: the read is aimed at send_at
[cycle 4] k --> s : send_read = 10
s -> m : beat 2: 10, not last. The read is aimed at the next place
[cycle 5] k --> s : send_read = 20
s -> m : beat 3: 20, last. The read is aimed at send_under
[cycle 6] k --> s : send_read = the cell under the message
s -> t : send_state 5: wants a wake; send_landed
note t : wake_valid: answers[send_slot] = that cell; stage 1 takes the thread
[cycle 7] t -> t : stage 2: the record, the instruction and the answer are read
[cycle 8] t -> t : stage 3: SendCells 2 runs with awaiting 1 and completes. The answer is the new top; the data pointer drops by 3
m -> m : whole messages, the threads' and the core's reports in turn; then the queue's head beat to send_route
```

*Sending `with 10 20 friend send`. The cycles are counted from the source, not read from a simulator trace, and are the earliest possible: the ring is empty, `send_out_ready` is up each cycle, and the turn takes the wake at once. A message of *n* cells is then *n* + 7 cycles from the park to the completing turn. The third stage runs other threads in the cycles between.*

## The sender has the thread's stack

Each slot's data stack is a memory of its own (`data_buffer_k`). A machine beside the core that has a parked thread's data stack is a `StackLease` in the source: while it holds, the stack of the slot it names is read at the place it gives, and the word comes back a cycle later. The sender's lease is `send_holds` (up in every state but 0 and 6), `send_slot`, `send_stack_at` and `send_read`. It reads and never writes.

The choice is made for each slot's memory by itself (`readApart`): the lease's place while the lease holds that slot, the controller's while it copies that slot (`away_owns`), and the turn's otherwise. So the sender reads the parked thread's stack in the same cycle that the turn runs another thread on another slot's stack. The mailbox machine has a lease of the same kind that writes ([receive](receiving.md#receive)).

A thread parked in a send keeps its slot until it is woken. The controller that puts threads away takes a thread asleep in `receive` with no mail, or stops one as it comes to its turn with `awaiting` clear, and a thread parked in a send is neither ([Threads put away](threads-put-away.md#putting-a-thread-away)).

## The path out of the core

```flow
The sender :: send_out_cell and send_out_last; a beat a cycle while send_state is 2, 3 or 4 -> send_merge :: whole messages, in turn with the core's reports -> send_queue :: 128 beats of a cell and a last mark -> send_route :: reads the node bits of each message's first cell
send_route, here :: the destination's node is this core -> send_local_* :: one input of the core's own inbox merge -> The core's intake :: as if it had come from the grid
send_route, away :: any other node -> messages_leaving :: the core's port to whatever connects the nodes
```

| Stage | Kind | What it does |
| --- | --- | --- |
| The sender | Registers, and `send_ring` as the build's `ring` setting says | Reads one parked thread's message from its data stack and offers it a beat at a time. |
| `send_merge` | Registers | `messageMerge` of the threads' messages and the reports. A stream owns the merge from its first beat to its last, and the two take turns (`send_merge_turn`). Present only when the build has reports. |
| `send_queue` | Queue | `streamFifo` of `depths.outgoing` beats, 128 for the Mandelbrot kind, each 33 bits. At that depth `streamFifo` keeps the beats in block RAM. It is what lets the sender finish a message, and wake its thread, while the grid is slow. |
| `send_route` | Registers | `messageRoute` to two streams. The choice is made from a message's first cell, its top `nodeBits` bits against the core's `messages_node`, and held in `send_route_held` until the last beat. |

### A message for a thread of the same core

A message whose destination names the sending core never touches the grid. `send_route` hands it to `send_local_cell`, `send_local_last` and `send_local_valid`, which are the second input of the core's `inbox` merge beside the beats arriving from the network. From there it is landed and filed like any other message, as [Receiving and mailboxes](receiving.md) describes. This is also the path of `this-core spawn`.

The check is on the node bits alone, so a message to the core's own thread creator and a message to one of its threads both stay inside.

## A run of a block

A message's cells may come from the block the thread has in use ([Records, and a block in use](instructions.md#records-and-a-block-in-use)) as well as from its stack. The program names the run and the sender reads it from the memory of blocks, so a row of a table costs the core the same two turns as one cell.

```
with 7 edge 1 18 friend send-run
```

| On the stack, deepest first | What it is |
| --- | --- |
| `7` | The message's first cells, from the stack: none to seven of them (`runCellsMost`). |
| `edge` | The place in the block of the run's first cell. |
| `1` | The step from one cell of the run to the next. A step of a row's length sends a column. |
| `18` | How many cells the run has. |
| `friend` | The destination, on top. |

The message on the wire is the destination, then the cells from the stack in the order written, then the run: the cell at `edge`, the cell at `edge` + 1, and so on for 18. The last of the run is marked last. `send-run` compiles to one `SendRun n`, where *n* is the count of cells from the stack, and drops *n* + 4 cells.

A core has the word only when its build says so (`runs`), and the build refuses a program that uses it otherwise. A build with `runs` gives the sender and the mailbox machine the memory of blocks in the cycles the turn does not use it.

**What the sender does.** The word in `send_ring` has one bit more, that the message has a run. For such a message the sender goes through eight states more (`send_state` is 4 bits):

| State | What it does |
| --- | --- |
| 7, 8, 9, 10 | Reads the count, the step and the place from the thread's stack, a cycle each, through the lease it has on that stack. |
| 11 | Checks the run: a bit of the count a cycle, it adds up the place of the run's last cell and holds it to the size of the block. |
| 2, 4 | The destination and the stack's cells, as for any message. |
| 12 | Asks the memory of blocks for the run's next cell (`run_read_wants`). The turn's own read of an own cell or a field, the read ahead of one, and the debug port's go first; the sender is granted any other cycle (`run_read_granted`). |
| 13 | The cell is there. It is the beat offered, and it is kept in `send_run_cell` if the queue does not take it this cycle. |
| 14 | Offers the kept cell until the queue takes it. |

A run's cell is two cycles when the queue takes each and the turn is not reading the memory. The sender reads and never writes it.

**A run that may not be sent.** The check in state 11 refuses a run when the thread has no block in use, when the count is zero, when the stack's cells and the run together are more than the kind's `message` depth, and when the place, the step or the last cell's place is outside the block. Nothing is sent. The thread is woken with the bit above its answer set, and its completing turn overruns: the thread is stopped and the fault is up, as for any overrun ([Faults](core.md#faults)).

**Its cost in cycles,** counted from the source: for *n* cells of the stack and a run of *r*, *n* + 2*r* + 12 + *b* from the park to the completing turn at the earliest, where *b* is how many bits *r* − 1 takes (5 for a run of 17 to 32 cells). An edge of 18 patches with one cell before it is 54 cycles.

## What holds a sender back

| Cause | Signal to look at | Effect on the sending thread |
| --- | --- | --- |
| Other threads of the core parked in a send first. | `send_ring_count` not zero while `send_state` is not 0 | The thread stays parked. The sender takes the ring in order, one message at a time. |
| `send_queue` is full. | `send_out_ready` down while `send_state` is 2, 3 or 4 | The sender holds its beat. The thread stays parked, and so does every thread behind it in the ring. |
| A report is passing through `send_merge`. | `send_merge_busy` with the reports stream as owner (`send_merge_owner`) | The same, for the four beats of the report. |
| The grid does not take beats. | `messages_leaving_ready` down | Nothing until the queue fills. Then as for a full queue. |
| The core's own intake does not take local beats. | `send_local_ready` down | The message at the queue's head waits, and every message behind it waits with it, whether for here or away. |
| The turn does not take the wake. | `send_landed` down while `send_state` is 5 | A wake is taken only when the turn's second stage is not held (`can_take`) and no port declared earlier is waking a thread that cycle. The sender stays in state 5 and begins no other message. |

A send always parks its thread and never retries. A thread that waits to send is in no queue and costs the core no turns while it waits.

The queue has one head, so a message for a busy destination holds back messages behind it that are for other destinations.

## A message too long, and a stack too short

The compiler refuses a `send` of more than 16 cells and a `spawn` that hands over more than 15. The build refuses a program whose longest message is more than the kind states (`program.messageCells` against `depths.message`, where a spawn counts the word's address as a cell). The message is never held in registers, so without runs that check is all `depths.message` does and it sizes nothing in the core. With runs it is also the most cells a message with a run may have, held at run time, and it sets the width of the run's count.

A `SendCells` or `SpawnCells` that asks for more cells than the data stack holds is not sent (`message_short`: the data pointer is less than what the instruction would drop). It does not ask and does not park. It overruns in that turn, which is a fault like any other overrun: the thread is stopped, `fault` goes up and stays up, and a report with the thread and the address is queued if there is room ([Faults](core.md#faults)).

## What it costs

**In turns.** Two for a message of any length: the park and the completing turn.

**In cycles.** *n* + 7 for a message of *n* cells at the earliest, from the park to the completing turn, counted from the source as in the figure above.

**In registers.** The sender's own, with the widths above: `send_state` (3), `send_slot` (3), `send_top` (32), `send_pointer`, `send_at` and `send_under` (6 each), `send_left` (5), `send_spawns` (1), and the ring's head, tail and count. None of it grows with the longest message. The ring is 8 words of 47 bits.

**In area.** Not measured: the sender has not been synthesised by itself. The size of a whole design that has it, and the speed of a model whose agents send and receive every round, are on [Agent models: how fast](agent-models.md).
