# HDL Landscape — Warp 11 in Context

## Why Warp 11 exists

**Warp 11 exists to make it as easy as possible to create a wide variety of FPGA designs at any scale** — wide variety first, ease second. In practice that means one description of a design that drives a cycle-accurate simulator *and* real silicon, host↔FPGA mixing in both worlds, a step-through debugger over the running design, and a generated seam so the host program and the fabric cannot disagree about the register map.

Warp 11 starts from a software developer who wants to deploy part of a workload to an FPGA and keep the rest on the host, and treats *the whole loop* — elaborate, simulate, debug, synthesize, drive from a program, read the telemetry back — as the thing to make cheap. That starting point, rather than any particular feature, is what the rest of this document is comparing.

That is not a claim of being "better" than the entrenched HDLs. Chisel, SpinalHDL and the others have years of production hardening, deeper formal stories, and broader standard libraries. It is a claim about a different axis: the distance from an idea to a thing running on a board with a program talking to it.

The rest of this doc walks Warp 11 against each major HDL feature by feature, then covers the [WarpCPU shape](#the-warpcpu-shape--an-architectural-pattern-not-a-language-feature) — an *architecture* the project keeps arriving at rather than a feature, and the place it differs most from the field.

## The shape: F# elaborates, Rust runs, the seam is generated

Unlike every other entry here, Warp 11 is **not one host language**. That is deliberate, and it was arrived at by building this toolkit end to end three times and measuring each:

- **F# is the DSL half.** Designs, the standard library, elaboration, the simulator, Verilog emission. Chosen at the *use* site: instances are ordinary functions, so `accumulate (multiply a b) (multiply (bump c) d)` is a design, and whether each of those is a module instance or inline logic is a definition-site decision invisible to the caller.
- **Rust is the runtime half.** The board-side driver, the daemons, the memory-mapped register access, the DMA. Chosen for board reach: the smallest targets in scope run no managed runtime at all.
- **The seam between them is generated, not agreed.** An AXI-Lite register map declared once in F# emits both the slave's RTL and a Rust seam of offsets, bit positions and masks that the host reads when it connects to that build. Neither side can drift from the other, because only one of them is authored.

The cost is real and was measured before being accepted: two toolchains, and one artifact crossing between them. The benefit is that neither half is compromised to keep the other happy — which is what happens when a single language has to be good at both algebraic data types and `#![no_std]`.

## TL;DR matrix

| HDL | Host language | Backend | Stdlib breadth | Sim story | Formal | Docs | Production users |
|---|---|---|---|---|---|---|---|
| **Chisel** | Scala 2.13 | FIRRTL → SV | Very broad (Decoupled, Queue, Arbiter, Vec, Mem, RegMapper, AXI generators…) | Treadle, ChiselSim, ChiselTest, Verilator integration | Via FIRRTL passes / external | Excellent, large bootcamp | SiFive RISC-V cores, RocketChip, BOOM, lots |
| **SpinalHDL** | Scala 2.13 | Direct → V/SV/VHDL | Very broad — explicit Stream/Flow/Fragment + AXI4, AHB, APB, Wishbone, TileLink | Built-in cocotb-like (SpinalSim), Verilator backend | SymbiYosys integration | Very good, Sphinx site | VexRiscv (popular open RISC-V), commercial designs |
| **HardCaml** | OCaml | Verilog/VHDL/SV | Broad (Hardcaml_circuits, Xilinx prims, FIFOs, RAMs, AXI in `hardcaml_axi`) | First-class OCaml simulator + `hardcaml_waveterm` | SAT-based via `hardcaml_verify` | Good (Jane Street style mdx) | Jane Street's HFT infrastructure |
| **Amaranth** | Python 3 | Verilog-2001 | Growing — `amaranth.lib` (data, fifo, cdc, wiring, io, memory) | Built-in Python event-driven simulator | Via Yosys + SBY | Good, sphinx site, examples | LiteX ecosystem, Glasgow Interface Explorer |
| **Clash** | Haskell (GHC) | Verilog/VHDL/SV | Functional stdlib (Vec, signals); narrower than Chisel-class | Interactive REPL, simulation in GHC | Via standard tools | Decent (Hackage + tutorial) | QBayLogic, niche academic |
| **Bluespec (BSV)** | BSV (own lang, SV-or-Haskell flavored) | Verilog | Guarded-atomic-actions stdlib (rules, methods, FIFOs, BRAMs, NoC fabric) | bluesim included | Recent partnership w/ Axiomise for RISC-V cores | Decent, BSC has 20+ yrs of materials | Flute, Piccolo, Shakti RISC-V; Achronix integrations |
| **Veryl** | own lang (Rust-syntax-inspired) | SystemVerilog | Thin (it's a transpiler, leans on SV ecosystem) | Defer to SV simulators (Verilator, VCS) | Defer to SV tools | Good, modern site, LSP integration | Early adopters, growing |
| **Warp 11** | F# (DSL) + Rust (runtime) | Verilog (multi-module, hierarchical) | Audio (biquad EQ + RBJ cookbook, FIR, broadband compressor, limiter, gain, tone, host-written dB gain tables, I2S, PDM microphones through a CIC decimator); a UART and an SDRAM controller; clock-domain crossings (synchronizers, a Gray counter, an async FIFO); AXI-Lite slave from a declarative register map with generated Rust layouts (registers, pulse/W1C bits, and windows in both directions — host-written with arbitrated readback, and design-written for the host to read), AXI4 master read+write (burst, multi-outstanding); typed streams with `wormhole` connect + operator chains, replication, unions, merge/dispatch trees, arbitration and connections chosen by the parent, units shared through sockets, stall telemetry; a stream through the host's memory over one to five ports at the ports' rate; snapshot buffer (CONFLATE/N=3); `reduceTree`/`countWhere`/`neighborhood`/`warpFu`/xoshiro; state machines over a union of states, decoded by name in the debugger; one numeric layer over the width-only IR — width, fraction bits and signedness in one format, so signed/unsigned integers and signed/unsigned fixed point are one type and the five sign-dependent primitives are chosen by the format rather than by the call site. no image-processing or crypto modules | Compiled cycle-based interpreter; Verilator differential across narrow + wide; **step-through debugger with signal breakpoints**; Rust driver runs against the F# sim over a bridge | None | This file + README + per-area design docs | One developer; three accelerators (Mandelbrot, GoL, GEP) running on a KV260, F#-elaborated and driven by the Rust runtime |

## Per-HDL deep dive

### Chisel (chipsalliance/chisel)

The 800-lb gorilla. Scala embedded DSL, lowers to FIRRTL (intermediate IR), then to Verilog/SystemVerilog. Latest at v7.x. Used to build RocketChip, SiFive's commercial cores, BOOM. Standard library is broad: `Decoupled` (ready/valid handshake), `Queue` (FIFO with Decoupled on both sides), `Arbiter`/`RRArbiter`, `Vec`, `Mem`/`SyncReadMem`, BlackBox for foreign Verilog, formal annotation hooks.

Ergonomics: powerful but Scala/sbt friction is the standard complaint. Error messages have improved a lot but still inherit Scala compiler diagnostics. The bootcamp materials (Jupyter-based) are excellent for onboarding. The FIRRTL intermediate layer enables transformations (CIRCT MLIR backend, lint passes, equivalence checks) that other HDLs can't easily do.

### SpinalHDL (SpinalHDL/SpinalHDL)

Often described as "Chisel with the rough edges smoothed." Direct generation to Verilog/VHDL (no FIRRTL middle), Scala embedded. The standard library is genuinely impressive:

- `Stream[T]`, `Flow[T]`, `Fragment[T]` as first-class communication primitives.
- Full AXI4 / AXI4-Lite / AXI4-Stream bus systems with one-line connections (`s1 >> s2` style).
- Wishbone, AHB-Lite, APB3, TileLink bus families.
- BMB (Banana Memory Bus, internal SpinalHDL bus).
- Built-in test infrastructure (SpinalSim) with cocotb-style fork/join.
- Auto-pipelining helpers, register transformation phases.

Production: VexRiscv (the popular open RISC-V soft-core) is SpinalHDL. Active development, responsive community.

### HardCaml (janestreet/hardcaml)

Jane Street's OCaml HDL, used in their HFT hardware infrastructure. Strongly typed, functional, with OCaml functors for parametric components. Includes a full simulator, waveform output (`hardcaml_waveterm`), SAT-based formal verification (`hardcaml_verify`), Xilinx primitive wrappers, and FPGA-friendly RAM/FIFO models.

Ergonomics: OCaml is a smaller talent pool, but the language gives you a very strong type system that catches many circuit-level errors at compile time. Jane Street's docs are good (executable markdown via mdx).

### Amaranth (amaranth-lang/amaranth)

Python embedded DSL, formerly nMigen. Targets Verilog-2001 (so any synthesis tool that takes Verilog-2001 works). The `amaranth.lib` stdlib is growing: `lib.fifo`, `lib.cdc` (clock-domain crossing), `lib.wiring` (typed interfaces), `lib.data` (struct/union/array types), `lib.io`, `lib.memory`. Built-in event-driven simulator in pure Python (no system deps).

Ergonomics: Python's accessibility is the main draw. First-class clock domains and FSMs make state machines easier than in most HDLs. NLnet has funded development; the project is active and well-documented.

Notable users: LiteX (an entire SoC framework built on it), Glasgow Interface Explorer hardware.

### Clash (clash-lang/clash-compiler)

Haskell-to-HDL compiler. Treats hardware as functions from `Signal a -> Signal b`. Strongly typed in a way only Haskell can manage — clock domains are type-level, mixing them is a type error. REPL-based development.

Ergonomics: Haskell's learning curve is real. But for a Haskeller, the design feels natural. Smaller community than Chisel/SpinalHDL.

### Bluespec (B-Lang-org/bsc)

Open-sourced in 2020 (was commercial before). Distinct from the others: uses *guarded atomic actions* — you describe hardware as concurrent rules with implicit scheduling. The compiler figures out the cycle-by-cycle behavior. Higher abstraction, steeper learning curve, but produces correct-by-construction designs that are very hard to write race conditions into.

Production: Flute, Piccolo, Shakti RISC-V cores. Recent commercial partnerships (Achronix Speedster7t embedding, Axiomise formal verification, July 2025).

### Veryl (veryl-lang/veryl)

Newer (~2023). NOT an embedded DSL — it's a standalone language with its own syntax (Rust-flavored). Transpiles to human-readable SystemVerilog. Comes with a formatter, language server (works in VSCode/Vim/Emacs), package manager, real-time semantic checker. Has a `translate` command to convert existing SV → Veryl.

## Feature-by-feature

### Typed I/O / bundles

| HDL | Mechanism |
|---|---|
| Chisel | `Bundle` classes with `Decoupled`/`Valid` wrappers; direction via `Input`/`Output`/`Flipped` |
| SpinalHDL | `Bundle` + `master`/`slave` interface direction; auto-connect via `>>` |
| HardCaml | OCaml records via PPX deriver |
| Amaranth | `lib.wiring.Signature` and `Component` |
| Clash | Type-level via Haskell records |
| Warp 11 | `defModule` with a re-runnable IO factory, so a module's ports are a typed value (tuple or record) at both definition and use — instantiating hands the same bundle back. **Instances read as functions**: a module's call shape is an ordinary wrapper function beside it (or `liftUnary`/`liftBinary` for the operand shapes), so a call site cannot tell a module from inline logic. Streams carry typed `Layout` payloads and `Union2` sum types; `Number` gives a format — width, fraction bits, signedness — so Q4.28 × Q4.28 is Q8.56 by construction and a mismatch fails at elaboration |

Two things here have no direct analogue in the field surveyed. **Call-site
invariance**: `dot2Ambient` and `dot2Inline` are character-for-character the
same design body — only the three stdlib bindings differ, and one elaborates to
four modules while the other elaborates to one flat module. Whether something is
a module is a decision at its *definition*, switchable without touching a
caller. And **one numeric layer** where a format is a width, a count of fraction bits
and a signedness: Q4.28 multiplied by Q4.28 is Q8.56 by construction, integers
are the `fracBits = 0` case of the same type, and the five operations whose bits
depend on signedness are chosen by the format rather than by the call site, with
`renormTo`/`reinterpret` as the only named escapes — the Q-format bookkeeping that every fixed-point
design does in comments is in the type system instead. Clash's type-level clock
domains are the nearest thing in spirit.

**Aggregates live above the IR, on purpose.** A bundle is a `Layout` and a
vector is an F# list, and both are gone before the IR sees anything — the IR is
ground types and nothing else. That is not a shortcut; it is where FIRRTL puts
them too, which is what its `LowerTypes` pass exists to do, and why *low* FIRRTL
has no aggregates at all. Two consequences worth stating:

- **A vector is a list, so it composes.** Audio's FIR builds its 16-tap delay
  line with `List.scan`, and the taps then `zip` against the coefficients and
  fold into an adder tree. A `Vec` type would be *worse* than this, not better —
  it would need its own map, its own zip and its own fold, all of which the host
  language already has.
- **Reading a design that does use them is a preprocessing step, not a missing
  feature.** `firtool --ir-fir | circt-translate --export-firrtl` scalarizes
  bundles and vectors into exactly the subset `Warp11/FirrtlImport.fs` reads.

Still missing versus SpinalHDL, and genuinely: nested-bundle helpers and
interface-level `master`/`slave` flipping. Those are ergonomics on the `Layout`
layer rather than anything the IR would need to grow.

### Registers and reset

| HDL | how you get a register that holds through reset |
|---|---|
| **Chisel** | `Reg(t)` — the default; `RegInit(v)` is the one that resets |
| **SpinalHDL** | `Reg(t)` by default; `.init(v)` adds the reset |
| **Amaranth** | `Signal(reset_less=True)` |
| **Clash** | `register` always takes an initial value; unreset needs `unsafe` primitives |
| **Warp 11** | `regNoReset "held" 8`, beside `reg "counter" 8` (resets to zero — the measured 98.6% case, so zero is the default) and `regInit "cleared" 8 3UL` |

Resetting every register is the safe default and the wrong one for a data
path. **A reset net reaching every flop costs fanout and
routing, and it stops Vivado inferring an SRL for a delay chain** — Xilinx's own
advice is to reset control state and leave the data path alone. Note where the
default sits: Chisel and Spinal make *unreset* the default and resetting the
thing you ask for; Warp 11 does the opposite, because a state machine that
survives reset is a bug and the safe default is worth more than the keystrokes.

A module whose registers are all `regNoReset` and which writes no memory emits
no reset branch at all, so the flops genuinely have none:

```verilog
always @(posedge clk) begin
    acc <= (sel ? bundleIn_a : bundleIn_b);
end
```

It is also FIRRTL's plain `reg`, which is what most Chisel output contains — so
this is the same feature that lets `Warp11/FirrtlImport.fs` read a lowered
Chisel design rather than refusing it.

### Mixing signed and unsigned

| HDL | `signedVal + unsignedVal` | connecting a signed value to an unsigned wire |
|---|---|---|
| **Chisel** | **Scala compile error** — `UInt` and `SInt` are distinct types with distinct operators (`def +(that: UInt)`) | **elaboration error** — `:=` takes `Data`, so scalac cannot help; `MonoConnect` requires structural type equivalence and "UInt and SInt are not" |
| **SpinalHDL** | rejected | rejected |
| **Amaranth** | allowed — the value model converts | allowed |
| **Warp 11** | **elaboration error** — in `add`/`sub`/`mux` as well as `mul`/`lt`; a literal borrows its neighbour's reading | **allowed**, and deliberately |

Chisel gets the compile-time win on operands because signedness lives in the
*Scala* type. Ours lives in a `GroundType` the `Expr` carries as a value, so the
same mistake is caught one stage later — at elaboration, which is the build.

The connect column is where we differ on purpose. A connection is solder: no
gates differ between the two readings, and the FIRRTL export inserts the
`asUInt`/`asSInt` that FIRRTL's typed connects require, at zero cost. Requiring
it in the source would mostly restate the target's own declaration — measured
across four projects, roughly half the unsigned→signed connections are
a `slice` or `cat` result landing on a wire declared `SInt`, which is exactly how
a design says "read these bits as signed" now that bit manipulation lands in
`UInt` by FIRRTL's rule.

What we do instead is make the *operations* strict and let the declarations carry
meaning, which is why `shr`, `pad` and `saturate` all return their operand's
reading rather than bit patterns.

### Shifting by a signal

| HDL | constant shift | shift by a signal |
|---|---|---|
| **Chisel** | `x << 3` | `x << n` — same operator, width `w + 2^m - 1` |
| **SpinalHDL** | `x << 3` | `x |<< n` (fixed width) or `x << n` (widening) |
| **Amaranth** | `x << 3` | `x << n` |
| **Warp 11** | `shl 3 a` | `shl n a` — same call, and `n` being a signal is what chooses |

The constant forms are a rewiring — `cat` and a part-select — and cost nothing;
the variable ones are a barrel shifter. `shl`/`shr` take either, dispatched on
the amount's *type*, so there is no second name and no way to write one meaning
the other.

The widths are FIRRTL's, including the part that surprises people: a dynamic
left shift keeps every bit it could ever produce, so 8 bits by a 3-bit amount is
**15 bits**. The elaborator cannot know the amount and will not guess; narrowing
is a decision you take with `saturate` or a slice. A shift amount wider than 12
bits is refused rather than attempted, since the rule would ask for a
4-gigabit value.

A dynamic right shift is arithmetic exactly when its operand is signed, and that
is **one of only two places the emitter writes `$signed`** (signed division is
the other) — a variable-distance sign fill has no width-explicit form, where the
constant case replicates a named bit.

### Folding a value to one bit

| HDL | any bit set | all bits set | parity |
|---|---|---|---|
| **Chisel** | `x.orR` | `x.andR` | `x.xorR` |
| **SpinalHDL** | `x.orR` | `x.andR` | `x.xorR` |
| **Amaranth** | `x.any()` | `x.all()` | `x.xor()` |
| **Warp 11** | `anyBitSet x` | `allBitsSet x` | `parity x` |

Named for what they answer rather than for the gate — FIRRTL and Verilog call
these `orr`/`andr`/`xorr` and `|x`/`&x`/`^x`, which say how rather than what.
`anyBitSet` is the one designs otherwise write as `x != 0`, and it is a single
OR gate where that is a comparator.

### Choosing between values

Every HDL has a statement-level conditional. The question is whether choosing *a value* has its own spelling, or whether you declare a signal and assign it from inside the branches.

| HDL | A ladder of conditions as a value |
|---|---|
| Chisel | `MuxCase(default, Array(c1 -> v1, c2 -> v2))`, plus `MuxLookup` for a keyed table. `when/.elsewhen/.otherwise` is the statement form |
| SpinalHDL | `Mux(cond, a, b)` for two, and a `when` block assigning a declared signal for more |
| Amaranth | `with m.If(…)/m.Elif(…)` assigning a signal; `Mux(sel, a, b)` for the two-case value form |
| HardCaml / Clash | Ordinary host-language expressions — `mux`, `if/then/else` and `case` are the language's own, since the circuit is a value |
| Warp 11 | `ifElse [ … ]` for statements, `selectFirst fallback arms` for one value, `selectPayload layout fallback arms` for a whole payload |

The pair matters more than either half. `ifElse` arms are `unit -> unit`: they drive signals, which is right when arms drive *different* signals, when a register should hold because nothing matched, or when an arm does something other than driving. But when every arm produces the same thing, the statement form makes the caller declare a wire per output and drive it in every arm — **and forgetting one arm is legal**, which is a latch-shaped bug nothing catches. `selectPayload` makes that unrepresentable: every arm supplies every field or it does not typecheck, and the layout riding the stream means the caller never writes a pack/unpack recipe.

Both fold to the same nested `mux`, first arm outermost, so first-match-wins is the rule in either form and the emitted Verilog is byte-identical to writing the nest by hand — asserted as a living check over a ladder with deliberately overlapping conditions, which is the only configuration that tells a first-match ladder apart from a one-hot select.

### Matching bits that do not matter

An encoding someone else designed, an instruction set above all, scatters its fields and leaves bits free, so decoding it is matching patterns in which some bits may be either value.

| HDL | A pattern with bits that may be either |
|---|---|
| Chisel | `BitPat("b1??0")`, compared with `===`; `chisel3.util.experimental.decode` also minimises a whole truth table of them |
| SpinalHDL | `M"1--0"`, a masked literal, in `===` and in `switch`/`is` |
| Amaranth | `value.matches("1--0")`, and the same strings as the patterns of `m.Case` |
| Clash | `$(bitPattern "1..0")`, a pattern in an ordinary `case` |
| Warp 11 | `bitPattern "1??0"` is the pattern and `matches pattern value` is one bit; Verilog's `casez` is `ifElse` or `selectFirst` over them |

`matches` is the value under the pattern's mask compared with the bits it names, and nothing more. The ladders above take the first arm that matches, so patterns may overlap and their order is their meaning, as in `casez`. Nothing minimises a table of patterns: that is left to synthesis. The living checks run every pattern of four places against every value, each held to what its text says read a character at a time, and a ladder of overlapping patterns against every word.

### Small parts

The pieces every design reaches for, named against Chisel's `chisel3.util`,
which has the most familiar set.

| what | Chisel | Warp 11 |
|---|---|---|
| a counter that wraps | `Counter(n)` | `counter name n enable` (a period), `counterTo name last enable` (a bound the design computes, inclusive); `satInc` saturates |
| bits set | `PopCount` | `popCount x`, and `countWhere width pred xs` over a list of signals |
| a one-hot select | `Mux1H` | `mux1H selects values` |
| index ↔ one-hot | `UIntToOH` / `OHToUInt` | `uintToOneHot n idx` / `oneHotToUInt bits` |
| first valid of many | `PriorityMux` | `priorityPick valids fields`, a log-depth tree rather than a linear fold |
| fair pick | `RRArbiter` | `roundRobinPick bits baseIdx width`; `streamMergeWith` for streams |
| a fair pick held for a whole packet | `LockingRRArbiter` | `messageMerge name inputs`: a message at a time, held to the beat marked last |
| addressed messages between units | not in the library; a TileLink or AXI crossbar from a generator | `messageGrid name columns perRouter nodes` over each unit's `MessagePorts`: routers in rows and columns, a registered stage a hop and no queue, a message holding its way from first beat to last; or `messageRing name build nodes`, the same nodes in a ring with a queue at each for what is going past, about a quarter of the LUTs |
| a unit as a node among the messages | not in the library | `messageNode name cellWidth nodeBits unit work`: a message's cells after its address are the unit's operands in order, and a beat of its results is a message whose first result is where it goes; `work` is the unit as placed, one copy or a farm |
| many units sharing one place among the messages | not in the library | `messageLeaves name leaves`: the leaves as one node, a leaf's number the group's with its own beneath; a message for the group goes to whichever leaf is ready, one that names a leaf to that leaf, and what the leaves send leaves a message at a time; one way down and one way up, about sixteen LUTs a leaf |
| a reduction | `Vec.reduceTree` | `reduceTree combine xs`; `reduceTreePipelined` / `adderTreePipelined` as a stream stage, every level registered; `reduceTreeRegistered` for a value nothing is aligned to |
| pseudo-random | `LFSR` | `lfsr name width seed step` (maximal-length taps, with `lfsrNext` the software reference); `xoshiro128pp` |
| an edge | by hand, `x && !RegNext(x)` | `edgeDetect name enable signal` |

The registered trees are the ones with a reason beyond convenience: a
combinational tree feeding DSP blocks is re-flattened by synthesis into a
linear cascade, and registers are the one thing it cannot move across. They
present a `Stream`, so nothing outside says how deep the tree is.

### Division

| HDL | what `/` gives you |
|---|---|
| **Chisel** | `a / b` for any operands — a combinational divider |
| **SpinalHDL** | `a / b` for any operands |
| **Amaranth** | `a // b` for any operands |
| **Warp 11** | `divideBy 10 a` — **constant divisors only**, enforced by the parameter being an `int` |

Every one of those emits a combinational divide, which is correct and, at width
on an FPGA, a timing failure that is invisible until Vivado's WNS report. Warp 11
draws the line where the cost is rather than at the operation: a constant divisor
is not a divider at all — `/ 8` is a part-select, `/ 10` is a multiply by a
reciprocal — and both are free from synthesis. A divisor that varies is thirty
levels of logic, and it looks identical at the call site, so this surface does
not let you write it. The F# type refuses it before elaboration runs.

The IR still carries the general form, because a foreign FIRRTL design is
entitled to divide by a signal and the reader has to take what it says. Same
split as the registers above: the IR mirrors FIRRTL, and the authoring surface
has opinions.

Widths follow FIRRTL, including the one that looks like padding and is not: a
signed quotient is one bit wider than its dividend, because −128 / −1 is +128.

For a divisor that genuinely varies, the stdlib has one — **as a stream stage,
not a latency**:

```fsharp
let results = divider "dv" 32 requests
// requests : Stream<Expr * Expr>   (dividend, divisor)
// results  : Stream<Expr * Expr>   (quotient, remainder)
```

Radix-2 restoring, one subtractor reused for `width` iterations, so it cannot
take a new pair every cycle — and `ready` is the only thing that can say so.
**No latency crosses the boundary**, which is the same principle by which
`pipe(latency)` was rejected for stream stages, applied to a unit that actually
needs it. Division by zero saturates to all-ones rather than trapping, because
every trial subtraction succeeds.

That is the default. `warpFu` wraps the same idea when many clients share one
divider and results need tags to find their way home, and a C-slow barrel can
use a bare fixed-latency core because `threads > latency` makes the handshake
unnecessary by arithmetic. Three regimes, and only the last one involves a
latency number.

### Storage style

| HDL | |
|---|---|
| Chisel | `SyncReadMem` / `Mem`; style via `annotate` or a `ram_style` chisel-annotation |
| SpinalHDL | `Mem(...).addAttribute("ram_style", "distributed")` |
| Amaranth | `Memory` + platform-specific attributes |
| Warp 11 | `distributedMem` / `blockMem` / `ultraMem`, and **the read is checked against it** |

The difference is where the mistake is caught. Everywhere else the style is an
attribute you may or may not have attached, and a combinational read of an array
the tool put in a block silently gains a cycle — which passes simulation, passes
Verilator, and corrupts on the board. Warp 11 makes the style part of the
declaration and a combinational `memRead` an error on anything but
`distributedMem`, so the
question is answered where the memory is created rather than discovered in a
timing report or a garbled frame. `ultraMem` (`ram_style = "ultra"`) is the
same rule over UltraRAM — synchronous reads only, and no initialized form,
because URAM takes no INIT and its post-configuration contents are zero, which
is the simulator's default too.

### Memories

| HDL | Patterns |
|---|---|
| Chisel | `Mem` (combinational read), `SyncReadMem` (BRAM); explicit read/write ports |
| SpinalHDL | `Mem`; reads as `mem.readSync(...)` / `mem.readAsync(...)` |
| HardCaml | RAM primitives, plus Xilinx-specific wrappers |
| Amaranth | `lib.memory.Memory` with `.read_port()` / `.write_port()` |
| Warp 11 | `distributedMem` / `blockMem` / `ultraMem name addrWidth width` with `memRead` (combinational, `distributedMem` only) / `memReadPort` (1 cycle, any storage, carries the caller's values across itself) / `memWrite` / `memWriteMasked` (one bit per lane — AXI's `wstrb`, the byte-enabled block-RAM shape), plus initialized ROMs. Depth is `2^addrWidth`, so an address can never leave the array. BRAM-shaped semantics; read-first on same-cycle write; initialized memories emit a Verilog `initial` block → BRAM INIT, and `Reset()` reloads them so the sim models reconfiguration |

Three of Vivado's behaviours are respected *by construction* here rather than
by documentation.

**Writes merge.** Writes issued under several `If` branches become a single
write site with muxed address and data, because two write sites kill BRAM
inference even when they are provably mutually exclusive.

**The storage is declared and the read is checked against it.** A combinational
read of an array the synthesiser put in a block gains a cycle that no cycle
simulator models — the trap that rendered a garbage frame here once. It is an
elaboration error now, not a documented hazard.

**A write can reach part of a word.** `memWriteMasked` takes one bit per lane
and emits the byte-enable template, so a 32-bit memory with a 4-bit strobe is
one block RAM with per-lane write ports rather than read-modify-write logic
around a whole-word write. The alternative — banking the word into one array
per lane — is the same silicon at wide lanes and much worse at narrow ones,
where a 32-bit array with four byte-enables is a single primitive and four
8-bit arrays are four of them at a width that wastes most of each.

Where Warp 11 is ahead of the field surveyed is narrower and worth stating
exactly: **the read port owns its own latency.** `memReadPort` hands back
`read.data` *and* `read.through "name" signal`, which delays a carried signal by
the port's depth rather than by a number written into the design. Everywhere
else the caller adds a `RegNext` per carried signal with the latency spelled
into each one — right until the read changes, and then silently not. See
[below](#carrying-a-callers-data-through-a-memory-read), including the case
where a port is the wrong tool.

### FSMs

| HDL | Native support? |
|---|---|
| Chisel | Library helpers, no native syntax — manual `switch/is` |
| SpinalHDL | First-class `StateMachine`/`State` |
| Amaranth | First-class `m.FSM()` / `m.State()` |
| Clash | Mealy/Moore machines as functions |
| Bluespec | Implicit via guarded actions |
| Warp 11 | First-class `machine "st" [ Idle; Fetch; … ]` — states are values of an ordinary union |

```fsharp
let stage = machine "stage" [ Idle; Fetch; Decode; Execute; Writeback; Done ]

bnot (stage.Is Idle ||| stage.Is Done) ==> busy
stage.If Execute (fun () -> If (bnot stall) (fun () -> stage.Goto Writeback))
```

Register, width, encoding, decode and the checks all come off that one
declaration. Three things distinguish it from the field's versions rather than
merely matching them:

- **States are typed values, not strings.** SpinalHDL's are objects too;
  Amaranth's are strings (`m.next = "READY"`). Warp 11 cannot take the string
  route — a name used to *refer* to something that already exists is the one
  thing its naming rule makes unrepresentable — and the union turns out to be
  the better end of that constraint anyway: a typo is a compile error, and a
  state the machine was not given is refused at the `Goto`.
- **The meaning of a code reaches the debugger.** Elaboration is the only layer
  that knows code 35 is `RootInsertionScan`; it records that on the module, so
  the watch table and the waveform lane read `Execute (0x3)` rather than `0x3`,
  and a code no state was given reads `?`. One GEP cluster design
  self-describes 13 machines with their instance paths — `cl_br0_oe_st`, 39
  states — where before there were 13 registers holding numbers.
- **A state nothing transitions to is an elaboration error.** Dead logic that a
  block of `let sFoo = 7UL` cannot report. It found a real one on first contact
  (below).

The encoding is the declaration order, and `machineCoded` spells it out where
something outside the design fixed it — a retired state that left a hole the
remaining ones must not close. That matters because it makes conversion free:
all ten hand-encoded machines in the codebase were converted — the Mandelbrot
coalescer, GEP's karva compiler, breeder block, unit engine and **39-state
operator engine**, and the cluster's filler, occupancy, emit and selection
machines — with the emitted Verilog byte-identical at every step, including the
6.4 MB file the bitstream is built from.

Thinner than SpinalHDL's and Amaranth's in what it does *not* have: no
`onEntry`/`onExit` hooks, no nested or parallel sub-machines, no one-hot
encoding option. Those are real conveniences, and none of the ten machines here
wanted one. The pain it removed turned out to be two-sided: the repetition an
earlier version of this section named, and — the half that was not anticipated —
not being able to tell what state a design was in while watching it run.

### Buffering a stream

| HDL | |
|---|---|
| Chisel | `Queue(io.in, 8)` — depth, optional flow/pipe |
| SpinalHDL | `stream.queue(8)`, `stream.s2mPipe`, `m2sPipe` |
| Amaranth | `lib.fifo.SyncFIFOBuffered(width, depth)` |
| Warp 11 | `streamFifo "name" 8 s` |

First-word fall-through in all of them, because the contract needs `payload` and
`valid` together.

**Multiple sources answer one AR channel.** A Warp 11 slave's read side is a
register bank plus as many memory windows as the aperture has room for, each
owning a range, and the host cannot tell how many there are — one aperture, one
handshake. The channel states how long it waits (`answersAfter`) and refuses a
source that needs longer, which is the part that used to be a coincidence: RDATA
was a 0-cycle mux over registers *and* a 1-cycle window read, correct only
because RVALID happened to rise exactly one cycle after the AR accept.

The reason a mixture works at all is worth stating, because it is what makes the
arrangement cheap: `readWord` is **held** while RVALID waits, so a combinational
mux over it reads the same word on every cycle of the wait, and so does a memory
whose address has stopped moving. No source needs alignment registers — only a
guarantee that it is ready by the time the channel samples. Overlapping windows,
and registers buried under one, are elaboration errors; both are silent
otherwise, since the read mux would simply pick one and the host would get
plausible words from the wrong memory.

A channel that waits longer than one cycle opens a gap between accepting an
address and answering it, and in that gap RVALID is still low — so the ordinary
"am I idle" guard would wave a second address straight in on top of the first,
and with one held address and one RDATA the host would be answered twice with
whichever won. A busy flag holds ARREADY down across the gap. It costs nothing
at depth one, where there is no gap and the RVALID register is already the
flag, so a slave whose sources all answer in a cycle emits what it always did.

**Warp 11's FIFO picks its own storage from the depth**, and that is the part worth
explaining. Up to 64 the words live in LUTs and the head is a combinational read,
which is what makes fall-through free. Past it they live in a block and the head
becomes a synchronous read behind a two-slot skid — one slot would have to wait
for the consumer to take a beat before it could issue the read that replaces it,
which is correct and half the throughput.

Neither is named at the call site. Both hold exactly `depth` beats and both
sustain a beat per cycle, so `streamFifo "name" 8` and `streamFifo "name" 8192`
differ in where the bits sit and in nothing a caller can write down. A `Stream`
already hides latency, so the storage was never part of the contract — it only
looked like it was while the deep one did not exist.

The general rule this draws, and the one the other entries here leave to the
author: **code may assume a combinational read of something that is always LUTs**
— a register file, a small table, and `distributedMem` says so and emits
`ram_style = "distributed"` to hold the synthesiser to it — **and must not assume
one of anything whose storage depends on how big it got.** The second class is
what carries its latency in a handshake instead. Getting that backwards is
the combinational-read-of-a-block trap: a hidden cycle on silicon that
this repo's Sim and
Verilator both pass.

### Delaying a stream

A FIFO holds beats until someone takes them. A **delay line** holds them for a
stated distance and hands them back on schedule — the same memory, a different
question, and the one an echo, a comb filter, a chorus or a matched pipeline
delay is actually asking.

| HDL | |
|---|---|
| Chisel | `SyncReadMem` plus your own pointer, or `ShiftRegister(x, n)` for the register-only case |
| SpinalHDL | `Delay(x, n)` in registers; `Mem` plus pointers past that |
| Amaranth | `lib.memory` plus a counter; no delay-line primitive |
| Clash | `delay`/`register` chains, or `blockRam` with an index you keep |
| Warp 11 | `delayChain "name" width n x` in registers, `delayBuffer "name" 32768 fired tap x` in a block |

Two primitives rather than one, split by intent instead of by a threshold —
which is the opposite of what `streamFifo` does one section up, and deliberately
so. A FIFO's storage is invisible because both storages give the same contract;
a delay's is not, because below about sixty-four beats a register chain is
smaller *and* exact at every tap, and a block RAM at that depth is a waste of a
block. So `delayBuffer` names its floor and refuses below it, pointing at the
register form by name.

**The tap is a value, not a parameter.** Capacity is fixed at elaboration
because it is a resource; how far back to read is an `Expr`, so a host register
moves an echo from ten milliseconds to half a second with no rebuild. Every
entry above leaves that to the author, and it is a place authors get it subtly
wrong, because of the next paragraph.

**The delay is measured in accepted beats, not in cycles**, and that distinction
is the whole difficulty. The write pointer only advances on a beat the stage
took, so a stalled stage freezes the line intact rather than clocking silence
through it. The trap is that a block RAM's read register does *not* stop when
the pointer does: hold the address one step ahead — the obvious way to spend the
memory's cycle rather than declare it — and the line advances during a stall,
which comes out as a delay one beat short of what was asked for. It is invisible
without backpressure, so `delayBuffer`'s check runs the same stimulus under four
stall patterns and requires the same answer from each. That bug was found by
writing the check before believing the primitive, which is the only reason it is
a paragraph here rather than a defect.


### Carrying a caller's data through a memory read

| HDL | |
|---|---|
| Chisel | `SyncReadMem.read(addr)`; delay the rest yourself with `RegNext` |
| SpinalHDL | `mem.readSync(addr)`; `Delay(x, 1)` for anything that must arrive with it |
| Amaranth | `lib.memory` read port; the caller adds its own pipeline registers |
| Warp 11 | `let read = memReadPort m addr` — then `read.through "tag" tag` |

Every entry here hands back a word one cycle late and leaves the caller to
remember what it asked for, which in practice means a register per carried
signal with the number **1** written into the design at each one. That is the
same objection this codebase raises against a stage that declares its latency:
the number is right until the read changes, and then nothing anywhere says
otherwise.

`through` delays by the port's depth rather than by a number, so the carried
signals follow the port. It is `withContext`'s bargain at a scale that does not
want a FIFO — no handshake, no backpressure, one register per carried signal,
and the caller names them so a waveform still reads the way it did.

**Where it deliberately does not apply**, because this is the more interesting
half: when the read register *is* a declared pipeline stage, it should stay one.
GEP's reciprocal divider registers five sibling signals by hand into a stage it
names `a3`, and the ROM's own read register is the sixth. There the latency is
not implicit — it is the structure, and a port would hide it. The rule that
falls out is about which of the two a site is doing: **carrying** wants the
port, **staging** does not.

### Carrying a caller's data through a slow stage

| HDL | |
|---|---|
| Chisel | put the context in the `Bundle` and thread it through the stage yourself; `Queue` + manual pairing, or an AXI-style `id` field |
| SpinalHDL | `Stream[T]` where `T` holds the context; `translateWith` before and after |
| Warp 11 | `withContext name depth operands results context stage s` |

The problem is the same everywhere: a divider takes operands and returns a
quotient, and knows nothing about the pixel or request the beat belonged to. The
usual answers are to widen the component so it carries a payload it never reads,
or to keep a shadow queue beside it and hope the orders line up.

**`withContext` puts it in a FIFO and hands it back paired with the result**, and
the stage is untouched:

```fsharp
let out = withContext "dv" 4 operands results context (divider "dv" 8) requests
// requests : Stream<(dividend, divisor) * ctx>
// out      : Stream<(quotient, remainder) * ctx>
```

`depth` is a **throughput** knob, not a correctness one — the context FIFO is
pushed and popped in lockstep with the stage's own accept and emit, so it cannot
mismatch; too shallow only holds the source off sooner.

It relies on the stage producing in the order it accepted, which is true of one
unit and false of a farm. So the farm carries context per lane:

```fsharp
// four dividers; every quotient still knows which request it is
Stream.farmWith "div" 4 2 operands results context (fun i -> divider $"dv{i}" 8) requests
```

**Still no tags**, which is the surprising part — a farm returns beats in
completion order, the case that usually forces one. But a farm owns both the
dispatch *and* the merge, so it knows which lane produced each beat; each lane
keeps its own context in its own FIFO and the merge interleaves beats that are
already paired. `farmWith` is literally `farm` of `withContext`, which is the
argument for having built the latter as a combinator.

A tag is needed only to route results *back* to independent clients, which is
`warpFu`. Three mechanisms, and a caller writes none of them:

| stage shape | how context rejoins | tag? |
|---|---|---|
| one in-order unit | `withContext` — a FIFO alongside | no |
| replicated (`farmWith`) | per-lane FIFO; the merge knows the lane | no |
| shared by independent clients | routed back by tag (`warpFu`) | yes |
| a pool of a slow unit, shared (`Fu.sharingAmong`) | the client's index rides through the unit (`withContext`) and lands it | yes, and no count |

**Sharing a unit that takes cycles, in pools.** `Fu.sharingAmong arbitration
copies unit name body` puts the sockets `body` makes on `copies` copies of a
unit, dealt in turn; one copy is `Fu.sharingWith`. A combinational unit — a
multiply — sits between registers behind `warpFu`; a unit that is itself a
stream stage and takes cycles — a divider holding `ready` low while it
works — is merged into from its clients, their index riding through it
beside the beat, and nothing anywhere says how long it takes. How many
copies is the application's to state, beside the design, as lanes are
(`Fu.Serving = InPlace | Shared of copies`). The `Pooled divide` toy: four
clients on two eight-bit stream dividers, every client's answers its own and
in its order under random stalls on every port, and two copies doing the
same 160 divides in 802 cycles against one copy's 1 602.

### Streaming / ready-valid

| HDL | Primitive? |
|---|---|
| Chisel | `Decoupled[T]`, `Irrevocable[T]`, `Valid[T]` in stdlib |
| SpinalHDL | `Stream[T]`, `Flow[T]`, `Fragment[T]`, `>>` connect |
| HardCaml | Library FIFOs; `hardcaml_axi` for streaming |
| Amaranth | `lib.stream` (Amaranth-stream) |
| Warp 11 | `Stream<'p>` with typed payloads from a shared `Layout` and `Union2` sum types. A stream is a *value you apply a sink to*, so chains are ordinary function application and the ready chain runs backwards through forward composition: `streamSource inPorts |> stage |> streamMap bump |> stage |> streamSink outPorts`. The boundary is a declared *group* rather than loose ports —
`streamInputPorts`/`streamOutputPorts` declare it from the same `Layout` the
payload uses, and five helpers reach it: `streamSource`/`streamSink` for a
module's own boundary, `streamDrive` where the body builds the produced stream
itself (its `ready` is the port, so there is nothing to hand back), and
`streamToInputPorts`/`streamOfOutputPorts` for the same boundary seen from the
caller, where every direction is flipped. Operators: `streamStageFor`/`streamMap`/`streamMapTo`/`streamFifo`/`streamBroadcast`/`streamForkEager`/`streamBalance`/`streamMerge2`/`streamMergeTree`/`streamMergeWith`/`streamJoin`/`streamJoinGroups`/`eachChannel`/`eachGroup`/`connectAs`/`streamConflate3`/`streamProbe`; `wormhole` + `wormholeOut`/`wormholeIn` for fan shapes (flat or clustered ~√N registered tree); `rangeStream` (a scan's read schedule as a value: 0…n−1 per start pulse), `streamWindow` (the last k beats as one window — FIR taps, 1D receptive fields; framed or free-running), `streamStride` (every n-th beat, frame-aligned — a pooling layer's stride, a decimator's rate change), `lineWindow` over the window, and `bandedWorld` (a double-buffered, band-striped 2D world store that hands lockstep engines their slices with the vertical halo routed — the working set under a stencil sweep, from Life to pooling) (raster rows in, k-row stencil windows out, shaped by a `WindowSpec` — kernel height, edge columns, cell width, edge policy; halo rows come from the loader, the horizontal edge is applied by widening, and a checked frame counter re-arms it between frames) |

**This is a strength rather than a gap** — see [`docs/streams.md`](streams.md). Several things have no direct analogue in the field surveyed:

- **Arbitration is one record, chosen where the askers meet.** `streamMergeWith arbitration` merges N streams through a single pick, and `Fu.sharingWith arbitration` (over `warpFuWith`) puts N clients on one unit; both take `{ policy = RoundRobin | Priority; timing = SameCycle | Registered }` — Chisel's `RRArbiter` and `Arbiter`, SpinalHDL's `StreamArbiterFactory` choices, as a value the parent passes. Round-robin is fair at any count (five saturated inputs get a fifth each, where `streamMergeTree`'s tree of pairs gives the odd one a half); `Registered` moves the grant and the mux select into registers for a cycle. Living checks hold the share, the priority order and the timing; the stages on either side do not change.
- **What a connection registers is the parent's choice, made on the connection.** `connectAs Connection.Wire | Forward | Backward | Both` between two stages: nothing, data and valid, `ready`, or both. A module does not register its own output, because whether a path is too long depends on what it is connected to — SpinalHDL's `m2sPipe`/`s2mPipe`/`halfPipe` on a `Stream`, and Chisel's `Queue(pipe, flow)`, are the same registers, reached as methods on the stream; here the choice is a value, so a drawn edge and a typed line carry the same one. Measured on the Icepi: two three-band EQs in series close at 45.8 MHz with `Backward` between bands and 61.3 with `Both`, the modules unchanged.
- **A stage per group, side by side.** `eachChannel` puts a stage on each field of a beat and `eachGroup` on each group of fields — a wide beat's frames, a vector's lanes — forked and joined so the groups are never assumed in step. It is how one module becomes k without knowing: two stereo frames a beat through the unchanged stereo gain is `eachGroup stereo (audioGain …)`, the same bytes out as one frame a beat. Its limit is stated where it is defined: each group has a stage of its own, so it is for stages with no memory from one beat to the next, or for groups that are separate streams.
- **The connect call carries the timing lesson.** The clustered fan builds the ~√N registered dispatch/merge tree that MandelPod needed to get from ~106 MHz to 166 MHz, so the next design gets it without a bitstream build and a timing report. Measured: at 104 lanes the generated tree's critical path has **zero logic levels** — pure route delay.
- **Exactly-once consumption is checked at elaboration.** A stream has one consumer; `checkStreams` counts drives of each ready net and refuses to emit a design where a stream was dropped or double-consumed. Dangling a stream is expressible, but only by saying so.

`Flow[T]` is valid-only: `streamToFlow`/`flowToStream`, `flowStage`, `flowMap`. The conversion back to a stream returns an `overflowed` term rather than swallowing it, because that is the one place a design silently loses data and the loss should be something the caller has to spend. Three sites that had been writing `1 ==> ready` by hand say so in the type now (the Mandelbrot pod's framebuffer write, the GEP cluster's burst response, `warpFu`'s single-client path), byte-identically. Still missing versus SpinalHDL: conditional routing, `Fragment`-style packetization, and Flow's CDC helpers — the last of which is the real reason Spinal has the type; here a flow crosses a clock domain as a stream, through `asyncFifo` ([below](#clock-domains-and-crossing-them)).

### Bus libraries (AXI/etc.)

| HDL | AXI etc.? |
|---|---|
| Chisel | rocketchip-diplomacy; community AXI libraries |
| SpinalHDL | AXI4, AXI4-Lite, AXI4-Stream, AHB-Lite, APB3, Wishbone, TileLink — all built-in |
| HardCaml | `hardcaml_axi` |
| Amaranth | `amaranth-soc` for SoC interconnect (CSR bus etc.); AXI via separate libs |
| Warp 11 | A **declarative register map** — a list of `pulseBit` / `rwReg` / `roField` / `w1cBit` / `roConst` / `rwArray` / `roArray` entries — from which `regMapSlave` synthesizes the W/R FSMs, register storage, multi-source IRQ OR and read mux, *and* `regMapRsLines` emits the Rust layout the driver imports. A window declares its storage like any memory, and a host-written one may carry initial contents (`preloadedBlockMem`): the design boots on them, the seam carries them as `{NAME}_INIT`, and a board with no processor is fitted from configuration. The same map goes behind a **UART** (`serialRegMapSlave`, 8N1, a framed request/reply with a checksum) with the design unable to tell which link it is behind. Written with `buildRegMap`, which **allocates the offsets**: registers are declared in order, packed words are a scope, and windows round the cursor up to their own alignment, so a map states widths and nothing states an address. `axiMasterReaderOn` (multi-beat INCR bursts, `maxOutstanding`), `axiMasterReaderBurstOn`, `axiMasterWriterOn` (single- and multi-outstanding ring-buffer modes), `axiMasterWriterBurstOn` (a descriptor and its beats, WLAST counted against the descriptor, one `landed` pulse per burst on its write response) |

Warp 11 doesn't ship higher-level fabrics (TileLink, Wishbone, etc.) or an AXI4 *slave* beyond AXI-Lite, but the AXI-Lite + AXI4-master pair covers KV260 deployments and is what every demo runs on — including GEP's sustained burst feed and Mandelbrot's 16-px-per-beat framebuffer egress.

The **generated seam** is the piece with the least prior art among the embedded HDLs: the register map is written once, and both the RTL and the host's constants are outputs of it, so offsets and bit positions provably cannot drift. LiteX is the closest analogue in the wider field — it generates CSR maps and host-side access from the SoC description — and is more general, being a whole SoC framework. The difference is which direction the artifact flows: here a single design-level declaration produces both sides: every build directory carries the seam its fabric was built from, and the host reads it when it connects; where a driver spells register names, those names are generated and committed as a type, so a review sees the seam move and the compiler checks the spelling.

### Memory windows, and what "done" means

| HDL | The abstraction a client writes against |
|---|---|
| Chisel | `Decoupled` channels; diplomacy negotiates parameters between nodes. An AXI library hands the client the five channels, write response included |
| SpinalHDL | `Axi4WriteOnly`/`Axi4Shared` and `Stream`, with the `B` channel present on the bundle; `BusSlaveFactory` builds the slave side from a description |
| HardCaml | `hardcaml_axi` channel records |
| Amaranth | `amaranth-soc` CSR/Wishbone, where `ack` is the transaction's own completion |
| Warp 11 | A `ReadWindow`/`WriteWindow`: `words` of `wordWidth`, addressed **by index**, with `idle` saying every word accepted has reached memory. No bus, no base address, no stride — a client takes windows and scalars and cannot tell what is behind them |
| Warp 11 | A **region** — `n.region ("queue", layout, records, Reads, SharedWithHost)` in a design's needs: records of a typed layout, read by index and written by index, and the write a stage whose output is the caller's context **once that record has landed**. The board places it: a slice of the host's memory behind AXI masters it spreads over the PS ports, with bursts, strides and the 4 KB rule the carrier's — or, for a region nothing outside the design sees, a block RAM on the chip, with the same answers byte for byte; on a board with no processing system, the host itself over the UART the registers share (a header word and the record, answered with the record or a landed word), or the board's SDRAM behind a controller that answers the same AXI buses the KV260's DDR does. Several regions on one master are arbitrated a record at a time and answered by an owner FIFO; the seam prints every region's place and every field as register-map constants, and a Rust `RegionDevice` reaches records by name |

Every entry above gives a design the write-response channel, so a completion
signal is always *reachable*. The question this section is about is a different
one: **what does the client have to know in order to build it.**

Against the channels, the answer is the transport — the client counts `B`
beats, or watches a ring's pointers, which means it knows there is a ring. That
is fine while the storage is settled, and it is what Warp 11's own designs did:
three of them solved it, in three different vocabularies, and two more got it
wrong in the same way (a done signal taken from a beat counter one stage
upstream of the master, which asserts with writes still in flight).

A window states it once instead. `idle` is a field on the type, so the client
line is

```fsharp
(allAccepted &&& sink.idle) ==> io.done
```

and that line does not change when the sink does. Against an array on this chip
`idle` is the constant one and the term folds away in the emitted Verilog;
against a region of an AXI port it is the master's quiescence and waits for the
write responses. The same source, correct in both, with nothing in it naming
either.

What the window type does **not** carry is a per-word acknowledgement: a write
response says only that *a* write landed, and attributing it needs an owner
tag beside the master. A region pays for that tag and carries it — each region
on a master is an owner, AXI's in-order responses at one ID make the head of a
FIFO the owner of the response that just returned, and a region's write
answers with the caller's own context, in order, as each record lands. So a
design that must not report a result before its payload landed (GEP advances
a ring per landed record) says it with an ordinary stream, and never names a
`B` channel.

### A stream through memory, over several ports

The other way a design meets memory: not a word by index, but a whole
buffer in at one end and a whole buffer out at the other — a recording, an
image, a table — as fast as the memory's ports will carry it.

| HDL | A stream to and from memory | Several ports for one stream |
|---|---|---|
| Chisel | AXI4 and TileLink through diplomacy: crossbars, width adapters, fragmenters. A mover from a stream to a memory-mapped port is the designer's, or a generator's on top | The crossbars join several masters to several slaves; spreading one stream over several slave ports is the designer's |
| SpinalHDL | `Axi4` with `Axi4CrossbarFactory` and read-only / write-only arbiters, beside `StreamArbiter` and the stream library; a mover is assembled from them | The arbiters bring several masters onto one slave; the other direction is the designer's |
| Amaranth / LiteX | **LiteDRAM**: a memory controller with a crossbar of user ports — native, AXI or Wishbone — arbitration handled for the user, with a DMA reader and writer and a FIFO in the DRAM as frontends | Several user ports onto the one controller, each a stream of its own |
| HardCaml / Clash / Bluespec / Veryl | AXI channel records and protocol libraries; the mover is the designer's | The designer's |
| Vendor IP, for scale | An AXI DataMover or DMA core moves a stream to and from one memory-mapped port; an HLS tool gives each array its own port when the source says so | One port a core; the source decides what goes on which |
| Warp 11 | A design declares `streamIn` and `streamOut` rows and a mapping puts them on the host's memory. The top it generates reads the buffer in bursts, unpacks rows, packs what comes back and writes it in bursts — a burst's address issued only when the whole burst is in hand, so nothing partial is ever on the bus | `streamPorts` in the mapping. The buffer in memory stays one contiguous run and the ports take its bursts in turn; each fills a ring of its own and a drain feeds the design in address order. The design and the host are the same at one port and at five |

What the libraries above ship is, by their documentation, the joining
direction: many users onto one memory, arbitrated. That is the common need,
and LiteDRAM's crossbar is the most complete answer to it, with its DMA
frontends the nearest thing to the mover here. Spreading **one** stream over
several ports to add their bandwidth does not appear as a library feature in
any of them, as far as their documentation shows; it is usually built for
the design at hand.

The shape here keeps two things apart that such a design tends to tie
together. **Filling knows ports and bursts and nothing about rows; draining
knows rows and nothing about ports.** How many ports is how fast the ring
fills; how wide a row the design takes is how fast it empties; neither fixes
the other, and throughput is the smaller. So the port count is a number in
the mapping, any count works, and a design written for one port is the same
source on five:

```fsharp
// the design: no port, no burst, no buffer
let gainWide =
    BoardTop.design
        "GainWide"
        (fun n -> {| rows = n.streamIn ("in", frames); out = n.streamOut ("out", frames) |})
        (fun p -> p.rows.stream |> eachGroup stereo gain |> p.out)

// the mapping: the memory's facts, and the only line that changes
{ kv260 with hostMemory = kv260.hostMemory |> Option.map (fun m -> { m with streamPorts = 4 }) }
```

Measured on a KV260 at 100 MHz, two seconds of stereo audio through a gain,
every run byte-identical to the simulator. A beat is 128 bits on one port in
one cycle; a port's ceiling is one beat a cycle, 1.6 GB/s each way.

| step | time | beats a cycle |
|---|---|---|
| a write a beat | 2.14 ms | 0.23 |
| sixteen-beat write bursts | 1.01 ms | 0.49, the design the limit |
| two frames a beat | 0.60 ms | 0.82 |
| 256-beat bursts, one port | 0.50 ms | 0.98 |
| two ports | 0.25 ms | 1.94 |
| three ports | 0.17 ms | 2.89 |
| four ports | 0.13 ms | 3.82 |
| five ports | 0.12 ms | 4.03–4.12 |

One port lands within 2% of its ceiling and four add almost in full; the
fifth adds about a quarter of a port and the runs begin to vary, which is
the processor's shared memory and not the fabric. Three things that
measurement taught are in the generated top rather than in a note: a burst
costs the port about three and a half cycles whatever its length, so the
burst length is a fact of the board and the KV260's is a whole 4 KB page; an
address is never issued ahead of its data; and a count that is not whole
bursts never finishes, which the host's tools avoid by reading the burst
from the design's seam.

What it does not do: a row is a power of two beats; a counted input, a
scattered output and a snapshot surface stay on one port; and one board has
host memory at all. The simulator's memory is ideal and independent per
port, so it predicts the design's side of these numbers and not the port's.

### The first design on a board

The LED-from-a-register design — the one a person builds first on any new
board, to prove the clock, the link and the pins before anything else is
asked of them — and what each HDL offers for the board half of it.

| HDL | Where the board enters |
|---|---|
| Chisel | The design is pure; a board is the user's constraint file and top wrapper, or a platform in a surrounding framework (RocketChip, LiteX) |
| SpinalHDL | The same: the design, then a wrapper and constraints per board; `SpinalConfig` carries device-level choices such as reset kind |
| HardCaml | The design; boards through the user's build scripts |
| Amaranth | `amaranth-boards`: a platform per board, resources by name, `platform.request("led")` in the design, and the platform's toolchain runs from the same program |
| Clash, Bluespec, Veryl | The design; boards through the toolchain's own files |
| Warp 11 | A design declares *needs* — one value, one reported bit per LED — and never names a pin or a link. A board is a record of facts (part, clock, host link, connectors by role, sockets), a value in code or a file. A mapping binds the two, and is code where the design is: `Hello.mappingFor` says the host's registers and `led1 → OnPin:led1` for whatever LEDs the board has, and `Hello.board` is the one line that moves it. `hello` then builds for the KV260 over AXI-Lite and for four boards over a UART from the same source, `warp11_regs --set pattern=5` writes it over either, and the build's gate reads the toolchain's own report back |

Amaranth's platforms are the nearest thing: a board as a Python object the
design asks for resources from. Warp 11 puts the board in a record — a
value in code or a data file — a design never sees, so a board can be added
without source and a design moved by changing one line — which is what the release matrix (every
example on every board) is built on.

### Formal verification

| HDL | Support |
|---|---|
| Chisel | `assert`/`assume`/`cover`; FIRRTL passes propagate to SVA |
| SpinalHDL | SymbiYosys / yosys-smtbmc integration |
| HardCaml | `hardcaml_verify` (SAT) |
| Amaranth | Yosys + SBY |
| Clash | Type system catches a lot at compile time |
| Bluespec | Strong typing + recent commercial formal partnerships |
| Warp 11 | `assert` only — no model checker |

`assertThat cond "message"` is an IR primitive: checked every cycle by the simulator (opt-in, since a claim costs what its expression costs), and emitted into a `translate_off` region that synthesis skips and Verilator compiles. So a claim written in a design is checked in *both* worlds on the differential's random stimulus, which is most of the value of assertions without any solver involved.

What is still missing is the solver, and with it `assume` — which constrains the environment so a model checker does not report impossible counterexamples, and which has no meaning in simulation, so it was deliberately not added. Without one, the Verilator differential remains a *behavioral* check (the F# sim, the emitted Verilog and Verilator all agree) rather than a *property* check (this circuit never deadlocks, under all inputs). That gap is the field's clearest remaining advantage over Warp 11.

One thing the feature demonstrated on arrival: the first assertion written into the catalog was `not (255 < r)` on an 8-bit register — constant-true, therefore vacuous, therefore worthless — and Verilator's `CMPCONST` warning caught it. Vacuity is the failure mode that makes a green assertion or formal run meaningless, and it is easy to write by accident.

### Simulation

| HDL | Built-in simulator | External |
|---|---|---|
| Chisel | ChiselSim (Treadle replacement) | Verilator integration via ChiselTest |
| SpinalHDL | SpinalSim — cocotb-like, fork/join, threading | Verilator-backed |
| HardCaml | First-class OCaml simulator | High-speed C++ backend |
| Amaranth | Built-in Python event-driven sim | — |
| Warp 11 | Cycle-based interpreter that **compiles the design at construction** — names become slot indices, every expression becomes a thunk with its widths and masks folded in, a tick allocates nothing. Narrow (≤64-bit) values on `uint64`, a parallel `BigInteger` path for wider. Differential against Verilator, narrow and wide | Verilator, as the oracle rather than as the simulator |

This is a Warp 11 strength, in two specific ways.

**The differential is a discipline, not a feature.** Every design in the catalog is driven through the F# simulator and through Verilator's execution of the emitted Verilog under the same seeded stimulus, and any divergence fails. It is the bug oracle the project actually leans on: it has caught emitter bugs on first contact repeatedly, and it is what makes a simulator rewrite safe — the compiled simulator above replaced a tree-walking one with an 11× speedup and the evidence that it was correct was `ALL DIFF PASS`, GEP's 22 checks, and a Mandelbrot render byte-identical at the same 12,933 cycles.

**Fast enough to be a design tool.** GEP's shape probes sweep breeders × lanes × fillers *in simulation*, with a per-shape hardware-vs-software divergence oracle, and pick the bitstream shape before Vivado runs at all. Measured after the compile pass: 2,468 cycles/s on the 104-lane Mandelbrot pod, the largest design here.

History is recorded per *cycle* into a bounded ring — inside the tick loop, not at snapshot rate, which is the difference between a waveform and a sparse sample — and comes out either as a waveform lane in the debugger or as **VCD** for GTKWave and Surfer. The ring trades depth against width inside a fixed budget: the watch list gets 8,192 cycles, every signal of a 4,245-signal design still gets nearly 2,000.

What is still narrower than the field: the trace holds what you chose to record before the run, and the in-app view pages at one pixel per cycle rather than offering zoom and search — which is why the VCD path exists at all.

### Interactive debugging

| HDL | What you get |
|---|---|
| Chisel | Treadle's REPL gave incremental execution and combined with a Scala debugger for step-through; ChiselSim replaced it. Breakpoints are on *testbench* code |
| SpinalHDL | SpinalSim is Scala, so an IDE debugger breaks in the testbench and can read DUT signals from there |
| Amaranth | Python sim, so `pdb`; signal history goes to a waveform file |
| cocotb (any HDL) | Python testbench, so `pdb` — the field's most common answer |
| HGDB (research, Chisel/others) | The most ambitious: source-level breakpoints mapped back to *generator* variables, conditional breakpoints, signal deposit, forward/backward debugging, driven against commercial simulators |
| Warp 11 | A **step-through debugger over the elaborated design** (Avalonia + FuncUI): filterable watch list over every signal at every hierarchy depth, editable inputs **and registers** — so a setting behind a register map is turned while the design runs, not only at reset — memory windows that page, a per-cycle waveform lane with a cursor, VCD export, state-machine registers shown as their state names, and **breakpoints written as expressions over the design's own signals** — `count == 0x40 && !valid`, `store[3] == 0x55`, `signed(zx) < 0` |

The capability is not novel — HGDB does more of it, and "put a breakpoint in your Python testbench" is a decade old. Three things are unusual in combination:

- **Breakpoints are the design's own expression language.** `generation == 1000` parses into the same `Expr` IR that the design's assignments are made of, and compiles through the same evaluator, so testing one costs a single thunk call per cycle and there is no second semantics to keep in sync. `>` is `Lt` with its operands swapped; nothing was added to the IR to support debugging.
- **It attaches to a running application.** Only one thing may call `Tick`, so the run loop lives in a session object and every window posts commands into it. The Game of Life view runs the *real elaborated 64×64 RTL* in simulation, and its Debugger button opens a debugger on the same session — set `generation == 1000`, press Flat out, and both windows stop together on the same cycle. Debugging the design an application is driving, without a separate testbench, is the part the field mostly does not offer. The same seam is how a project points the debugger at its own designs — `dotnet run --project Warp11.Gep -- debug operator-engine` opens on the 39-state engine — rather than a shared catalog reaching into every example to list them.
- **A state machine reads as its states.** `machine` records what each code means at elaboration, so the watch table and the waveform lane show `MutationGate (0x0b)` where the register holds 11, at any hierarchy depth (`cl_br0_oe_st`). The alternative everywhere else is a note beside the monitor.
- **It ships with the toolkit.** No simulator integration, no debug symbol table, no second tool to install.

Against that: no backward stepping and no source-level mapping to the F# that generated a signal — HGDB does both. History being opt-in is not on that list: the run is deterministic, so re-running with more recorded is exact and cheap, and tracing everything by default would cost simulator throughput and disk to answer a question a second run answers for free.

### Elaboration-time checks

Not a feature other HDLs lack so much as a policy Warp 11 keeps arriving at from the same direction: every one of these exists because a real design was silently wrong, and the fix was to make that wrongness unrepresentable rather than documented.

| check | the bug that bought it |
|---|---|
| **One driver per signal per level** — a second `==>` at one scope is an error, not last-connect-wins | a discarded first assign is silent through elaboration, lint *and* synthesis, because the emitter writes one `assign` per target, so Vivado's multi-driver check never sees it |
| **One declaration per name**, instance staging wires included | an instance named `b` beside a stream output named `b_low` declared the same net twice — an instance's staging wires live in the *parent's* namespace — and emitted a port redeclared as a wire and self-assigned. The stream checker *passed*, because the self-assign counted as the ready net's one driver |
| **Width checks gate emission** | a truncating assign reached Verilog and only Verilator objected — the check existed but only reported |
| **Reserved-word check** | six live designs were emitting Verilog that would not parse |
| **Streams consumed exactly once** | a dropped stream is a deadlock with no error anywhere |
| **Every state of a machine has a way in** | the unit engine's `WAITREMOTE` is reachable only where there is a divide pod to offload to, so in the per-lane build it was dead logic — invisible while the states were a block of `let sFoo = 7UL`, because an unused number reads exactly like a used one |

The generalization is the interesting part: each of these is a case where the *emitted Verilog was legal* and therefore no downstream tool could complain. That is the class of bug an embedded DSL is uniquely positioned to catch, because it is the only layer that still knows what the author meant.

### Tooling

| HDL | LSP | Formatter | Package manager |
|---|---|---|---|
| Veryl | Yes | Yes | Yes |
| Chisel | Via Metals (Scala) | scalafmt (Scala) | sbt |
| SpinalHDL | Via Metals | scalafmt | sbt |
| Amaranth | Via Python tooling | black/ruff | pip |
| Warp 11 | Via F# LSP — Ionide, Rider (general) | Fantomas (general) | NuGet / `dotnet` (plus Cargo for the runtime half) |

Veryl's commitment to dev tooling is unusual. Warp 11 inherits the .NET ecosystem's tooling on the DSL side and Cargo's on the runtime side; neither is HDL-aware, which is the standard trade for an embedded DSL. The cost of the two-language shape shows up here honestly: two toolchains to install before anything runs.

### Generated output quality

| HDL | Output |
|---|---|
| Chisel | FIRRTL → Verilog (machine-generated, machine-readable) |
| SpinalHDL | Verilog/VHDL, generally clean and readable |
| Veryl | SystemVerilog, designed for human review |
| HardCaml | Verilog, fairly clean |
| Warp 11 | Verilog, multi-module, hierarchical, width-typed literals throughout |

Warp 11's Verilog quality is comparable to SpinalHDL's: multi-module hierarchical output, transitive clk/rst threading, no `genvar` salad or machine-generated naming, and names that survive from the design to the emitted file, which is what makes the debugger's watch list and a Vivado timing report talk about the same signals. Reviewable by a human.

One honest gap: there is no automated `verilator --lint-only -Wall` sweep across the catalog. The differential compiles every design under Verilator, which catches anything that will not build, but the stricter warning pass is run by hand.

### FIRRTL interoperability

Everything above compares languages. This compares what they can *hand to
something else*, which is a different question and one the field answers
lopsidedly.

| HDL | emits `.fir` | reads `.fir` |
|---|---|---|
| Chisel | yes — it is the compiler's own IR | no |
| SpinalHDL, Amaranth, HardCaml, Veryl, Clash, Bluespec | no | no |
| Warp 11 | yes — `Warp11/Firrtl.fs` | **yes — `Warp11/FirrtlImport.fs`** |

The emit column is unremarkable: Chisel's whole backend is FIRRTL, and the
others each chose to own their path to Verilog. The read column is where this
sits alone, and it is worth being precise about why, because "reads FIRRTL" is
true of `firtool` too and means something else there. A compiler reads `.fir` to
*lower* it. Warp 11 reads it back into the same IR the DSL elaborates into — so
an imported design is indistinguishable from one written here, and goes through
the same simulator, the same debugger and the same emitter.

What that is actually for, in order of how much it has paid:

1. **A second opinion on the emitter.** The differential's third leg runs
   `firtool` on the exported `.fir` and asserts the Sim's trace against
   *someone else's* Verilog. Both other legs come from our emitter, so a bug in
   it is invisible to them by construction — this one found a memory write
   firing during reset.
2. **Foreign input as a judge of the reader.** `hdl/firrtl-foreign/` is
   hand-written `.fir` that `firtool` also compiles, so a disagreement is ours
   and provably not a matter of taste. It found `sub` on two `UInt` operands
   being read as signed — which a round trip could never have found, because
   export and import were wrong together.
3. **A stated semantics.** The IR's operations mean what the FIRRTL spec says
   they mean, width rules included, and that is checkable rather than asserted.

The honest limits, all of them:

- **Low FIRRTL only.** Bundles and vectors are not read, which is the same
  choice as the [Typed I/O](#typed-io--bundles) section's: `firtool --ir-fir |
  circt-translate --export-firrtl` scalarizes them into exactly the subset that
  is read, and the one construct that does not survive that is dynamic indexing
  into a vector (`multibit_mux`).
- **Preloaded ROM contents cannot be exported.** `.fir` has no initialiser, so
  every such design is refused by name rather than silently emitting an empty
  memory.
- **A lane-masked memory exports but does not come back.** A FIRRTL write
  port's mask mirrors its data type, so a scalar carries one mask bit and only a
  vector carries one per lane; a masked memory therefore exports as
  `data-type => UInt<8>[4]`, connected lane by lane, with reads reassembling the
  word. `firtool` compiles that and the third leg passes on it. The *reader*
  refuses a vector memory by name, because putting a masked write back together
  from per-lane connects is inference rather than parsing — the connects need not
  be adjacent or complete — and a write reconstructed wrong is circuit behaviour
  changed in silence. Masked designs are excluded from the round-trip the way
  preloaded ROMs are.
- **`ram_style` does not survive a round trip.** FIRRTL describes a circuit, not
  how to build one. Behaviour is unaffected, so the export carries the memory
  and drops the attribute; the round-trip check compares with it stripped.
- **We do not depend on `firtool`.** Our emitter stays the default, and the
  third leg is behind `FIRTOOL_LEG=1` because CIRCT is a 200 MB pinned download.
  FIRRTL is an interchange format and a discipline here, deliberately not a
  build dependency.

`hdl/README.md` has the
subset table enumerated against the spec.

### Scaling, replication and stall telemetry

Two capabilities the field mostly leaves to the user, treated here as first-class because every accelerator in the project needed both. The [WarpCPU section](#the-warpcpu-shape--an-architectural-pattern-not-a-language-feature) covers the architecture; this is where it sits against the field.

| HDL | Replication / fan | In-design telemetry |
|---|---|---|
| Chisel | `Vec` + `Arbiter`; the fan topology is yours to build | Hand-written counters |
| SpinalHDL | Stream fan-out/fan-in with arbitration; explicit pipelining API | Hand-written counters |
| Amaranth / HardCaml / Clash | Manual | Hand-written counters |
| LiteX / LiteScope | — | **LiteScope**: an embedded logic analyzer with configurable triggers, capture into FPGA memory, upload to a host, VCD/sigrok/CSV export |
| Warp 11 | Lane count is **one integer**: the fan builder instantiates N copies, dispatches into them and merges their results, choosing flat or a ~√N registered tree by size. `Chunked.lanes = 104` is the whole knob for filling 100% of the chip's 1,248 DSPs. A unit as one stage is `Fu.stage`; `Fu.farm order controls unit name k` is k of it over one stream, in order or as each finishes, and at one copy is the stage and nothing else | `streamProbe` puts two saturating counters on any link — `blocked` (`valid && !ready`) and `starved` (`ready && !valid`) — and `streamReport` walks a design for them. The same registers are peeked in the simulator and read over AXI-Lite on the board. Every design on the host's memory also carries `readWaits` and `writeWaits` beside its cycle count: the cycles it had no row to work on and the cycles a row could not leave |

The distinction from LiteScope is worth being precise about, because LiteScope is the better tool for its own job. It is a *logic analyzer*: you trigger, capture a window of samples into BRAM, and upload it to look at waveforms. Warp 11's counters are *aggregate occupancy* — no window, no trigger, no waveform, just "this link blocked 17,749 times". That is much less information, and it is available continuously, in simulation, at zero upload cost, which turns out to be the shape that answers "where is the bottleneck" in one `tick` and one `peek`.

Two things about a farm are fixed by rule rather than left to the caller. **A unit never knows it is farmed**, so its `ready` may wait on its `valid` and the dispatch's `valid` waits on a lane's `ready` — a combinational loop through an innocent unit. `Fu.farm` therefore puts each copy between a `ready` register and a register stage; one alone halves an ordered farm (measured: 64 products on four sixteen-cycle multipliers in 276 cycles bare, 593 with the `ready` register alone, 283 with both). And **the two wait counters are what found a board's real limit**: a drawn gain measured 2.19 cycles a frame on a KV260 with the counters reading 53% of the cycles blocked on writes and none on reads, which named the write side — one AXI write a beat — where the simulator's ideal memory showed one cycle a frame.

What that buys is a development loop: telemetry, not intuition, has re-ranked GEP's roadmap three times (the table in [§3 below](#3-telemetry-as-a-first-class-output-readable-in-simulation)), and the shape sweep that picks a bitstream's breeder × lane × filler counts runs entirely in simulation before Vivado starts.

### Folding a datapath onto one multiplier

| HDL | |
|---|---|
| Chisel / SpinalHDL | by hand: a state machine or a hand-scheduled pipeline, an operand mux, per-instance state in a `Mem`/`SyncReadMem`; nothing relates the folded design to the unfolded one |
| Clash | retiming/resource sharing is not automatic; `mealy` over an explicit schedule, by hand |
| HardCaml | by hand; `Hardcaml_xilinx` has no fold |
| Amaranth | by hand |
| Bluespec | rules + a shared register file give the schedule for free, but the design is written folded from the start |
| Warp 11 | `multibandCompressorFolded` — the spatial `multibandCompressor`'s operations chained over a `warpFu`-shared multiplier, over the same stream and law with the per-band gains in a table the bank reads rather than sixteen wires; checked bit-exact against the spatial engine as a living property |

The 8-band stereo compressor is the same DSP in two shapes. Spatial: fourteen
biquads and sixteen band compressors with every multiply in hardware, 588 DSP
blocks on a KV260. Folded: the same operations, chained —

```fsharp
streamOfStereo io.s
|> sections shape |> readNode shape stores
|> skidBuffer "node_skid" (sectionLayout shape)
|> issueTaps shape stores biquad |> collectTaps shape biquad
|> writeHistory shape stores |> writeNode shape stores |> bands
|> skidBuffer "band_skid" bandLayout
|> readState stores
|> boost pod io |> writeDetected stores |> detect |> envelope pod io
|> skidBuffer "stepped_skid" steppedLayout
|> writeEnvelope stores |> reduction pod io |> apply pod
|> sumBands
```

— each stage holding one beat, and one 34×32 multiplier shared behind them
through `warpFu`: a stage asks the `SharedMultiplier` for a client, and
`Finish` puts every client behind the arbiter with the registered multiply as
the core. The crossover is a graph — `crossoverTree`, 24 sections an ear in
dependency order — that both engines run: the spatial one as a seven-level
pipeline, the fold as a program whose `readNode` waits, exactly, for the node
a section reads to have been written this sample. **6 of an iCE40 UP5K's 8
DSP blocks, 16 of its 30 block RAMs, 84% of its logic cells with the I2S
link, the limiter and a serial register map beside it, 27.9 MHz placed and
routed at a 24 MHz target, 341 cycles a stereo frame of the 512 available at
46 875 Hz.** The bits are the
spatial engine's by construction — every multiply issued at the widths the
spatial engine uses, each stage rescaling its product exactly as the spatial
one did, a section's products summed serially in the reference's own 59-bit
accumulator — and by measurement: `audio: folded engine matches the spatial
one` runs both on one stimulus under random stalls and compares frame for
frame.

**The crossover is a phase-matched tree, and it was not always.** The first
was subtractive — seven low-passes, band *k* the difference of successive
ones — which reconstructs the input bit for bit and isolates terribly: two
low-passes with different cutoffs are not in phase below either, so a 440 Hz
tone came out of the 1.4 kHz band at a third of its level, and a prescription
with +30 dB in the high bands put +20 dB on the bass (measured, the first time
a real prescription went through it). The tree is seven Linkwitz-Riley
splits, each half compensated by the all-passes of the other half's splits, so
the bands sum to an all-pass — flat to 0.01 dB — and a tone two bands away
leaks at −15 to −25 dB rather than −5 to −10. Unity is no longer bit-exact,
and the checks say so: `unity settings are an all-pass`, and a band's gain
lands on its own frequencies. What the tree cannot telescope away is the
direct-form biquad's fixed-point bias — ~1 100 LSB of DC offset, −78 dBFS —
which is its own small increment.

**Timing on the chain, since the numbers are what a reader wants.** The skid
transition that lets a stage accept in the cycle its offer is taken makes
`ready` combinational down the whole chain — fourteen stages, 46 ns on an
iCE40 — so a two-beat register buffer cuts it every few stages. `warpFu`'s
round-robin pick over five clients was 25 ns on its own, so the pod uses
`warpFuPriority`: the pick registered, the grant announced a cycle later,
the crossover's client served first because its taps are the pass's critical
path; the combinational `warpFu` is untouched, and GEP's emission was A/B'd
byte-identical across the change.

**What rides in a beat is what no store can supply.** The first fold read a
section's four history words into the beat and shifted them back out four
writes later; two stages held 142 bits each to carry them. Now `issueTaps`
fetches each history word as the tap issues, exactly as it fetches the
coefficient — two ports, this tap and the next — and the history is two slots
of `x` and `y` indexed by the sample's parity, so a sample writes two words
and nothing is shifted. The gains went the same way, and further: the
folded engine's law is a table — a per-band gain curve the bank reads a word
at a time by `ear ++ band ++ entry` — rather than sixteen wires, because on
the UP5K sixteen host-written registers and their readback mux were the
difference between fitting and not — a window costs a block, a register file
costs the fabric. The curve says the total gain at every level, so it
replaces the threshold and the ratio as well as the makeup gains, and that is
where the two engines now differ: `MultibandFoldedSettings` carries
`attack`, `releaseRate` and a `curve: GainTable`, where the spatial engine
takes a threshold, a ratio and sixteen gains. The call shape is the same;
the law is not.

**No stage states a latency, and nothing is scheduled.** A beat moves when the
next stage can take it. A stage holds one beat, so a result from the shared
unit always has a place to land, which is `warpFu`'s contract; a section is
never in the chain twice, so its history read and write cannot race; a band's
state is read and written one stage apart, sixteen beats before the same slot
comes round again. The two shapes that preceded this one — a state machine
with the multiplier's depth summed into a hand schedule (376 cycles), and a
program ROM driving lockstep stages that dispatched on the op they were handed
(167 cycles, unreadable) — are in `notes/BACKLOG.md`; this one is what the
rule in CLAUDE.md now asks for.

**Sharing cost negative logic** on the multiply side: the four-deep adder tree
over 59-bit values you delete is bigger than the operand mux you add.
`warpFu`'s rule — cheap units are per-lane, always, measured on GEP where
pooling a 697-LUT divider cost throughput and saved nothing — is right there
and wrong here, and the discriminator is which resource binds: LUTs on GEP,
the eight multiplier blocks on a UP5K. What one-beat stages cost is
*registers*: every stage holds its beat, and the first draft, holding each
twice, did not place.

**Since then, sharing is the parent's decision and the module does not
change.** A module that needs a multiply declares a **socket** — the operands
out, the product back; `Fu.fu` wraps any combinational function as one,
`Fu.multiplier` the multiply with its whole product, `Fu.multiplierWrapping`
the multiply that keeps the product's low bits at the operands' width (the
same bits read signed or unsigned, and at 24 and 32 bits fewer DSP blocks
than the whole product: 1 for 2 and 3 for 4 on a KV260) — and whoever instantiates it serves the socket: with
a multiplier of its own (`Fu.inPlace`, whose emitted Verilog is byte-identical to the inline multiply), or as one client of a shared copy
(`Fu.sharingWith arbitration unit name`), the arbitration the same record a
merge takes. The stereo gain's two channels on one multiplier, and a
three-band EQ's thirty products on three or on one, are the same modules
with a different line in the parent, bit-exact against the in-place form:

| three-band EQ | multiplies | on an Icepi Zero (28 multiplier blocks) |
|---|---|---|
| in place | 30 | does not fit (148 blocks) |
| a multiplier a band | 3 | 12 blocks, 67.5 MHz |
| one multiplier | 1 | — |

This is the manual half of what high-level synthesis calls resource sharing
— there the tool decides what shares, here the parent says — and it is
closest in spirit to Bluespec, where a shared register file and rules give a
folded schedule, with the difference that the design is written unfolded and
folded afterwards. The folded compressor above predates sockets and still
carries its own multiplier pool; moving it over is owed.

### A nonlinear curve: formula, generated ROM, or host-written table

A compression law is four straight lines in decibels, and there are three
places the bend can live. Most HDLs make the first two easy and leave the third
to the design.

| Where the curve lives | What it costs | What changing it costs |
|---|---|---|
| Evaluated in fabric | a logarithm, or an approximation to one whose error lands on the curve's slope | a parameter, if the shape was parameterised; a rewrite if not |
| A ROM the elaborator fills | a memory, and a Verilog `initial` block most flows accept | a re-synthesis |
| A memory the host writes | the same memory, plus the write port it already has for its registers | a memory write |

Every entry can express all three — a table is a `mem` and a host write is a
bus transaction. The difference is whether the stdlib ships the third one's
arithmetic, because that is where the work is: the index is the envelope's
exponent and mantissa, so the logarithm becomes a priority encoder, and the
interpolation has to be the same arithmetic on both sides of the seam or the
host cannot predict what the fabric will do.

Warp 11's `gainTableWords` tabulates any `float -> float` in decibels and
`gainTableIndex`/`gainTableGain` read it back, and `gainTableLookup` is the
host's model of that read — integer, truncating where the fabric truncates, so
the living check holds the two to the last of sixteen bits rather than to a
tolerance. The grid is two entries an octave, which puts a prescription within
0.6 dB: three quarters of that is a knee falling inside one entry, where no
interpolation on that grid could do better, and the rest is the chord being
straight in amplitude while the law is straight in decibels. Both numbers are
in the entry's own comment, because the choice between them and a finer grid is
two words a band.

What this buys is that a fitting change — a different prescription, a quiet-room
curve against a quiet-talker one — is something the phone writes, not something
the toolchain builds.

**And a logarithmic gain has to come back.** `gainApply` is the other half: the
fraction of a log2 gain picks a mantissa out of sixteen interpolated points of
`2^f`, the integer part is the shift, and the product saturates. Storing the
gain in log2 rather than decibels is what makes both of those free — the
alternative is a multiply by 1/6.0206 per band and sample — while every
host-facing number stays in decibels, which is the unit a curve is written in.
Sixteen points with one multiply-add is more accurate than 256 points without
(`(h·ln2)²/8` is 0.002 dB), and a select over literals is the mux tree a
synthesiser would build from a small ROM anyway while staying FIRRTL-exportable,
which a preloaded memory is not.

The **variable shifter** is what a gain spanning octaves costs, and on a small
part it is worth more attention than the arithmetic around it: measured on an
iCE40 UP5K, the exponential is 42 LUT4 and the shifter was 346. Bounding the
octaves the apply delivers makes the low part of the shift constant and drops a
barrel stage, and not sign-extending the value before the multiply narrows every
stage — together 346 to 180. A folded engine has one shifter however many bands
it serves, which is the shape that makes it affordable at that size.

### Clock frequency, and rates derived from it

A divider is arithmetic on the fabric clock, so anything that generates a baud rate, a sample rate or a timer interval needs to know what that clock is. Where that number lives is a real design axis, and the field answers it four different ways.

| HDL | Where the fabric clock frequency lives |
|---|---|
| SpinalHDL | On the clock domain, and readable ambiently — `ClockDomain(frequency = FixedFrequency(100 MHz))`, then `ClockDomain.current.frequency`. The most developed answer: a module derives its own divisors without being handed the number |
| Clash | In the *type* — a domain carries its period, so connecting logic from mismatched domains is a type error rather than a runtime one |
| Amaranth | On the board object — `platform.default_clk_frequency`, which the platform supplies and a design reads during elaboration |
| Chisel / HardCaml / Bluespec / Veryl | No built-in notion; the frequency is an ordinary parameter threaded by the designer |
| Warp 11 | A plain frequency, passed to whatever divides it. A `Board` record holds one per target alongside the host bus binding, but it is the application's to hold — constructors take the number, not the record. A clock domain names a clock, not a rate ([below](#clock-domains-and-crossing-them)), and no frequency is ambient |

Warp 11's position is the last row deliberately, and the interesting part is what it does at the point of use instead. A constructor that needs a rate takes the fabric frequency and the rate, derives the divisors, and then **checks the rate it actually achieved against the one requested**:

```fsharp
i2sMasterHz kv260.fabricHz 48_828 32 "I2sMaster"   // picks 4 / 16 / 32
i2sMasterHz 100_000_000 48_000 32 "I2sMaster"      // elaboration error
```

The second line fails because 100 MHz does not divide into 48 kHz — the nearest divisor gives 48.828 kHz, 1.7% out. That is the case the pattern exists for: divisors chosen by hand are silently wrong on a board with a different clock, and the failure is inaudible in simulation because a cycle-accurate model has no opinion about what a converter expects. Naming the rate turns a comment into a build failure.

The honest limit is that the frequency is passed rather than implied, so nothing stops two modules in one design from being handed different ones — which the ambient and type-level answers above both rule out by construction. That is a deliberate trade twice over. An ambient clock domain would be a second piece of hidden elaboration state beside the builder's; and threading a `Board` record through instead would put a fact about *targets* into the signature of everything that divides a clock, which is a different kind of leak rather than a fix. A stage that needs a number asks for the number. The `Board` record still exists — it carries the frequency and the host bus binding (`AxiLiteAt 0xB0000000`, `UartAt <baud>` on a part with no bus, or `NoHost`) for the build generator to read — but it is the application's to hold, and call sites that have one write `kv260.fabricHz`. It is held **per app rather than per part**: `kv260At <hz>` is the constructor, because each app's device-tree overlay pins its own PL clock and this repository runs one KV260 at three different frequencies. The generated register-map seam carries that frequency to the host as `FABRIC_HZ`, so a driver's milliseconds and the fabric's cycles cannot disagree.

### Clock domains, and crossing them

Multi-clock is where a cycle-accurate simulator is most dangerous: an
unsynchronised crossing latches unsettled values on silicon while every
simulation passes, because the hazard is a setup/hold question and there is no
timing model. The field splits on where the safety lives.

| HDL | Domains | Unsafe crossing is… | CDC library |
|---|---|---|---|
| Chisel | `withClock(...)` blocks; clock/reset are values | Legal — nothing checks; discipline and lint | `AsyncQueue` in chisel-lib, `SynchronizerShiftReg` |
| SpinalHDL | `ClockDomain` values, `ClockingArea` blocks | **Checked** — a cross-domain read outside a crossing area is an elaboration error | `BufferCC`, `StreamFifoCC`, `PulseCCByToggle` — the most complete set |
| HardCaml | Clocks are ordinary signals on `reg` specs | Legal — nothing checks | Project-local |
| Amaranth | First-class named domains, `m.domains +=` | Legal at elaboration; Yosys-level lint external | `lib.cdc`: `FFSynchronizer`, `PulseSynchronizer`, `AsyncFIFO` |
| Clash | Domains in the *types* — `Signal dom a` | **A type error** — the strongest static answer | `asyncFIFOSynchronizer`, `dualFlipFlopSynchronizer` |
| Bluespec | Clocks are first-class, methods carry clock family | **Checked** — the compiler rejects cross-clock method calls | `SyncFIFO`, `SyncReg`, the oldest complete set |
| Veryl | `clock`/`reset` types, one domain per module boundary | Checked at module boundaries | Defer to SV |
| Warp 11 | A default domain every module is in; `withDomain` blocks; `defModuleIn` pins a module; a domain is a **declared need** the board mapping satisfies with a clock source — no frequency on the domain | **An elaboration error naming the module, the register and the signal** — the check walks register input cones per module and again on the flattened design, and the CDC entries' marked flops are the only legal crossings | `synchronize` (one bit, two flops), `synchronizeReset`, `synchronizePulse`, `grayCounter` + `synchronizeGray`, `memReadPortAcross` (the dual-clock storage shape), `asyncFifo` (Gray-pointer stream crossing) |

Two things distinguish the Warp 11 row. The crossing check is **closed over
the primitives**: `synchronize`'s one-bit restriction is enforced (a wider
signal is refused by name toward the Gray counter and the FIFO), so the safe
subset is the only expressible subset, where SpinalHDL's `crossClockDomain`
tag and Chisel's discipline both let a design bless anything. And the
differential's third leg holds the whole family to firtool: each CDC toy's
testbench drives every clock at its own period and asserts every output on
every edge instant, so the two-flop delay, the pulse toggle-and-detect and
the FIFO's pointer exchange are measured against a stranger's compiler, not
just against our own emitter.

### Peripheral links as one call

An I2S front end is a clock generator, two framers, a set of pins and a rule about which clock edge each framer uses. Every HDL here can express that; the question is whether a design has to.

| HDL | What a design writes to get audio in and out |
|---|---|
| Chisel / SpinalHDL / HardCaml / Clash / Veryl / Bluespec | Community or in-house IP, instantiated and wired by the design: the generator, each framer, the tick or edge logic between them, and the pins. SpinalHDL ships the largest peripheral library of these (`spinal.lib.com`), though I2S specifically is usually project-local |
| Amaranth | `amaranth-soc` and LiteX both offer peripheral cores with generated CSR wiring; audio front ends are typically project-local |
| Warp 11 | `i2sPins p SharedBus` in the io factory, `i2sLink "i2s" pins kv260.fabricHz 48_828 32` in the body, and the design is a pipeline: `i2s.input |> reduceVolume |> i2s.send` |

The interesting property is not the line count. **The edge ticks never reach the caller**, so routing the transmit tick to the receiver — a bug that elaborates cleanly, passes every stream check, and cannot be caught in simulation at all, because it is a setup/hold question and there is no timing model — is not expressible through the interface. The pin sets are a closed set of variants for the same reason: a design must declare exactly what its constraint file binds, so `SharedBus` and `SeparateCodecs` are board facts the type system enumerates rather than free-form port declarations a design gets right by convention.

What keeps that from being an abstraction that costs something: the emitted Verilog is **byte-identical** to the hand-wiring, asserted as a living check over both pinouts, so the choice is invisible below the call site. The underlying `i2sMaster` / `i2sRx` / `i2sTx` remain public for the cases the link does not cover — two links at different rates, a receiver with no transmitter, an undescribed pin set.

A UART is the same shape at the byte: `uartReceive name fabricHz baud rx` hands back a `Flow` of bytes and `uartTransmit name fabricHz baud bytes` takes a `Stream` of them, each deriving its bit time from the fabric clock and refusing a baud the clock cannot reach within 2%, which is where 8N1 starts to miss its tenth bit.

### PDM microphones

A digital MEMS microphone answers a bit clock in the low megahertz with a one-bit stream whose density is the sound pressure, and two share a data line by each driving one half of the clock period. What the fabric owes them is the clock and a decimator.

| HDL | What a design writes to get a microphone pair in |
|---|---|
| Chisel / SpinalHDL / HardCaml / Clash / Veryl / Bluespec | Project-local or community IP: the decimator (a CIC or a FIR), the clock divider, and the edge logic that gives each microphone its half period |
| Amaranth | The same; microphone front ends are typically project-local |
| Warp 11 | `pdmPins p` in the io factory, `pdmLink "pdm" pins fabricHz 3_125_000 64` in the body, and a `Stream<Expr * Expr>` out — a fourth-order CIC per channel with no multiplier in it, its droop tabulated by `cicDroopDb` for whoever sets gains downstream, and `biquadCascade (butterworthLowPass 4 fc fs)` for when the modulator's noise above the band has to go |

The same property as the I2S link: **which edge each microphone is sampled on is settled inside the link**, because handing a microphone the edge it is still switching on elaborates cleanly and is only wrong on silicon. The living check drives a −20 dBFS tone through a second-order modulator model into the decimator and reads it back at the level the CIC's own droop predicts, within 0.05 dB, and silence as exactly zero — the decimator holds its output until its combs have a history, so a quiet microphone does not click at power-on; `cicDecimator` stays public for a bit stream that arrives some other way. On a board top the same move is a mapping's: a harness that carries the `PdmMics` role puts the decimator on the design's input, the I2S link turns transmit-only, and the design does not change.

### Driving a peripheral in simulation

Simulating a design is one thing; simulating the *thing on the other end of its pins* is another, and it is where an audio or sensor front end is actually verified. Most entries leave it to the user's testbench.

| HDL | Driving a codec's pins in simulation |
|---|---|
| Chisel / SpinalHDL / HardCaml / Clash / Veryl / Bluespec | Your own testbench, in the host language or in Verilog. SpinalHDL's simulation layer makes writing one pleasant (fork/sleep/waitUntil over the DUT's pins) but ships no converter models |
| Amaranth | `amaranth.sim` with a hand-written process per peripheral; some board models live in `amaranth-boards`, but not converters |
| Warp 11 | `SimI2s` — a codec on the design's pins, speaking stereo samples. Eager (`i2sExchange`) or as a lazy pipeline (`i2sThrough`), over `SimStream`'s ready/valid driver |

The point is not convenience, it is **what the other legs structurally cannot check**. Warp 11's living checks drive the DSP through stream ports, so the framers are not in the path. The differential drives every declared input with a seeded random value per cycle, which is exactly right for comparing two simulators and says nothing about audio. And a loopback design wires the transmitter to the receiver, which shows the two framers agreeing *with each other* — a transmitter one bit early and a receiver one bit late both pass their own inspection.

So `SimI2s` is written against the **standard** rather than against `i2sRx`/`i2sTx`: it changes its line on the falling bit-clock edge, samples the design's line on the rising one, and places the MSB one bit-time after the word select turns. When a design round-trips samples through it exactly, that is an independent implementation agreeing, not a tautology — and the same run exercises whatever processing sits between the framers.

The honest limit: one person can misread a datasheet twice, so a model agreeing is not a converter agreeing. This narrows what a bench session has to find; it does not remove the bench.

### Testing a streaming design

A design that presents a `Stream` is exercised by working its ready/valid handshake: hold `valid` while there is something to offer, watch `ready` to learn it was taken, hold `ready` on the way out, read on `valid`. Every entry here leaves that loop to the user, and it is a loop that is wrong in interesting ways when it is wrong — offering a beat that was never accepted, or reading one twice.

| HDL | Driving a ready/valid port from a test |
|---|---|
| Chisel | `chiseltest` has `enqueueSeq` / `expectDequeueSeq` for `DecoupledIO` — the closest thing in the field to a first-class answer |
| SpinalHDL | `StreamDriver` / `StreamMonitor` / `StreamReadyRandomizer` in the simulation library, including randomised backpressure |
| Amaranth / HardCaml / Clash / Veryl / Bluespec | A hand-written process or testbench per design |
| Warp 11 | `streamThrough sim inPins outPins values` — a **lazy sequence**, so `Seq.take 3` advances the simulation three beats' worth and stops |

The laziness is the part with no counterpart. Elsewhere a stream test states a cycle budget — run N cycles, then look at what accumulated — and that budget is a number the test has to keep in step with the design's latency. Pulling instead means a test reads as a pipeline with no budget in it at all, values in and `take` off the end, and the input sequence may be infinite because it is pulled on demand too:

```fsharp
samples
|> i2sThrough sim sharedBusSimPins
|> Seq.skipWhile i2sSilence
|> Seq.take 3
```

A background thread running the simulation freely would give the same shape and cost determinism — `Sim` is single-threaded mutable state, so it would need a lock around every poke, and a test that races is worse than one that is verbose. Suspension gets the ergonomics without the race.

`streamThroughWith` adds injected backpressure, because a stage that behaves differently under stalls has a real defect — that is the shape the audio signal-shift bug lived in — and a check that only ever runs unstalled is checking the easy half.

### A design as data, and drawing one

| HDL | The design as something other than source |
|---|---|
| Chisel | FIRRTL and CIRCT's dialects are the design as data, for tools; viewers draw an elaborated circuit. The project ships no editor |
| SpinalHDL / HardCaml / Amaranth / Clash / Bluespec / Veryl | The netlist or RTL the compiler emits; no drawn form in the project |
| LiteX | An SoC is a Python description assembled from cores, with the interconnect generated |
| Vendor block editors, for scale | Vivado's IP Integrator and Intel's Platform Designer: components with typed interfaces, a connection per interface pair, the interconnect and its arbitration generated from what meets where. Platform Designer is the stated model for the canvas here |
| Graphical dataflow tools, for scale | Simulink with HDL Coder, LabVIEW FPGA: the diagram is the source |
| Warp 11 | **Experimental.** A design is also a file — boxes with ports and edges between ports — that elaborates through exactly the calls typed code makes: a box is its unit applied once, an edge is `connectAs`, edges that meet are a broadcast, a balance or an arbitrated merge, a unit with sockets connected to it is shared. The checks hold each drawn shape against a pipeline written by hand, byte for byte, and the export prints the typed F# and is compiled and compared. A node editor over it runs the design in the simulator behind the drawing |

The claim worth making is the narrow one: **the drawing is not a second
language.** It has no semantics of its own to drift from the library's,
because elaborating it is calling the library, and the bytes are compared.
What a drawn edge registers, how edges that meet are arbitrated and whether
a multiplier is shared are the same values typed code passes. The vendor
block editors are far more capable tools at their own job — whole systems,
catalogued IP, address maps; this is a view of one design's stream graph,
and the editor is early ([`docs/design-canvas.md`](design-canvas.md)).

### Boards, toolchains and the build

Where the board enters, how a design moves between boards, and what runs the vendor tool. This is the layer the release matrix — every example on every board — is built on, and the one the other entries mostly leave to the user or to a surrounding framework.

| HDL | The board, as the design sees it | The build |
|---|---|---|
| Chisel | No board layer in the language; the SoC frameworks around it (Rocket Chip, Chipyard's `fpga-shells`) carry per-board shells and constraints | The vendor flow, from the framework's scripts or yours |
| SpinalHDL | `SpinalConfig` carries device-level choices (reset kind, default clock); boards are the user's constraints and wrapper, or an SoC example's | Yours |
| HardCaml | None; `hardcaml_xilinx` wraps primitives | Yours |
| Amaranth | `amaranth-boards`: a platform class per board with its resources — pins, I/O standards, clocks — and `platform.request("led")` in the design; `amaranth.vendor` knows the Lattice, Xilinx, Intel and other toolchains | `platform.build()` runs the toolchain from the same program and returns the products |
| LiteX | A platform per board and a target per SoC; the SoC generator produces the interconnect, the CSR map, a BIOS and a host bridge (UART, Ethernet, PCIe) | The builder runs Yosys, Vivado or Quartus, and the field's broadest board catalogue |
| Clash, Bluespec, Veryl | None in the language; Bluespec's Connectal was a host-and-FPGA integration layer with board platforms | Yours |
| Warp 11 | A **board is data**: a record of facts — the part and what it holds (cells, multipliers, block RAM, a processing system), the clock, how the host reaches the design (an AXI-Lite aperture, a UART), how a bitstream is loaded, which pins carry which role, where a harness plugs in — kept as a JSON file or an F# value. A **design declares needs** (rows in and out, a value, an action, a bit, a table, a surface, a region of records) and never names a pin. A **mapping** binds the two: code beside the design where the design is code, a file beside it where the design is a file. A board on a toolchain the library knows is a file with no source change | `Build.write` derives the directory the board's toolchain builds from — the top, a PLL wrapper where the clock needs one, constraints, the flow, and on a Zynq the block design, overlay and packaging — and its `build.sh` ends with a **gate that reads the toolchain's own report**: resources used of the part's, the clock achieved against the target, and a refusal if a fact in the board file disagrees with what the tool says the part has |

Amaranth's platforms are the nearest thing, and the comparison is worth being exact about. Both put the board in a value a program builds from and run the toolchain from the same place. Amaranth's design asks the platform for a resource by name, so the design knows it is on a board with an LED; Warp 11's design declares a bit it reports and the mapping says whether that is an LED, a register, or both — the same source elaborates with no board at all for the simulator, and a board is added without touching it. The cost is the mapping, a record beside the design. LiteX goes further than either on the host side, generating a whole SoC with its CSR map and bridge; Warp 11 generates the register seam and the carriers for rows, not a processor.

**The memory's own facts are board facts too.** How long a burst is and how many ports a stream is spread over sit in the board's record beside its ports and their width, so they are in the mapping file and a design never states them; the host's tools read the resulting row and burst shape from the generated seam. Moving a design from one memory port to four is that one number ([above](#a-stream-through-memory-over-several-ports)).

Two things the carriers do that the table cannot show. **The same design moves between host transports**: rows through a Zynq's DDR on one board and frames on a UART beside the register map on another, with the host tools reading the shape from the generated seam, and the test is the same file in and the same bytes out on every board as in the simulator. And **a design's size is the design's, not the board's** — Mandelbrot's lanes and Life's world are parameters stated beside the design (`Chunked.lanes = 104`, `World.side = 64`), so moving a design to a smaller part is a board line and a size line, and a size the part cannot hold is refused by the gate with the tool's own numbers.

Measured, 2026-11: five boards (a KV260 through Vivado; an iCEBreaker, a Go Board and an Icepi Zero through yosys and nextpnr; a DE10-Lite through Quartus), every example in the release built for every board that holds it by naming the board, and every board that does not hold one saying so with the gate's number.

### Board and host integration

The part of the loop the other entries mostly consider out of scope — and, for a project whose stated goal is the distance from an idea to a thing running on a board, the part that matters most.

| HDL | From elaborated design to a program talking to silicon |
|---|---|
| Chisel / SpinalHDL / HardCaml / Clash / Veryl | Emit RTL; the vendor flow, the register map and the driver are yours. Register offsets are agreed by hand between HDL and host code |
| Amaranth | Same, unless you adopt **LiteX**, which is the field's strongest answer: a full SoC framework that generates the interconnect, a CSR map, and host-side access (plus LiteScope for capture) |
| Warp 11 | One declarative register map → the slave (AXI-Lite, or the same map over a UART) *and* the Rust seam the host reads. The generator writes the RTL and the seam into one build directory, and a host names that directory (`Connection`) and is handed the register window and the design's regions — a uio mapping and the host's memory, a serial line, or the simulator's bridge. A Rust runtime (`RegisterWindow` over `/dev/mem` mmap, `/dev/uioN` with blocking IRQ, udmabuf contiguous buffers, a GDMA bulk-read path worth 12–16× on large reads). Board daemons publish over Zenoh to a desktop GUI. The board binary is a cross-compiled `cargo build` (aarch64 musl); `xmutil` switches which bitstream is loaded |

The piece with the least prior art is what the runtime's `RegisterWindow` trait makes possible: **the same driver code runs against silicon and against the simulator**, because a register window can be backed by `/dev/mem` *or* by the cycle simulator driving the slave's `s_axi_*` pins through real five-channel handshakes. It goes one step further than that across the language seam — `FsSimWindow` spawns the F# project in a `simserve` mode and speaks a line protocol to it, so a Rust driver exercises an F#-elaborated design with **no board and no bitstream**, through the same handshakes it will use on hardware.

That is what makes a host-side bug cheap: the AXI rehearsal that replays every host action as a real transaction, reading frames back out of a fake DDR, is the same sequence the board driver runs, and it runs in a test.

Two honest limits. Boards are five and toolchains three — a Linux-class PS driving a PL slave over AXI on the KV260 through Vivado, a UART register link on three Lattice boards through the open flow and on a DE10-Lite through Quartus — described as data (a board file, a mapping) with the toolchain's flow generated from them and gated on its own report; place-and-route itself is not abstracted beyond that. And "the same driver against silicon and simulator" holds for the register map, the batch path and a design's regions: GEP's cluster runs one host program against the KV260, the Icepi over its link and the simulator.

## The WarpCPU shape — an architectural pattern, not a language feature

Everything above compares *primitives*. The most distinctive thing Warp 11 has
produced isn't a primitive, it's a repeatable **architecture** for accelerators,
arrived at by measurement on two unrelated workloads (Mandelbrot rendering and
genetic-programming search) and now the house shape for both. Calling it out here
because it's the part a prospective user would actually adopt, and because it's
the axis on which Warp 11 differs most from the field — the other HDLs give you
better primitives and leave the architecture to you.

**None of the three ingredients is novel on its own.** Barrel (C-slow) processors
are CDC-6600-era; Sun's Niagara shared one FPU across 8 barrel cores and the GPU
SM shares ~4 special-function units across ~32 lanes; performance counters are
older than that. The claim is narrower and, I think, defensible: *no surveyed HDL
makes this shape cheap to author, cheap to instrument, and cheap to re-size* — so
in practice you get it once, by hand, if you already knew to want it.

### 1. Barrel threading as the default answer to a slow cone

The pattern: pipeline the datapath deeply, then interleave N independent work
items round-robin so each item's next operation enters exactly as its previous one
exits. Latency is hidden, the pipe stays full, and the clock is set by one stage
rather than the whole cone.

The governing rule, worth stating because it decides every functional-unit design
in both projects: **latency costs threads, not throughput** — a fully pipelined
unit accepts work every cycle however deep it is, so pad short operators to match
the deepest and add threads. **Initiation interval > 1 costs throughput and
threads cannot fix it** — a structurally-occupied unit blocks the shared execute
slot, and a data-hazard cure doesn't touch a structural hazard.

Measured, on the same 4 DSPs:

| GEP evaluation datapath | clock (OOC, xck26) |
|---|---|
| combinational engine (~45 logic levels) | 80 MHz |
| ALU-pipelined (`GEP_ALU_PIPELINE_LATENCY = 4`) | 275 MHz |
| + registered SOURCE stage | **317 MHz** |

Issue→writeback latency is 7, hidden by 8 threads. The predicted ~4× clock, at
identical DSP cost. Mandelbrot's `mandelBarrelLane` is the same shape around a
4-stage `mandelStep` cone, built on `barrel mandelStepLatency nThreads`, which
refuses `nThreads <= latency` at elaboration.

The pattern's *negative* result is equally load-bearing and is why it's stated as
a principle rather than a preference: GEP's breeder is the one pod that stayed a
single-item 39-state FSM, and it is **11.2k LUT — 47% of the whole design — at
~63% busy, pinning the PL clock at ~130 MHz while the threaded lanes clear
252 MHz**. Monolithic single-item logic costs idle area *and* dead Fmax. (Honest
caveat: threading needs cross-item parallelism. The lanes have it — independent
fitness cases. The breeder's operators are sequential within one offspring and
mutate a buffer in place, so it can only be threaded *across* offspring, which is
genuinely hard and still open.)

| HDL | Support for this shape |
|---|---|
| SpinalHDL | Closest: an explicit pipelining API (`Stageable` / stage areas) plus automatic register-retiming phases. Aimed at classic in-order pipelines rather than thread interleaving. |
| Bluespec | A different answer to the same problem — guarded atomic actions let the compiler schedule concurrent rules, so keeping a datapath busy is the compiler's job. Arguably the most principled approach in the field. |
| Chisel | Manual. Rocket/BOOM contain hand-built pipelines; nothing in the stdlib generalizes them. |
| HardCaml / Amaranth / Clash / Veryl | Manual. |
| Warp 11 | The invariant and the carry chains are a stdlib entry (`barrel`); the control is manual — **but** the surrounding machinery (streams, replication, telemetry, a simulator fast enough to sweep shapes) is what makes it practical, and the pattern is documented with its measurements. |

**Being honest about the gap:** there is no `barrel(threads, body)` primitive.
What Mandelbrot's lane and GEP's engine share is in the stdlib as `barrel latency
threads`: the cone's depth stated once, `threads > latency` checked at
elaboration, and `Carry` delaying a thread's context by exactly that depth. The
control is not — Mandelbrot free-runs its turn counter and refills empty slots at
issue, GEP nests thread inside program counter inside case-wave under a
six-state scheduler — and a shape that covered both would be a parameter list,
not an abstraction. A third barrel design is what would settle it.

**One family of that control is a stdlib entry: the ring lane** (`Ring.lane`).
Where a job is a run of elements, each worked on until it says it is finished,
the pipeline's own registers are where elements wait: the arithmetic is cut by
registers and joined end to start, so as many elements as there are registers go
round at once and what is between them works every cycle. A design states what
an element is, how one starts, and a lap as `Ring.stage … |> Ring.cut n pins |>
Ring.finish …`; every register of the arithmetic is one a `cut` asked for. The
lane brings the control: taking a job, issuing its elements, putting the next
element where a finished one was in the same cycle, and gathering results into
cells that leave in order though elements finish in any. It does not cover a
barrel whose state lives in a memory beside the cone, or GEP's nested scheduler.

### 2. Scaling as a number you edit

The WarpCPU shape is a **rate-matched hierarchy of work queues with barrel
processors at the leaves**, where every stage type scales independently — including
to zero — as an elaboration decision:

```
fillers ──queue──▶ breeders ──queue──▶ eval lanes ──interleave──▶ threads ──issue──▶ FUs
```

Each ratio is sized by `service_time × frequency`. Three properties fall out:

- **Replication is one integer.** `Stream.farm n worker` instantiates n
  copies, dispatches into them, and merges their results, so lane count is a
  number you tune. `Chunked.lanes = 104` is the whole knob for
  "fill 100% of the chip's 1,248 DSPs" — each lane is a fixed 12-DSP quantum.
- **The fan gets the right topology for free.** Above `fanFlatMax` lanes the
  farm builds the ~√N registered dispatch/merge tree, which is what took MandelPod from ~106 MHz to
  166 MHz, so scaling up doesn't quietly reintroduce the fan-out wall.
- **Per-operator placement is a knob, not a redesign.** An operator can be
  **absent** (not in the function set → elides from the bitstream entirely,
  e.g. `withDiv = false`), **resident** (one instance per lane), or **pooled**
  (`warpFu` wraps any fixed-latency II=1 unit into an N-requester shared pod
  *without modifying the unit* — round-robin arbiter → the unchanged core → a
  matched tag delay-line → response demux). Moving an operator is a rebuild.

And the measured rule for choosing, which is the sort of thing you only learn by
building it both ways: **pooling a cheap FU is a mistake.** GEP's divider is
697 LUT — 5.6% of the design for all 8 lanes — and pooling it *cost 44–118%
throughput* while saving nothing on the binding resource, because dividers are
DSP/BRAM-heavy and both were abundant. Pooling pays only for units that are big
**and** rare, which is what the transcendentals will be.

Chisel's rocketchip-diplomacy is the field's most developed answer to
parameterized assembly — negotiated parameters across a hierarchy — and is more
general than anything here. The difference is scope: diplomacy negotiates *bus
and address* parameters for SoC construction; this is about sizing *compute pods*
against each other from measured service times.

### 3. Telemetry as a first-class output, readable in simulation

The part with the least prior art in the surveyed HDLs. Counters are authored in
HDL, so **the same registers serve both worlds**: the simulator peeks them while
tuning, and the board reads them over AXI-Lite through the generated layout.

- `streamProbe name s` puts two saturating counters on any link —
  `blocked` (`valid && !ready`, consumer too slow) and `starved`
  (`ready && !valid`, producer too slow). That pair localizes a bottleneck to a
  specific link and names the fix.
- GEP's cluster exposes ~20 aggregate counters plus a **per-breeder and per-lane
  busy-cycle block**, generated by a loop over `roField(...)`, so utilization is
  visible per unit rather than in aggregate.

What this buys is a development loop the field doesn't offer. Finding where a
64-lane pod stalls conventionally costs a synthesis run and a timing report;
here it costs a `tick` and a `peek`. Concretely, telemetry — not intuition — has
re-ranked GEP's roadmap twice:

| reading | what it forced |
|---|---|
| fill 95.4% busy, lanes 75%, one breeder at 2.3% | the wall was the serial dispatcher, not lane count — dispatch de-serialization jumped the queue ahead of FU scaling |
| after that fix: fill 59.0%, lanes 96.9% | the wall had *moved* to eval capacity, so lane scaling paid again |
| flat 71 cyc/offspring across 6×12 and 8×16, fill saturated ~77%, breeders 29–39% idle | a single dispatcher cannot feed 6–8 breeders; warping it restored linear throughput-per-area (8×16 went 71 → 40) |

The last row came from the shape sweep (`Warp11.Gep -- sweep`), which sweeps breeders × lanes × fillers
**in simulation**, with a per-shape hardware-vs-software divergence oracle, and
picks the bitstream shape before Vivado runs at all. That is the payoff of a
cycle-based simulator fast enough to be a design tool rather than only a check —
and of instrumentation that exists in the design rather than in the testbench.

Two caveats on the claim. Every HDL can hand-write a counter; nothing here is
unreachable elsewhere. And this is measured on one chip (KV260 / ZU5EV) by one
developer, so the *thresholds* (`fanFlatMax`, the pooling rule, filler counts)
are calibrated to that target, not established generally.

## Where Warp 11 sits

**Strong at:**
- **The whole loop, on real silicon.** Three non-trivial accelerators on a $300 KV260, each authored entirely in the DSL with Vivado only as the place-and-route backend:
  - [**Mandelbrot**](../hdl/Warp11.Mandelbrot/README.md) — 1400×800 / 256 iterations in **4.34 ms (258 Mpx/s)** — about 723,500 cycles — at 104 barrel lanes filling **100% of the chip's 1,248 DSPs** at 166.67 MHz. Beats a vectorized numpy on an M4 Max end-to-end by 124×, and DuckDB by 255×.
  - **GEP symbolic regression** — the *whole* generation loop (selection, breeding, Karva compilation, fitness) in fabric, bit-exact against a software twin. Solved Feynman I.12.2 exactly on silicon; the cluster runs 512/512 offspring bit-exact at 0.85 µs/offspring.
  - [**Game of Life**](../hdl/Warp11.GoL/README.md) — 64×64 at 166.67 MHz, the whole grid in one cycle: **167M generations/s**, CONFLATE/N=3 triple-buffered into PS DDR for tear-free display.
- **Board and host integration as a first-class concern.** One declarative register map produces the slave *and* the driver's constants; the same driver code runs against `/dev/mem` and against the simulator, across the language seam. [Section above.](#board-and-host-integration) The caveat is the second toolchain, and it is smaller than it sounds: designing, simulating, debugging and emitting Verilog need .NET alone — Rust enters only when you deploy to a board. Every entry here needs a host-language toolchain plus the vendor flow, so the marginal cost is one more, paid at the point you have hardware in hand rather than at the front door. Against the HDLs surveyed that is the price of a capability they do not offer at all; against **LiteX**, which generates a CSR map and host-side access from Python end to end, it is a real comparative cost.
- **Boards as data, and the build derived from them.** A design declares needs, a board is a record of facts (a value or a file), a mapping binds them, and the directory the toolchain builds from — with its gate reading the tool's own report — is written from the three. Five boards and three toolchains at 0.1.0, every example on every board that holds it, and a board on a known toolchain added with no source change. [Section above.](#boards-toolchains-and-the-build)
- **The step-through debugger.** Watch lists, memory windows, breakpoints written as expressions over the design's own signals, and state machines that read as their state names — attachable to the session an application is already driving. [Section above.](#interactive-debugging)
- **Memory as a stream, at the ports' rate.** A design declares rows in and rows out; the mapping says the host's memory, how long a burst is and how many ports; the generated top reaches 98% of one port's ceiling and adds four ports almost in full, with the design and the host unchanged — measured on a KV260, byte-identical to the simulator. [Section above.](#a-stream-through-memory-over-several-ports)
- **Structure decided by the parent.** What a connection registers, how streams that meet are arbitrated, how many copies of a unit there are and whether a multiplier is shared are values the instantiating module passes; the module below does not change and does not know. The same values are what a drawn design's edges carry.
- **The stream connect layer.** One connect call for every fan shape, with the measured timing fix (~√N registered tree) chosen by size, and exactly-once consumption checked at elaboration. See [`docs/streams.md`](streams.md).
- **The WarpCPU accelerator shape** — barrel-threaded compute pods, rate-matched and independently scalable, with in-HDL telemetry that reads the same in simulation and on silicon. Not a language feature and not novel in its parts, but the surrounding machinery makes it cheap to author and re-size, which is what the other HDLs leave to you. [Section above.](#the-warpcpu-shape--an-architectural-pattern-not-a-language-feature)
- **The differential oracle as a working discipline.** F# simulator ↔ emitted Verilog ↔ Verilator agree cycle-by-cycle across every design, every run. It has caught emitter bugs on first contact repeatedly, and it is what makes large internal changes (an 11× simulator rewrite) safe to make at all.
- **Correctness that is unrepresentable-by-construction rather than documented.** One driver per signal, one declaration per name, width checks gating emission, reserved words rejected, streams consumed exactly once — each from a real bug that was legal Verilog. [Section above.](#elaboration-time-checks)
- **One numeric layer over a width-only IR.** Width, fraction bits and signedness live in a single format, so signed and unsigned integers and signed and unsigned fixed point are one type, and the five sign-dependent primitives are chosen by the format rather than by the call site. A Q4.28 × Q4.28 product is Q8.56 by construction, and a format mismatch is an elaboration error rather than a silent rescale. This was a units-of-measure type until 2026-08-15, when the measure was retired in favour of a format record checked at elaboration; the retirement emitted byte-identical Verilog across all six design projects.
- **A domain library at all.** The audio chain — biquad EQ with the RBJ cookbook, FIR, compressor, limiter, gain, tone generation, I2S in and out — is the kind of thing the field leaves to application code. SpinalHDL's `spinal.lib.graphic` is video *timing*, SpinalCrypto is a separate companion repo, and Jane Street's JPEG decoder is a standalone project; nobody ships DSP blocks in-library. This is an axis rather than a scoreboard — nothing here says the others should — but if you want working, oracle-tested signal processing rather than the parts to build it from, this is unusual.

**Weak at:**
- **No model checker.** `assert` exists and is checked in simulation and under Verilator, but nothing proves a property for *all* inputs, and `assume` — which a solver needs and simulation cannot use — is deliberately absent until one arrives. The field's clearest remaining advantage.
- **A short list of things to plug into.** AXI4-Lite from the register map, AXI4 master read and write, a UART register link, I2S and PDM in and out — where SpinalHDL ships AXI4/AXI4-Lite/AXI4-Stream, AHB-Lite, APB3, Wishbone, TileLink and BMB plus UART/I2C/SPI/JTAG, and LiteX brings DRAM, Ethernet, PCIe and SATA controllers. This is about the hardware edges, not the library as a whole — the audio chain and the stream connect layer are deep.
- **Three toolchains and five boards**, where Amaranth's vendor layer and LiteX's board catalogue each cover far more. A part on a toolchain the library does not know is source, not a file ([how to add a toolchain](add-a-toolchain.md)). GEP's cluster, its memory a set of regions, runs on the KV260 and at one breeder and one lane on the Icepi; one breeder exceeds the iCE40 parts.
- **Clock domains are new.** A default clock plus declared domains, checked crossings and a CDC stdlib landed late in 2026; the audio tops use them, and the differential covers them, but no large design has been written across several yet.
- **No minimiser for a decode table.** Chisel's `decode` turns a truth table of don't-care patterns into minimized logic. Here `bitPattern` and `matches` give the patterns, a decoder is the ladder it is written as, and the minimising is left to synthesis.
- **No conditional stream routing, no `Fragment`-style packetization.** `Flow[T]` exists for a producer that cannot be stopped, and crosses a clock domain as a stream through `asyncFifo`; what is missing is SpinalHDL's vocabulary above it — `Fragment` for packets, `StreamDemux` keyed on the payload — which a design here writes as the muxes it is.

**At parity with the field:**
- Typed IO / bundles, and ahead on call-site invariance and Q-format typing.
- Memory primitives (BRAM-shaped, clean, Vivado infers correctly).
- Multi-module hierarchy + Verilog emission quality.
- Ready/valid streaming and arbitration.

The WarpCPU shape is documented in depth where it is built — the barrel
datapath and the pod/wormhole cluster in
[`Warp11.Gep`](../hdl/Warp11.Gep/README.md), the barrel-threaded lane in
[`Warp11.Mandelbrot`](../hdl/Warp11.Mandelbrot/README.md). The stack's own docs
are [`hdl/README.md`](../hdl/README.md) (the DSL and everything above it) and
[`runtime/README.md`](../runtime/README.md) (the runtime).

Sources:
- [Barrel processor (CDC 6600 lineage)](https://en.wikipedia.org/wiki/Barrel_processor) and [C-slow retiming](https://en.wikipedia.org/wiki/C-slowing) — the prior art the barrel lanes are an instance of
- [UltraSPARC T1 (Niagara)](https://en.wikipedia.org/wiki/UltraSPARC_T1) — 8 barrel cores sharing one FPU, the shared-FU precedent
- [Chisel - chipsalliance/chisel](https://github.com/chipsalliance/chisel)
- [Chisel docs](https://www.chisel-lang.org/docs)
- [SpinalHDL docs](https://spinalhdl.github.io/SpinalDoc-RTD/master/index.html)
- [SpinalHDL Stream library](https://spinalhdl.github.io/SpinalDoc-RTD/master/SpinalHDL/Libraries/stream.html)
- [HardCaml on GitHub](https://github.com/janestreet/hardcaml)
- [Jane Street: Growing the Hardcaml toolset](https://blog.janestreet.com/growing-the-hardcaml-toolset-index/)
- [Amaranth language & toolchain](https://amaranth-lang.org/docs/amaranth/latest/intro.html)
- [Amaranth on GitHub](https://github.com/amaranth-lang/amaranth)
- [Clash compiler](https://clash-lang.org/)
- [Bluespec Compiler (BSC)](https://github.com/B-Lang-org/bsc)
- [Bluespec - Wikipedia](https://en.wikipedia.org/wiki/Bluespec)
- [Veryl language](https://veryl-lang.org/)
- [Veryl paper (arxiv)](https://arxiv.org/pdf/2411.12983)
- [LiteScope — embedded FPGA logic analyzer](https://github.com/enjoy-digital/litescope) and [using it to debug a LiteX SoC](https://github.com/enjoy-digital/litex/wiki/Use-LiteScope-To-Debug-A-SoC) — the closest prior art for in-design telemetry and generated host-side access
- [HGDB: Bringing Source-Level Debugging Frameworks to Hardware Generators (arxiv)](https://arxiv.org/pdf/2203.05742) and [libhgdb](https://pypi.org/project/libhgdb/) — the most ambitious hardware-debugger work, and more capable than Warp 11's on every axis except being packaged with the toolkit
- [Treadle (Chisel's interactive simulator REPL)](https://github.com/chipsalliance/treadle) — prior art for step-through simulation from a host-language debugger
- [Amaranth simulator docs](https://amaranth-lang.org/docs/amaranth/latest/simulator.html)
- [LiteDRAM](https://github.com/enjoy-digital/litedram) — the crossbar of user ports and the DMA frontends: the nearest prior art for a stream to and from memory
- [SpinalHDL AXI4 library](https://spinalhdl.github.io/SpinalDoc-RTD/dev/SpinalHDL/Libraries/Bus/amba4/axi4.html) and [its API](https://spinalhdl.github.io/SpinalHDL/dev/spinal/lib/bus/amba4/axi/index.html) — the crossbar factory and the read-only / write-only arbiters
- [Zynq UltraScale+ Processing System product guide (PG201), Slave Interface](https://docs.amd.com/r/3.4-English/pg201-zynq-ultrascale-plus-processing-system/Slave-Interface) and [Traffic Shaping of HP Ports on Zynq UltraScale+](https://xilinx-wiki.atlassian.net/wiki/spaces/A/pages/688128001/Traffic+Shaping+of+HP+Ports+on+Zynq+UltraScale) — the ports the multi-port measurements are of
- [Kria K26 SOM data sheet (DS987)](https://www.sundance.com/wp-content/uploads/docs/k26-som-Data-Sheet.pdf) — the memory behind them
