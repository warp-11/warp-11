# Size and speed

How big the CPU is on an FPGA and how fast its clock can go, beside upstream's Verilog built the same way; how many cycles programs take; and how fast the simulator runs it.

Every area and clock figure here is from Vivado 2025.2 for the KV260's part (a Zynq UltraScale+), placed and routed, measured on 2026-12-22 unless a row says otherwise. A module "alone" is placed and routed out of context, with nothing around it, which gives a clock some 15% better than the same logic reaches inside a full design.

## One CPU

The two-port CPU alone, at the two small configurations, asked for a 3.0 ns clock (`hdl/Warp11.Forth/reference/riscv/area.tcl`).

| | LUTs | Flip-flops | DSPs | Clock reached |
| --- | ---: | ---: | ---: | ---: |
| `bench_rv32im`, upstream's Verilog | 1,517 | 576 | 8 | 144.8 MHz |
| `bench_rv32im`, the port | 1,520 | 576 | 8 | 141.5 MHz |
| `bench_rv32i`, upstream's Verilog | 1,151 | 419 | 0 | 246.4 MHz |
| `bench_rv32i`, the port | 1,083 | 419 | 0 | 202.1 MHz |

At `bench_rv32im` the two are the same. The path that sets the clock is the multiplier's DSP blocks into the register file, in both.

At `bench_rv32i` the clock is the same too, though one row alone would not say so. A 3.0 ns clock is more than either can reach, and what the placer reaches against a target it cannot meet moves by a fifth with the target:

| `bench_rv32i`, clock asked for | Upstream's Verilog | The port |
| --- | ---: | ---: |
| 3.0 ns | 246.4 MHz | 202.1 MHz |
| 4.0 ns | 210.5 MHz | 254.9 MHz |
| 4.5 ns | 213.9 MHz | 225.6 MHz |

Each reaches about 250 MHz at one target and 205 to 225 at the others. The slowest path is the same in both: the register file's read, the bypass, the branch comparison, the jump, the next instruction's register numbers, and the bypass selects. The port is 6% under upstream's LUTs at every target.

## Module by module

Each alone. `default` is the configuration with nearly everything on.

| Module | Configuration | Upstream's LUTs | The port's LUTs | Flip-flops, upstream's and the port's | Upstream's clock | The port's clock |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| `hazard3_decode` | `bench_rv32im` | 198 | 201 | | 482 MHz | 495 MHz |
| `hazard3_decode` | `default` | 417 | 426 | | | |
| `hazard3_instr_decompress` | `default` | 291 | 293 | | 490 MHz | 448 MHz |
| `hazard3_frontend` | `bench_rv32im` | 114 | 112 | 141 and 140 | 416 MHz | 360 MHz |
| `hazard3_frontend` | `default` | 649 | 663 | 325 and 324 | 376 MHz | 370 MHz |
| `hazard3_mul_fast` | `bench_rv32im` | 109 | 110 | 47 and 47, with 8 DSPs each | 157 MHz | 161 MHz |
| `hazard3_csr` | `bench_rv32im` | 50 | 50 | 0 and 0 | | |
| `hazard3_csr` | `default` | 2,998 | 2,952 | 507 and 507 | 144 MHz | 154 MHz |
| `hazard3_irq_ctrl`, 32 interrupts | `default` | 2,176 | 2,205 | 248 and 248 | 161 MHz | 165 MHz |
| `hazard3_pmp`, 4 regions | `default` | 497 | 440 | 148 and 148 | 348 MHz | 354 MHz |
| `hazard3_triggers`, 4 breakpoints | `default` | 182 | 179 | 168 and 168 | 484 MHz | 458 MHz |
| `hazard3_power_ctrl` | `default` | 10 | 10 | 6 and 6 | 834 MHz | 800 MHz |

The CSRs at `default` are twice the size of the whole of a small CPU, and most of that is the interrupt controller with its 32 inputs and 16 priorities.

The decoder is where how the source is written showed most. It is a table and not a chain of conditions ([Decode and execute](execute.md#the-decoder-is-a-table)), because the same function written as a chain of conditions came to 298 LUTs at `bench_rv32im` where the table comes to 201.

## Sixteen in a design

The sixteen-CPU design of [The CPU in a design](in-a-design.md#sixteen-on-a-board), a full build for the KV260 at 100 MHz, beside the same design with upstream's Verilog for the CPUs (built 2026-12-20):

| CPUs | LUTs | Flip-flops | Block RAM tiles | DSPs | Clock reached |
| --- | ---: | ---: | ---: | ---: | ---: |
| Upstream's Verilog | 27,948 | 13,758 | 64 | 128 | 113.6 MHz |
| The port | 27,160 | 13,760 | 64 | 128 | 118.4 MHz |

On the board the two take the same number of clock cycles: 449,244,673 for 100,000 rounds of the game.

## Cycles

A CPU of the port takes exactly as many cycles as upstream's for every program run on both ([Held to upstream](verification.md#upstreams-tests-on-this-cpu)). On the bench of block RAM, from reset to the answer:

| Program | `bench_rv32i` | `bench_rv32im` |
| --- | ---: | ---: |
| Recursive Fibonacci of 34 | 176,646,724 | 176,646,724 |
| The same, every call made | 313,733,808 | 313,733,808 |
| Sieve, ten times | 1,408,968 | 1,408,968 |
| Mandelbrot, 32 by 24, in fixed point | 16,436,041 | 462,066 |

Only the Mandelbrot multiplies, and with a multiply in one cycle it is 36 times quicker. [The pipeline](pipeline.md#cycles-an-instruction) has the cycles each kind of instruction takes.

## The simulator

How fast the Warp 11 simulator runs the bench, in clock cycles a second: a Release build on one core of a desktop machine, over the first 60,000 cycles of the Mandelbrot program.

| Configuration | Signals after flattening | Cycles a second |
| --- | ---: | ---: |
| `min` | 894 | 52,789 |
| `bench_rv32i` | 872 | 49,153 |
| `bench_rv32im` | 939 | 44,988 |
| `default`, reset vector at zero | 1,653 | 5,008 |
| `default` without the interrupt controller | 1,550 | 7,421 |

A Debug build runs at about 0.6 of these. The sixteen-CPU design runs at about 1,200 cycles a second.

Verilator runs the same bench from the emitted Verilog at 6.8 million cycles a second: the 177 million cycles of the Fibonacci program in 26 seconds. So the simulator and the debugger are for watching a CPU work and for programs of up to a few million cycles, and Verilator or a board is for a long run. All three run the same design.
