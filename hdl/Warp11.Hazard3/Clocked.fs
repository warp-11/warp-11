[<AutoOpen>]
module Warp11.Hazard3.Clocked

open Warp11

/// The former for every module of the port with state: upstream's pins,
/// `clk` and an active-low `rst_n`. The reset is synchronous here where
/// upstream's is asynchronous (`notes/HAZARD3_PORT.md`, fork 1).
let defClocked name (io: Ports -> 'io) (body: 'io -> unit) =
    defModuleClocked
        { clockPort = "clk"
          resetPort = "rst_n"
          resetActiveLow = true }
        name
        io
        body

/// A value given upstream's name for it, so that it can be sliced and so
/// that it is found by that name in a waveform.
let named (name: string) (value: Expr) =
    let signal = wire name (typeOf value)
    value ==> signal
    signal
