# Configuration

A CPU is built from a `Config`: a record with one field for each of upstream's parameters, under upstream's name. What a configuration leaves out is not built: its registers, its logic and its instructions are absent from the module, the simulator does not compute them, and the Verilog does not contain them.

Source: `hdl/Warp11.Hazard3/Config.fs`.

## Making one

```fsharp
open Warp11.Hazard3

let mine = { benchRv32im with EXTENSION_C = true; EXTENSION_ZBB = true }
let cpu = Cpu2Port.hazard3_cpu_2port mine
```

A flag is a `bool`. A value that upstream gives as a vector with an element for each PMP region or each interrupt is a list, element 0 first. `Config.verilogParameters` gives any configuration as the parameters an instance of upstream's Verilog would be given, which is how the checks build upstream's module at the same configuration.

## The parameters

The default is the value in `Config.defaults`, which is upstream's.

### Where it starts

| Parameter | Default | What it is |
| --- | --- | --- |
| `RESET_VECTOR` | 0 | The address of the first instruction after reset. |
| `MTVEC_INIT` | 0 | What `mtvec` holds at reset: where traps go until a program says otherwise. |
| `MTVEC_WMASK` | 0xfffffffd | Which bits of `mtvec` a program can write. Bit 1 is never writable. Clearing bit 0 fixes whether interrupts are vectored. |

### Instructions

| Parameter | Default | What it adds |
| --- | --- | --- |
| `EXTENSION_E` | off | RV32E: sixteen registers and not thirty-two. |
| `EXTENSION_M` | on | Multiply and divide. |
| `EXTENSION_A` | on | Load-reserved, store-conditional and the atomic memory operations. |
| `EXTENSION_C` | on | 16-bit instructions. |
| `EXTENSION_ZBA`, `ZBB`, `ZBC`, `ZBS` | off | Bit manipulation: shift-and-add; the basic set; carry-less multiply; single bits. |
| `EXTENSION_ZBKB`, `ZBKX` | off | The bit manipulation of the cryptography extensions. |
| `EXTENSION_ZCB` | off | More 16-bit instructions. |
| `EXTENSION_ZCMP` | off | Push, pop and the double moves. |
| `EXTENSION_ZILSD`, `ZCLSD` | off | 64-bit loads and stores of a register pair, and their 16-bit forms. |
| `EXTENSION_ZIFENCEI` | off | `fence.i`. |
| `EXTENSION_XH3BEXTM` | off | Hazard3's own: extract up to eight bits. |
| `EXTENSION_XH3IRQ` | off | Hazard3's own: the interrupt controller ([CSRs, traps and interrupts](traps.md#the-interrupt-controller)). |
| `EXTENSION_XH3PMPM` | off | Hazard3's own: PMP regions for machine mode without locking them. |
| `EXTENSION_XH3POWER` | off | Hazard3's own: the deeper sleep states, block and unblock ([Sleep](protection.md#sleep)). |

### Control and status registers

| Parameter | Default | What it adds |
| --- | --- | --- |
| `CSR_M_MANDATORY` | on | The identification registers and `misa`. |
| `CSR_M_TRAP` | on | Traps. Without it nothing can raise an exception or take an interrupt. |
| `CSR_COUNTER` | off | The cycle and instruction counters. |
| `U_MODE` | off | User mode. Needs `CSR_M_TRAP`. |
| `MVENDORID_VAL`, `MCONFIGPTR_VAL` | 0 | What two of the identification registers read as. |

### Memory protection

| Parameter | Default | What it is |
| --- | --- | --- |
| `PMP_REGIONS` | 0 | How many regions, to 16. Zero is no PMP. Needs `CSR_M_TRAP`. |
| `PMP_GRAIN` | 0 | The smallest region is four bytes shifted left by this. |
| `PMP_MATCH_NAPOT` | on | Regions that are a power of two in size. |
| `PMP_MATCH_TOR` | off | Regions that run from the one before. |
| `PMP_HARDWIRED`, `PMP_HARDWIRED_ADDR`, `PMP_HARDWIRED_CFG` | none | Which regions are fixed, and their address and configuration. An element a region. |

### Debug and interrupts

| Parameter | Default | What it is |
| --- | --- | --- |
| `DEBUG_SUPPORT` | off | Debug Mode, its registers and pins, and the trigger unit. Needs `CSR_M_MANDATORY` and `CSR_M_TRAP`. |
| `BREAKPOINT_TRIGGERS` | 0 | How many breakpoints the trigger unit has. Needs `DEBUG_SUPPORT`. |
| `NUM_IRQS` | 1 | The width of the `irq` input, to 512. |
| `IRQ_PRIORITY_BITS` | 0 | Bits of priority an interrupt, to 4. Needs `EXTENSION_XH3IRQ`. |
| `IRQ_INPUT_BYPASS` | none | Which interrupt inputs are not registered on the way in. An element an interrupt. |

### Size against speed

| Parameter | Default | What it does |
| --- | --- | --- |
| `MULDIV_UNROLL` | 1 | Bits a cycle of the sequential multiply and divide. A power of two. |
| `MUL_FAST` | off | `mul` in one cycle on a multiplier of its own. |
| `MUL_FASTER` | off | That multiplier's result a stage earlier. Needs `MUL_FAST`. |
| `MULH_FAST` | off | The high-half multiplies on it too. Needs `MUL_FAST`. |
| `FAST_BRANCHCMP` | on | A comparator of its own for branches. |
| `BRANCH_PREDICTOR` | off | The one-entry branch target buffer. Upstream asks for `EXTENSION_ZIFENCEI` with it, so that a program that rewrites its own code can clear the prediction. |
| `REDUCED_BYPASS` | off | An instruction waits for the registers it reads to be written, where otherwise it takes them from the instructions ahead. |
| `RESET_REGFILE` | off | The registers cleared at reset, which makes them flip-flops and not a memory. |

What one parameter needs of another is upstream's rule. Two are checked when the module is made, and say so: `MUL_FASTER` and `MULH_FAST` without `MUL_FAST`, and a `MULDIV_UNROLL` that is not a power of two.

## The nine with names

`Config.configurations` is the list every check is run at. The name is what the command line takes (`run bench_rv32im ...`).

| | `config_vh` | `default` | `late_mul` | `default_rve` | `pmpfull` | `min_debug` | `min` | `bench_rv32i` | `bench_rv32im` |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Value in `Config.fs` | `defaults` | `upstreamDefault` | `upstreamLateMul` | `upstreamDefaultRve` | `upstreamPmpFull` | `upstreamMinDebug` | `upstreamMin` | `benchRv32i` | `benchRv32im` |
| Registers | 32 | 32 | 32 | 16 | 32 | 32 | 32 | 32 | 32 |
| M, A, C | all | all | all | all | all | none | none | none | M |
| Bit manipulation and the other Z extensions | none | all | all | all | all | none | none | none | none |
| Hazard3's own extensions | none | all | all | all | all | none | none | none | none |
| Identification, traps | both | both | both | both | both | both | neither | neither | neither |
| Counters | no | yes | yes | yes | yes | no | no | no | no |
| User mode | no | yes | yes | yes | yes | yes | no | no | no |
| PMP regions | 0 | 4 | 4 | 4 | 16 | 4 | 0 | 0 | 0 |
| Debug, breakpoints | no | yes, 4 | yes, 4 | yes, 4 | yes, 4 | yes, 0 | no | no | no |
| Interrupt inputs, priority bits | 1, 0 | 32, 4 | 32, 4 | 32, 4 | 32, 4 | 32, 0 | 32, 0 | 1, 0 | 1, 0 |
| `MULDIV_UNROLL` | 1 | 2 | 1 | 2 | 2 | 1 | 1 | 1 | 1 |
| Fast multiplier | no | `mul` and `mulh`, in X | `mul`, in M | as `default` | as `default` | no | no | no | `mul` and `mulh`, in M |
| Branch comparator, predictor | yes, no | yes, yes | yes, yes | yes, yes | yes, yes | no, no | no, no | yes, yes | yes, yes |
| Reduced bypass | no | no | no | no | no | yes | yes | no | no |
| Registers cleared at reset | no | yes | yes | yes | yes | yes | yes | no | no |
| Reset vector | 0 | 0x80000040 | 0x80000040 | 0x80000040 | 0x80000040 | 0x80000040 | 0x80000040 | 0 | 0 |

`default`, `late_mul`, `default_rve`, `pmpfull`, `min_debug` and `min` are the configurations of upstream's test bench (its `config_*.vh` files), and `check.sh` compares each with upstream's file parameter by parameter before anything else. Their reset vector is where upstream's test bench has its memory. To run one of them on the bench of this repository, move it: `{ upstreamDefault with RESET_VECTOR = 0UL }`.

`bench_rv32i` and `bench_rv32im` are small CPUs for an FPGA: no CSRs, the registers in LUT memory, the multiplier in DSP blocks.
