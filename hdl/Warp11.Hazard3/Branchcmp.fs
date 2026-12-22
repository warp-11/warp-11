// Copyright (C) 2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/arith/hazard3_branchcmp.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.Branchcmp

open Warp11

type Io =
    { cir: Expr
      op_a: Expr
      op_b: Expr
      cmp: Expr }

// The branch decision path through the ALU is slow because:
//
// - Sees immediates and PC on its inputs, as well as regs
// - Add/sub rather than just add (with complex decode of the sub condition)
// - 2 extra mux layers in front of adder if Zba extension is enabled
//
// So there is sometimes timing benefit to a dedicated branch comparator.
let hazard3_branchcmp =
    defModule
        "hazard3_branchcmp"
        (fun p ->
            { cir = p.inPort "cir" 32
              op_a = p.inPort "op_a" W_DATA
              op_b = p.inPort "op_b" W_DATA
              cmp = p.outPort "cmp" 1 })
        (fun (io: Io) ->
            let diff = wire "diff" W_DATA
            io.op_a - io.op_b ==> diff

            // funct3 instruction
            // ------------------
            // 000    BEQ
            // 001    BNE
            // 100    BLT
            // 101    BGE
            // 110    BLTU
            // 111    BGEU
            let cmp_is_unsigned = slice 13 13 io.cir
            let sign value = slice (W_DATA - 1) (W_DATA - 1) value

            let lt = mux (eq (sign io.op_a) (sign io.op_b)) (sign diff) (mux cmp_is_unsigned (sign io.op_b) (sign io.op_a))

            mux (slice 14 14 io.cir) lt (bnot (eq io.op_a io.op_b)) ==> io.cmp)
