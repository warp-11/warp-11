# The buses

The CPU reaches memory and everything else through AHB5, a bus with an address phase and a data phase. The core itself speaks something simpler, a request and two answers for each of its two streams of accesses, and each of the two top-level modules turns that into AHB5: one with a bus for each stream, one with both on a single bus.

Source: `hdl/Warp11.Hazard3/Cpu2Port.fs` (`hazard3_cpu_2port`), `Cpu1Port.fs` (`hazard3_cpu_1port`), and the port records of `Core.fs`.

## Which module

| | `hazard3_cpu_2port` | `hazard3_cpu_1port` |
| --- | --- | --- |
| Buses | `i_` for instruction fetch, `d_` for loads, stores and atomic accesses. | One, for everything. |
| Suits | A memory with two ports, or a system that can take two bus managers. Block RAM has two ports, so this is the natural one on an FPGA. | A system with one bus. |
| Speed | A fetch and a load or store in the same cycle. | One access a cycle. A load or store goes first and the fetch waits, which costs nothing as long as the prefetch queue has instructions. |

The designs in this repository use the two-port module. For the one-port module upstream recommends the C extension, since shorter instructions are fewer fetches competing for the bus.

## What each signal carries

The two-port module's signals have `i_` or `d_` in front; the one-port module's have nothing.

| Signal | Bits | Direction | What the CPU does with it |
| --- | ---: | --- | --- |
| `haddr` | 32 | out | The address. Always a multiple of the access's size; a fetch is always a whole word at a word address. |
| `htrans` | 2 | out | 2 (a transfer) or 0 (idle). There are no bursts, so bit 1 alone says whether an access is asked for. |
| `hwrite` | 1 | out | A store. Always 0 on `i_`. |
| `hsize` | 3 | out | 0, 1 or 2: a byte, a halfword, a word. Always 2 on `i_`. |
| `hburst`, `hmastlock` | 3, 1 | out | Always 0. |
| `hprot` | 4 | out | Bit 0: 1 for data, 0 for an instruction. Bit 1: 1 in machine mode, 0 in user mode. Bits 3 and 2: 0, not cacheable and not bufferable. |
| `hmaster` | 8 | out | 0 for the CPU's own accesses, 1 for a debugger's. |
| `hexcl` | 1 | out | The access is exclusive: `lr.w`, `sc.w` or an atomic memory operation. Not on `i_`. |
| `hwdata` | 32 | out | A store's data, in the data phase. Always 0 on `i_`. |
| `hready` | 1 | in | The bus has finished the phase it is in. |
| `hresp` | 1 | in | The access in its data phase failed. |
| `hexokay` | 1 | in | The exclusive access in its data phase succeeded. Not on `i_`. |
| `hrdata` | 32 | in | A load's or a fetch's data, in the data phase. |

## An access, cycle by cycle

```seq
actors: c=CPU | b=Bus
[cycle 0] c -> b : address phase: htrans = 2, haddr, hsize, hwrite
[cycle 0] b --> c : hready = 1: the address is taken
[cycle 1] c -> b : data phase: hwdata, for a store
[cycle 1] c -> b : the next access's address phase, if there is one
[cycle 1] b --> c : hready = 1, with hrdata for a load, hresp, hexokay
```

*With a bus that never waits, an access is two cycles and a new one can start every cycle.*

An access's address is on the bus for a cycle, and its data the cycle after. The next access's address goes out during this one's data phase, so a stream of accesses is one a cycle. A phase ends at a clock edge where `hready` is high; while it is low the CPU keeps its address-phase signals as they are and nothing moves.

The store in the program of [The pipeline](pipeline.md#a-program-cycle-by-cycle) is this exactly: in cycle 38 `d_htrans` is 2, `d_haddr` is 0x80000000 and `d_hwrite` is 1; in cycle 39 `d_hwdata` is 55.

A store's data arriving a cycle after its address is the one thing a memory on this bus has to deal with, since by then the address lines may already carry the next access. [The CPU in a design](in-a-design.md#the-memory) has a memory that does.

## The core's side

Inside, each of the two streams is these signals, with `_i` for fetch and `_d` for data:

| Signal | Direction | What it says |
| --- | --- | --- |
| `bus_aph_req` | out | An access is wanted. Once raised it stays, with its address, until taken. |
| `bus_aph_ready` | in | The address is taken this cycle. |
| `bus_dph_ready` | in | The data phase of the access taken earlier ends this cycle. |
| `bus_dph_err` | in | That access failed. |
| `bus_dph_exokay_d` | in | That exclusive access succeeded. |
| `bus_haddr`, `bus_hsize`, `bus_priv`, `bus_hwrite_d`, `bus_aph_excl_d` | out | The address-phase signals. |
| `bus_wdata_d`, `bus_rdata` | out, in | Data. |

The core never makes its request depend on the bus's answer in the same cycle, so there is no path through the CPU from `hready` back to `htrans`.

The two-port module does almost nothing to these. It makes `htrans` from the request, and keeps one register for each stream that says an access is in its data phase (`dphase_active_i`, `bus_active_dph_d`), so that `hready` is passed on as the right one of the two answers.

## The arbiter

The one-port module chooses, each cycle, whose address phase goes onto the bus (`bus_gnt_ids`, a bit each for fetch, data and the debugger):

| Order | Who | Why here |
| ---: | --- | --- |
| 1 | Whoever was granted last cycle, if the bus did not take the address (`bus_hold_aph`). | An address on the bus does not change until taken. |
| 2 | A load or store. | Making one wait always costs the program a cycle. |
| 3 | A debugger's access (`dbg_sbus_vld`). | It is rare, and above fetch so that a program fetching every cycle cannot shut it out. |
| 4 | A fetch. | Making one wait costs nothing while the prefetch queue has instructions. |

Three registers (`bus_active_dph_i`, `_d`, `_s`) remember whose access is in its data phase, and the answers go back to that one. The two-port module has the same thing on its data bus only, for a load or store and the debugger.

The debugger's access is a way for a debug module to read and write memory through the CPU's own bus without stopping the program. A design without one ties `dbg_sbus_vld` low.

## Errors

The bus reports a failed access with `hresp` in its data phase, for two cycles: one with `hready` low, one with it high.

On the data bus the core is told in the first of the two (`bus_dph_err_d` does not wait for `hready`). The instruction in M raises a load or store access fault, and a load or store right behind it in X is kept from starting. On the instruction bus the error is taken with the data and travels with the word; it becomes an instruction access fault only if an instruction in that word is executed.

## Exclusive accesses

The atomic instructions of the A extension mark their accesses with `hexcl` and read the bus's `hexokay` ([Decode and execute](execute.md#atomic-instructions)). In a system where several CPUs share memory, something on the bus watches for another CPU writing a word between one CPU's exclusive read and its exclusive write, and answers `hexokay` low for the write if so. In a system with one CPU, or with CPUs that share no memory, `hexokay` is tied high.

## What the bus can rely on

- Every access is aligned to its size, and there are no bursts.
- Loads and stores are issued in program order, each one to the bus. A store is not held back or merged, and a load is never answered from an earlier store inside the CPU.
- Instructions are fetched ahead of where the program is, and what is fetched may never be executed. So memory that can be fetched from must be safe to read. In a system with user mode and devices whose registers change when read, the instruction bus should not reach those devices; on the one-port module, `hprot` bit 0 tells a fetch from a load.
- The CPU does not order a store before a later fetch of the same address, except by `fence.i`.
- An instruction that is several accesses (a push or pop sequence, a 64-bit load or store) may be interrupted partway and run again from the start, so its accesses may be seen twice.

## The other pins, and what to give them

A Warp 11 module's inputs must all be driven: an input left unconnected is an error when the design is elaborated. `Bench.alone` drives every pin of a two-port CPU that a design with no debugger, no interrupts and a memory that never waits has no use for:

| Pins | Given | |
| --- | --- | --- |
| `pwrup_ack` | `pwrup_req` | The power request acknowledges itself. |
| `unblock_in` | 0 | |
| `i_hready`, `d_hready` | 1 | The memory answers every access in a cycle. |
| `i_hresp`, `d_hresp` | 0 | No access fails. |
| `d_hexokay` | 1 | Every exclusive access succeeds. |
| `fence_rdy` | 1 | There is nothing to flush. |
| `dbg_req_halt`, `dbg_req_halt_on_reset`, `dbg_req_resume`, `dbg_instr_data_vld`, `dbg_sbus_vld` and the debugger's data pins | 0 | No debugger. |
| `irq`, `soft_irq`, `timer_irq` | 0 | No interrupts. |
| `mhartid_val`, `eco_version` | 0 | What `mhartid` and part of `mimpid` read as. |

The outputs a design may ignore are `clk_en`, `unblock_out`, `fence_i_vld`, `fence_d_vld`, and the debug outputs.

A design that does use one of these pins calls `alone`'s lines itself for the rest; a signal has one driver, so a pin `alone` drives cannot also be driven by the design.
