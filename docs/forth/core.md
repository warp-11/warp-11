# The core's turn

A core keeps nothing of its own. Every thread that is at work lives in a slot: a word of the `records` memory and two stacks, each a memory of its own. The core runs one instruction for whichever thread it is handed, in three registered stages. A thread that has more to do keeps the third stage and runs an instruction every cycle.

Source: `hdl/Warp11.Forth/Layer.fs`, function `forthCore`, from the comment "Three stages" to the end of the file. Signal names below are the names in the simulator; inside the design they are under `core_N`.

A core may hold more threads than it has slots. Each thread is known by its number in a thread table, and in a core built with more threads than slots a controller beside the core puts a thread away when its slot is wanted and brings it back when it has a reason to run ([Threads put away](threads-put-away.md)). Sending and receiving are also done beside the core: the instruction parks its thread, and a machine works on the thread's stack while the core runs other threads ([Sending](sending.md), [Receiving and mailboxes](receiving.md)).

Where this page gives a size, it is of the Mandelbrot kind in the board's build as the source states them (`kindOf` in `Mandelbrot.fs`, `boardBuild` in `Benchmarks.fs`): cells of 32 bits, 8 slots a core, a table of 64 threads, data and return stacks of 63 cells, code addresses of 13 bits, a slice of 256 instructions.

This core runs on the KV260 in the Minority Game on sixteen cores, which states 4 slots a core.

## The three stages

```flow
Stage 1: take :: choose a thread and address its record -> Stage 2: record read :: the record arrives; code, both stacks and the answer are addressed from it -> Stage 3: run :: one instruction; the record and the stacks are written
```

The first stage chooses the thread for the next turn. Four things can ask for it, and they are served in this order:

| Order | Who | Signal | Slot taken | Why it comes first |
| --- | --- | --- | --- | --- |
| 1 | A thread a port has woken | `wake_valid` | `wake_slot` | The port is holding an answer for it and can do nothing else until it is taken. |
| 2 | A thread being made | `build_take` | `build_into` | A beat of the message that makes it is waiting at the core's intake. See [Threads and scheduling](threads.md). |
| 3 | A borrowed turn | `debug_take` | `debug_slot` | The controller that puts threads away borrows a turn to look at a thread or to set one going ([Threads put away](threads-put-away.md)). In a build with the debug port, the port borrows the same turn ([Host and debug port](debug.md)). |
| 4 | The next thread in the run queue | `ring_pop` | `ring_head_slot` | Everything that is ready and waiting its turn. |

The choice is `slot_1`. Nothing is taken unless `can_take` is up, which is the same as the second stage not being held (`stage_2_held` down). The run queue is also not popped while the core is frozen by the debug port.

The second stage holds the chosen slot in `slot_2` with `valid_2`, and four marks that say what kind of turn it is: `building_2`, `debugging_2`, `debug_read_2` and `woke_2`. The thread's record comes out of the `records` memory in this cycle as `record_read`. The third stage holds `slot_3` with `valid_3` and the record itself in the register `record_held`.

## A thread's record

One word of the `records` memory holds everything about a thread that is not on its stacks. The top of the data stack is in the record, so an instruction that only needs the top and the cell under it reads one stack cell and not two.

```bits
title: A thread's record, 68 bits with a table of 64 threads
67:62 | thread | The number of the thread in this slot (thread_number). A thread is known by its number, not by its slot.
61:58 | generation | How many threads with this number had ended when this one was made. It is the low bits of the thread's name, so a message for a thread that has ended is not given to the one that has its number next.
57 | awaiting | The thread is parked on a port. When it is next handed to the third stage, its instruction is finished with the answer and is not asked again.
56:51 | return pointer | Cells on the return stack. The top of the return stack is at this index.
50:45 | data pointer | Cells on the data stack under the top. The cell under the top is at this index.
44:13 | top | The top of the data stack.
12:0 | pc | The address of the thread's next instruction.
```

The width is `addressWidth + cellWidth + dataBits + returnBits + 1 + generationBits`, which is 13 + 32 + 6 + 6 + 1 + 4 = 62, and the bits of a thread's number above that, 6 for a table of 64 threads. A pointer is 6 bits because it counts from 0 to 63. In `boardBuild` the records are a LUT memory, a word a slot. The full list of a core's memories is on [Memories and registers](memory.md).

## A thread arriving and then staying

Every memory is read in the cycle after it is addressed, whether it is block RAM or LUT memory. So a thread taken in one cycle runs its first instruction two cycles later. After that, a thread that stays addresses the memories from the result of the instruction it is running, and runs one instruction every cycle.

| Cycle | 0 | 1 | 2 | 3 | 4 |
| --- | :---: | :---: | :---: | :---: | :---: |
| Stage 1, take | **thread A chosen** | next thread B chosen, if any | held | held | held |
| Stage 2, record read |  | **A** | B staged | B staged | B staged |
| Stage 3, run |  |  | **A, instruction 1** | **A, instruction 2** | **A, instruction 3** |
| `records` addressed with | `slot_1` = A | `slot_1` = B | B again | B again | B again |
| `code` addressed with (`fetch_address`) |  | A's pc, from `record_read` | `next_pc` of instruction 1 | `next_pc` of instruction 2 | `next_pc` of instruction 3 |
| Data stack addressed with (`next_at`) |  | A's data pointer, from `record_read` | `data_pointer_next` | `data_pointer_next` | `data_pointer_next` |
| Return stack addressed with (`return_top_at`) |  | A's return pointer, from `record_read` | `return_pointer_next` | `return_pointer_next` | `return_pointer_next` |
| `answers` addressed with (`answer_at`) |  | `slot_2` = A | `slot_3` = A | A | A |
| `record_held` loaded with |  | `record_read` of A | the record instruction 1 leaves | the record instruction 2 leaves | the record instruction 3 leaves |

In cycle 2 the third stage has, all read from memory in cycle 1: the instruction (`fetched`), the cell under the top (`next_read`), the top of the return stack (`return_top_read`) and the answer a port left for this slot (`answer`). The program counter, the top and both pointers come out of `record_held` as `pc`, `top`, `data_pointer` and `return_pointer`.

The stack address has the slot above the pointer. Every slot's stack memory is read at the pointer, and the slot's word is chosen from them the cycle after.

When thread A finally leaves the third stage, thread B is already staged with its record read, and it runs in the very next cycle. A change of thread costs no empty cycle when another thread is staged. A thread that leaves and is the only one ready goes round the run queue and runs again three cycles after its last instruction.

### Cells handed on to the next instruction

A thread that stays reads its stacks in the same cycle it writes them. A cell written this cycle is not yet in the memory the next instruction's read returns, so the cell is handed on in a register instead.

| Register | Set when | Used as |
| --- | --- | --- |
| `next_kept`, `next_kept_cell` | The thread stays and its instruction wrote the old top to the data stack. | `next` is the kept cell in place of `next_read`. |
| `return_top_kept`, `return_top_kept_cell` | The thread stays and its instruction wrote the return stack (a call, or a compute instruction with the write-return bit). | `return_top` is the kept cell in place of `return_top_read`. |

## Keeping the third stage: stays, gives way, the slice

A thread keeps the third stage for the next cycle when `stays` is up. That needs three things: its instruction completed, the thread did not end, and `gives_way` is down.

| Signal | What it says |
| --- | --- |
| `stays` | `completes` and not `ends` and not `gives_way`. In a build with a slice of zero this is always down, and every thread goes back to the run queue after every instruction. In any build, a thread in the first of the two cycles of an own cell's read stays for the second, whoever waits. |
| `gives_way` | Up when a thread is staged in the second stage and either the slice is spent (`slice_spent`) or the staged turn is a thread being made, a borrowed turn or a woken thread. Also up at once when any port wants to wake a thread (`wake_wants`), a beat of a new thread is waiting (`build_wants`), the controller or the debug port wants to borrow a turn (`debug_wants`), or the core is frozen. |
| `slice_left` | Loaded with the slice less one (255) when a thread advances into the third stage, and counted down each cycle the thread stays. At zero the slice is spent. A spent slice only matters when another thread is staged; a thread with nothing behind it runs on. |
| `stage_2_held` | Up while a thread is staged and the third stage stays. The staged thread waits with its record addressed every cycle, so the record it advances with is current. A borrowed turn for the very thread the third stage is running is also held a cycle, until that thread's record is written. |
| `stage_2_advances` | The staged thread moves to the third stage: `valid_2` and not `stage_2_held`. |

So a thread runs for at most 256 instructions while another ready thread waits behind it, gives way within one instruction to a woken thread or a new one, and leaves by itself when it parks, ends or must retry. A thread that gives way without parking is pushed on the tail of the run queue. The run queue itself is described in [Threads and scheduling](threads.md).

## Decoding and what is computed

The instruction is 16 bits. Its encodings are on [Instructions](instructions.md). The decode is a handful of wires: `instruction[15]` says a literal, and for the rest bits 14 and 13 say jump, branch, call or the last group, where bit 12 says compute (0) or external (1). An external instruction with bit 7 set is an own cell's.

```flow
T, N, R :: top from the record, next from the data stack, return top from the return stack -> Seventeen candidates :: every operation worked out side by side -> operation, 5 bits :: a tree of two-way choices picks one: computed -> new_top :: the literal, the thread's own name, its core, a destination, a port's answer, an own cell, a block's handle, or computed
```

The seventeen candidates are the operations in their code order: T, N, R, N + T, N − T, and, or, exclusive or, not T, equal, less (signed), less (unsigned), T is zero, shift left, shift right keeping the sign, shift right, and the literal extension. One subtraction (`difference`, 33 bits) serves subtract and all three comparisons. The list is padded to 32 with its last entry, and five levels of two-way choice pick one by the bits of `operation`.

| Instruction | `operation` | `new_top` | `data_move` | `return_move` | `next_pc` |
| --- | --- | --- | --- | --- | --- |
| Literal | not used | the 15 bits, zero above | +1 | 0 | pc + 1 |
| Jump | 0, keep T | T | 0 | 0 | target |
| Branch | 1, take N | N | −1 | 0 | target when T is zero, else pc + 1 |
| Call | 0, keep T | T | 0 | +1 | target; pc + 1 is written to the return stack |
| Compute | bits 4:0 | computed | bits 8:7 | bits 6:5 | R when the returns bit is set, else pc + 1 |
| External | 1, take N | the answer when it takes a result; the name, core or destination for those three; T for `own-block`, the new handle for `allocate`, the handle with the place added for the checked add of `block@` and `block!`; else N | bits 9:8, but for the message operations see below | −1 when it returns | R when it returns; else pc + 1 |
| Own cell | 1, take N | the cell for a read; N for a write | bits 9:8, and 0 in the first of a read's two cycles | −1 when it returns, and 0 in the first of a read's two cycles | pc in the first of a read's two cycles; R when it returns; else pc + 1 |

A stack move is two bits: 0 is no move, 1 is one more cell, 3 is one fewer. The pointers after the instruction are `data_pointer_next` and `return_pointer_next`.

Three kinds of external instruction move the data pointer by more than one, and the core takes the amount from which operation the instruction names, not from the two bits. A `SendCells` drops the count and one, and a `SpawnCells` the count and two (`message_drop`). A `ReceiveCells` raises it by the count (`message_pointer_taken`). The count is part of the operation: 1 to 16 for a send or a receive, 0 to 15 for a spawn.

An own cell's read takes one cycle when the memory of blocks was addressed for it while the instruction before ran, and two when it was not. In the first of the two the memory is addressed and nothing of the thread moves; the wire that holds the program counter for that cycle is named `receive_more`. The path is described on [Instructions](instructions.md#in-the-core).

## Whether the instruction runs

The third stage has a thread's turn when `turn` is up: `valid_3`, not a building or borrowed turn, and the thread not held at its turn (`debug_stop_held`), which the debug port does to a thread it has stopped and the controller to one it is putting away. What happens to the instruction is then one of four things.

| Outcome | Signal | When | What follows |
| --- | --- | --- | --- |
| It completes | `completes` | Any instruction that is not external; an external one that needs no waiting (a later field of a beat already taken, the thread's name, its core, a destination, the end of the thread, an own cell, a block taken, given back or put in use); a put that is open (`put_open`); or a parked instruction whose answer has come (`awaiting`). | The record and stacks are written. The thread stays, or goes to the run queue, or ends. |
| It parks | `parks` | An external instruction that asks a port (`asks`) and the port takes the request. A send or a spawn always parks. | The record is written unchanged with `awaiting` set. The thread is in no queue until the port wakes it. |
| It retries | `retries` | It asks a port that is busy with another thread, which for a `receive` is the mailbox machine at work on another event; or it is a put of a stream's field and the stream is claimed by another thread; or it takes a block and the allocator's next block is not yet read; or the thread is ending and there is no room for the report or the mailbox machine is not idle. | Nothing is written. The thread goes to the tail of the run queue and runs the same instruction on its next turn. |
| It overruns | `overruns` | It would move a stack pointer past the stack's depth or below zero. A send or a spawn that asks for more cells than the data stack holds (`message_short`) does not ask and overruns at once. A `receive` overruns at its completing turn when the message it was handed had another number of cells than the instruction says. An own cell or a block used wrongly overruns too. | A fault. See [Faults](#faults). |

The wire `would_run` is the instruction being able to run, and `runs` is that less the case of an end waiting for report room. `completes` is `runs` without an overrun. `turn_done` is `completes` or `parks`, and the debug port uses it to count a step.

## What a turn writes

| Written | Where | What | When |
| --- | --- | --- | --- |
| `records` | `slot_3` | The record after the instruction: `next_pc`, `new_top`, both next pointers, `awaiting` clear. The generation is one more when the thread ends. | `completes` |
| `records` | `slot_3` | The record as it was, with `awaiting` set. | `parks` |
| `records` | `slot_3` | A new thread's record, or one more cell pushed on a new thread's stack; the record of a thread brought back or set going on a borrowed turn. | `starts`, `build_stacks`, `debug_resumed`; see [Threads and scheduling](threads.md) |
| The slot's data stack, `data_buffer_k` | `slot_3`, `data_pointer_next` | The old top, which becomes the cell under the new top. | `completes` and the instruction is a literal, a compute with the write-next bit, or an external that adds a cell |
| The slot's data stack | `slot_3`, the data pointer plus one | The top, as a push would leave it. The mailbox machine writes the message above it. | `receive_parks` |
| The slot's return stack, `return_buffer_k` | `slot_3`, `return_pointer_next` | pc + 1 for a call; the old top for a compute with the write-return bit. | `completes` and one of those two |
| `generations` | the thread's number | Alive with its generation at a start; not alive with the generation one more at an end; not alive with the same generation at an overrun. | `starts`, `ends`, `overruns` |
| `thread_place` | the thread's number | Whether the thread is in a slot, and which. | `starts`, `ends`, and a thread brought back by the controller |
| Free numbers (`number_ring`) | tail | The thread's number and the generation count its next thread will have. | `ends` |
| Run queue (`ring_push`) | tail | `slot_3` | The instruction completed and the thread neither ended nor stays; or it retries; or a new thread's last cell is in; or a borrowed turn puts a thread back |
| Free slots (`free_ring`) | tail | `slot_3`, or the slot of a thread the controller has put away | `ends`, or the controller's `away_commits` |

In a program that declares an allocator, a turn also writes the memory of blocks (`own_cells`), the allocators' rings of free blocks and the table `thread_block`; those are on [Instructions](instructions.md#in-the-core).

A thread ends (`ends`) when it completes an instruction that leaves it (`leaves_thread`): a return with nothing on the return stack, or the end-thread operation.

Each slot's two stacks are memories of their own, and the turn is not the only thing that reads and writes them. The controller has a slot's stacks while it copies a thread out or in; the sender reads the data stack of a thread parked in a send; the mailbox machine writes the data stack of a thread parked in `receive`. Each does so for a slot the turn is not running, in the same cycle that the turn works on another slot's stacks. See [Threads put away](threads-put-away.md).

## An instruction that parks and is woken

A port is a small machine of its own beside the turn. It takes the request and the asking slot in registers, lets the turn go on with other threads, and when its answer is ready it asks for a turn for the thread it holds. The same path serves a socket, a window read or write, a stream taken or offered, a send, `receive` and a break.

```seq
actors: t=Stage 3, the turn | p=The port | a=answers memory | r=records memory | s=Stage 1, take
[cycle 0] t -> p : asks: an external instruction names this port, and awaiting is clear
[cycle 0] p -> p : parks: busy, the asker's slot and the operand cells are registered
[cycle 0] t -> r : the record written as it was, awaiting = 1. No push to the run queue
note t : The third stage goes on with other threads. The parked thread is in no queue.
note p : The port works: a request offered and taken, a result arriving. Any number of cycles.
[cycle w] p -> s : wants, and no earlier port wants, and can_take: landed
[cycle w] s -> a : wake_valid: the answer written at wake_slot
[cycle w] s -> r : the record addressed with wake_slot. A wake is taken before anything else
[cycle w+1] r --> t : record_read; code, stacks and answers addressed
[cycle w+2] a --> t : answer read. The same instruction is fetched again, awaiting is set, so it completes
[cycle w+2] t -> r : new_top = the answer (if it takes a result), pc + 1, awaiting = 0
```

*A parked thread costs the core nothing while it waits. From the cycle the port lands its answer, the thread's instruction completes two cycles later, and the thread may then stay and run on.*

When several ports want to wake a thread in the same cycle, the one declared first lands and the others wait a cycle. The order is the kind's ports as declared, then a break, then the sender, then `receive`. A port that lands also makes a running thread give way (`wake_wants`), so the woken thread is not kept waiting for a slice to end.

The `answers` memory is one word a slot, 33 bits for the Mandelbrot kind: a cell and one bit above it. A kind with a stream in of several fields has a cell for each field of a beat. For a send the cell is the one under the message, which becomes the thread's top. For `receive` the cell is the message's last, and the bit above says the message had as many cells as the instruction says; the cells before the last are already on the thread's stack when it wakes. How a message reaches this path is on [Receiving and mailboxes](receiving.md), and how one leaves on [Sending](sending.md).

A put does not park. Setting a field of a stream out completes at once when the stream is free or already this thread's, and retries otherwise.

A break parks only in a build with the debug port, and nothing but the port wakes the thread. In a build without the port a break never parks: the thread retries it at every turn and gets no further.

## Faults

| Fault | Signal | What is left behind |
| --- | --- | --- |
| A stack pointer would pass its depth or go below zero; a send or a spawn asks for more cells than the data stack holds; a `receive` is handed a message of another length than it says; an own cell or a block is used wrongly ([Instructions](instructions.md#own-cells-and-the-block-they-are-in)) | `overruns` | The instruction does not complete and nothing of the thread is written, so its record is as it was before the instruction. The thread is not pushed on the run queue, its slot is not freed, and the controller does not put it away. Its entry in `generations` is marked not alive, so messages for it are undelivered. A report with code 3 and the program counter is sent when there is room. |
| A message that makes a thread has more cells than the data stack holds | `pushes` without `build_stacks` | The cell is not pushed. |

Either of these sets `fault_held`, which drives the core's `fault` output and stays up. The Mandelbrot design and the Minority Game's each read their cores' faults together as one bit in a register.

## Measured area

The only measurement of a core part by part is of an earlier build: the Mandelbrot build placed and routed on 2026-12-11, which had 32 slots a core, both stacks in block RAM and no thread table. LUTs are as synthesised, averaged over the sixteen cores. The split inside a core is by the name of the signal each LUT drives, so it is a guide. The turn's figure includes logic that synthesis left without a name and is the least certain.

| Part of a core | LUTs | Flip-flops | Block RAMs |
| --- | ---: | ---: | ---: |
| The turn: decode, arithmetic, and logic with no name | 522 | 46 | 0 |
| Thread records | 288 | 124 | 0 |
| Stacks and code | 106 | 33 | 5 |
| Run queue | 39 | 35 | 0 |
| One whole core, messaging and ports included | 1,618 | 1,073 | 11 |
