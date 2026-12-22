// Copyright (C) 2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/arith/hazard3_onehot_priority.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.OnehotPriority

open Warp11

type Io = { req: Expr; gnt: Expr }

let hazard3_onehot_priority (W_REQ: int) (HIGHEST_WINS: bool) =
    let all = (1UL <<< W_REQ) - 1UL

    defModule
        $"hazard3_onehot_priority__W_REQ%d{W_REQ}_HIGHEST_WINS%d{if HIGHEST_WINS then 1 else 0}"
        (fun p ->
            { req = p.inPort "req" W_REQ
              gnt = p.outPort "gnt" W_REQ })
        (fun (io: Io) ->
            let gnt i =
                // The requests that beat request i: those above it, or those below.
                let ahead = if HIGHEST_WINS then (all <<< (i + 1)) &&& all else (1UL <<< i) - 1UL
                slice i i io.req &&& bnot (anyBitSet (io.req &&& lit ahead W_REQ))

            catAll [ for i in W_REQ - 1 .. -1 .. 0 -> gnt i ] ==> io.gnt)
