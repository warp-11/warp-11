# Warp11.Hazard3

[Hazard3](https://github.com/Wren6991/Hazard3), Luke Wren's RISC-V core
(Apache-2.0), translated into the DSL a module at a time. Each file here is a
translation of the upstream file its first lines name, at the commit they
name, and keeps upstream's names for modules, ports and signals.

Every module of upstream's `hazard3.f` is ported: the arithmetic (the
one-hot and priority encoders, the barrel shifter, the branch comparator,
the ALU, the fast multiplier, the sequential multiplier and divider), the
register file, the instruction decompressor, the decoder, the frontend, the
PMP, the triggers, the interrupt and power controllers, the CSRs, the core,
and the two bus wrappers (`Cpu2Port.hazard3_cpu_2port`,
`Cpu1Port.hazard3_cpu_1port`). A CPU is a function of a `Config`, upstream's
parameters as a record (`Config.fs`). The debug module and its transports
are not ported.

Two things differ from upstream by decision: reset is synchronous, and there
is one clock (upstream's `clk_always_on` is not a port).

```sh
./check.sh <build directory>             # fetch upstream, prove every ported module equal to it
./check.sh <build directory> hazard3_alu # only the checks with this in their name
./tests.sh <build directory>             # upstream's own test programs, on upstream's CPU and on the port
```

`check.sh` needs yosys and Verilator. Every module's ports are held to
upstream's. A module with no state is proven equal to upstream's for every
input. One with state is proven by induction (two copies whose registers are
equal stay equal, with reset released) and is run beside upstream's on the
same random inputs, reset now and then, every output compared on every
cycle. All at each configuration in `Config.fs` that has the module. The
core and the wrappers are proven with the modules inside them closed: each
of those has its own proof at the same configuration.

`tests.sh` needs Verilator, a RISC-V gcc (the one inside Vivado unless
`RISCV_PREFIX` names another) and python3 with PyYAML. It builds upstream's
Verilator testbench twice at each configuration upstream tests at, once with
the port's CPU in the place of upstream's, and has upstream's runner run
upstream's programs on both; then the instruction tests upstream runs
(riscv-tests), and the benchmark programs of
`../Warp11.Forth/reference/riscv`. A program passes on the port where it
passes on upstream's, with the same output in the same number of cycles.

```sh
dotnet run --project ../Warp11.Hazard3.App                 # a CPU with a small program, in the step-through debugger
dotnet run -c Release -- run bench_rv32im <image.hex>      # a program in the Sim: cycles to its answer, the answer
```

`Bench.fs` is a CPU on a block-RAM memory with a program in it (the bench
`../Warp11.Forth/reference/riscv` measures on, in the DSL). The Sim runs it
at some forty to fifty thousand cycles a second at the small
configurations; Verilator, from the emitted Verilog, is the tool for a long
program.

`Cluster.fs` is several of them for a network of ports beside them, each
held at its reset state until the design says go (`Restart.fs`: a module
given a `restart` input, proven equal to the module under its own reset).
`../Warp11.Forth/reference/riscv/board_ported.sh` builds the sixteen-core
Minority Game with it for the KV260, the whole design from the DSL.

`docs/hazard3/` is the documentation, a page a part of the CPU: how it works,
how to use it in a design, how it is held to upstream, and what it measures.
A change here that alters what a page says changes the page in the same
piece of work.

`examples/leds.fsx` is the smallest design with the CPU in it, a script to run.

`notes/HAZARD3_PORT.md` is the plan and the record: what was measured, and
the calls made on the way.
