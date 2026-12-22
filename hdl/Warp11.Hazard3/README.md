# Warp11.Hazard3

[Hazard3](https://github.com/Wren6991/Hazard3), Luke Wren's RISC-V core
(Apache-2.0), translated into the DSL a module at a time. Each file here is a
translation of the upstream file its first lines name, at the commit they
name, and keeps upstream's names for modules, ports and signals.

The port is in progress. What is ported so far: the arithmetic (the one-hot
and priority encoders, the barrel shifter, the branch comparator, the ALU,
the fast multiplier, the sequential multiplier and divider), the register
file, the instruction decompressor and the decoder.

```sh
./check.sh <build directory>             # fetch upstream, prove every ported module equal to it
./check.sh <build directory> hazard3_alu # only the checks with this in their name
```

`check.sh` needs yosys and Verilator. Every module's ports are held to
upstream's. A module with no state is proven equal to upstream's for every
input. One with state is proven by induction (two copies whose registers are
equal stay equal, with reset released) and is run beside upstream's on the
same random inputs, reset now and then, every output compared on every
cycle. All at each configuration in `Config.fs` that has the module.
