# The CPU in a design

A CPU is a module like any other in Warp 11: a function is called to make it, an instance is placed, and its ports are fields to connect. This page puts one on a memory, adds a register a program can write, runs a program on it, and then goes on to several CPUs that a design starts and starts again, and the sixteen that run on the KV260.

Source: `hdl/Warp11.Hazard3/examples/leds.fsx` (the small design), `Bench.fs` (the memory, the bench), `Cluster.fs` and `Restart.fs` (several CPUs), `hdl/Warp11.Forth/reference/riscv/board_ported.fsx` (the board's design).

## Making and placing one

```fsharp
open Warp11
open Warp11.Hazard3

let cpu = (Cpu2Port.hazard3_cpu_2port benchRv32i).NewNamed "cpu"
```

`Cpu2Port.hazard3_cpu_2port` takes a `Config` and gives the module. `NewNamed` places an instance under that name, inside the body of the module being defined, and gives back its ports as a record: `cpu.i_haddr`, `cpu.d_hwdata`, and the rest ([The buses](bus.md#what-each-signal-carries)). The name is what the instance's signals start with in the simulator and in the Verilog.

`benchRv32i` is one of the nine configurations with names. Any other is a record made from one: `{ benchRv32im with EXTENSION_C = true }` ([Configuration](configuration.md)).

The CPU's clock and reset are the design's. Each of its modules has the pins `clk` and `rst_n`; a design that has a reset that is active high has it inverted for them where the Verilog is written.

## The memory

`Bench.coreMemory name words image` is a memory for one CPU: `words` words of block RAM, starting as `image` (the program, a word an element from address zero) with zero after it. It has a port for each of the CPU's buses.

| Port | Bits | Direction | What it is |
| --- | ---: | --- | --- |
| `fetch_index` | as many as index `words` | in | Which word the instruction bus asks for. |
| `fetch_word` | 32 | out | That word, the cycle after. |
| `fetch_take` | 1 | in | A fetch is asked for. Not used: the port reads on every clock. |
| `data_take` | 1 | in | A load or store is asked for at this memory. |
| `data_write` | 1 | in | It is a store. |
| `data_index` | as `fetch_index` | in | Which word. |
| `data_lanes` | 4 | in | Which of the word's four bytes a store writes. |
| `data_written` | 32 | in | A store's data, the cycle after its address. |
| `data_word` | 32 | out | A load's word, the cycle after its address. |

Block RAM takes an address at a clock edge and gives the word after it, which is the bus's two phases exactly, so a fetch or a load needs nothing more. A store does: its data comes a cycle after its address, and by then the same port may be wanted for the address of a load. The memory handles that with two small sets of registers.

| Register | What it holds |
| --- | --- |
| `arriving`, `arriving_index`, `arriving_lanes` | A store's address was taken last cycle, and its data is on the bus now. |
| `kept`, `kept_index`, `kept_lanes`, `kept_data` | A store whose data came while the port was reading. It is written the next cycle the port is not reading. |
| `over_lanes`, `over_data` | For a load of the word a store is still on its way to: which bytes to take from the store's data in place of the memory's. |

A store whose data arrives while no load is asking goes straight into the memory. One whose data arrives under a load is kept, and goes in as soon as the port is free, which is always before a second could need keeping. A load of the very word that is kept or arriving gets its bytes from there. To the CPU the memory behaves as one that writes at once.

`Bench.lanesOf size within` works out `data_lanes` from the bus's `hsize` and the low two bits of the address.

A memory with a different image is a different module, and has to be given a different `name`.

## Addresses, storage and the linker

Three separate things decide how a program sees memory, and only one of them is in the CPU.

**The CPU knows nothing of what is where.** It puts a 32-bit address on a bus and takes back a word. It has one address built in, `RESET_VECTOR`, where it fetches its first instruction, and `MTVEC_INIT`, where a trap first goes.

**The design decides what answers at an address.** That is ordinary logic in the module around the CPU, and it has two parts. Some high bits of the address say which thing is meant, and some low bits say which word of it:

| Address bits | Used for | In `leds.fsx`, with 1,024 words |
| --- | --- | --- |
| The top few | Choosing between the memory and anything else. | Bit 30 set is the register; clear is the memory. |
| From bit 2 up, as many as index the memory | The word within the memory. | Bits 11 to 2. |
| Bits 1 and 0, with the size | Which bytes of the word. | `Bench.lanesOf` |

Bits between the two are not looked at, so the memory repeats: with 1,024 words at zero, address 0x1000 is word 0 again. Nothing reports an access to an address where there is nothing. A design that wants such an access to trap raises `hresp` for it.

**What the memory is made of is a declaration, and no address is part of it.** The DSL has a function for each kind of storage, and a design may put any of them behind any address:

| Declared with | Storage | A read | Starts as | Suits |
| --- | --- | --- | --- | --- |
| `blockMem`, `preloadedBlockMem` | Block RAM, 36 kilobits a tile | The word arrives the cycle after its address. | Zero, or an image that is part of the bitstream. | A program and its data. `coreMemory` is this: 4,096 words are four tiles. |
| `ultraMem` | UltraRAM, 288 kilobits a block | The cycle after, as block RAM. | Zero. It cannot be given an image. | A large memory for data. A program could only be put there by another program. |
| `distributedMem` | LUTs | In the same cycle. | Zero, or an image. | Something small. The CPU's own register file is this, and is not on the bus at all. |

Block RAM and UltraRAM both answer a cycle after the address, which is the bus's two phases, so either goes behind `coreMemory`'s kind of port unchanged. The KV260's part has 144 block RAM tiles (5.2 megabits) and 64 UltraRAM blocks (18.4 megabits).

### The program's side

The linker does not find out what memory there is. It is told, in a linker script written by hand, and the script has to say what the design's logic does. `hdl/Warp11.Forth/reference/riscv/link.ld` is the one the programs here are linked with:

```
MEMORY { ram (rwx) : ORIGIN = 0, LENGTH = 256K }
ENTRY(_start)
SECTIONS {
    .text   : { *(.text.start) *(.text*) } > ram
    .rodata : { *(.rodata*) *(.srodata*) } > ram
    .data   : { *(.data*) *(.sdata*) } > ram
    .bss    : { *(.bss*) *(.sbss*) *(COMMON) } > ram
    stack_top = DEFINED(ram_top) ? ram_top : ORIGIN(ram) + LENGTH(ram);
}
```

| In the program | Has to agree with | In the design |
| --- | --- | --- |
| `ORIGIN` of the memory, and `.text.start` placed first in it | Where the first instruction is fetched from, and where the memory answers. | `RESET_VECTOR`, and the address decode. |
| `LENGTH`, or `ram_top` given on the command line, which is where the stack starts | How much memory there is. | `words` times four. |
| The address of each register, written as a number in the C source (`*(volatile uint32_t *)0x80000000u`) | Where the design answers for it. | The address decode. |

Nothing checks any of the three. A program linked for more memory than the design has runs until its stack or its data reaches an address that repeats onto something else. The script that builds the sixteen programs for the board gives the linker each core's real size and refuses a program that would not leave room for a stack.

The compiled program becomes the memory's contents before the design is built: the linker's output is turned into a list of words, `Bench.readImage` reads it, and `preloadedBlockMem` makes it the block RAM's initial contents, which the bitstream carries. There is no loader and no boot ROM. The CPU comes out of reset and the program is there.

That is also why `start.S` is five lines: set the stack pointer, call the program, store what it returns. Initialised data is already in place at the address it is used at, since it was linked there and the whole image is in the memory. Variables that start as zero are in memory the image leaves zero, so nothing clears them.

A second memory is a second line in each place: another declaration and another range in the design's decode, another entry under `MEMORY` in the script, and the sections that are to live there sent to it. A program's variables and stack could be given an UltraRAM that way, with the program itself left in block RAM.

## A small design

`examples/leds.fsx` is a CPU, a memory, and one eight-bit register at address 0x40000000. The program counts and stores each count there:

```fsharp
let program: uint64[] =
    [| 0x00000513UL // li   a0, 0
       0x400002b7UL // lui  t0, 0x40000
       0x00150513UL // 1: addi a0, a0, 1
       0x00a2a023UL // sw   a0, 0(t0)
       0xff9ff06fUL |] // j 1b
```

The module has one output, and its body places the two instances:

```fsharp
let countingLeds =
    defClocked
        "counting_leds"
        (fun p -> { leds = p.outPort "leds" 8 })
        (fun (io: LedsIo) ->
            let cpu = (Cpu2Port.hazard3_cpu_2port config).NewNamed "cpu"
            let memory = (Bench.coreMemory "leds_memory" words program).NewNamed "memory"
```

Instructions come from the memory's first port. `htrans` bit 1 is "an access is asked for", and the word's index is the address without its low two bits:

```fsharp
            slice 1 1 cpu.i_htrans ==> memory.fetch_take
            slice (indexBits + 1) 2 fetch_address ==> memory.fetch_index
            memory.fetch_word ==> cpu.i_hrdata
```

Loads and stores go to its second port, except those at the register. Deciding where an access goes is a comparison of address bits; here one bit is enough:

```fsharp
            let at_leds = named "at_leds" (slice 30 30 data_address)

            data_transfer &&& bnot at_leds ==> memory.data_take
            data_write ==> memory.data_write
            slice (indexBits + 1) 2 data_address ==> memory.data_index
            Bench.lanesOf cpu.d_hsize (slice 1 0 data_address) ==> memory.data_lanes
            data_written ==> memory.data_written
            memory.data_word ==> cpu.d_hrdata
```

The register is the store's two phases written out. In the address phase the design notes that a store to the register is under way; in the next cycle the data is on the bus:

```fsharp
            let writing_leds = regBit "writing_leds"
            let leds = reg "leds_r" 8
            data_transfer &&& data_write &&& at_leds ==> writing_leds
            If writing_leds (fun () -> slice 7 0 data_written ==> leds)
            leds ==> io.leds

            Bench.alone config cpu)
```

`Bench.alone` gives every pin this design has no use for its idle value ([The buses](bus.md#the-other-pins-and-what-to-give-them)). The memory never makes the CPU wait, so `hready` is tied high there too.

Run in the simulator, the register goes up by one every four cycles: `addi` and `sw` are a cycle each and the jump is two.

```sh
dotnet build ..            # once: the script loads the built library
dotnet fsi leds.fsx
```

```
leds = 9
leds = 19
leds = 29
leds = 39
leds = 49
```

The same value is the simulator's, the debugger's and the Verilog's: `Sim(countingLeds.def)` runs it, and `Verilog.emitDesign countingLeds.def` is the text `dotnet fsi leds.fsx leds.v` writes.

A register the program reads works the same way from the other side: note in the address phase that a load from it is under way, and in the next cycle give `cpu.d_hrdata` the register and not the memory's word. `Cluster.node`, below, does this for two addresses.

## The bench

`Bench.bench config words image` (module `hazard3_bench`) is the same shape with the register replaced by an answer: a store at 0x80000000 sets `answer` and raises `finished`. It is what [Getting started](getting-started.md) runs, what the debugger opens, and what the benchmark programs are measured on.

`Bench.run config words image limit` runs it in the simulator until `finished` and gives the cycles and the answer. `Bench.readImage path` reads a program from a file of one hexadecimal word a line.

## Several, and a restart

`Cluster.node config name words image` is one CPU on its memory with three more places in its address space:

| Address | What is there |
| --- | --- |
| 0x00000000 | The memory. |
| 0x20000000 | `setting`: a word the design gives every node, read-only. |
| 0x40000000 | The node's port on a network: four words chosen by address bits 3 and 2 (`select`), read with `read` and `from_port`, written with `write` and `written`. |
| 0x80000000 | The answer: a store here sets `result` and raises `finished`. |

`Cluster.cluster config words images` (module `Hazard3Cluster`) is one node for each image in the list, their network ports side by side as wide signals with node 0 in the low bits, and one input, `run`.

### A reset the design drives

While `run` is low every node is held as it is at reset, and when `run` rises they all start from the reset vector together. Lowering and raising it again starts the programs again without loading the design again.

A Warp 11 module's reset is its clock's, and an instance has its parent's; a design does not drive it. So the cluster does not reset its nodes. It rewrites them. `Restart.restartable` takes a module and gives another, which has one more input, `restart`:

```fsharp
let one, restart =
    restartable (node config name words image) |> instanceNamed instance

bnot io.run ==> restart
```

The rewrite is of the module as data. The input is added to the module and to every module under it, and while it is high:

| What | Does |
| --- | --- |
| A register with a reset value | Takes that value. |
| A register with none | Keeps what it has. |
| A memory | Is not written. |

That is what each does under the real reset. The rewritten modules have `_restartable` after their names (`hazard3_core_restartable`), since they are other modules than the ones they were made from. The rewritten CPU is proven equal to the CPU under its own reset ([Held to upstream](verification.md#the-restart)).

A memory keeps its contents through a restart, as it does through a reset. A program that is to be started again sets up its own data when it starts and does not rely on the image.

## Sixteen on a board

`hdl/Warp11.Forth/reference/riscv/board_ported.fsx` is a design for the KV260 with a `Cluster.cluster` of sixteen CPUs at `bench_rv32im`, each with 4,096 words of memory and its own program, their ports joined by the library's message ring, and a register map the host reaches over AXI-Lite: the number of rounds, a start bit, `finished`, the answer, and a count of clock cycles. The programs play the Minority Game, a core's share of 501 traders each. `board_ported.sh` builds it and checks it in Verilator through the same registers.

Placed and routed for the KV260's part by Vivado 2025.2 at 100 MHz, 2026-12-22:

| LUTs | Flip-flops | Block RAM tiles | DSPs | Clock reached |
| ---: | ---: | ---: | ---: | ---: |
| 27,160 | 13,760 | 64 | 128 | 118.4 MHz |

Each memory is four block RAM tiles and each multiplier eight DSPs. Run on the board the same day, started three times in a row without loading again:

| Rounds | Clock cycles | Cycles a round | Answer |
| ---: | ---: | ---: | --- |
| 20 | 95,871 | 4,793 | As the model in F# gives. |
| 1,000 | 4,486,457 | 4,486 | The same. |
| 100,000 | 449,244,673 | 4,492 | The same. |

The counts are the same to the cycle in Verilator from the emitted Verilog, and for 20 rounds in the Warp 11 simulator (`dotnet fsi board_ported.fsx 16 <images> sim 20`). The hundred thousand rounds are four and a half seconds on the board.

## What is not there

- **CPUs of two configurations in one design, as Verilog.** The simulator runs such a design. The emitter refuses it, because both CPUs' modules have upstream's names (`hazard3_core`, `hazard3_decode`) and two different modules may not share one. Any number of CPUs at one configuration are one module, instanced.
- **A bus between the CPU and what it reaches.** There is no AHB decoder or multiplexer in the library. A design decodes addresses itself, as above.
- **A design with the one-port CPU.** It is checked against upstream's ([Held to upstream](verification.md)), and nothing here places it.
- **Interrupts and the debug pins in a design.** They are checked the same way and tied off in every design here.
