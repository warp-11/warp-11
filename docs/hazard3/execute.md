# Decode and execute

Stage X takes the instruction in the current instruction register, works out what it asks for, and does all of it that does not need the data bus's answer. This page is the decoder, the arithmetic, the register file, and what a load, a store and an atomic instruction do in X and in M.

Source: `hdl/Warp11.Hazard3/`: `Decode.fs`, `Alu.fs`, `ShiftBarrel.fs`, `Branchcmp.fs`, `MuldivSeq.fs`, `MulFast.fs`, `Regfile.fs`, and the execute and memory parts of `Core.fs`. The codes named here are in `Ops.fs`.

## What the decoder gives

`hazard3_decode` (instance `decode_u`) holds the program counter and turns the instruction into controls. The instruction is always in its 32-bit form by the time it gets here ([Fetch](fetch.md#instructions-of-16-bits)).

| Output | Bits | What it says |
| --- | ---: | --- |
| `d_pc` | 32 | The address of the instruction. The register is `pc`. |
| `d_rs1`, `d_rs2`, `d_rd` | 5 each | The registers read and the one written. Zero where the instruction has none. |
| `d_imm` | 32 | The immediate, in whichever of the five formats the instruction uses, sign-extended. |
| `d_alusrc_a`, `d_alusrc_b` | 1 each | The ALU's first operand is rs1 or the program counter; its second is rs2 or the immediate. |
| `d_aluop` | 6 | Which operation the ALU does. `ALUOP_MULDIV` means the result comes from a multiplier or the divider. |
| `d_mulop` | 3 | Which multiply or divide. |
| `d_memop` | 5 | Which load, store or atomic access, or `MEMOP_NONE`. |
| `d_branchcond` | 2 | Never, always, or when the comparison is zero or not zero. |
| `d_addr_offs`, `d_addr_is_regoffs` | 32, 1 | What the address adder adds, and whether to rs1 or to the program counter. |
| `d_csr_ren`, `d_csr_wen`, `d_csr_wtype`, `d_csr_w_imm` | 1, 1, 2, 1 | A CSR is read; written; by write, set or clear; with rs1's number as the value. |
| `d_except` | 4 | An exception the instruction is by itself: illegal, a fault on its fetch, `ecall`, `ebreak`, and `mret` and the refetch after `fence.i`, which travel the same way. |
| `d_fence_i`, `d_fence_d`, `d_sleep_wfi`, `d_sleep_block`, `d_sleep_unblock` | 1 each | The fences and the sleep instructions. |
| `d_starved` | 1 | There is no whole instruction to decode. |
| `df_cir_use` | 2 | To the frontend: how many halfwords this instruction is, or 0 when it is not leaving X this cycle. |

### The decoder is a table

The instructions are bit patterns in `RvOpcodes.fs`, a `?` for a bit that is not looked at:

```fsharp
let RVOPC_BEQ = bitPattern "?????????????????000?????1100011"
```

The decoder is one table over them (`casezTable`, in `Clocked.fs`). Every control has a default, and each instruction is an arm that says what differs:

```fsharp
arm "sw" RVOPC_SW
    [ raw_addr_is_regoffs <-- 1UL
      raw_aluop <-- ALUOP_RS2
      raw_memop <-- MEMOP_SW
      raw_rd <-- X0 ]
armIf config.EXTENSION_M "mul" RVOPC_MUL
    [ raw_aluop <-- ALUOP_MULDIV
      raw_mulop <-- M_OP_MUL ]
```

An arm given with `armIf` is there only in a configuration with its extension. Without it the instruction matches no arm and is illegal.

The table is built as hardware in a particular shape. Each instruction has a wire that says the instruction is that one (`is_sw`, `is_mul`; in the simulator `cpu_core_decode_u_is_sw`), made by comparing the instruction's fields (funct7, rs2, rs1, funct3, rd, opcode) with the pattern's, each distinct field comparison made once and shared. Each control is then an OR over the arms that set it. Where two patterns can match the same instruction, the earlier arm wins, and which pairs can is worked out when the design is elaborated.

The table gives the `raw_` controls. They become the `d_` outputs unless the instruction cannot run: it is illegal, there is not a whole instruction (`d_starved`), or its fetch failed. Then it reads and writes no register, makes no access and no branch, and carries only its exception.

### The program counter

`pc` moves when the instruction leaves X: by 2 or 4 (`pc_seq_next`), to the branch target buffer's target if the instruction is a predicted branch, or to the frontend's jump target when a jump is taken (`f_jump_now`). A debugger's write of `dpc` sets it directly. While a multi-part instruction is in X (a push or pop sequence, the first half of a 64-bit load or store) it stays.

## Operands and result

| Signal | What it is |
| --- | --- |
| `x_rs1_bypass`, `x_rs2_bypass` | The two registers' values, from the register file or an instruction ahead ([The pipeline](pipeline.md#operands-the-bypasses)). |
| `x_op_a` | The ALU's first operand: `x_rs1_bypass`, or `d_pc` for `auipc` and for a jump's link value. |
| `x_op_b` | The second: `x_rs2_bypass` or `d_imm`. |
| `x_alu_result` | The ALU's answer. |
| `x_addr_sum` | The address adder: rs1 or the program counter, plus `d_addr_offs`. |

What goes into `xm_result` at the end of X is the first of these that applies: a CSR's value for a CSR read; the product, with `MUL_FASTER`; the sequential circuit's result for a multiply or divide; and the ALU's result otherwise. For a store the ALU's operation is `ALUOP_RS2`, which passes rs2 through, so `xm_result` is the data to store.

## The ALU

`hazard3_alu` has no registers. It is built from a few shared units and a final choice by `aluop`.

| Unit | Serves |
| --- | --- |
| One adder (`sum`), which subtracts by inverting the second operand and adding one | Add, subtract, both comparisons, the shift-and-add instructions of Zba. |
| `lt`: less than, from the adder's sign bit, or from the operands' signs where they differ | `slt`, `sltu`, the branches without a comparator of their own, minimum and maximum. |
| `bitwise`: and, or, exclusive or, and pass-through, chosen by the low two bits of `aluop`, with the second operand inverted for the Zbb forms | `and`, `or`, `xor`, `andn`, `orn`, `xnor`, and a store's data. |
| `shifter` (`hazard3_shift_barrel`): five layers, one a bit of the amount; a right shift is a left shift of the reversed word | The three shifts, the rotates of Zbb, single-bit extract. |
| `cmp` | To the core: for subtract, whether the operands differ; otherwise `lt`. |

The bit manipulation extensions each add arms to the final choice and, some of them, a unit: a count of leading or trailing zeros through a priority encoder and a population count (Zbb), a carry-less multiply (Zbc), a one-bit mask (Zbs), bit and byte permutations (Zbkb, Zbkx), a multi-bit extract (Xh3bextm). A unit is built only in a configuration with its extension.

## Branches

A branch decodes to a comparison and a condition: `beq` is subtract with "branch when zero", `blt` is less-than with "branch when not zero". The comparison's one-bit answer is `x_branch_cmp_noinvert`.

With `FAST_BRANCHCMP` it comes from `hazard3_branchcmp`, a subtractor that sees only the two registers and reads the kind of branch from the instruction's own bits. Without it, it is the ALU's `cmp`. The comparator of its own is faster because the ALU's adder also has to serve immediates, the program counter, and the Zba shifts in front of it.

The target is `x_addr_sum` with bit 0 cleared. In a configuration without the C extension a target with bit 1 set is an exception (instruction address misaligned) and the jump is not made.

## Multiply and divide

With `EXTENSION_M` there is always the sequential circuit, and with `MUL_FAST` a multiplier beside it.

### The sequential circuit

`hazard3_muldiv_seq` (instance `muldiv`) does every multiply and divide it is given in one 64-bit register, `accum`, a bit a cycle, or `MULDIV_UNROLL` bits a cycle.

| Register | What it holds |
| --- | --- |
| `accum` | Starts as the first operand in its low half. Ends as the product, or as the remainder in its high half and the quotient in its low half. |
| `op_b_r` | The second operand: the multiplicand, or the divisor. |
| `ctr` | Bits still to do, from 32 down. |
| `op_r` | Which operation. |
| `sign_preadj_done`, `sign_postadj_done`, `sign_postadj_carry`, `op_a_neg_r`, `op_b_neg_r` | Where the work on signs has got to. |

The arithmetic itself is unsigned. A step of multiply shifts the register right and, if the bit that fell off was set, adds the multiplicand into the high half. A step of divide tries subtracting the divisor from the top of the register, keeps the difference if it did not borrow, and shifts left with the next bit of the quotient coming in at the bottom. Signed operations take the magnitudes of their operands first, in a cycle before the steps, and correct the sign of the result after them, in the same register.

The core offers the operands once (`x_muldiv_op_vld`) and holds the instruction in X until `result_vld` (`x_stall_muldiv`). `result_h` is the answer for the high-half multiplies and the remainders, `result_l` for `mul` and the quotients. A trap arriving while it works stops it at once (`op_kill`).

### The fast multiplier

`hazard3_mul_fast` (instance `mul_fast`) is a multiply written as a multiply, which a synthesis tool makes of whatever the part has: on the KV260's part, DSP blocks.

| Configuration | What happens |
| --- | --- |
| `MUL_FAST` | `mul` only. The operands are registered at the end of X (`op_a_r`, `op_b_r`), the product is made in M and joins `m_result`. The instruction after it waits a cycle if it uses the product, as after a load. |
| with `MUL_FASTER` | The operands are not registered. The product is made in X and goes into `xm_result`, so nothing after it waits; the multiplier is then in the path that sets X's speed. |
| with `MULH_FAST` | The operands are extended to 64 bits by their signs and the product is 64 bits. `mulh`, `mulhsu` and `mulhu` take its upper half. The sequential circuit then only divides. |

## The register file

`hazard3_regfile_1w2r` (instance `regs`) is 32 words of 32 bits, or 16 with `EXTENSION_E`, with two read ports and one write port.

- **A read takes a cycle.** The addresses are given in F ([Fetch](fetch.md#register-numbers-early)) and the values are in the registers `rdata1_r` and `rdata2_r` during X.
- **The write is at the end of M**: `m_result` to `xm_rd`, when `m_reg_wen`. That is not raised for register zero, for an instruction that raised an exception, or while the instruction's load is still waiting for the bus.
- **Register zero is not special in here.** Its word is never written, and an operand that names it takes no bypass and no read: all three select bits are clear, which gives zero.
- **Storage.** With `RESET_REGFILE` the words are flip-flops, cleared at reset. Without it they are a memory in LUTs (`distributedMem`) with no reset.

## Loads and stores

A load or a store is two cycles on the data bus, and they are its two stages.

| Stage | What is done |
| --- | --- |
| X, the address phase | The address is `x_addr_sum`, given to the bus as `bus_haddr_d` with the size (byte, halfword or word) and whether it is a write. The PMP checks it in the same cycle. The request (`bus_aph_req_d`) is not made if the address is misaligned for its size, the PMP forbids it, a breakpoint is on the instruction, a trap is about to be entered, or the instruction must wait for a value. |
| M, the data phase | A store's data is driven; a load's data is taken, cut to size and extended, and becomes `m_result`. |

A store's data is put on every lane it could be wanted on: a byte four times across the word, a halfword twice. The address and size tell the memory which lanes to take. A load picks its byte or halfword out of the word by the address's low bits, kept in `xm_addr_align`.

A misaligned address is an exception and no access is made. A bus error in the data phase (`bus_dph_err_d`) makes the instruction in M raise a load or store fault. The bus gives an error in two cycles, and the first is enough for the core to keep a load or store that is right behind in X from starting.

Every load and store goes to the bus, in program order. Nothing is forwarded from a store to a later load of the same address, and no stores are merged.

With `EXTENSION_ZILSD`, `ld` and `sd` move 64 bits between a pair of registers and memory as two 32-bit accesses. The decoder keeps the instruction for two cycles (`d_lspair_phase_r`) and adds four to the address in one of them. Which half goes first is chosen so that a load does not overwrite its own base register before the second access has used it.

## Atomic instructions

With `EXTENSION_A`. Each of these marks its bus access as exclusive (`bus_aph_excl_d`, the bus's `HEXCL`), and the bus answers each with `HEXOKAY`: whether no one else has written the word in between.

**Load-reserved and store-conditional.** One register, `mw_local_exclusive_reserved`, is the CPU's own memory of a reservation. An `lr.w` is a load that sets it if the bus answers `HEXOKAY`. An `sc.w` with it clear makes no bus access at all and fails. With it set, the store is made, and the result is 0 for success only if the bus answers `HEXOKAY` too; otherwise 1. Any `sc.w` clears the register, and so does a return from a trap.

**Atomic memory operations.** `amoadd.w` and the others are a read and a write of one word, both exclusive, issued from stage X while X stalls and M is given bubbles. `x_amo_phase` counts through them:

| Phase | What is on the bus | What the core does |
| ---: | --- | --- |
| 0 | The read's address | |
| 1 | The read's data | The word is kept in `mw_result`. If the bus does not answer `HEXOKAY` the memory does not support exclusive access, and the instruction faults. |
| 2 | The write's address | The ALU is given the kept word in place of rs1, and works out the new value with rs2. |
| 3 | The write's data | If the bus answers `HEXOKAY`, done: the old word is the instruction's result. If not, another processor wrote the word, and it starts again from phase 0. |
| 4 | Nothing | A fault is being raised: a misaligned address, a PMP refusal, a bus error, or the refusal in phase 1. |

An exclusive access may not begin while another is in its data phase, so an `lr.w` or `sc.w` in M makes an atomic instruction behind it wait a cycle (`x_stall_on_exclusive_overlap`).

## Fences

| Instruction | What the core does |
| --- | --- |
| `fence` | Waits in X until no load or store is in its data phase, raises `fence_d_vld`, and waits for the system to answer `fence_rdy`. No load or store is issued meanwhile. |
| `fence.i` (with `EXTENSION_ZIFENCEI`) | Waits also until the frontend has stopped fetching, raises `fence_i_vld`, waits for `fence_rdy`, then has everything after it fetched again: it goes to M with the code `EXCEPT_REFETCH`, and the jump that code causes is to the next instruction. The branch target buffer is cleared. |

A system with no caches of its own ties `fence_rdy` high, and a fence then costs nothing but the wait for the buses.
