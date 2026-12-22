// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/arith/hazard3_mul_fast.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.MulFast

open Warp11

type Io =
    { op: Expr
      op_vld: Expr
      op_a: Expr
      op_b: Expr
      result: Expr
      result_vld: Expr }

// MUL-only (cfg: MUL_FAST) and MUL/MULH/MULHU/MULHSU (cfg: MUL_FAST &&
// MULH_FAST) are handled by different circuits. In either case it's a simple
// behavioural multiply, and we rely on inference to get good performance on
// FPGA.
let hazard3_mul_fast (config: Config) =
    if config.MULH_FAST && not config.MUL_FAST then
        failwith "hazard3_mul_fast: MULH_FAST requires that MUL_FAST is also set."

    if config.MUL_FASTER && not config.MUL_FAST then
        failwith "hazard3_mul_fast: MUL_FASTER requires that MUL_FAST is also set."

    let XLEN = W_DATA

    defClocked
        "hazard3_mul_fast"
        (fun p ->
            { op = p.inPort "op" W_MULOP
              op_vld = p.inPort "op_vld" 1
              op_a = p.inPort "op_a" W_DATA
              op_b = p.inPort "op_b" W_DATA
              result = p.outPort "result" W_DATA
              result_vld = p.outPort "result_vld" 1 })
        (fun (io: Io) ->
            // Latency of 1:
            let result_vld_r = regBit "result_vld_r"
            io.op_vld ==> result_vld_r
            result_vld_r ==> io.result_vld

            // This pipestage is folded into the front of the DSP tiles on
            // UP5k. Note the intention is to register the bypassed core regs
            // at the end of X (since bypass is quite slow), then perform
            // multiply combinatorially in stage M, and mux into MW result
            // register.
            let held (name: string) (value: Expr) =
                if config.MUL_FASTER then
                    named name value
                else
                    let register = regNoReset name (width value)
                    If io.op_vld (fun () -> value ==> register)
                    register

            let op_a_r = held "op_a_r" io.op_a
            let op_b_r = held "op_b_r" io.op_b

            if not config.MULH_FAST then
                // Fast MUL only
                let product = named "product" (op_a_r * op_b_r)
                slice (XLEN - 1) 0 product ==> io.result
            else
                // Fast MUL/MULH/MULHU/MULHSU
                let op_r = held "op_r" io.op
                let op_a_signed = named "op_a_signed" (eq op_r M_OP_MULH ||| eq op_r M_OP_MULHSU)
                let op_b_signed = named "op_b_signed" (eq op_r M_OP_MULH)
                let sign value = slice (XLEN - 1) (XLEN - 1) value

                let op_a_sext = named "op_a_sext" (cat (fill XLEN (sign op_a_r &&& op_a_signed)) op_a_r)
                let op_b_sext = named "op_b_sext" (cat (fill XLEN (sign op_b_r &&& op_b_signed)) op_b_r)

                // Upstream's product is cut to twice XLEN by the wire it is
                // given to; a product here is as wide as its operands
                // together, and the cut is a slice.
                let product = named "product" (op_a_sext * op_b_sext)
                let result_full = named "result_full" (slice (2 * XLEN - 1) 0 product)

                mux (eq op_r M_OP_MUL) (slice (XLEN - 1) 0 result_full) (slice (2 * XLEN - 1) XLEN result_full)
                ==> io.result)
