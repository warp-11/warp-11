# Instructions

An instruction is 16 bits. There are seven kinds: a literal, three that change the program counter, a compute instruction that always takes one cycle, an instruction that reads or writes one of a thread's own cells, and an external instruction that asks one of the core's ports and waits for as long as that takes.

Source: `hdl/Warp11.Forth/Instructions.fs` (the encoding and what each operation means), `hdl/Warp11.Forth/Ports.fs` (external operations), `hdl/Warp11.Forth/Compiler.fs` (what Forth words become).

On this page T is the top of the data stack, N is the cell under it and R is the top of the return stack. How the core runs an instruction is on [The core's turn](core.md).

## The seven encodings

```bits
title: Literal
15 | 1 | Says a literal.
14:0 | value | Pushed with zeros above it. The old top is written to the data stack.
```

```bits
title: Jump
15:13 | 000 | Says a jump.
12:0 | address | The next instruction.
```

```bits
title: Branch
15:13 | 001 | Says a branch.
12:0 | address | The next instruction when T is zero. T is dropped either way.
```

```bits
title: Call
15:13 | 010 | Says a call.
12:0 | address | The next instruction. The address after the call is pushed on the return stack.
```

```bits
title: Compute
15:12 | 0110 | Says a compute instruction.
11 | returns | The next instruction is at R. A word's exit is this bit with a return move of one fewer.
10 | write next | The old top is written to the data stack, where it becomes N.
9 | write return | The old top is written to the return stack.
8:7 | data move | How the data stack pointer moves.
6:5 | return move | How the return stack pointer moves.
4:0 | operation | What the new top is made from T, N and R.
```

```bits
title: External
15:12 | 0111 | Says an external instruction.
11 | returns | The next instruction is at R, and the return stack drops one.
10 | takes result | The operation hands back a cell, which becomes the top. Without it the top becomes N.
9:8 | data move | How the data stack pointer moves.
7 | 0 | Says an operation of the kind's. With 1 here the instruction is an own cell's, below.
6:0 | index | Which of the kind's external operations.
```

```bits
title: Own cell
15:12 | 0111 | The external form.
11 | returns | The next instruction is at R, and the return stack drops one.
10 | reads | Set: the cell is read onto the stack. Clear: the cell is written from the stack.
9:8 | data move | +1 for a read of a named cell, 0 for a read at a place on the stack, −1 for a write.
7 | 1 | Says an own cell. No external operation of a kind has this bit.
6 | place on top | The place is the top of the stack and not in the instruction. Bit 1 then says the block in use, bit 0 that the top is a cell's address made from a handle (block@, block!), and bits 5:2 are not used.
5 | block in use | With the place in the instruction: the cell is of the block the thread has in use (field@, field!) and not of its own block.
4:0 | place | The cell's place in its block, 0 to 31.
```

An address is 13 bits (`addressWidth`), so a core holds at most 8,192 instructions. An external index is 7 bits, so a kind has at most 128 external operations (`externalOperationsMost`).

### A stack move

| Bits | The pointer |
| --- | --- |
| `00` | does not move |
| `01` | one more cell |
| `11` | one fewer |
| `10` | not an instruction; `decode` hands back nothing for it |

### Literals wider than 15 bits

A literal carries 15 bits (`literalWidth`). The compiler builds a wider number from several instructions. A number whose complement fits 15 bits is a literal and an invert. Any other is built from the top down: the high part, then a literal of the low 15 bits, then the `ExtendLiteral` operation, which makes the top from N shifted left 15 with T beneath and drops one cell. A 32-bit number is at most five instructions.

## The compute operations

The code is the operation's place in the list in `Instructions.fs`. Comparisons leave all ones when they hold and zero when they do not. Codes 17 to 31 are free and are not instructions.

| Code | Operation | New top |
| ---: | --- | --- |
| 0 | `KeepTop` | T |
| 1 | `TakeNext` | N |
| 2 | `TakeReturn` | R |
| 3 | `Add` | N + T |
| 4 | `Subtract` | N − T |
| 5 | `And` | N and T |
| 6 | `Or` | N or T |
| 7 | `Xor` | N exclusive or T |
| 8 | `Invert` | every bit of T turned over |
| 9 | `Equal` | N = T |
| 10 | `LessSigned` | N &lt; T, both as signed numbers |
| 11 | `LessUnsigned` | N &lt; T, both as unsigned numbers |
| 12 | `IsZero` | T = 0 |
| 13 | `ShiftLeft` | T shifted left one bit |
| 14 | `ShiftRightSigned` | T shifted right one bit, its sign kept |
| 15 | `ShiftRightUnsigned` | T shifted right one bit, zero in at the top |
| 16 | `ExtendLiteral` | N shifted left 15 bits, or T |

An ordinary Forth word is one compute instruction: an operation with the three flags and the two moves that give it its stack effect. For example `drop` is `TakeNext` with a data move of one fewer, and a word's exit is `KeepTop` with the returns bit and a return move of one fewer. There is no multiply or divide: an operation of that size is a socket the parent serves, reached by an external instruction.

The compiler folds a word's exit into its last instruction where it can. A compute instruction that leaves the return stack alone, an external instruction other than `free`, or an own cell's instruction gets the returns bit, and a call in last place becomes a jump. Any other word ends with an exit of its own.

## External operations

What a core can reach beyond its stacks is its kind's ports, and each port becomes one or more numbered external operations. The numbering is the same list for the compiler, the software twin and the hardware (`externalOperations`): the kind's ports in the order they are declared, then sixty-three that every kind has: four, forty-eight for messages, one for each count of cells, and eleven for blocks.

| From | Operations, in order |
| --- | --- |
| A stream in of *f* fields | `TakeField` for each field, 0 to *f* − 1. The first waits for a beat; the last takes it. |
| A stream out of *f* fields | `PutField` for fields 1 to *f* − 1, then `Offer`, whose own top is field 0. |
| A socket | `Exchange` with one or two operands. |
| A window | `Exchange` with one operand if it can be read, then `WriteWord` if it can be written. |
| A memory that takes runs of up to *m* words | The same as a stream out of *m* + 2 fields: `PutField` for the count and for each word, fields 1 to *m* + 1, then `Offer`, whose own top is the place. |
| A destination | `PushDestination`. |
| Every kind, after its ports | `OwnName`, `OwnCore`, `EndThread`, `Break`; then `ReceiveCells` for each count from 1 to 16, `SendCells` for each count from 1 to 16, and `SpawnCells` for each count from 0 to 15; then `OwnBlock` for each of four allocators, `Allocate` for each of four, `Free`, `BlockPlace` and `UseBlock`; then `SendRun` for each count from 0 to 7, `ReceiveHead` for each count from 1 to 7, and `ReceiveRun`. |

The most cells a message may have is 16 (`messageCellsMost`). The count of a message's cells is in the operation and not on the stack, so a send, a spawn or a receive of any length is one instruction. A program declares at most four allocators (`allocatorsMost`), and which one is in the operation too. A message with a run of a block has up to 7 cells of the stack before the run (`runCellsMost`). The seventy-nine leave a kind 49 of the 128 for its ports.

### The shape of each

An operation's kind fixes the instruction's two shape fields (`externalInstruction`).

| Operation | Takes result | Data move | Waits? |
| --- | --- | --- | --- |
| `TakeField`, first field | yes | +1 | Parks until a beat is offered. |
| `TakeField`, later fields | yes | +1 | No. The beat is already in the thread's answer. |
| `PutField` | no | −1 | Retries while another thread has the stream. |
| `Offer` | no | −1 | Parks until the beat is taken. |
| `Exchange`, one operand | yes | 0 | Parks until the result comes. |
| `Exchange`, two operands | yes | −1 | Parks until the result comes. |
| `WriteWord` | no | −1 | Parks until the write is taken. The compiler follows it with a drop for the second cell. |
| `PushDestination`, `OwnName`, `OwnCore` | yes | +1 | No. |
| `SendCells`, `SpawnCells` | yes | −1 in the instruction; the pointer drops by the count and one, and by the count and two for a spawn | Always parks, until a sender beside the core has put the message into the queue that leaves the core. The result is the cell under the message, which becomes the top. |
| `ReceiveCells` | yes | 0 in the instruction; the pointer rises by the count | Parks until the mailbox machine has written a whole message onto the stack. The result is the message's last cell. Retries while the mailbox machine is busy. |
| `EndThread` | no | 0 | No, unless there is no room for the report of the end. |
| `Break` | no | 0 | Parks until the debug port resumes the thread. Retries while the port has an earlier break still to report. |
| `OwnBlock` | no | 0 | No. Retries while the allocator's next free block is being read. |
| `Allocate` | yes | +1 | The same. The result is the block's handle. |
| `Free`, `UseBlock` | no | −1 | No. |
| `BlockPlace` | yes | −1 | No. The result is the handle with the place added. |

### The Mandelbrot kind's list

The kind declares four ports in this order (`kindOf` in `Mandelbrot.fs`): the stream out `answer` with one field, the destinations `workers` and `lanes`, and `picture`, a memory that takes runs of up to four cells (`k.runs`). So its external operations are these seventy-two: nine from its ports and the sixty-three every kind has.

| Index | Operation | Word in a program | Encoded | What it does here |
| ---: | --- | --- | --- | --- |
| 0 | `Offer answer` | `answer out` | `0x7300` | Offers the top on the answer stream. The design counts this as the program having answered. |
| 1 | `PushDestination workers` | `workers` | `0x7501` | Pushes the placing unit's address. |
| 2 | `PushDestination lanes` | `lanes` | `0x7502` | Pushes the address of this core's group of lanes. |
| 3 | `PutField picture, count` | part of `picture store` | `0x7303` | Pops the number of cells in the run into the port's count register. |
| 4 | `PutField picture, word 0` | part of `picture store` | `0x7304` | Pops the run's first cell into the port's register for it. |
| 5 | `PutField picture, word 1` | part of `picture store` | `0x7305` | Pops the second cell. |
| 6 | `PutField picture, word 2` | part of `picture store` | `0x7306` | Pops the third cell. |
| 7 | `PutField picture, word 3` | part of `picture store` | `0x7307` | Pops the fourth cell. |
| 8 | `Offer picture` | part of `picture store` | `0x7308` | Pops the place of the run's first cell, offers the run and parks the thread until the design has taken it. |
| 9 | `OwnName` | `self` | `0x7509` | Pushes the running thread's name. |
| 10 | `OwnCore` | `this-core` | `0x750A` | Pushes this core's thread creator as a destination. |
| 11 | `EndThread` | `end-thread` | `0x700B` | Ends the thread and frees its slot and its number. |
| 12 | `Break` | `break` | `0x700C` | Stops the thread for the debug port. The Mandelbrot build has no debug port, so there a break never parks: the thread retries it at every turn and gets no further. |
| 13 to 28 | `ReceiveCells` 1 to 16 | `receive` | `0x740D to 0x741C` | Pushes the thread's oldest waiting message, whole. The program's `receive ( place bits )` and `receive ( storer group )` are both `ReceiveCells 2`, index 14, `0x740E`. |
| 29 to 44 | `SendCells` 1 to 16 | `send` | `0x771D to 0x772C` | Sends the cells under the top to the destination on top, and drops them all. The storer's ready is `SendCells 2`, index 30, `0x771E`; the asker's row is `SendCells 3`, index 31, `0x771F`. |
| 45 to 60 | `SpawnCells` 0 to 15 | `spawn` | `0x772D to 0x773C` | Sends a message that makes a thread: the word's address is on top, the core that makes it under that, and the cells handed over under that. `with self workers spawn storer` is `SpawnCells 1`, index 46, `0x772E`. |
| 61 to 64 | `OwnBlock` 0 to 3 | `own-block` after an allocator's name | `0x703D to 0x7040` | The Mandelbrot program declares no allocator, so its cores have no memory of blocks and the compiler refuses this word and the four below. |
| 65 to 68 | `Allocate` 0 to 3 | `allocate` after an allocator's name | `0x7541 to 0x7544` |  |
| 69 | `Free` | `free` | `0x7345` |  |
| 70 | `BlockPlace` | part of `block@` and `block!` | `0x7746` |  |
| 71 | `UseBlock` | `use` | `0x7347` |  |
| 72 to 79 | `SendRun` 0 to 7 | `send-run` | `0x7748 to 0x774F` | Sends cells of the stack and then a run of the block in use. A core has this and the two below when its build has `runs`, which the Mandelbrot build has not. |
| 80 to 86 | `ReceiveHead` 1 to 7 | `receive-head` | `0x7450 to 0x7456` | Pushes the first cells of the oldest waiting message and leaves the rest. |
| 87 | `ReceiveRun` | `receive-run` | `0x7757` | Writes the cells of the oldest waiting message into the block in use. |

The encoded column is `encode` of `externalInstruction` for each index, with the returns bit clear. Where the compiler folds a word's exit into one of these, bit 11 is set as well.

## What the message words compile to

The compiler writes each of these as plain instructions in the word's body. Nothing is expanded on the core.

| Source | Instructions, in order | Stack before, and the message that leaves |
| --- | --- | --- |
| `with a b dest send` | one `SendCells 2` | Stack: a, b, dest. The thread parks with all three where they are. A sender beside the core reads dest and then a and b from the thread's stack, and the message leaves as \[dest; a; b\], in the order written. When the thread is woken all three are dropped. |
| `with a b where spawn word` | the literal of the word's address, then one `SpawnCells 2` | Stack: a, b, where, and then the address on top. The message leaves as \[where; address of word; a; b\], and all four are dropped. The core it reaches starts a thread at that address with a and b on its stack, b on top. |
| `receive ( x y )` | one `ReceiveCells 2` | The comment's names are the count of the message's cells; a `receive` with no comment is `ReceiveCells 1`. The thread parks once and is woken with the whole message pushed in the order it was sent, so y is on top. A message with another number of cells stops the thread with a fault. |
| `with a place step count dest send-run` | one `SendRun 1` | Stack: a, place, step, count, dest. The message leaves as \[dest; a; the cell at place of the block in use; the cell a step on; and so on for count\], and all five are dropped. The sender reads the run from the memory of blocks ([A run of a block](sending.md#a-run-of-a-block)). |
| `receive-head ( x )` | one `ReceiveHead 1` | Pushes the first cell of the oldest waiting message. The cells after it stay in the mailbox for the next `receive-run`, `receive` or `receive-head`. |
| `place step receive-run` | one `ReceiveRun` | Stack: place, step. The cells at the head of the mailbox are written to the block in use, the first at place and each after it a step on; place and step are dropped and how many cells there were is pushed ([The first cells, and the rest into a block](receiving.md#the-first-cells-and-the-rest-into-a-block)). |
| `self` | one `OwnName` | Pushes the running thread's name: its node, its number and its generation count. See [The message network](network.md) for the layout of a name. |
| `this-core` | one `OwnCore` | Pushes this core's address with the creator bit set. |
| `name` of a destination port | one `PushDestination` | Pushes the address the parent wired to that port. |
| `name out`, a stream of *f* fields | `PutField` for fields *f* − 1 down to 1, then `Offer` | The fields are on the stack in order, field 0 deepest. |
| `name!`, a window | `WriteWord`, then a drop | Stack: word, index. Both are gone afterwards. |
| `with place w0 w1 name store`, a memory that takes runs | `PutField` for each word, the last written first; the literal of how many words; `PutField` for the count; `Offer` | Stack: place, w0, w1. The run leaves as the place, the count and the words, and the thread parks until the design has taken it. A run of *n* words is *n* + 3 instructions: seven for the picture's four cells. The compiler refuses a run of no words or of more than the port was declared to take. |

`with` itself compiles to nothing. It marks the stack depth so that `send`, `spawn` and `store` can count the cells written since, and the compiler refuses a `spawn` that hands over a different number of cells than the word's stack comment says it takes. It also refuses a `send` of more than 16 cells, a `spawn` that hands over more than 15, a `receive` whose comment names more than 16, and a `send-run` with more than 7 cells before its run or a `receive-head` of more than 7.

Each message word is one instruction. The thread is handed to a machine beside the core and brought back when the machine is done, so the core spends no turn on a cell of a message. The sender, and what happens when several threads of a core send at once, are on [Sending](sending.md); how a whole message is written onto a parked thread's stack is on [Receiving and mailboxes](receiving.md). What a core does with a message that starts a thread is on [Threads and scheduling](threads.md).

### A run of words to a memory

A window's `name!` writes one word at an index. A port declared with `k.runs name words word most` takes a run instead: from one to `most` words that sit one after another in the memory, with the place of the first. In a program that is `with`, the place, the words in order, and `name store`. On the core it is a stream out whose fields are `place`, `count` and `word0` to the last (`runFields` in `Ports.fs`), so it has a stream's registers and a stream's rules: the first `PutField` claims the port for the thread, another thread's `PutField` retries until the run has gone, and `Offer` parks the thread until the run is taken.

A run shorter than the longest leaves the word registers past its count as they were; whatever takes the run reads the count. What the run becomes outside the core is the design's: the Mandelbrot design writes each run of four cells as one record of its picture ([a run, end to end](run.md)).

## Own cells, and the block they are in

An actor is a thread, and what it keeps from one message to the next is in cells of its own. Those cells are a **block** of a memory on the thread's core, which the thread takes from an **allocator** as it begins. They are not part of its data stack, so they are not copied when the thread is put away ([Threads put away](threads-put-away.md)), and no other thread's `own@` or `own!` reaches them.

Own cells in a block, and records, have run on the KV260, in the Minority Game ([the agent model](agent-models.md)). The words `allocate`, `free`, `block@`, `block!`, `use`, `field@` and `field!` have run only in the simulator.

| Source | What it is | What it compiles to | Cycles |
| --- | --- | --- | --- |
| `16 64 allocator room` | Outside a definition: an allocator whose blocks are 16 cells, 64 of them on every core. A program has up to four. | Nothing in the code. The core is built with the memory and the allocator. |  |
| `room own-block` | Take a block of `room` as this thread's own. The block goes back to its allocator when the thread ends. | One instruction that names the allocator. | 1 |
| `own score`, `5 own scores` | Outside a definition: one cell, or a run of cells, by its place in the block, counted from 0. An instruction names one of the first 32. | Nothing. The name alone, in a definition, is a literal of the cell's place. |  |
| `score own@` | Read a named cell onto the stack. | One own-cell instruction with the place in it. | 1 when it follows the instruction before it in order, else 2 |
| `score own!` | Write the top of the stack to a named cell and drop it. | One own-cell instruction with the place in it. | 1 |
| `scores 2 + own@` | Read the cell at a place worked out on the stack. The cell takes the place's place. | One own-cell instruction with *place on top*, after whatever made the place. | 2 |
| `scores 2 + own!` | Write the cell under the top to the place on top, and drop both. | One own-cell instruction with *place on top*, then a drop. | 2 |

**What stops a thread** (the core's fault, as a stack overrun does): `own@` or `own!` before the thread has taken a block; a place outside the block; `own-block` when the allocator has no block left; a second `own-block`. A block is not cleared: a thread finds in it what the thread before left, and sets its own.

The compiler refuses a program that declares own cells and no allocator, a fifth allocator, a named cell past the first 32 of its block, an own cell or an allocator with the name of a word, a constant or a variable, and `own@` or `own!` in a program that declares none. A set of cells for each kind of actor is a [record](#records-and-a-block-in-use).

### A block for anything else

A program takes a block from the same allocators for whatever it likes, and reaches it by a **handle**: a cell with this core's number at the top, a mark under it, and where the block starts in the low bits.

| Source | Stack | What it compiles to | Cycles |
| --- | --- | --- | --- |
| `room allocate` | ( -- block ) | One instruction that names the allocator. | 1 |
| `block@` | ( block place -- cell ) | Two: one adds the place to the handle and checks it, one reads the cell at that address. | 3 |
| `block!` | ( cell block place -- ) | Three: the checked add, the write, a drop. | 3 |
| `free` | ( block -- ) | One instruction. It is never the instruction a thread ends in. | 1 |

A handle can be sent to another thread of the same core in a message, and that thread can read, write and give back the block: nothing says whose a block is. On another core the handle stops the thread that uses it.

**What stops a thread:** a place outside the block; a handle whose number is not this core's, that has no mark, or that is beyond the memory; `allocate` with no block left; `free` of what is not a handle. **What the core does not check:** a block given back twice, a handle used after its block is given back, and an address a program worked out itself from a handle. A block taken and never given back is lost when its thread ends; only a thread's own block goes back by itself.

### Records, and a block in use

A named own cell is read in one cycle because where its block starts is in a register of the thread's slot and its place is in the instruction. A thread has a second such register: the block it has **in use**. Named cells of that block are as fast, so a record's fields can be laid over any block.

| Source | What it is | Cycles |
| --- | --- | --- |
| `record four` | Outside a definition: the cells declared after it count their places from 0 again. A program's first cells are a record with no name. |  |
| `field first`, `2 field rest` | The same as `own`: a named place, or a run of places. |  |
| `use` ( block -- ) | The block whose handle is on top is the one this thread has in use from here on. | 1 |
| `first field@`, `first field!` | Read or write a named cell of the block in use. | 1, as `own@` and `own!` |
| `rest 1 + field@` | A cell of the block in use at a place worked out on the stack. | 2 |

A name is good with `own@` and with `field@`: it is only a place. Nothing at run time says which record a block is laid out by. An instruction names one of the first 32 cells of a block; a cell past that is reached by its place, and the compiler says so. A thread is stopped by a field with no block in use, a place outside the block in use, and `use` of what is not this core's handle. A block in use that has since been given back is not caught.

Each kind of actor has a record of its own this way: the Minority Game's trader and its foreman do, each in its own block.

### In the core

A program with no allocator builds a core with none of this. With one (`OwnPath` and the lines above it in `Layer.fs`):

- **The memory** `own_cells` holds every allocator's blocks, one range each, and is placed by the build's `blocks` setting. It has one write, the turn's, and one read, which is the turn's and the debug port's.
- **An allocator** hands out blocks never used first, counting them (`block_fresh_k`, `block_fresh_at_k`), and then blocks given back, from a ring read one ahead (`block_free_k`), as the mail pool does for cells. `own-block` and `allocate` complete when the allocator's next block is read, are tried again when it is not yet, and are a fault when there is none.
- **A thread's block**: where it starts, which allocator it is from, and whether there is one are in registers of the thread's slot (`block_at_k`, `block_of_k`, `block_has_k`; and `use_at_k`, `use_of_k`, `use_has_k` for the block in use), and in the table `thread_block` by the thread's number, from which the slot's registers are loaded when a thread that was put away is brought back. A thread made has none. A thread that ends pushes its own block onto its allocator's ring in that turn.
- **The write** is done in the cycle of its instruction.
- **The read** waits for the memory, which answers a cycle after it is addressed. So the core reads its code a second time, one address on (`fetched_ahead`), and has the instruction after the one that runs. When that reads a named own cell and the thread keeps the stage, the memory is addressed for it at once (`own_asking`). The next cycle the read checks that what was asked was its slot and its place (`own_asked_hit`) and takes the cell: one cycle. When nothing was asked, or something else (after a jump, a branch taken, a call or a return, after `own-block` or `use`, at a thread's first instruction of a turn, and always for a place on the stack), the read's first cycle addresses the memory (`own_aims`) and its second has the cell.
- **A cell written in the cycle it is asked for** is handed over as written (`own_handed`), since the memory would bring what it held before.
- **The fault** is one comparison of the place with the size of a block of the thread's allocator, and whether the thread has a block.

The controller that puts a thread away knows nothing of blocks: it copies the data stack and the return stack, and the block stays where it is. The debug port reads a stopped thread's own cells from the memory: a read whose index has its top bit up.

## The words of a model's interface

A program may say how its variables are shown and which of its words are buttons, outside any definition. The compiler records them with the program and lays no instruction for them; they are for whoever shows the model (`hdl/Warp11.ForthView`), and a core runs the same with or without that window.

| Source | What it is | What the compiler makes of it |
| --- | --- | --- |
| `1 501 2 101 slider number` | A variable, set by a slider: the least, the most, the step and what it starts as. | A variable, as `variable number` makes one, and its starting value. |
| `monitor history` | A variable, shown. | Nothing in the core. It is refused if `history` is not a variable. |
| `plot ones` | A variable, drawn against the variable `ticks`. | The same. |
| `button setup` | A word, run at the observer when pressed. | Nothing in the core. It is refused if `setup` is not a word. |
| `forever button go` | A word run again and again until stopped. | The same. The window runs `begin go repl-going @ 0= until`, and stops it by setting that variable to zero, so it ends at a tick. |

A program's variables are words of its `data` window. A design that serves that window with `OnBoard.variablesBehind` keeps them in LUT memory that the host reaches too, by four registers (`variable_at`, `variable_word`, `variable_write`, `variable_read`); a write of the host's goes first and the core's waits a cycle. The observer of a model is the thread typed lines run on: `setup` and `go` are run by it, so the traders it makes have one name to answer to.
