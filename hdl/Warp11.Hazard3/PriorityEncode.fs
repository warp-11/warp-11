// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/arith/hazard3_priority_encode.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.PriorityEncode

open Warp11

type Io = { req: Expr; gnt: Expr }

let hazard3_priority_encode (W_REQ: int) (HIGHEST_WINS: bool) =
    let W_GNT = ceilLog2 W_REQ

    defModule
        $"hazard3_priority_encode__W_REQ%d{W_REQ}_HIGHEST_WINS%d{if HIGHEST_WINS then 1 else 0}"
        (fun p ->
            { req = p.inPort "req" W_REQ
              gnt = p.outPort "gnt" W_GNT })
        (fun (io: Io) ->
            let gnt_onehot = wire "gnt_onehot" W_REQ

            let priority_u = (OnehotPriority.hazard3_onehot_priority W_REQ HIGHEST_WINS).NewNamed "priority_u"
            io.req ==> priority_u.req
            priority_u.gnt ==> gnt_onehot

            let encode_u = (OnehotEncode.hazard3_onehot_encode W_REQ).NewNamed "encode_u"
            gnt_onehot ==> encode_u.req
            encode_u.gnt ==> io.gnt)
