// Copyright (C) 2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/arith/hazard3_onehot_priority_dynamic.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.OnehotPriorityDynamic

open Warp11

type Io = { pri: Expr; req: Expr; gnt: Expr }

/// `PRIORITY_HIGHEST_WINS`: the numerically highest level has the greatest
/// priority, otherwise the lowest. `TIEBREAK_HIGHEST_WINS`: the
/// highest-numbered request at that level wins, otherwise the lowest.
let hazard3_onehot_priority_dynamic
    (W_REQ: int)
    (N_PRIORITIES: int)
    (PRIORITY_HIGHEST_WINS: bool)
    (TIEBREAK_HIGHEST_WINS: bool)
    =
    let W_PRIORITY = ceilLog2 N_PRIORITIES
    let digit (value: bool) = if value then 1 else 0

    defModule
        $"hazard3_onehot_priority_dynamic__W_REQ%d{W_REQ}_N_PRIORITIES%d{N_PRIORITIES}_PRIORITY_HIGHEST_WINS%d{digit PRIORITY_HIGHEST_WINS}_TIEBREAK_HIGHEST_WINS%d{digit TIEBREAK_HIGHEST_WINS}"
        (fun p ->
            { pri = p.inPort "pri" (W_REQ * W_PRIORITY)
              req = p.inPort "req" W_REQ
              gnt = p.outPort "gnt" W_REQ })
        (fun (io: Io) ->
            // 1. Stratify requests according to their level
            let req_stratified =
                [ for i in 0 .. N_PRIORITIES - 1 ->
                      let level = wire $"req_stratified_%d{i}" W_REQ

                      catAll
                          [ for j in W_REQ - 1 .. -1 .. 0 ->
                                slice j j io.req
                                &&& eq (slice (W_PRIORITY * j + W_PRIORITY - 1) (W_PRIORITY * j) io.pri) (uint64 i) ]
                      ==> level

                      level ]

            let level_has_req = wire "level_has_req" N_PRIORITIES
            catAll [ for level in List.rev req_stratified -> anyBitSet level ] ==> level_has_req

            // 2. Select the highest level with active requests
            let active_layer_sel = wire "active_layer_sel" N_PRIORITIES

            let prisel_layer =
                (OnehotPriority.hazard3_onehot_priority N_PRIORITIES PRIORITY_HIGHEST_WINS).NewNamed "prisel_layer"

            level_has_req ==> prisel_layer.req
            prisel_layer.gnt ==> active_layer_sel

            // 3. Mask only those requests at this level
            let reqs_from_highest_layer = wire "reqs_from_highest_layer" W_REQ

            [ for i, level in List.indexed req_stratified -> level &&& fill W_REQ (slice i i active_layer_sel) ]
            |> List.reduce (|||)
            ==> reqs_from_highest_layer

            // 4. Do a standard priority select on those requests as a tie break
            let prisel_tiebreak =
                (OnehotPriority.hazard3_onehot_priority W_REQ TIEBREAK_HIGHEST_WINS).NewNamed "prisel_tiebreak"

            reqs_from_highest_layer ==> prisel_tiebreak.req
            prisel_tiebreak.gnt ==> io.gnt)
