// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/arith/hazard3_shift_barrel.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.ShiftBarrel

open Warp11

type Io =
    { din: Expr
      shamt: Expr
      right_nleft: Expr
      rotate: Expr
      arith: Expr
      dout: Expr }

// Implement the three shifts (left logical, right logical, right arithmetic)
// using a single log-type barrel shifter. Around 240 LUTs for 32 bits.
// (7 layers of 32 2-input muxes, some extra LUTs and LUT inputs used for arith)
let hazard3_shift_barrel (config: Config) =
    defModule
        "hazard3_shift_barrel"
        (fun p ->
            { din = p.inPort "din" W_DATA
              shamt = p.inPort "shamt" W_SHAMT
              right_nleft = p.inPort "right_nleft" 1
              rotate = p.inPort "rotate" 1
              arith = p.inPort "arith" 1
              dout = p.outPort "dout" W_DATA })
        (fun (io: Io) ->
            let din_rev = wire "din_rev" W_DATA
            mux io.right_nleft (reverse io.din) io.din ==> din_rev

            let sext = wireBit "sext"
            io.arith &&& slice 0 0 din_rev ==> sext

            // One layer a bit of the amount; upstream's one variable written
            // over in a loop is a wire a layer here.
            let layer (shift_accum: Expr) (i: int) =
                let by = 1 <<< i
                let next = wire $"shift_accum_%d{i}" W_DATA
                let shifted = cat (slice (W_DATA - 1 - by) 0 shift_accum) (lit 0UL by)
                let filled = fill W_DATA sext &&& lit ((1UL <<< by) - 1UL) W_DATA

                let rotated =
                    if config.EXTENSION_ZBB then
                        fill W_DATA io.rotate
                        &&& cat (lit 0UL (W_DATA - by)) (slice (W_DATA - 1) (W_DATA - by) shift_accum)
                    else
                        lit 0UL W_DATA

                mux (slice i i io.shamt) (shifted ||| filled ||| rotated) shift_accum ==> next
                next

            let shift_accum = List.fold layer din_rev [ 0 .. W_SHAMT - 1 ]
            mux io.right_nleft (reverse shift_accum) shift_accum ==> io.dout)
