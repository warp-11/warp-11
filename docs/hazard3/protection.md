# Memory protection, triggers and sleep

Three parts of the CPU that a small configuration leaves out altogether: the PMP, which says what memory a program may touch; the trigger unit, which stops a program at a place or an event; and the power controller, which is what `wfi` reaches. This page also says what there is of debug.

Source: `hdl/Warp11.Hazard3/Pmp.fs`, `Triggers.fs`, `PowerCtrl.fs`, and the parts of `Csr.fs` and `Core.fs` that join them.

## Memory protection

`hazard3_pmp` (instance `pmp`) is there when `PMP_REGIONS` is above zero, up to sixteen. It is the standard RISC-V physical memory protection: a list of regions, each with read, write and execute permissions, checked for every fetch and every load and store.

### A region

| Register | Bits | What it holds |
| --- | ---: | --- |
| `pmpaddr_0` and up | 30 | The region's address register: bits 31 to 2 of an address. |
| `pmpcfg_a_0` and up | 2 | How the region is matched: off, top of range, four bytes, or a power of two. |
| `pmpcfg_r`, `pmpcfg_w`, `pmpcfg_x` | A bit a region | Read, write, execute. |
| `pmpcfg_l` | A bit a region | Locked: the region applies to machine mode too, and cannot be changed until reset. |
| `pmpcfg_m` | A bit a region | With `EXTENSION_XH3PMPM`: the region applies to machine mode too, without being locked. |

The CSRs `pmpcfg0` to `3` and `pmpaddr0` to `15` all exist when there is any region. Those for regions the configuration has not got read as zero.

How a region is matched is its A field:

| A | Name | The region is | Needs |
| ---: | --- | --- | --- |
| 0 | Off | Nothing. | |
| 1 | TOR | From the address register of the region before (zero for region 0) up to this region's. | `PMP_MATCH_TOR` |
| 2 | NA4 | The four bytes at the address. | `PMP_MATCH_NAPOT` |
| 3 | NAPOT | A power-of-two block: the low bits of the address register that are one, up to the first zero, say how big. | `PMP_MATCH_NAPOT` |

Writing a mode the configuration leaves out turns the region off. The two kinds of match are separate comparators, so a configuration with only one of them is smaller. `PMP_GRAIN` makes every region a multiple of a larger size, which shortens the comparisons.

A region can be fixed when the CPU is built (`PMP_HARDWIRED`, with `PMP_HARDWIRED_ADDR` and `PMP_HARDWIRED_CFG`). It has no registers that change, and costs much less than one that software sets.

### A check

There are two lookups:

| Lookup | Asked with | When | A refusal |
| --- | --- | --- | --- |
| Execute | The address of a fetch, and the mode it is made in (`i_addr`, `i_m_mode`). | In stage F, while the word is coming back from the bus. | `i_kill`: the word is marked as an error, and an instruction in it raises an instruction access fault if it is executed. |
| Read or write | A load's or store's address, the mode, and which it is (`d_addr`, `d_m_mode`, `d_write`). | In stage X, before the address is given to the bus. | `d_kill`: the access is not made, and the instruction raises a load or store access fault. |

The rule is the standard one. The lowest-numbered region that matches decides. In user mode the access needs that region's permission, and an address in no region is refused. In machine mode the access is allowed unless the deciding region is locked or marked for machine mode, and then it needs the permission too.

Only the first byte of an access is looked up. A load or store that is not aligned to its size has already been refused as misaligned, so an aligned one cannot cross out of a region that holds its first byte. A fetch is always one aligned word, and an instruction that lies across two words is two fetches, each checked.

A locked region's registers ignore writes. A locked top-of-range region also locks the address register of the region below it, which is its base.

A write to a PMP register is followed by fetching again from the next instruction, so nothing fetched under the old rules is executed ([CSRs, traps and interrupts](traps.md#reading-and-writing-one)).

Nothing is refused in Debug Mode.

## Triggers

`hazard3_triggers` (instance `triggers`) is there with `DEBUG_SUPPORT`. It raises a break when a programmed condition is met, and a break goes either to machine mode as a breakpoint exception or into Debug Mode.

| Trigger | `tselect` | Fires when | Goes to |
| --- | --- | --- | --- |
| Breakpoints, `BREAKPOINT_TRIGGERS` of them | 0 and up | An instruction at exactly the programmed address (`tdata2`) is about to run. | Machine mode or Debug Mode, as programmed. |
| Instruction count | After the breakpoints | One instruction has run. This is single-stepping under a machine-mode handler's control. | Machine mode. |
| Interrupt | Next | A chosen interrupt has been entered, before the handler's first instruction. | Debug Mode. |
| Exception | Next | A chosen exception has been entered, before the handler's first instruction. | Debug Mode. |

Software and the debugger program them through `tselect`, `tdata1`, `tdata2` and `tinfo`; `tcontrol` says whether triggers that go to machine mode are enabled. A trigger a debugger has claimed (its `dmode` bit) can be written only from Debug Mode.

A breakpoint is compared with fetch addresses and not with the program counter. That keeps the comparison out of stage X, where the jump and the bus request are decided. The trigger unit is asked with each fetch's address and answers for each of the word's two halfwords (`break_any`, `break_d_mode`); the frontend carries the answer with the halfword, and the break is taken when an instruction that starts in a marked halfword reaches stage X. Writing `tdata1` or `tdata2` fetches again from the next instruction, for the same reason a PMP write does.

## What there is of debug

Upstream's debug module, which a debugger talks to over JTAG, is not ported. The core's half of that conversation is, in a configuration with `DEBUG_SUPPORT`:

| Pins | What they do |
| --- | --- |
| `dbg_req_halt`, `dbg_req_halt_on_reset`, `dbg_req_resume` | Ask the CPU to enter Debug Mode, to enter it straight out of reset, and to leave it. |
| `dbg_halted`, `dbg_running` | The CPU is in Debug Mode; is running. |
| `dbg_instr_data`, `dbg_instr_data_vld`, `dbg_instr_data_rdy` | An instruction for the halted CPU to run, given straight to the frontend's queue. |
| `dbg_instr_caught_exception`, `dbg_instr_caught_ebreak` | How that instruction ended. |
| `dbg_data0_rdata`, `dbg_data0_wdata`, `dbg_data0_wen` | The debug module's data register, which the CPU reads and writes as the CSR `dmdata0`. A debugger reads a register by giving the CPU an instruction that writes it there. |
| `dbg_sbus_addr` and the other `dbg_sbus_` pins, on the top-level modules | A bus access of the debugger's own, which the top-level module fits in between the CPU's ([The buses](bus.md#the-arbiter)). |

Entering Debug Mode is a trap of a kind: a halt request is taken as an interrupt is, between two instructions, and an `ebreak` or a breakpoint as an exception is. The address to resume at is kept in `dpc`, which is the decoder's own program counter.

Upstream's test bench connects upstream's debug module to these pins, and this CPU runs upstream's test programs there ([Held to upstream](verification.md#upstreams-tests-on-this-cpu)). Upstream's debugger tests, which drive that module over JTAG, are not among the ones run. A design that has no debugger ties the inputs low; `Bench.alone` does.

## Sleep

`wfi` stops the CPU until there is something to do. The instruction goes to stage M and stays there (`m_sleeping` holds `m_stall`) until `hazard3_power_ctrl` (instance `power_ctrl`) releases it.

What wakes it (`pwr_wfi_wakeup_req`) is any interrupt that is pending and enabled in `mie`, whether or not `mstatus.mie` is set, or a debugger's halt request. If one is already there, `wfi` does not sleep.

In a configuration without `EXTENSION_XH3POWER` that is all: a sleeping CPU is a stalled pipeline. With it there are deeper states, a pair of instructions, and four pins.

| `msleep` bit | Name | While asleep |
| ---: | --- | --- |
| 0 | `deepsleep` | `clk_en` is lowered. |
| 1 | `powerdown` | `pwrup_req` is lowered, the CPU waits for `pwrup_ack` to go low, and on waking raises it again and waits for `pwrup_ack` before it fetches. |
| 2 | `sleeponblock` | A block sleeps as deeply as a `wfi`. |

| State of `power_ctrl` | Code | Leaves when |
| --- | ---: | --- |
| Awake | 0 | An instruction is asleep in M, a deeper state is allowed, nothing is asking to wake, and the frontend has come to rest (`frontend_pwrdown_ok`). |
| Entering sleep | 1 | `pwrup_ack` has gone low. Only with `powerdown`. |
| Asleep | 2 | Something asks to wake. `pwrup_req` and `clk_en` go high. |
| Waking | 3 | `pwrup_ack` is high, or power was never asked off. The instruction in M is released (`stall_release`). |

The two instructions are hints that an ordinary RISC-V CPU runs as no-ops. `h3.block` (`slt x0, x0, x0`) sleeps until the pin `unblock_in` pulses or an interrupt would wake a `wfi`. `h3.unblock` (`slt x0, x0, x1`) pulses `unblock_out`. Cross-connected between CPUs they let one wait for another. An unblock that arrives before the block is remembered, and the block then does not sleep.

**One clock.** Upstream has a second clock for the few registers that must go on running while `clk` is gated: the power controller's state, and the registers the interrupt and halt requests are sampled in. The port has one clock for everything. `clk_en` is still an output, but a design must not use it to stop `clk`, because the registers that would wake the CPU are on that clock. A design that leaves `msleep` alone, or that has no clock gate, is unaffected.
