// Copyright (C) 2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/arith/hazard3_onehot_encode.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.OnehotEncode

open Warp11

type Io = { req: Expr; gnt: Expr }

let hazard3_onehot_encode (W_REQ: int) =
    let W_GNT = ceilLog2 W_REQ

    defModule
        $"hazard3_onehot_encode__W_REQ%d{W_REQ}"
        (fun p ->
            { req = p.inPort "req" W_REQ
              gnt = p.outPort "gnt" W_GNT })
        (fun (io: Io) ->
            [ for i in 0 .. W_REQ - 1 -> fill W_GNT (slice i i io.req) &&& lit (uint64 i) W_GNT ]
            |> List.reduce (|||)
            ==> io.gnt)
