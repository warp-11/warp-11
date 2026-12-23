# CSRs, traps and interrupts

The control and status registers are one module, `hazard3_csr` (instance `csr_u`). It holds the registers, answers the instructions that read and write them, and is also where the decision to trap is made: it is told of exceptions and interrupt requests, and it tells the core when to enter a trap and at what address.

Source: `hdl/Warp11.Hazard3/Csr.fs`, `CsrAddr.fs` (the addresses), `IrqCtrl.fs` (the interrupt controller), and the trap parts of `Core.fs`. Upstream's documentation describes every field of every register here; this page says what is there, when, and how a trap moves through the pipeline.

## What a configuration has

| Parameter | What it brings |
| --- | --- |
| `CSR_M_MANDATORY` | The identification registers, `misa`, `mstatus`. |
| `CSR_M_TRAP` | Traps: `mepc`, `mcause`, `mtvec`, `mie`, `mip`, `mtval`, and with them exceptions and interrupts at all. Without it an instruction that would raise an exception does nothing, and no interrupt is taken. |
| `CSR_COUNTER` | The cycle and retired-instruction counters. |
| `U_MODE` | A second privilege level, user. |
| `EXTENSION_XH3IRQ` | The interrupt controller and its registers. |

A configuration with neither of the first two has no CSR at all, and the module comes to almost nothing ([Size and speed](measurements.md#module-by-module)).

## Reading and writing one

A CSR instruction is done in stage X.

| Signal into `csr_u` | What it is |
| --- | --- |
| `addr` | The CSR's address: bits 31 to 20 of the instruction. |
| `wdata` | The value: rs1, or for the immediate forms the five bits of rs1's field. |
| `wtype` | Write, set the bits that are one, or clear them. |
| `ren`, `wen` | The instruction reads; writes. Up only in the cycle the instruction leaves X. |
| `ren_soon`, `wen_soon` | The same without waiting for the instruction to leave, used to decide whether the access is legal. |

The read is combinational: `rdata` goes into `xm_result` and so to the instruction's destination register. The write takes effect at the clock edge, so the instruction after sees the new value.

An access is illegal (`illegal`, which the core makes an illegal instruction exception) when the configuration has no CSR at that address, when a read-only one is written, or when the privilege is not enough: machine-mode registers from user mode, Debug Mode registers from outside Debug Mode.

A write to a PMP register or to `tdata1`, `tdata2` or `tcontrol` changes how the instructions already fetched should have been checked. `write_is_fetch_ordered` then has the core throw them away and fetch again from the next instruction, which makes such a write three cycles.

## The registers

Every CSR the port has, by address. A register not listed, or listed and not in the configuration, is illegal to access.

| Address | Name | There with | What it is |
| --- | --- | --- | --- |
| 0x300 | `mstatus` | `CSR_M_MANDATORY` or `CSR_M_TRAP` | `mie` (bit 3), `mpie` (7), `mpp` (12:11), `mprv` (17), `tw` (21). The last three only mean something with `U_MODE`. |
| 0x301 | `misa` | `CSR_M_MANDATORY` | Which single-letter extensions the configuration has. A constant. |
| 0x304 | `mie` | `CSR_M_TRAP` | Interrupt enables: software (bit 3), timer (7), external (11). |
| 0x305 | `mtvec` | `CSR_M_TRAP` | Where traps go. Starts as `MTVEC_INIT`; `MTVEC_WMASK` says which bits can be written. Bit 0 chooses vectored interrupts. |
| 0x306 | `mcounteren` | `CSR_COUNTER` and `U_MODE` | Which counters user mode may read. |
| 0x30a, 0x31a | `menvcfg`, `menvcfgh` | `U_MODE` | Zero. |
| 0x310 | `mstatush` | `CSR_M_MANDATORY` or `CSR_M_TRAP` | Zero. |
| 0x320 | `mcountinhibit` | `CSR_COUNTER` | Stops the cycle counter (bit 0) and the instruction counter (bit 2). Both are stopped at reset. |
| 0x323 to 0x33f | `mhpmevent3` to `31` | `CSR_COUNTER` | Zero. |
| 0x340 | `mscratch` | `CSR_M_TRAP` and `CSR_M_MANDATORY` | Thirty-two bits for a handler's use. |
| 0x341 | `mepc` | `CSR_M_TRAP` | The address to return to. |
| 0x342 | `mcause` | `CSR_M_TRAP` | Bit 31 for an interrupt, and four bits of cause. |
| 0x343 | `mtval` | `CSR_M_TRAP` | Zero. |
| 0x344 | `mip` | `CSR_M_TRAP` | Interrupts pending, the same three bits as `mie`. Read-only. |
| 0x3a0 to 0x3a3 | `pmpcfg0` to `3` | `PMP_REGIONS` above zero | Passed to the PMP ([Memory protection](protection.md#memory-protection)). |
| 0x3b0 to 0x3bf | `pmpaddr0` to `15` | `PMP_REGIONS` above zero | The same. |
| 0x7a0 to 0x7a5 | `tselect`, `tdata1`, `tdata2`, `tdata3`, `tinfo`, `tcontrol` | `DEBUG_SUPPORT` | Passed to the trigger unit ([Triggers](protection.md#triggers)). |
| 0x7b0, 0x7b1 | `dcsr`, `dpc` | `DEBUG_SUPPORT` | Debug Mode's status, and the program counter while halted. In Debug Mode only. |
| 0xb00, 0xb80 | `mcycle`, `mcycleh` | `CSR_COUNTER` | Clock cycles, 64 bits. |
| 0xb02, 0xb82 | `minstret`, `minstreth` | `CSR_COUNTER` | Instructions retired, 64 bits. |
| 0xb03 to 0xb1f, 0xb83 to 0xb9f | `mhpmcounter3` to `31` and their high halves | `CSR_COUNTER` | Zero. |
| 0xbd0 | `pmpcfgm0` | `PMP_REGIONS` above zero and `EXTENSION_XH3PMPM` | Which PMP regions also apply in machine mode. |
| 0xbe0 to 0xbe5 | `meiea`, `meipa`, `meifa`, `meipra`, `meinext`, `meicontext` | `CSR_M_TRAP` and `EXTENSION_XH3IRQ` | The interrupt controller ([below](#the-interrupt-controller)). |
| 0xbf0 | `msleep` | `EXTENSION_XH3POWER` | How deeply to sleep ([Sleep](protection.md#sleep)). |
| 0xbf1 | `h3misa` | `CSR_M_MANDATORY` | Every extension the configuration has, as a bitmap read a word at a time. |
| 0xbff | `dmdata0` | `DEBUG_SUPPORT` | The debug module's data register. In Debug Mode only. |
| 0xc00, 0xc80, 0xc02, 0xc82 | `cycle`, `cycleh`, `instret`, `instreth` | `CSR_COUNTER` | The counters, read-only. User mode may read one if `mcounteren` allows. |
| 0xf11 to 0xf15 | `mvendorid`, `marchid`, `mimpid`, `mhartid`, `mconfigptr` | `CSR_M_MANDATORY` | Identification. `mvendorid` and `mconfigptr` are parameters, `marchid` is 27 (Hazard3's registered number), `mimpid` is upstream's version with the pins `eco_version` in bits 7 to 4, and `mhartid` is the pins `mhartid_val`. |

## Exceptions

An exception is found in stage X and travels to stage M with its instruction, as the four-bit register `xm_except`. The codes are `mcause`'s, with two of the core's own:

| Code | Name in `Ops.fs` | Raised when |
| ---: | --- | --- |
| 0 | `EXCEPT_INSTR_MISALIGN` | A jump to an address with bit 1 set, in a configuration without the C extension. |
| 1 | `EXCEPT_INSTR_FAULT` | The instruction's fetch failed: a bus error, or the PMP forbids executing it. |
| 2 | `EXCEPT_INSTR_ILLEGAL` | No such instruction in this configuration, an illegal CSR access, or `wfi` in user mode with `mstatus.tw` set. |
| 3 | `EXCEPT_EBREAK` | `ebreak`, or a breakpoint or step trigger. |
| 4, 6 | `EXCEPT_LOAD_ALIGN`, `EXCEPT_STORE_ALIGN` | A load's or a store's address is not a multiple of its size. |
| 5, 7 | `EXCEPT_LOAD_FAULT`, `EXCEPT_STORE_FAULT` | The PMP forbids the access, or the bus reports an error for it. Raised in M when it is the bus. |
| 8, 11 | `EXCEPT_ECALL_U`, `EXCEPT_ECALL_M` | `ecall`, by the privilege it was made from. |
| 10 | `EXCEPT_MRET` | Not an exception: `mret`. It goes down the pipeline the same way and causes the jump to `mepc`. |
| 14 | `EXCEPT_REFETCH` | Not an exception: fetch again from the next instruction, after `fence.i` or a write to a register that fetch depends on. |
| 15 | `EXCEPT_NONE` | Nothing. |

An instruction with an exception makes no bus access and writes no register.

## Entering a trap

```seq
actors: m=Stage M | c=csr_u | f=frontend | x=Stage X
[cycle 0] m -> c : except: the instruction in M has an exception
c -> m : trap_enter_soon, trap_enter_vld, trap_addr
c -> x : the instruction in X is held and will not run
m -> f : f_jump_req with trap_addr: a trap is a jump from stage M
[cycle 0] f --> c : trap_enter_rdy: the frontend takes the address
[cycle 0] c -> c : mepc, mcause, mstatus written at the clock edge
[cycle 1] f -> f : the handler's first word is fetched
[cycle 2] f -> x : the handler's first instruction is in X
```

*An exception. `ecall` is one cycle in X and then these: three cycles to the handler's first instruction.*

`csr_u` raises `trap_enter_vld` and keeps it up until the frontend has taken `trap_addr` (`trap_enter_rdy`). At that clock edge:

| Register | Becomes |
| --- | --- |
| `mepc` | The address of the instruction that trapped. |
| `mcause` | Bit 31 for an interrupt, and the code. |
| `mstatus.mpie` | `mstatus.mie` as it was. |
| `mstatus.mie` | 0. |
| `mstatus.mpp`, with `U_MODE` | The privilege as it was; the CPU is now in machine mode. |

`trap_addr` is `mtvec`'s base. For an interrupt with `mtvec` bit 0 set it is the base ORed with four times the cause: 0x0c for software, 0x1c for the timer, 0x2c for external.

`mret` is the same path with other values: `trap_addr` is `mepc`, `mstatus.mie` takes `mpie` back, `mpie` becomes 1, and with `U_MODE` the privilege becomes what `mpp` held.

### Which instruction is interrupted

An exception belongs to the instruction in M. That instruction is replaced by the trap: it writes nothing. The instruction behind it in X is thrown away. `mepc` is the address of the one in M, which the core works out from the program counter of X and the size of the instruction in M (`m_exception_return_addr`).

An interrupt belongs to no instruction. It is taken between the instruction in M and the one in X: the one in M finishes and writes its result, the one in X is thrown away, and `mepc` is the address of the one in X, which runs after the handler returns.

An interrupt cannot always be taken at once. It waits (`delay_irq_entry`) while the instruction in X has a load or store whose address the bus has been given and not yet taken, since that access cannot be withdrawn; during an atomic memory operation; during the last part of a push or pop sequence; while a fence waits for the system; while a load or store ahead of it is still in its data phase and may yet fault; and while the CPU is asleep, until it has woken. Meanwhile `trap_enter_soon` keeps X from starting anything new, so the wait ends.

## Interrupts

Three requests reach `mip`, each a level that the source holds until it is served. Each is registered once on the way in.

| Pin | `mip` and `mie` bit | Cause |
| --- | ---: | ---: |
| `soft_irq` | 3 | 3 |
| `timer_irq` | 7 | 7 |
| `irq`, `NUM_IRQS` bits | 11 | 11 |

An interrupt is taken when it is pending and enabled, and `mstatus.mie` is set or the CPU is in user mode. When more than one is, external comes before software, and software before the timer.

Without `EXTENSION_XH3IRQ` the bits of `irq` are ORed into one register, `external_irq_pending_r`, and that is `mip`'s external bit. A system with more than one source puts its own interrupt controller in front.

### The interrupt controller

With `EXTENSION_XH3IRQ`, `hazard3_irq_ctrl` (instance `irq_ctrl` under `csr_u`) stands between the `irq` pins and `mip`'s external bit. It takes up to 512 requests and gives each a priority of `IRQ_PRIORITY_BITS` bits.

| Register | Bits | What it holds |
| --- | ---: | --- |
| `irq_q_0` and up | 1 each | The requests, registered. An input named in `IRQ_INPUT_BYPASS` has no register. |
| `meiea` | `NUM_IRQS` | Which requests are enabled. |
| `meifa` | `NUM_IRQS` | Requests forced by software. One is cleared when its interrupt is read as the next. |
| `meipra` | 4 a request | Priorities. |
| `meicontext_preempt`, `_ppreempt`, `_pppreempt` | 5, 4, 4 | The priority an interrupt must reach to be taken now, and that level for the two handlers this one interrupted. |
| `meicontext_irq`, `_noirq`, `_mreteirq` | | Which interrupt is being served, that none is, and that `mret` should restore the priorities. |

The arrays are too wide for a CSR, so each array's CSR (`meiea`, `meipa` for the pending requests, `meifa`, `meipra`) reads and writes a window of sixteen bits, in the upper half of the value, chosen by the low bits of what the same instruction writes.

The external bit of `mip` is raised when some request is pending, enabled, and of a priority at or above `meicontext.preempt`. A handler reads `meinext` to learn which: the number of the highest-priority such request, times four, or bit 31 if there is none. Reading it with bit 0 written as one also records that interrupt in `meicontext` and raises the level, so that the handler can enable interrupts again and be interrupted only by something more urgent. The choice of the next request is the instances `eirq_priority_u` and `eirq_encode_u`.

## Privilege

With `U_MODE` the register `m_mode` says whether the CPU is in machine mode. Three outputs of `csr_u` carry it to where it is used:

| Output | What it is | Used for |
| --- | --- | --- |
| `m_mode_execution` | The mode the program runs in. | The privilege of the fetch after a jump, and the PMP's check of what is executed. |
| `m_mode_trap_entry` | Machine mode for a trap; for `mret`, the mode being returned to. | The privilege of the fetch at the trap's address. |
| `m_mode_loadstore` | The mode loads and stores are made in: `mstatus.mpp` when `mstatus.mprv` is set. | The PMP's check of loads and stores, and the privilege the data bus is told. |

Each bus carries the privilege of its access in `HPROT` ([The buses](bus.md#what-each-signal-carries)). Without `U_MODE` all three are constant machine mode.

## Counters

With `CSR_COUNTER`: `mcycle` counts clock cycles and `minstret` counts instructions that leave stage X without an exception (`x_instr_ret`; `ecall`, `ebreak` and `mret` count). Each is 64 bits in two CSRs. Both are stopped by `mcountinhibit` until a program clears its bits.
