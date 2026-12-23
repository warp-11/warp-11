# The pipeline

An instruction goes through three stages, a clock cycle in each when nothing holds it up: it is fetched (F), executed (X), and finishes in the memory stage (M). The core is the registers between those stages and the rules for when an instruction moves on, waits, or is thrown away.

Source: `hdl/Warp11.Hazard3/Core.fs`, function `hazard3_core`. Signal names below are the core's; in the simulator they are under the core's instance, as `cpu_core_x_stall`.

## The three stages

```flow
F: fetch :: the instruction arrives from the bus into the instruction buffer -> X: execute :: decoded and worked out; an address for the data bus -> M: memory :: data from or to the bus; the register file written
```

| Stage | What is done in it | Module |
| --- | --- | --- |
| F | The data phase of an instruction fetch. The prefetch queue and the instruction buffer. A 16-bit instruction is expanded to its 32-bit form. The numbers of the registers the instruction reads are picked out, and the register file is addressed with them. The fetch address is looked up in the PMP and compared with the breakpoints. | `frontend` ([Fetch](fetch.md)) |
| X | The instruction is decoded. Its operands are chosen from the register file and from the two instructions ahead. The ALU works out the result, the address adder a jump target or a load's or store's address. A jump or a taken branch sends its target to the frontend. A load or a store begins on the data bus (its address phase), after the PMP has passed the address. A CSR is read and written. | `decode_u`, `alu`, `branchcmp_u`, `muldiv`, `csr_u`, `pmp` ([Decode and execute](execute.md)) |
| M | A load's data arrives and a store's leaves (the data phase). An exception or an interrupt is entered. The result is written to the register file at the end of the cycle. | `core`, `csr_u`, `regs` |

The address phase of a fetch belongs to no stage of its own. The frontend puts an address on the instruction bus a cycle before the data comes back, and a jump's target goes onto that bus straight from stage X.

A signal's first letters say where it belongs:

| Prefix | Meaning | Example |
| --- | --- | --- |
| `f_` | Worked out in F, or going to it. | `f_jump_target` |
| `fd_` | A register between F and X. | `fd_cir`, the instruction in X |
| `d_` | Out of the decoder, in X. | `d_aluop`, `d_pc` |
| `x_` | Worked out in X. | `x_alu_result`, `x_stall` |
| `xm_` | A register between X and M. | `xm_result` |
| `m_` | Worked out in M. | `m_result`, `m_stall` |
| `mw_` | A register after M: what was last written. | `mw_result` |

## The registers between the stages

| Register | Bits | What it holds |
| --- | ---: | --- |
| The instruction buffer, in `frontend` | 60 | The instruction in X (`fd_cir`) and up to one halfword after it, with `cir_vld` saying how much of it is there. See [Fetch](fetch.md#the-instruction-buffer). |
| `pc`, in `decode_u` | 32 | The address of the instruction in X, read as `d_pc`. |
| `rdata1_r`, `rdata2_r`, in `regs` | 32 each | The two registers the instruction in X reads, as the register file has them. |
| `d_rs1_predecoded`, `d_rs2_predecoded` | 5 each | The numbers of those two registers, picked out in F. |
| `x_rs1_select_regs_xm_mw`, `x_rs2_select_regs_xm_mw` | 3 each | For each operand, one bit set: take it from the register file, from `xm_result`, or from `mw_result`. None set for the zero register. |
| `xm_rs1`, `xm_rs2`, `xm_rd` | 5 each | The registers the instruction in M read and the one it writes. `xm_rd` is zero for an instruction that writes none, and for a bubble. |
| `xm_result` | 32 | What X worked out: the ALU's result, a CSR's value, a product, or a store's data. |
| `xm_addr_align` | 2 | The low two bits of a load's or store's address, which choose the byte or halfword in M. |
| `xm_memop` | 5 | Which load or store is in its data phase, or none. |
| `xm_except` | 4 | The exception the instruction in M raises, or none. |
| `xm_except_to_d_mode`, `xm_no_pc_increment`, `xm_sleep_wfi`, `xm_sleep_block`, `xm_delay_irq_entry_on_ls_stagex` | 1 each | A breakpoint that goes to Debug Mode; an instruction whose address is also the next one's (part of a sequence); the two kinds of sleep; an interrupt that must wait for the instruction in X. |
| `mw_rd`, `mw_result` | 5, 32 | The last register written and its value. |
| `x_amo_phase` | 3 | How far an atomic memory operation has got ([Decode and execute](execute.md#atomic-instructions)). |
| `mw_local_exclusive_reserved` | 1 | A load-reserved has been done and no store-conditional since. |
| `prev_instr_was_32_bit` | 1 | The size of the instruction in M, to work out its address from `d_pc` if it traps. |

## Operands: the bypasses

The instruction in X reads registers that the one or two instructions ahead of it may not have written yet. So each operand has three places to come from, and a 3-bit register for each operand says which:

| Bit of the select | Source | When |
| --- | --- | --- |
| 2 | `x_rdata1` or `x_rdata2`, the register file's read | Neither instruction ahead writes this register. |
| 1 | `xm_result` | The instruction now in M writes it. |
| 0 | `mw_result` | The instruction that has just left M wrote it. |

The select is worked out the cycle before it is used, from the register numbers the frontend picked out of the coming instruction (`d_rs1_predecoded_nxt`) and the registers that will then be in M and behind it (`xm_rd_nxt`, `mw_rd_nxt`). The operand is then an AND of each source with its select bit and an OR of the three (`x_rs1_bypass`, `x_rs2_bypass`), with no comparison of register numbers left in the cycle that uses it. Register zero sets no bit, so it reads as zero wherever it comes from.

`mw_result` is there because the register file does not pass a write through to a read of the same register in the same cycle. A value written at the end of M is in `mw_result` for the cycle in which the register file cannot yet give it.

A store's data is chosen again in M (`m_wdata`): if the instruction that has just left M wrote the register the store stores, the data is `mw_result`. That is what lets a store follow the load of its data with no wait.

With `REDUCED_BYPASS` an instruction waits in X while either instruction ahead of it writes a register it reads.

## Waiting

Stage X holds its instruction while `x_stall` is up, and stage M while `m_stall` is. `x_stall` is the OR of these:

| Signal | The instruction in X waits because |
| --- | --- |
| `m_stall` | Stage M is not moving. |
| `x_stall_on_raw` | It reads a register whose value the instruction in M does not have until the end of M: a load, a load-reserved, a store-conditional's result, or a product from the fast multiplier when that answers in M. This is the one cycle a load costs the instruction after it. A store that only stores that register does not wait. |
| `x_stall_muldiv` | It is a multiply or a divide on the sequential circuit, which has not finished. |
| `x_stall_on_amo` | It is an atomic memory operation, which is four bus phases issued from X. |
| `x_stall_on_exclusive_overlap` | It is a load-reserved, a store-conditional or an atomic memory operation directly behind a load-reserved or a store-conditional. The bus does not allow one exclusive access to begin while another is in its data phase. |
| `x_stall_on_fence` | It is a fence, and the buses are not yet quiet or the system has not answered `fence_rdy`. |
| `x_stall_on_trap` | A trap is about to be entered, or is being entered and the frontend cannot take its address yet. |
| `bus_aph_req_d` and not `bus_aph_ready_d` | Its load or store is asked of the data bus and the bus has not taken the address. |
| `x_jump_req` and not `f_jump_rdy` | It jumps, and the frontend cannot take the target because the fetch address already on the bus has not been taken. |

`m_stall` is the OR of three:

| Signal | The instruction in M waits because |
| --- | --- |
| `m_bus_stall` | Its load or store is in the data phase and the bus is not ready. |
| `m_trap_enter_vld` and not `m_trap_enter_rdy`, for an exception | It raises an exception and the frontend cannot yet take the trap's address. |
| `m_sleeping` | It is a `wfi` or a block, and nothing has woken the CPU. |

One more thing keeps X from doing anything: `d_starved`, which the decoder raises when the instruction buffer does not hold a whole instruction. That happens after a jump, while the target is fetched, and when the bus is slow.

When X has nothing to pass on (`x_bubble`: stalled, starved, or a trap about to be entered) and M moves, M is given a bubble: `xm_rd` zero, no load or store, no exception.

## Jumps and branches

The target of a jump or a branch is the address adder's sum with its lowest bit cleared (`x_jump_target`). Whether a branch is taken comes from the branch comparator, or from the ALU in a configuration without one. A jump or a taken branch raises `x_jump_req`, and the core passes it to the frontend with the target (`f_jump_req`, `f_jump_target`).

The frontend puts the target on the instruction bus in the same cycle and throws away what it had fetched behind the jump. The target's instruction comes back a cycle later, so X has nothing for one cycle. A jump or a taken branch therefore takes two cycles, and a branch that is not taken takes one.

With `BRANCH_PREDICTOR` the frontend remembers one branch: the last one that was taken backwards. When it fetches that branch again it fetches the target next, without being told, and the branch takes one cycle. If the branch then turns out not to be taken, X jumps to the instruction after it, which costs the cycle a taken branch would have cost, and the frontend forgets the branch. [Fetch](fetch.md#the-branch-target-buffer) has how.

A branch that compares a register which a load in M is still fetching waits for it (`x_stall_on_raw`) and does not ask for the jump until it has the value.

A trap is a jump from M. While `m_trap_enter_vld` is up, the target given to the frontend is the trap's address, and a jump asked for by X is not taken ([CSRs, traps and interrupts](traps.md#entering-a-trap)).

## A program, cycle by cycle

This is the program of [Getting started](getting-started.md), on the bench at `bench_rv32i` (which has the branch predictor), as the simulator runs it. The memory answers a fetch in the cycle after its address, as block RAM does, and never makes the CPU wait.

```
00:  li   a0, 0
04:  li   a1, 10
08:  add  a0, a0, a1      <- loop
0c:  addi a1, a1, -1
10:  bnez a1, 08
14:  lui  t0, 0x80000
18:  sw   a0, 0(t0)
1c:  j    1c
```

| Cycle | Fetch address on the bus | In X | Written at the end of M | What happens |
| ---: | --- | --- | --- | --- |
| 0 | none | nothing | | Just out of reset. |
| 1 | 00 | nothing | | The first fetch's address phase. |
| 2 | 04 | nothing | | The word at 00 arrives. |
| 3 | 08 | 00: `li a0, 0` | | The first instruction is in X. |
| 4 | 0c | 04: `li a1, 10` | a0 = 0 | |
| 5 | 10 | 08: `add` | a1 = 10 | `add` reads a1 from `xm_result` and a0 from `mw_result`. |
| 6 | 14 | 0c: `addi` | a0 = 10 | |
| 7 | 08 | 10: `bnez` | a1 = 9 | Taken, and not predicted: `f_jump_now` with target 08, which is on the bus at once. `x_btb_set`: the frontend is told to remember this branch. |
| 8 | 0c | nothing | | `d_starved`: the word at 08 is arriving. The branch has cost two cycles. |
| 9 | 10 | 08: `add` | | |
| 10 | 08 | 0c: `addi` | a0 = 19 | The frontend has just fetched the word with the branch in it, and fetches its target next by itself. |
| 11 | 0c | 10: `bnez` | a1 = 8 | Predicted taken, and it is: no jump is asked for. One cycle. |
| 12 | 10 | 08: `add` | | Three cycles a turn of the loop from here. |
| ... | | | | |
| 34 | 08 | 0c: `addi` | a0 = 55 | The last turn. |
| 35 | 14 | 10: `bnez` | a1 = 0 | Predicted taken, and it is not: `f_jump_now` with target 14. The frontend forgets the branch. |
| 36 | 18 | nothing | | `d_starved`. |
| 37 | 1c | 14: `lui` | | |
| 38 | 20 | 18: `sw` | t0 = 0x80000000 | The store's address phase: `d_haddr` is 0x80000000 with `d_hwrite`. The address is t0 from `xm_result`. |
| 39 | 1c | 1c: `j 1c` | | The store's data phase: `d_hwdata` is 55. The jump's target is on the instruction bus. |
| 40 | 20 | nothing | | The bench's `finished` is 1. |

The loop's ten turns are 3 cycles each and one more for the first, when the branch was not yet known.

## Cycles an instruction

With a bus that never waits. These are upstream's figures for a configuration with everything set for speed (`MULDIV_UNROLL` 2, the fast multiplier, the branch predictor), and the port takes the same number of cycles as upstream in every test program run on both ([Held to upstream](verification.md#upstreams-tests-on-this-cpu)).

| Instructions | Cycles | |
| --- | --- | --- |
| Register and immediate arithmetic, shifts, comparisons, `lui`, `auipc` | 1 | |
| The bit manipulation instructions (Zba, Zbb, Zbc, Zbs, Zbkb, Zbkx) | 1 | |
| `jal`, `jalr` | 2 | 3 when the target is a 32-bit instruction that starts in the upper half of a word: it takes two fetches. |
| A branch | 1 or 2 | 1 when not taken, or taken and predicted. 2 when taken and not predicted, or predicted and not taken. The same extra cycle for an unaligned target. |
| A load | 1 or 2 | 2 when the next instruction uses the value. |
| A store | 1 | |
| `mul` | 1 | With `MUL_FAST`. With `MUL_FASTER` off, 2 when the next instruction uses the product. |
| `mulh`, `mulhsu`, `mulhu` | 1 | With `MULH_FAST`. Without it they are worked out a bit or two a cycle on the sequential circuit, as a divide is. |
| `div`, `rem` | 18 or 19 | At `MULDIV_UNROLL` 2; the extra cycle is a correction of sign. |
| `divu`, `remu` | 18 | At `MULDIV_UNROLL` 2. |
| `lr.w`, `sc.w` | 1 or 2 | 2 when the next instruction uses the result or is itself an atomic instruction. |
| `amoswap.w` and the other atomic memory operations | 4 | For each attempt. It is tried again when another processor wrote the word in between. |
| A CSR instruction | 1 | 3 for a write to a PMP or trigger register, after which what was fetched is fetched again. |
| `ecall`, `ebreak` | 3 | To the first instruction of the handler. |
| A 16-bit instruction | As its 32-bit form | |
| `ld`, `sd` (Zilsd) | 2 | Two loads or two stores. |
| `cm.push`, `cm.pop` | 1 + n | n registers. |
| `cm.popret` | 2 + n | 4 for one register. |
| `cm.popretz` | 3 + n | |
| `cm.mva01s`, `cm.mvsa01` | 2 | |
