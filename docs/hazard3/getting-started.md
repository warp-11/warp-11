# Getting started

From nothing to a program running on the CPU: open a CPU in the debugger and step a program through it, run the same program in the simulator from the command line, write the design as Verilog, and hold the port to upstream. The first three need only the .NET SDK; no board and no RISC-V compiler.

Source: `hdl/Warp11.Hazard3/Bench.fs` (the bench and the program), `hdl/Warp11.Hazard3/Registry.fs` (what the debugger opens), `hdl/Warp11.Hazard3/Main.fs` (the command line).

## What you need

The .NET 10 SDK, and this repository. Commands are run from `hdl/`.

```sh
export PATH="$HOME/.dotnet:$PATH"     # if the SDK is not on the path already
cd hdl
```

## The bench

Everything on this page runs a CPU on the same small design, `Bench.bench` (module `hazard3_bench`): the two-port CPU, a memory of block RAM with a program in it from address zero, and two outputs. A program says it is done by storing a word at address 0x80000000. That word is `answer`, and `finished` is high from then on.

The program is `Bench.sumProgram`, eight instructions written out as numbers so that no compiler is needed. It adds ten, nine, and so on down to one, and stores the sum:

```
00:  li   a0, 0
04:  li   a1, 10
08:  add  a0, a0, a1      <- loop
0c:  addi a1, a1, -1
10:  bnez a1, 08
14:  lui  t0, 0x80000
18:  sw   a0, 0(t0)       the answer, 55
1c:  j    1c
```

## Step it in the debugger

```sh
dotnet run --project Warp11.Hazard3.App
```

![The debugger with the CPU forty cycles in: finished is 1, answer is 0x37, the program counter is 0x1c.](../images/hazard3-start-debugger.png)

*Forty cycles after reset. `finished` is 1 and `answer` is 0x37, which is 55.*

The window opens on the CPU at the configuration `bench_rv32i`, at cycle 0, just out of reset. On the left is every signal of the design, 870 of them. In the middle is the watch list, which opens with five:

| Signal | What it is |
| --- | --- |
| `finished`, `answer` | The bench's two outputs. |
| `cpu_core_d_pc` | The address of the instruction in the execute stage. |
| `cpu_core_fd_cir` | That instruction. |
| `cpu_core_xm_result` | What the instruction now in the memory stage worked out. |

A signal's name starts with the instances it is in: `cpu` is the CPU, `cpu_core` its core, `cpu_core_frontend` the fetch stage. After that it is upstream's name for the signal.

- **Step** runs one clock cycle. Press it three times: at cycle 3 `cpu_core_fd_cir` is 0x00000513, the first instruction, and `cpu_core_d_pc` is 0. From here the program counter moves by four each cycle until the branch.
- **Step N** runs as many cycles as the box beside it says. Four presses of ten reach cycle 40, the picture above.
- **Reset** puts the CPU back to cycle 0.
- Type in **filter signals** to find one: `btb` shows the branch target buffer, `regs` the register file. Clicking a signal adds it to the watch list.
- A breakpoint is an expression over signals. `finished == 1` in the box under the watch list, then **Add**, then **Run**, stops at cycle 40.
- The **memory** tab shows the design's two memories, chosen from its list: the program's memory, and the register file, `cpu_core_regs_mem`, where a0 is word 10 and holds 0x37 at cycle 40. The **verilog** pane on the right is the design as it is emitted.

[The pipeline](pipeline.md#a-program-cycle-by-cycle) follows this program through all forty cycles and says what each of them is.

The window opens other CPUs by name:

```sh
dotnet run --project Warp11.Hazard3.App -- "Hazard3, RV32IM"
dotnet run --project Warp11.Hazard3.App -- "Hazard3, upstream's default configuration"
```

The last is the configuration with nearly everything on, with its reset vector moved to zero, where this bench has its memory.

## Run a program in the simulator

The same bench runs without the window. A program is a file with one 32-bit word a line in hexadecimal, the first line the word at address zero. This is `sumProgram` as such a file:

```sh
printf '%s\n' 00000513 00a00593 00b50533 fff58593 fe059ce3 800002b7 00a2a023 0000006f > sum.hex
dotnet run -c Release --project Warp11.Hazard3 -- run bench_rv32i sum.hex
```

```
40 cycles, answer 55, 0.0 s, 17273 cycles a second
```

The first argument after `run` is a configuration's name ([Configuration](configuration.md#the-nine-with-names)). The count is cycles from reset to the store at 0x80000000. A program that runs for longer than a moment shows the simulator's real speed, some forty to fifty thousand cycles a second at the small configurations ([Size and speed](measurements.md#the-simulator)).

The bench's memory here is 65,536 words from address zero, and the CPU starts at the configuration's reset vector, which is zero for `bench_rv32i` and `bench_rv32im`.

### A program from C

A program compiled for the bench needs three things: its first instruction at address zero, a stack, and its result stored at 0x80000000. `hdl/Warp11.Forth/reference/riscv/` has all three for the benchmark programs: `start.S` (sets the stack pointer, calls the program's function `kernel`, and stores what it returns at 0x80000000), `link.ld` (the memory from zero) and `answer.h` (the same store, for a program that answers from where it is). Its `run.sh` compiles each program with a RISC-V gcc (`-march=rv32i` or `rv32im`), turns the binary into the hexadecimal file above, and runs it; it uses the gcc inside Vivado unless `RISCV_GCC` names another.

## Write the Verilog

```sh
dotnet run -c Release --project Warp11.Hazard3 -- bench bench_rv32i sum.hex bench.v
```

`bench.v` is the whole design in one file: a module for each of the CPU's modules under upstream's names (`hazard3_frontend`, `hazard3_decode`, `hazard3_alu`, and the rest up to `hazard3_cpu_2port`), then `core_memory` with the program as its initial contents, then `hazard3_bench`. It is what Verilator or a synthesis tool reads. Verilator runs it at several million cycles a second, so it is the tool for a long program.

Each module has a clock, `clk`, and a reset, `rst_n`, which is active low and synchronous.

## A CPU in a design of your own

`hdl/Warp11.Hazard3/examples/leds.fsx` is a script with a whole design in it: a CPU, a memory, and one register that a program writes. Build the project once, then run the script:

```sh
dotnet build Warp11.Hazard3
cd Warp11.Hazard3/examples
dotnet fsi leds.fsx           # in the simulator
dotnet fsi leds.fsx leds.v    # as Verilog
```

```
leds = 9
leds = 19
leds = 29
leds = 39
leds = 49
```

[The CPU in a design](in-a-design.md) walks through it.

## Hold it to upstream

Two scripts in `hdl/Warp11.Hazard3/` compare the port with upstream's Verilog. Both fetch upstream from GitHub into the directory they are given.

```sh
cd Warp11.Hazard3
./check.sh /tmp/hazard3-check                # every module proven equal and run beside upstream's
./check.sh /tmp/hazard3-check hazard3_alu    # only the checks with this in their name
./tests.sh /tmp/hazard3-check                # upstream's own test programs on both
```

`check.sh` needs yosys and Verilator, and takes under ten minutes. `tests.sh` needs Verilator, a RISC-V gcc and python3 with PyYAML. [Held to upstream](verification.md) says what each one shows.
