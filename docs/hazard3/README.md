# Hazard3 in Warp 11

[Hazard3](https://github.com/Wren6991/Hazard3) is Luke Wren's RISC-V processor: three pipeline stages, RV32I or RV32E, and a long list of extensions that a configuration turns on or leaves out. `hdl/Warp11.Hazard3` is that processor written in the Warp 11 DSL, a module for each of upstream's modules, with upstream's names for the modules, the ports and the signals.

A CPU is a function of a configuration. What it returns is an ordinary Warp 11 module, so the same source runs in the cycle-accurate simulator, opens in the step-through debugger, is emitted as Verilog, and goes into a design as an instance beside everything else the design is made of.

Every module is held to upstream's Verilog: proven equal with yosys, and run beside it in Verilator on the same inputs. Upstream's own test programs pass on this CPU with the same output in the same number of cycles as on upstream's.

Source: `hdl/Warp11.Hazard3/` (the modules, the bench, the checks), `hdl/Warp11.Hazard3.App/` (the debugger's window), `hdl/Warp11.Hazard3/examples/` (a CPU in a small design).

## Where to start

- [Getting started](getting-started.md): open a CPU in the debugger and step a program through it, run a program in the simulator, write the Verilog.
- [The CPU in a design](in-a-design.md): a CPU, a memory and a register a program writes; several CPUs that a design starts and starts again; sixteen on a board.
- [Held to upstream](verification.md): what is proven, what is run, and what is not.

## The whole CPU

```flow
F: fetch :: the bus answers a fetch; the prefetch queue and the instruction buffer; 16-bit instructions expanded; register numbers read out early -> X: execute :: decode, the ALU, the address adder, the branch decision, CSR access; a load's or a store's address goes to the bus -> M: memory :: a load's data arrives, a store's leaves; a trap is entered; the result is written to the register file
```

An instruction is fetched in stage F, decoded and worked out in stage X, and finishes in stage M. Most instructions take one cycle in each stage, with the next instruction one stage behind. [The pipeline](pipeline.md) has the stalls, the bypasses and a program followed cycle by cycle.

There are two top-level modules, and a design chooses one. Both are the core with its two buses brought out as AHB5:

| Module | Function | Buses |
| --- | --- | --- |
| `hazard3_cpu_2port` | `Cpu2Port.hazard3_cpu_2port config` | One for instruction fetch, one for loads and stores. |
| `hazard3_cpu_1port` | `Cpu1Port.hazard3_cpu_1port config` | One for both, with an arbiter in front of it. |

The core is made of these modules. An instance's name is the name its signals have in the simulator and the debugger: `cpu_core_frontend_fetch_addr` is the register `fetch_addr` of the instance `frontend`, in the core of a CPU placed as `cpu`.

| Module | File | Instance | What it is | When it is there |
| --- | --- | --- | --- | --- |
| `hazard3_core` | `Core.fs` | `core` | The pipeline: the registers between the stages, the stalls, the bypasses, what goes to the two buses. | Always |
| `hazard3_frontend` | `Frontend.fs` | `frontend` | Stage F: the fetch address, the prefetch queue, the instruction buffer, the branch target buffer. | Always |
| `hazard3_instr_decompress` | `InstrDecompress.fs` | `frontend_decomp` | 16-bit instructions expanded to their 32-bit forms, and the push and pop instructions as sequences. | With `EXTENSION_C` |
| `hazard3_decode` | `Decode.fs` | `decode_u` | The program counter, and an instruction as the controls the execute stage reads. | Always |
| `hazard3_alu` | `Alu.fs` | `alu` | Add, subtract, compare, shift, the bitwise operations, and what the bit manipulation extensions add. | Always |
| `hazard3_shift_barrel` | `ShiftBarrel.fs` | `alu_shifter` | The ALU's shifter: left, right, arithmetic, rotate. | Always |
| `hazard3_priority_encode` | `PriorityEncode.fs` | `alu_ctz_priority_encode` | Count of leading or trailing zeros. | With `EXTENSION_ZBB` |
| `hazard3_branchcmp` | `Branchcmp.fs` | `branchcmp_u` | A comparator of its own for branches. | With `FAST_BRANCHCMP` |
| `hazard3_muldiv_seq` | `MuldivSeq.fs` | `muldiv` | Multiply and divide a few bits a cycle. | With `EXTENSION_M` |
| `hazard3_mul_fast` | `MulFast.fs` | `mul_fast` | Multiply in one cycle. | With `MUL_FAST` |
| `hazard3_regfile_1w2r` | `Regfile.fs` | `regs` | The registers, 32 words or 16 with RV32E: two read ports, one write port. | Always |
| `hazard3_csr` | `Csr.fs` | `csr_u` | The control and status registers, and the decision to trap and where to. | Always |
| `hazard3_irq_ctrl` | `IrqCtrl.fs` | `csr_u_irq_ctrl` | An interrupt controller for up to 512 external interrupts with priorities. | With `EXTENSION_XH3IRQ` |
| `hazard3_onehot_priority_dynamic`, `hazard3_onehot_priority`, `hazard3_onehot_encode` | `OnehotPriorityDynamic.fs`, `OnehotPriority.fs`, `OnehotEncode.fs` | under `irq_ctrl` | Which pending interrupt is next. | With `EXTENSION_XH3IRQ` |
| `hazard3_pmp` | `Pmp.fs` | `pmp` | Physical memory protection. | With `PMP_REGIONS` above zero |
| `hazard3_triggers` | `Triggers.fs` | `triggers` | Breakpoints and the other debug triggers. | With `DEBUG_SUPPORT` |
| `hazard3_power_ctrl` | `PowerCtrl.fs` | `power_ctrl` | Going to sleep and waking. | Always |

Beside the modules: `Config.fs` (the parameters), `Ops.fs` (the codes the decoder gives the execute stage), `RvOpcodes.fs` (the instructions as bit patterns), `CsrAddr.fs` (the addresses of the control and status registers) and `Clocked.fs` (the clock and reset every module has, and the decoder's table).

## How it works, a page a part

| Page | What is on it |
| --- | --- |
| [The pipeline](pipeline.md) | The three stages and the registers between them, the bypasses, every reason an instruction waits, a program followed cycle by cycle, and how many cycles each instruction takes. |
| [Fetch](fetch.md) | The fetch address, the prefetch queue, the instruction buffer, jumps, the branch target buffer, register numbers read out early, 16-bit instructions and the push and pop sequences. |
| [Decode and execute](execute.md) | What the decoder gives, the ALU, the address adder, branches, multiply and divide, the register file, loads and stores, the atomic instructions, fences. |
| [CSRs, traps and interrupts](traps.md) | Reading and writing a control and status register, the list of them, exceptions, entering and leaving a trap, interrupts and the interrupt controller, the two privilege levels. |
| [Memory protection, triggers and sleep](protection.md) | The regions of the PMP and how an address is checked, breakpoints and the other triggers, what is there of debug, and the sleep states. |
| [The buses](bus.md) | The AHB5 ports of the two top-level modules, an access cycle by cycle, the arbiter, errors, exclusive accesses, and what to give the pins a design does not use. |
| [Configuration](configuration.md) | Every parameter, and the nine configurations that have names. |
| [The CPU in a design](in-a-design.md) | The memory a CPU is put on, a small design, a bench that runs a program, several CPUs with a restart, and the sixteen on the KV260. |
| [Held to upstream](verification.md) | The four kinds of check, upstream's tests on this CPU, and what was not run. |
| [Size and speed](measurements.md) | LUTs and clock beside upstream's, cycles a program, and how fast the simulator runs a CPU. |

## What a configuration states

A CPU is built from a `Config`, a record with upstream's parameters under upstream's names. Nine have names in `Config.fs`, and every check is run at each of them. [Configuration](configuration.md) has every parameter.

| Name | Value | Instruction set | Beyond it | Where it is from |
| --- | --- | --- | --- | --- |
| `config_vh` | `defaults` | RV32IMAC | The trap CSRs, one interrupt, multiply and divide a bit a cycle. | The defaults of upstream's `hazard3_config.vh`. |
| `default` | `upstreamDefault` | RV32IMAC with Zba, Zbb, Zbc, Zbs, Zbkb, Zbkx, Zcb, Zcmp, Zclsd, Zilsd, Zifencei and the four custom extensions | User mode, four PMP regions, debug with four breakpoints, 32 interrupts with 16 priorities, counters, multiply in one cycle, the branch predictor. | Upstream's test configuration with nearly everything on. |
| `late_mul` | `upstreamLateMul` | As `default` | The fast multiplier's result a stage later, and `mulh` on the sequential circuit. | Upstream's tests. |
| `default_rve` | `upstreamDefaultRve` | As `default` with RV32E | Sixteen registers. | Upstream's tests. |
| `pmpfull` | `upstreamPmpFull` | As `default` | Sixteen PMP regions. | Upstream's tests. |
| `min_debug` | `upstreamMinDebug` | RV32I | User mode, four PMP regions, debug with no breakpoints, the reduced bypass. | Upstream's tests. |
| `min` | `upstreamMin` | RV32I | No CSRs, no traps. | Upstream's tests. |
| `bench_rv32i` | `benchRv32i` | RV32I | No CSRs, no traps, the branch predictor. | The benchmarks of `hdl/Warp11.Forth/reference/riscv`. |
| `bench_rv32im` | `benchRv32im` | RV32IM | The same, with every multiply in one cycle. | The same benchmarks. The CPU of the sixteen on the KV260. |

## What differs from upstream's

The port is of upstream's commit `8af992930f71a69b0e06c38734c1094f41a05ca0`, and each file names the upstream file it is a translation of. Four things are not as upstream has them.

| What | Upstream | Here |
| --- | --- | --- |
| Reset | Asynchronous, active low (`rst_n`). | Synchronous, active low, on the same pin. A register is reset at a clock edge while `rst_n` is low. |
| Clocks | Two: `clk`, which a clock gate may stop while the CPU sleeps, and `clk_always_on` for what must wake it. | One, `clk`. There is no `clk_always_on` pin. `clk_en` is still an output and the sleep states are all there, so a design that never gates the clock sees no difference. |
| The debug module | A debug module and its transports (JTAG and others) in `hdl/debug/`. | Not ported. The core's side of debug is: the halt and resume pins, Debug Mode, its CSRs, the triggers, instruction injection. |
| A value upstream leaves open | A `casez` whose default is a don't-care. | Zero. The two agree wherever upstream says what the value is. |

A register with no reset value holds what it has while reset is asserted. Upstream's goes on taking its input. Nothing at a CPU's pins shows the difference unless its inputs move during reset.

## What runs where

| What | Where it has run |
| --- | --- |
| Every module, at each of the nine configurations that has it | Proven equal to upstream's in yosys, and beside upstream's in Verilator for 200,000 cycles of random inputs (`check.sh`). |
| Upstream's test programs, at `default`, `late_mul`, `min` and `min_debug` | In upstream's Verilator testbench with this CPU in the place of upstream's (`tests.sh`). |
| The RISC-V instruction tests upstream runs (riscv-tests), at `default` | The same testbench. |
| A program on the bench (`Bench.fs`) | In the Warp 11 simulator, in the debugger, and in Verilator from the emitted Verilog. |
| Sixteen CPUs at `bench_rv32im` in one design, each on its own memory, joined by a ring | In the Warp 11 simulator, in Verilator, and on the KV260 at 100 MHz. |
| The one-port CPU | Proven and run beside upstream's. No design here uses it. |

Not run: upstream's programs at `default_rve` (they need RV32E libraries for the compiler), the RISC-V architecture tests, upstream's debug tests over JTAG, and upstream's formal checks. [Held to upstream](verification.md) says why for each.

Not built: the debug module and its transports, a second clock, and an asynchronous reset.

## Licence

Hazard3 is Copyright Luke Wren and is distributed under the Apache License, version 2.0. Each file of `hdl/Warp11.Hazard3` that is a translation of an upstream file carries upstream's copyright notice and licence identifier in its first lines. Upstream's own documentation, which describes every CSR field and every instruction's behaviour, is in its repository under `doc/`.

## Writing these pages

Each page is a markdown file in `docs/hazard3/`, and the site builds them with the rest of the documentation. A sequence diagram, a bit layout or a flow is a fenced block of a few lines of text (`seq`, `bits`, `flow`), drawn on the site by `site/diagrams.js` and readable as text anywhere else; `site/README.md` has the three formats. A change to the source that alters what a page says changes the page in the same piece of work. A measured number says what it was measured on and when.
