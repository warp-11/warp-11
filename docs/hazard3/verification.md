# Held to upstream

The port is meant to be upstream's Hazard3 in another language, so it is checked against upstream's Verilog and not against a description of what a RISC-V processor should do. Two scripts do it. `check.sh` takes each module by itself and shows it is the same circuit as upstream's. `tests.sh` takes the whole CPU and runs upstream's own test programs on it and on upstream's, side by side.

Source: `hdl/Warp11.Hazard3/check.sh`, `tests.sh` and `Checks.fs`. Both scripts fetch upstream at the commit the port is of into the directory they are given. The figures on this page are from runs of 2026-12-22.

## Four kinds of check

`check.sh <directory>` makes a directory for each check, runs them all, and prints a table. A second argument runs only the checks with that text in their name. There are 436, all passing, in under ten minutes.

| Kind | How many | Tool | What it shows |
| --- | ---: | --- | --- |
| Ports | 171 | Verilator | The port's module has upstream's ports: the same names, widths and directions. |
| Proof | 74 | yosys | For a module with no state: the two give the same outputs for every input. |
| Induction | 94 | yosys | For a module with state: if the two have the same values in their registers, then after one clock, with any inputs, they still have, and their outputs are the same. |
| Lock-step | 97 | Verilator | Both in one simulation on the same inputs for 200,000 cycles, random but shaped to look like what the module is given, with a reset now and then. Every output is compared every cycle. |

Every check is made at each of the nine configurations that has the module, and the modules with parameters of their own (the encoders, the interrupt controller, the PMP) at more settings besides. Before any of it, the six configurations that are upstream's test configurations are compared with upstream's own files, parameter by parameter.

### What a proof compares

Both modules are flattened and every signal that has the same name in both is compared, not only the outputs. That is one reason the port keeps upstream's names: the ALU's proof with every extension on is 792 small proofs, one a bit of a named signal, and not 33 large ones. A register is paired with upstream's register of the same name, which is what the induction starts from.

An induction says the two circuits step alike from any state they share. It does not say they start alike; the lock-step, which starts both from reset, does.

### The core and the top-level modules

The core is proven with every module inside it closed: on each side an instance is one cell, the proof shows the two cells are given the same inputs, and their outputs are taken to be the same. Each of those modules has its own proof at the same configuration, so nothing is assumed that is not shown elsewhere. What the core's proof then covers is the core's own logic, in a minute or two a configuration. The two top-level modules are proven the same way around the core.

The core in one piece, nothing closed but the fast multiplier, was also proven equal at eight of the nine configurations, in three to eighteen minutes each. At `pmpfull`, with sixteen PMP regions, that proof did not finish in half an hour; it is not part of `check.sh`.

The fast multiplier is the one module with no proof. Two multipliers written differently are not something a SAT solver finds equal in reasonable time. It is held by its lock-step.

### The checks do refuse

A proof that always passes proves nothing, so mistakes were put into the port on purpose, one at a time, and each run again:

| Mistake | Caught by |
| --- | --- |
| The ALU's `maxu` gives the smaller operand. | The proof, at the four configurations with Zbb. The five without it still pass. |
| The divider's remainder is left without its last correction. | The lock-step, at cycle 548, at all six configurations with the module. |
| The core's write enable for the register file is wrong. | The core's induction and its lock-step. |
| The one-port arbiter grants the wrong requester. | Its induction and its lock-step. |

## Upstream's tests, on this CPU

Upstream tests Hazard3 by running programs on it in a Verilator test bench: its memory, its console, and its debug module around the two-port CPU. `tests.sh` builds that test bench twice at each configuration upstream tests at, once as it is and once with this port's CPU in the place of upstream's and nothing else changed. Upstream's own runner then runs each program on both and judges each as upstream does: by its exit code, and by its output where the program states what to expect.

A program's log has what it printed and how many cycles it ran. So when the two logs of a program are the same file, the port gave the same output in the same number of cycles.

| Configuration | Programs | Pass on upstream's | Pass on the port | Same log, cycle for cycle | Cycles in all |
| --- | ---: | ---: | ---: | ---: | ---: |
| `default` | 75 | 75 | 75 | 75 | 2,913,811 |
| `late_mul` | 74 | 74 | 74 | 74 | 2,976,809 |
| `min` | 1 | 1 | 1 | 1 | 1,220 |
| `min_debug` | 15 | 15 | 15 | 15 | 281,413 |
| The RISC-V instruction tests (riscv-tests: rv32ui, uc, um, ua, mi), at `default` | 77 | 77 | 77 | 77 | 33,455 |

Then the benchmark programs of `hdl/Warp11.Forth/reference/riscv`, on a bench of block RAM, with upstream's CPU and with the port's:

| Configuration | Program | Cycles on upstream's | Cycles on the port | Answer on both |
| --- | --- | ---: | ---: | ---: |
| `bench_rv32i` | Recursive Fibonacci of 34 | 176,646,724 | 176,646,724 | 5,702,887 |
| `bench_rv32i` | The same, every call made | 313,733,808 | 313,733,808 | 5,702,887 |
| `bench_rv32i` | Sieve, ten times | 1,408,968 | 1,408,968 | 1,899 |
| `bench_rv32i` | Mandelbrot, 32 by 24 | 16,436,041 | 16,436,041 | 8,823 |
| `bench_rv32im` | Recursive Fibonacci of 34 | 176,646,724 | 176,646,724 | 5,702,887 |
| `bench_rv32im` | The same, every call made | 313,733,808 | 313,733,808 | 5,702,887 |
| `bench_rv32im` | Sieve, ten times | 1,408,968 | 1,408,968 | 1,899 |
| `bench_rv32im` | Mandelbrot, 32 by 24 | 462,066 | 462,066 | 8,823 |

Last, two of those programs are run on the same bench written in the DSL, in the Warp 11 simulator: the sieve at `bench_rv32i` and the Mandelbrot at `bench_rv32im`, each with the count above.

With a mistake put in on purpose (the ALU's signed and unsigned comparisons exchanged where the operands' signs differ), 33 of upstream's programs fail on the port and the Mandelbrot's answer changes.

### What the programs do not show

One mistake the programs do not see: with the two-port module never marking an access exclusive, every program still passes. No program of upstream's turns on the test bench's monitor for exclusive accesses, and without it the test bench answers every access as though it were exclusive. That signal is an output of the module, and it is the module's proof and lock-step that hold it.

The two scripts cover different things. Random inputs at a module's pins are not a program: some outputs of the core never move in its lock-step. And a program is not every input: a decoder's proof covers encodings no test program contains.

## The restart

`Restart.restartable` rewrites a CPU so that an input puts it back to its reset state ([The CPU in a design](in-a-design.md#a-reset-the-design-drives)). `check.sh` proves the rewrite, by induction: the rewritten two-port CPU with its own reset released, against the CPU as it was with its reset asserted wherever the other's `restart` is high, every register and wire paired by name. It is equal at `bench_rv32i` and `bench_rv32im`, the two configurations a design here restarts, in one to two minutes each. The same proof at `default`, 17,607 points, was run once and took nine minutes.

## Not run

| What | Why |
| --- | --- |
| Upstream's 58 programs at `default_rve` | The compiler used (the RISC-V gcc inside Vivado) has no libraries for RV32E. The configuration is held by its proofs and lock-steps. |
| The RISC-V architecture tests, which upstream runs at `pmpfull` | They need the `riscof` framework. |
| Upstream's debugger tests | They drive the debug module over JTAG with openocd and gdb. |
| CoreMark, Dhrystone, Embench | Not built. |
| Upstream's formal checks | They need the RISC-V formal interface, which the port has not got. |

## What the scripts need

| Script | Needs |
| --- | --- |
| `check.sh` | yosys, Verilator, git, python3, the .NET SDK. |
| `tests.sh` | Verilator, git, make, a C++ compiler, python3 with PyYAML, the .NET SDK, and a RISC-V gcc: the one inside Vivado, or the one `RISCV_PREFIX` names. |

The gcc inside Vivado has no libraries built for the exact architecture strings upstream's build names. `tests.sh` writes a wrapper that compiles with upstream's string and links with the libraries of the nearest one the compiler has.
