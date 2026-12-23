# Fetch

The frontend keeps the execute stage supplied with instructions. It asks the bus for words ahead of the program counter, queues what comes back, lines instructions up for the decoder whatever their size and alignment, and starts again from a new address when the core jumps.

Source: `hdl/Warp11.Hazard3/Frontend.fs` (`hazard3_frontend`) and `InstrDecompress.fs` (`hazard3_instr_decompress`). In the simulator the frontend's signals are under `cpu_core_frontend`.

```flow
The fetch address :: a counter of words ahead of the program counter; the bus gives each word a cycle after its address -> The prefetch queue :: two words, for when the decoder is not taking -> The instruction buffer :: three halfwords; the first two are the instruction in X
```

## The fetch address

Every fetch is of one whole word at a word address. The frontend never reads a halfword from the bus.

| Signal | What it is |
| --- | --- |
| `fetch_addr` | The address of the next word to ask for. It starts at `RESET_VECTOR` and goes up by four each time the bus takes an address. |
| `mem_addr`, `mem_addr_vld`, `mem_addr_rdy` | The request to the bus: an address, that it is wanted, and that the bus has taken it. |
| `mem_addr_hold` | An address was asked for and not taken. The same address is asked for again; this is the bus's rule that a request, once made, does not change. |
| `mem_data`, `mem_data_vld`, `mem_data_err` | The word coming back, and whether the bus reports an error for it. |
| `pending_fetches` | How many addresses have been taken whose words have not come back, 0 to 2. |
| `ctr_flush_pending` | How many of those are to be thrown away when they come, because the core has jumped since. |
| `fetch_stall` | No new address is asked for: the queue is full, or it has one free entry and a word is on its way, or two words are on their way. |

The address given to the bus is the core's jump target when the core is asking for a jump and no earlier address is being held, and `fetch_addr` otherwise. So a jump's target reaches the bus in the cycle the jump is decided, without first passing through a register.

`fetch_stall` is worked out from registers only. The bus's ready signal does not reach the request, so there is no path through the CPU from the bus's answer to the bus's next request. The price is the second queue entry: with one, a fetch could not be asked for until the last was known to have somewhere to go.

## The prefetch queue

Two entries (`FIFO_DEPTH`), each a word and what is known about it.

| Register, for entry 0 and 1 | Bits | What it holds |
| --- | ---: | --- |
| `fifo_mem_0`, `fifo_mem_1` | 32 | The word. |
| `fifo_valid_hw_0`, `fifo_valid_hw_1` | 2 | Which of the word's two halfwords are wanted. Both, unless the word is the target of a jump into its upper half, or holds a predicted branch in its lower half. |
| `fifo_err_0`, `fifo_err_1` | 1 | The bus reported an error for the word, or the PMP forbids executing it. |
| `fifo_predbranch_0`, `fifo_predbranch_1` | 2 | For each halfword, that it is part of a branch the frontend has predicted taken. |
| `fifo_break_any_0` and `_1`, `fifo_break_d_mode_0` and `_1` | 2 each | For each halfword, that a breakpoint matches its address, and that the breakpoint goes to Debug Mode. |

A word that arrives when the queue is empty and the instruction buffer has room goes straight to the buffer and is not queued (`fifo_push` stays down). The queue fills only while the decoder is not taking instructions.

## The instruction buffer

Instructions are 16 or 32 bits and may start at any halfword, so the decoder is not given words. It is given a buffer of three halfword slots that shifts by as many halfwords as the decoder says it has used.

```bits
title: One slot of the instruction buffer, 20 bits
19 | break any | A breakpoint matches this halfword's address.
18 | break to debug | That breakpoint goes to Debug Mode.
17 | error | The fetch of this halfword's word failed, on the bus or in the PMP.
16 | predicted | This halfword is part of a branch predicted taken.
15:0 | halfword | Sixteen bits of instruction.
```

| Signal | What it is |
| --- | --- |
| `buf_contents` | The three slots, 60 bits. Slots 0 and 1 are the current instruction register (CIR): the instruction in X, or its first halfword and the next instruction's. Slot 2 holds a halfword left over when instructions are not aligned to words. |
| `buf_level` | How many slots hold something, 0 to 3. |
| `cir_vld` | How many halfwords of the CIR hold something, 0 to 2. |
| `cir_use` | From the decoder: how many halfwords it takes this cycle. 0 when it is stalled or has no whole instruction, 1 for a 16-bit instruction, 2 for a 32-bit one. |
| `cir` | The instruction for the decoder, always in its 32-bit form. |
| `cir_is_32bit` | The instruction was 32 bits in memory. The program counter moves by four, or by two. |
| `cir_err`, `cir_predbranch`, `cir_break_any`, `cir_break_d_mode` | The slots' other bits, for the halfwords of the CIR. |

Each cycle the buffer drops the halfwords the decoder used, moves the rest down, and takes new halfwords from the queue (or from the bus when the queue is empty) if it has room for them.

In a configuration without the C extension every instruction is a word. The buffer never holds a stray halfword, the third slot is unused, and `cir` is the buffer's first two slots as they are.

## A jump

The core asks with `jump_target_vld` and a target. The frontend takes it when `jump_target_rdy` is up, which is whenever no fetch address is being held. In that cycle (`jump_now`):

- The queue is emptied and the buffer too.
- Words already asked for and not yet back are counted into `ctr_flush_pending` and dropped as they come.
- The target's word address goes to the bus. `fetch_addr` becomes the word after it if the bus takes the target in that cycle, and the target's word if it does not.
- If the target is in the upper half of its word, the word's lower halfword is marked not wanted.

A 32-bit instruction that starts in the upper half of a word is in two words. The second fetch is a cycle behind the first, so a jump to such an instruction costs a cycle more.

One case keeps something through a jump. An instruction can ask for its jump and still be stalled itself: a `jal` whose target the frontend takes while its own move to stage M waits. The decoder then raises `cir_flush_behind`, and the frontend keeps that one instruction in the CIR and throws away only what is behind it.

## The branch target buffer

With `BRANCH_PREDICTOR` the frontend has one entry of prediction.

| Register | What it holds |
| --- | --- |
| `btb_valid_r` | The entry is in use. |
| `btb_src_addr_r` | The address of the branch. |
| `btb_src_size_r` | The branch is a 32-bit instruction. |
| `btb_target_addr_r` | Where it goes. |

The core sets the entry (`btb_set`) when a conditional branch is taken, goes backwards, and was not predicted: the branch at the bottom of a loop, the first time round. It clears it (`btb_clear`) when a predicted branch turns out not to be taken, on a `fence.i`, and when a trap is entered.

While the entry is in use, the frontend compares each fetch address with the word the branch is in. On a match:

- The next fetch address is the target's word and not the next word.
- The halfwords of the branch are marked predicted, and travel with that mark through the queue and the buffer.
- The halfwords after the branch in its word are marked not wanted, and so are any before the target in the target's word.

The decoder sees the mark on the instruction in X and sets the program counter to the target (`btb_target_addr_out`) and not to the next instruction. To the execute stage the two paths look like one. The execute stage turns the branch's test round: for a predicted branch it asks for a jump when the branch is *not* taken, to the instruction after the branch, and that is the recovery.

A branch that is 32 bits and starts in the upper half of a word hangs over into the next word. The frontend then redirects one fetch later (`btb_prev_start_of_overhanging`).

## Register numbers, early

The register file's read takes a cycle, so it is addressed in F with the numbers of the registers the *next* instruction in X will read. Those are picked out of the buffer as it will be after this cycle's shift (`next_instr`), before the instruction is expanded:

| Output | What it is | Used for |
| --- | --- | --- |
| `predecode_rs1_coarse`, `predecode_rs2_coarse` | The register fields of a 32-bit instruction; for a 16-bit one, the registers its format names, with the stack pointer where the format implies it. Right whenever the instruction reads a register on that port, and anything when it does not. | Addressing the register file. |
| `predecode_rs1_fine`, `predecode_rs2_fine` | The same, but zero where the expanded instruction reads the zero register (`c.li`, `c.mv`, `c.beqz`, `c.bnez`). | The bypass selects ([The pipeline](pipeline.md#operands-the-bypasses)). |

While X is stalled with an instruction in it, the core addresses the register file with that instruction's own registers, so that the values it is reading do not change under it.

## Instructions of 16 bits

With `EXTENSION_C`, the instance `decomp` expands each 16-bit instruction into the 32-bit instruction it stands for, at the end of stage F, and the result is registered as the CIR (`cir_r`). The decoder sees only 32-bit instructions, and `cir_is_32bit` tells it how far to move the program counter. A 16-bit pattern that is no instruction raises `cir_invalid_16bit`, which the decoder makes an illegal instruction exception.

`EXTENSION_ZCB` and `EXTENSION_ZCLSD` add more 16-bit forms of existing instructions to the same table.

### Push, pop and the double moves

The Zcmp instructions (`EXTENSION_ZCMP`) each stand for several 32-bit instructions. The decompressor gives them one a cycle, counted by `uop_ctr_r`. The longest is `cm.popretz` with thirteen registers:

| Count | Instruction given | |
| ---: | --- | --- |
| 0 to 12 | `lw` of ra, s0, s1 and s2 to s11 from the stack | |
| 13 | `addi a0, zero, 0` | Not interruptible from here. |
| 14 | `jalr` through ra | |
| 15 | `addi sp, sp, ...` | Run in the cycle the return's target is being fetched. |

Four outputs describe the instruction in X while a sequence runs:

| Signal | What it says |
| --- | --- |
| `cir_is_uop` | It is part of a sequence. |
| `cir_uop_nonfinal` | More of the sequence follows. |
| `cir_uop_no_pc_update` | The program counter stays where it is: every part of the sequence has the address of the one 16-bit instruction. |
| `cir_uop_atomic` | No interrupt is taken before the sequence ends. |

An interrupt during the loads or stores abandons the instruction, and it runs again from the start after the handler returns. So the same stack words may be read or written twice, which matters only for memory that is not ordinary memory.

The 64-bit loads and stores of `EXTENSION_ZILSD` are not sequences of this kind. The decoder holds the one instruction for two cycles and issues a 32-bit access in each ([Decode and execute](execute.md#loads-and-stores)).

## What is checked as a word is fetched

The address of each fetch is registered when the bus takes it (`check_addr_dph`) and checked during the cycle its word comes back:

- **Memory protection.** The PMP is asked whether the address may be executed. If not (`pmp_i_kill`), the word is marked as an error, exactly as a bus error is.
- **Breakpoints.** The trigger unit says, for each halfword, whether a breakpoint matches its address.

Neither does anything at once. The marks travel with the halfwords, and the exception is raised only if an instruction that starts in a marked halfword reaches the decoder. A word fetched ahead and then jumped over is dropped with its marks.

So a word may be read from the bus that the program is not allowed to execute and never does execute. Memory that instructions are fetched from has to be safe to read.

## At rest

`pwrdown_ok` tells the power controller that the frontend has stopped: its queue is full and no jump is being asked for. A sleeping CPU is not stopped by force; the pipeline stalls, the frontend fills its queue and comes to rest, and then the power can go.

With `EXTENSION_XH3POWER` the first fetch after reset waits until the power-up request has been acknowledged (`delay_first_fetch`).

In Debug Mode the frontend asks for nothing. An instruction the debugger offers (`dbg_instr_data`) is put in the queue's first entry when the frontend is empty and at rest.
