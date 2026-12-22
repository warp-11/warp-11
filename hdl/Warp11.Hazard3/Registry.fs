/// The port as something the debugger can be opened on: a CPU on the
/// benchmarks' bench with a program already in its memory, so that stepping
/// shows instructions going down the pipeline. `Warp11.Hazard3.App` is the
/// window.
module Warp11.Hazard3.Registry

open Warp11
open Warp11.Catalog

/// Where the program is, what is being decoded, what was last worked out,
/// and whether the program has answered.
let private watched =
    [ "cpu_core_d_pc"; "cpu_core_fd_cir"; "cpu_core_xm_result"; "finished"; "answer" ]

let private words = 1024

let private onBench (label: string) (config: Config) =
    entry label (nameof Bench.bench) (fun () -> (Bench.bench config words Bench.sumProgram).def)
    |> watching watched

/// Each with `Bench.sumProgram`: ten to one added up, the answer 55 after
/// forty cycles. Upstream's `default` resets to an address its testbench
/// has memory at; here it starts at zero, where the bench's is.
let catalog =
    designs
        [ onBench "Hazard3, RV32I" benchRv32i
          onBench "Hazard3, RV32IM" benchRv32im
          onBench "Hazard3, upstream's default configuration" { upstreamDefault with RESET_VECTOR = 0UL } ]
