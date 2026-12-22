// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/arith/hazard3_muldiv_seq.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.MuldivSeq

open Warp11

type Io =
    { op: Expr
      op_vld: Expr
      op_rdy: Expr
      op_kill: Expr
      op_a: Expr
      op_b: Expr
      /// mulh* or rem*
      result_h: Expr
      /// mul or div*
      result_l: Expr
      result_vld: Expr }

// Combined multiply/divide/modulo circuit. All operations performed at 1 bit
// per clock; aiming for minimal resource usage on iCE40 FPGA. Optionally the
// circuit can be unrolled for slightly higher performance.
//
// When op_kill is high, the current calculation halts immediately. op_vld can
// be asserted on the same cycle, and the new calculation begins without
// delay, regardless of op_rdy. This may be used by the processor on e.g.
// mispredict or trap.
//
// The actual multiply/divide hardware is unsigned. We handle signedness at
// input/output.
let hazard3_muldiv_seq (config: Config) =
    let MULDIV_UNROLL = config.MULDIV_UNROLL

    if MULDIV_UNROLL <= 0 || MULDIV_UNROLL &&& (MULDIV_UNROLL - 1) <> 0 then
        failwith "hazard3_muldiv_seq: MULDIV_UNROLL must be a positive power of 2"

    let XLEN = W_DATA
    let W_CTR = ceilLog2 (XLEN + 1)

    defClocked
        "hazard3_muldiv_seq"
        (fun p ->
            { op = p.inPort "op" W_MULOP
              op_vld = p.inPort "op_vld" 1
              op_rdy = p.outPort "op_rdy" 1
              op_kill = p.inPort "op_kill" 1
              op_a = p.inPort "op_a" W_DATA
              op_b = p.inPort "op_b" W_DATA
              result_h = p.outPort "result_h" W_DATA
              result_l = p.outPort "result_l" W_DATA
              result_vld = p.outPort "result_vld" 1 })
        (fun (io: Io) ->
            let high value = slice (2 * XLEN - 1) XLEN value
            let low value = slice (XLEN - 1) 0 value
            let top value = slice (width value - 1) (width value - 1) value

            // ----------------------------------------------------------------
            // Operation decode, operand sign adjustment

            // On the first cycle, op_a and op_b go straight through to the
            // accumulator and the divisor/multiplicand register. They are
            // then adjusted in-place on the next cycle. This allows the same
            // circuits to be reused for sign adjustment before output (and
            // helps input timing).

            let op_r = reg "op_r" W_MULOP
            let accum = reg "accum" (2 * XLEN)
            let op_b_r = reg "op_b_r" XLEN
            let op_a_neg_r = regBit "op_a_neg_r"
            let op_b_neg_r = regBit "op_b_neg_r"

            let op_a_signed =
                named "op_a_signed" (eq op_r M_OP_MULH ||| eq op_r M_OP_MULHSU ||| eq op_r M_OP_DIV ||| eq op_r M_OP_REM)

            let op_b_signed = named "op_b_signed" (eq op_r M_OP_MULH ||| eq op_r M_OP_DIV ||| eq op_r M_OP_REM)

            let op_a_neg = named "op_a_neg" (op_a_signed &&& slice (XLEN - 1) (XLEN - 1) accum)
            let op_b_neg = named "op_b_neg" (op_b_signed &&& top op_b_r)

            // Non-divide parts of the circuit should be constant-folded if all
            // the MUL operations are handled by the fast multiplier
            let is_div = named "is_div" (if config.MUL_FAST && config.MULH_FAST then lit 1UL 1 else slice 2 2 op_r)

            // Controls for modifying sign of all/part of accumulator
            let accum_neg_l = wireBit "accum_neg_l"
            let accum_inv_h = wireBit "accum_inv_h"
            let accum_incr_h = wireBit "accum_incr_h"

            // ----------------------------------------------------------------
            // Arithmetic circuit

            let addend = named "addend" (cat (cat (is_div &&& anyBitSet op_b_r) op_b_r) (lit 0UL (XLEN - 1)))

            // Multiply/divide iteration layers. Upstream's variables written
            // over in a loop are a wire a layer here.
            let layer (accum_next: Expr) (i: int) =
                let shift_tmp =
                    named $"shift_tmp_%d{i}" (mux is_div accum_next (cat (lit 0UL 1) (slice (2 * XLEN - 1) 1 accum_next)))

                let addsub_tmp = named $"addsub_tmp_%d{i}" (shift_tmp + addend)
                let no_borrow = bnot (top addsub_tmp)

                let taken =
                    named $"accum_taken_%d{i}" (mux (mux is_div no_borrow (slice 0 0 accum_next)) addsub_tmp shift_tmp)

                named $"accum_next_%d{i}" (mux is_div (cat (slice (2 * XLEN - 2) 0 taken) no_borrow) taken)

            let iterated = List.fold layer accum [ 0 .. MULDIV_UNROLL - 1 ]

            // Alternative path for negation of all/part of accumulator
            let negated_l = named "negated_l" (cat (lit 0UL 1) (bnot (low accum)) + 1UL)
            let neg_l_borrow = named "neg_l_borrow" (accum_neg_l &&& top negated_l)

            let adjusted_h =
                named "adjusted_h" ((high accum ^^^ fill XLEN accum_inv_h) + cat (lit 0UL (XLEN - 1)) accum_incr_h)

            let accum_next =
                named
                    "accum_next"
                    (cat
                        (mux (accum_incr_h ||| accum_inv_h) adjusted_h (high iterated))
                        (mux accum_neg_l (low negated_l) (low iterated)))

            // ----------------------------------------------------------------
            // Main state machine

            let sign_preadj_done = regInit "sign_preadj_done" 1 1UL
            let ctr = reg "ctr" W_CTR
            let sign_postadj_done = regInit "sign_postadj_done" 1 1UL
            let sign_postadj_carry = regBit "sign_postadj_carry"

            let CTR_TOP = lit (uint64 XLEN) W_CTR
            let op_rdy = wireBit "op_rdy_w"
            let op_b_negate = named "op_b_negate" (op_b_neg ^^^ is_div)

            ifElse
                [ io.op_kill ||| (io.op_vld &&& op_rdy),
                  (fun () ->
                      // Initialise circuit with operands + state
                      mux io.op_vld CTR_TOP (lit 0UL W_CTR) ==> ctr
                      bnot io.op_vld ==> sign_preadj_done
                      bnot io.op_vld ==> sign_postadj_done
                      0UL ==> sign_postadj_carry
                      io.op ==> op_r
                      io.op_b ==> op_b_r
                      cat (lit 0UL XLEN) io.op_a ==> accum)
                  bnot sign_preadj_done,
                  (fun () ->
                      // Pre-adjust sign if necessary, else perform first
                      // iteration immediately
                      op_a_neg ==> op_a_neg_r
                      op_b_neg ==> op_b_neg_r
                      1UL ==> sign_preadj_done

                      ifElse
                          [ accum_neg_l ||| op_b_negate,
                            (fun () ->
                                If accum_neg_l (fun () -> cat (high accum) (low accum_next) ==> accum)
                                If op_b_negate (fun () -> lit 0UL XLEN - op_b_r ==> op_b_r))
                            otherwise,
                            (fun () ->
                                ctr - uint64 MULDIV_UNROLL ==> ctr
                                accum_next ==> accum) ])
                  anyBitSet ctr,
                  (fun () ->
                      ctr - uint64 MULDIV_UNROLL ==> ctr
                      accum_next ==> accum)
                  bnot sign_postadj_done ||| sign_postadj_carry,
                  (fun () ->
                      1UL ==> sign_postadj_done

                      cat
                          (mux (accum_inv_h ||| accum_incr_h) (high accum_next) (high accum))
                          (mux accum_neg_l (low accum_next) (low accum))
                      ==> accum

                      If (accum_neg_l &&& bnot is_div) (fun () ->
                          neg_l_borrow ==> sign_postadj_carry
                          bnot neg_l_borrow ==> sign_postadj_done)) ]

            // ----------------------------------------------------------------
            // Sign adjustment control

            // Pre-adjustment: for any a, b we want |a|, |b|. Note that the
            // magnitude of any 32-bit signed integer is representable by a
            // 32-bit unsigned integer.

            // Post-adjustment for division:
            // We seek q, r to satisfy a = b * q + r, where a and b are given,
            // and |r| < |b|. One way to do this is if
            // sgn(r) = sgn(a)
            // sgn(q) = sgn(a) ^ sgn(b)
            // This has additional nice properties like
            // -(a / b) = (-a) / b = a / (-b)

            // Post-adjustment for multiplication:
            // We have calculated the 2*XLEN result of |a| * |b|.
            // Negate the entire accumulator if sgn(a) ^ sgn(b).
            // This is done in two steps (to share div/mod circuit, and avoid
            // 64-bit carry):
            // - Negate lower half of accumulator, and invert upper half
            // - Increment upper half if lower half carried

            let do_postadj = named "do_postadj" (bnot (anyBitSet ctr ||| sign_postadj_done))
            let op_signs_differ = named "op_signs_differ" (op_a_neg_r ^^^ op_b_neg_r)

            (bnot sign_preadj_done &&& op_a_neg)
            ||| (do_postadj &&& bnot sign_postadj_carry &&& op_signs_differ &&& bnot (is_div &&& bnot (anyBitSet op_b_r)))
            ==> accum_neg_l

            // Upstream's ladder gives the pair {accum_incr_h, accum_inv_h}:
            // both for a division, the inversion then the increment for a
            // multiply. No two of its three conditions hold together.
            let for_div = do_postadj &&& is_div &&& op_a_neg_r
            let for_mul = do_postadj &&& bnot is_div &&& op_signs_differ
            for_div ||| (for_mul &&& sign_postadj_carry) ==> accum_incr_h
            for_div ||| (for_mul &&& bnot sign_postadj_carry) ==> accum_inv_h

            // ----------------------------------------------------------------
            // Outputs

            bnot (anyBitSet ctr ||| accum_neg_l ||| accum_incr_h ||| accum_inv_h) ==> op_rdy
            op_rdy ==> io.op_rdy
            op_rdy ==> io.result_vld

            high accum ==> io.result_h
            low accum ==> io.result_l)
