// Copyright (C) 2021-2023 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_instr_decompress.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.InstrDecompress

open Warp11

type Io =
    { instr_in: Expr
      instr_is_32bit: Expr
      instr_out: Expr
      // If instruction is a non-final uop, need to suppress PC update, and
      // null the PC offset in the mepc address in stage 3.
      instr_out_is_uop: Expr
      instr_out_is_final_uop: Expr
      instr_out_uop_no_pc_update: Expr
      // Indicate instr_out is a uop from the noninterruptible part of a uop
      // sequence. If one uop is noninterruptible, all following uops until
      // the end of the sequence are also noninterruptible.
      instr_out_uop_atomic: Expr
      // Current ucode sequence is stalled on downstream execution
      instr_out_uop_stall: Expr
      instr_out_uop_clear: Expr
      // To regnum decoder in frontend
      df_uop_step: Expr
      invalid: Expr }

let hazard3_instr_decompress (config: Config) =
    let W_REGADDR = 5
    let PASSTHROUGH = not config.EXTENSION_C

    // The counter is the module's only state, and is there only with Zcmp.
    let former name io body = if config.EXTENSION_ZCMP then defClocked name io body else defModule name io body

    former
        "hazard3_instr_decompress"
        (fun p ->
            { instr_in = p.inPort "instr_in" 32
              instr_is_32bit = p.outPort "instr_is_32bit" 1
              instr_out = p.outPort "instr_out" 32
              instr_out_is_uop = p.outPort "instr_out_is_uop" 1
              instr_out_is_final_uop = p.outPort "instr_out_is_final_uop" 1
              instr_out_uop_no_pc_update = p.outPort "instr_out_uop_no_pc_update" 1
              instr_out_uop_atomic = p.outPort "instr_out_uop_atomic" 1
              instr_out_uop_stall = p.inPort "instr_out_uop_stall" 1
              instr_out_uop_clear = p.inPort "instr_out_uop_clear" 1
              df_uop_step = p.outPort "df_uop_step" 4
              invalid = p.outPort "invalid" 1 })
        (fun (io: Io) ->
            let bits hi lo = slice hi lo io.instr_in
            let bit i = slice i i io.instr_in
            let zeros n = lit 0UL n
            let regnum (n: int) = lit (uint64 n) W_REGADDR
            let word32 (value: uint64) = lit value 32

            // Fields put side by side, most significant first, which must
            // come to a whole instruction.
            let fields (parts: Expr list) =
                let joined = catAll parts

                if width joined <> 32 then
                    failwith $"hazard3_instr_decompress: fields that come to %d{width joined} bits, not 32"

                joined

            // Long-register formats: cr, ci, css
            // Short-register formats: ciw, cl, cs, cb, cj
            let rd_l = named "rd_l" (bits 11 7)
            let rs1_l = named "rs1_l" (bits 11 7)
            let rs2_l = named "rs2_l" (bits 6 2)
            let rd_s = named "rd_s" (cat (lit 1UL 2) (bits 4 2))
            let rs1_s = named "rs1_s" (cat (lit 1UL 2) (bits 9 7))
            let rs2_s = named "rs2_s" (cat (lit 1UL 2) (bits 4 2))

            // Mapping of cx -> x immediate formats (we are *expanding*
            // instructions, not decoding them):

            let imm_ci = named "imm_ci" (fields [ fill 7 (bit 12); bits 6 2; zeros 20 ])

            let imm_cj =
                named
                    "imm_cj"
                    (fields
                        [ bit 12
                          bit 8
                          bits 10 9
                          bit 6
                          bit 7
                          bit 2
                          bit 11
                          bits 5 3
                          fill 9 (bit 12)
                          zeros 12 ])

            let imm_cb =
                named "imm_cb" (fields [ fill 4 (bit 12); bits 6 5; bit 2; zeros 13; bits 11 10; bits 4 3; bit 12; zeros 7 ])

            let imm_c_lb = named "imm_c_lb" (fields [ zeros 10; bit 5; bit 6; zeros 20 ])
            let imm_c_lh = named "imm_c_lh" (fields [ zeros 10; bit 5; zeros 1; zeros 20 ])

            let rfmt_rd (rd: Expr) = fields [ zeros 20; rd; zeros 7 ]
            let rfmt_rs1 (rs1: Expr) = fields [ zeros 12; rs1; zeros 15 ]
            let rfmt_rs2 (rs2: Expr) = fields [ zeros 7; rs2; zeros 20 ]
            let shiftedRight (by: int) (value: Expr) = cat (zeros by) (slice 31 by value)

            // ----------------------------------------------------------------
            // Push/pop and friends

            // The longest uop sequence is a maximal cm.popretz:
            //
            // - 13x lw                     (counter = 0..12)
            // - 1x addi to set a0 to zero  (counter = 13   ) < atomic section
            // - 1x jalr to jump through ra (counter = 14   ) < atomic section
            // - 1x addi to adjust sp       (counter = 15   ) < atomic section

            let uop_ctr = wire "uop_ctr" 4
            let uop_ctr_nxt_in_seq = wire "uop_ctr_nxt_in_seq" 4
            let in_uop_seq = wireBit "in_uop_seq"
            let uop_no_pc_update = wireBit "uop_no_pc_update"

            let zcmp_is_pushpop = bit 12

            let uop_seq_end =
                if config.EXTENSION_ZCMP then
                    mux zcmp_is_pushpop (eq uop_ctr 0xfUL) (slice 0 0 uop_ctr)
                else
                    lit 0UL 1

            let uop_atomic =
                if config.EXTENSION_ZCMP then
                    mux zcmp_is_pushpop (bnot (lt uop_ctr 0xeUL)) (slice 0 0 uop_ctr)
                else
                    lit 0UL 1

            let uop_ctr_nxt =
                named "uop_ctr_nxt" (mux io.instr_out_uop_clear (lit 0UL 4) (mux io.instr_out_uop_stall uop_ctr uop_ctr_nxt_in_seq))

            in_uop_seq ==> io.instr_out_is_uop
            uop_seq_end ==> io.instr_out_is_final_uop
            uop_atomic ==> io.instr_out_uop_atomic
            uop_no_pc_update ==> io.instr_out_uop_no_pc_update
            uop_ctr ==> io.df_uop_step

            let invalidOnly = [ io.invalid <-- 1UL ]

            // Upstream's if, else if, else inside an arm: the first condition
            // that holds gives its drives, and `last` where none does.
            let firstOf (cases: (Expr * Drive list) list) (last: Drive list) =
                let rec go (noneYet: Expr option) (remaining: (Expr * Drive list) list) =
                    let under (condition: Expr) =
                        match noneYet with
                        | Some none -> none &&& condition
                        | None -> condition

                    match remaining with
                    | [] ->
                        match noneYet with
                        | Some none -> whenever none last
                        | None -> last
                    | (condition, drives) :: rest -> whenever (under condition) drives @ go (Some(under (bnot condition))) rest

                go None cases

            // The six Zcmp arms, in upstream's order. Without the extension
            // each one only says the instruction is invalid, and none of what
            // they are built from is there.
            let zcmpArms () : Drive list option list =
                if not config.EXTENSION_ZCMP then
                    List.replicate 6 None
                else
                    // The offset from current sp value to the lowest-addressed
                    // saved register, +64.
                    let zcmp_rlist = named "zcmp_rlist" (bits 7 4)
                    let zcmp_n_regs = named "zcmp_n_regs" (mux (eq zcmp_rlist 0xfUL) (lit 0xdUL 4) (zcmp_rlist - 3UL))

                    let zcmp_rlist_invalid =
                        named
                            "zcmp_rlist_invalid"
                            (lt zcmp_rlist 4UL ||| (if config.EXTENSION_E then lt (lit 6UL 4) zcmp_rlist else lit 0UL 1))

                    let zcmp_stack_adj_base =
                        selectFirst
                            (lit 0x010UL 12)
                            [ eq zcmp_rlist 0xfUL, lit 0x040UL 12
                              bnot (lt zcmp_rlist 0xcUL), lit 0x030UL 12
                              bnot (lt zcmp_rlist 0x8UL), lit 0x020UL 12 ]

                    let zcmp_stack_adj =
                        named "zcmp_stack_adj" (zcmp_stack_adj_base + catAll [ zeros 6; bits 3 2; zeros 4 ])

                    // Note we perform all load/stores before moving the stack pointer.
                    let below = named "zcmp_regs_left" (zcmp_n_regs - uop_ctr)
                    let zcmp_stack_sw_offset = named "zcmp_stack_sw_offset" (lit 0UL 12 - catAll [ zeros 6; below; zeros 2 ])
                    let zcmp_stack_lw_offset = named "zcmp_stack_lw_offset" (zcmp_stack_sw_offset + zcmp_stack_adj)

                    let zcmp_ls_reg =
                        named
                            "zcmp_ls_reg"
                            (selectFirst
                                (lit 15UL 5 + cat (zeros 1) uop_ctr) // s2-s11 (s2 == x18)
                                [ eq uop_ctr 0UL, regnum 1 // ra
                                  eq uop_ctr 1UL, regnum 8 // s0
                                  eq uop_ctr 2UL, regnum 9 ]) // s1

                    let zcmp_push_sw_instr =
                        word32 RVOPC_NOZ_SW
                        ||| rfmt_rs1 (regnum 2)
                        ||| rfmt_rs2 zcmp_ls_reg
                        ||| fields [ slice 11 5 zcmp_stack_sw_offset; zeros 13; slice 4 0 zcmp_stack_sw_offset; zeros 7 ]

                    let zcmp_pop_lw_instr =
                        word32 RVOPC_NOZ_LW
                        ||| rfmt_rd zcmp_ls_reg
                        ||| rfmt_rs1 (regnum 2)
                        ||| fields [ zcmp_stack_lw_offset; zeros 20 ]

                    let zcmp_push_stack_adj_instr =
                        word32 RVOPC_NOZ_ADDI
                        ||| rfmt_rd (regnum 2)
                        ||| rfmt_rs1 (regnum 2)
                        ||| fields [ lit 0UL 12 - zcmp_stack_adj; zeros 20 ]

                    let zcmp_pop_stack_adj_instr =
                        word32 RVOPC_NOZ_ADDI ||| rfmt_rd (regnum 2) ||| rfmt_rs1 (regnum 2) ||| fields [ zcmp_stack_adj; zeros 20 ]

                    let zcmp_sa01_r1s =
                        named "zcmp_sa01_r1s" (catAll [ anyBitSet (bits 9 8); bnot (anyBitSet (bits 9 8)); bits 9 7 ])

                    let zcmp_sa01_r2s =
                        named "zcmp_sa01_r2s" (catAll [ anyBitSet (bits 4 3); bnot (anyBitSet (bits 4 3)); bits 4 2 ])

                    let zcmp_sa01_invalid =
                        if config.EXTENSION_E then anyBitSet (cat (bits 9 8) (bits 4 3)) else lit 0UL 1

                    // Upstream sets the next count to one more and then looks
                    // at what it set; here the one more has a name.
                    let uop_ctr_incr = named "uop_ctr_incr" (uop_ctr + 1UL)
                    let jalrThroughRa = word32 RVOPC_NOZ_JALR ||| rfmt_rs1 (regnum 1)

                    // A load or a store of the sequence: the count goes on,
                    // to `after` once the last register is done.
                    let loadOrStore (instr: Expr) (after: uint64) =
                        [ in_uop_seq <-- 1UL
                          uop_ctr_nxt_in_seq <-- mux (eq uop_ctr_incr zcmp_n_regs) (lit after 4) uop_ctr_incr
                          io.instr_out <-- instr
                          uop_no_pc_update <-- 1UL ]

                    // The stack adjustment that ends a sequence.
                    let lastStackAdjust (instr: Expr) (noPcUpdate: bool) =
                        [ in_uop_seq <-- 1UL
                          uop_ctr_nxt_in_seq <-- 0UL
                          io.instr_out <-- instr
                          if noPcUpdate then
                              uop_no_pc_update <-- 1UL ]

                    // Note although this is only the first instruction in the
                    // uninterruptible sequence, we mark this instruction as
                    // uninterruptible: there is some special case logic to
                    // allow this jump to execute without flushing the final
                    // stack adjust uop, which can cause the wrong exception PC
                    // to be sampled if this uop is interrupted.
                    let jumpThroughRa =
                        [ in_uop_seq <-- 1UL
                          uop_ctr_nxt_in_seq <-- uop_ctr_incr
                          io.instr_out <-- jalrThroughRa ]

                    let move (first: Expr) (second: Expr) =
                        firstOf
                            [ zcmp_sa01_invalid, invalidOnly
                              eq uop_ctr 0UL,
                              [ in_uop_seq <-- 1UL
                                uop_ctr_nxt_in_seq <-- uop_ctr_incr
                                uop_no_pc_update <-- 1UL
                                io.instr_out <-- first ] ]
                            [ in_uop_seq <-- 1UL
                              uop_ctr_nxt_in_seq <-- 0UL
                              io.instr_out <-- second ]

                    [ // cm.push
                      Some(
                          firstOf
                              [ zcmp_rlist_invalid, invalidOnly
                                eq uop_ctr 0xfUL, lastStackAdjust zcmp_push_stack_adj_instr false ]
                              (loadOrStore zcmp_push_sw_instr 0xfUL)
                      )
                      // cm.pop
                      Some(
                          firstOf
                              [ zcmp_rlist_invalid, invalidOnly
                                eq uop_ctr 0xfUL, lastStackAdjust zcmp_pop_stack_adj_instr false ]
                              (loadOrStore zcmp_pop_lw_instr 0xfUL)
                      )
                      // cm.popret
                      Some(
                          firstOf
                              [ zcmp_rlist_invalid, invalidOnly
                                eq uop_ctr 0xeUL, jumpThroughRa
                                eq uop_ctr 0xfUL, lastStackAdjust zcmp_pop_stack_adj_instr true ]
                              (loadOrStore zcmp_pop_lw_instr 0xeUL)
                      )
                      // cm.popretz
                      Some(
                          firstOf
                              [ zcmp_rlist_invalid, invalidOnly
                                eq uop_ctr 0xdUL,
                                [ in_uop_seq <-- 1UL
                                  uop_ctr_nxt_in_seq <-- uop_ctr_incr
                                  uop_no_pc_update <-- 1UL
                                  io.instr_out <-- (word32 RVOPC_NOZ_ADDI ||| rfmt_rd (regnum 10)) ] // li a0, 0
                                eq uop_ctr 0xeUL, jumpThroughRa
                                eq uop_ctr 0xfUL, lastStackAdjust zcmp_pop_stack_adj_instr true ]
                              (loadOrStore zcmp_pop_lw_instr 0xdUL)
                      )
                      // cm.mvsa01
                      Some(
                          move
                              (word32 RVOPC_NOZ_ADDI ||| rfmt_rd zcmp_sa01_r1s ||| rfmt_rs1 (regnum 10))
                              (word32 RVOPC_NOZ_ADDI ||| rfmt_rd zcmp_sa01_r2s ||| rfmt_rs1 (regnum 11))
                      )
                      // cm.mva01s
                      Some(
                          move
                              (word32 RVOPC_NOZ_ADDI ||| rfmt_rd (regnum 10) ||| rfmt_rs1 zcmp_sa01_r1s)
                              (word32 RVOPC_NOZ_ADDI ||| rfmt_rd (regnum 11) ||| rfmt_rs1 zcmp_sa01_r2s)
                      ) ]

            // ----------------------------------------------------------------

            if PASSTHROUGH then
                1UL ==> io.instr_is_32bit
                io.instr_in ==> io.instr_out
                0UL ==> io.invalid
                // Upstream leaves these three undriven here.
                0UL ==> in_uop_seq
                0UL ==> uop_no_pc_update
                0UL ==> uop_ctr_nxt_in_seq
            else
                let arm (label: string) (pattern: BitPattern) (drives: Drive list) = label, pattern, Some drives
                let expands (label: string) (pattern: BitPattern) (instr: Expr) = arm label pattern [ io.instr_out <-- instr ]

                // An instruction that is only there with some extensions.
                let optional (label: string) (pattern: BitPattern) (present: bool) (instr: Expr) =
                    arm
                        label
                        pattern
                        [ io.instr_out <-- instr
                          if not present then
                              io.invalid <-- 1UL ]

                let zcb = config.EXTENSION_ZCB
                let zclsd = config.EXTENSION_ZILSD && config.EXTENSION_ZCLSD
                let zcmp = zcmpArms ()
                let op (opcode: uint64) = word32 opcode

                casezTable
                    (named "instr_in_16" (bits 15 0))
                    // funct3, the three fields a compressed format is made of, and the quadrant
                    [ 15, 13; 12, 10; 9, 7; 6, 5; 4, 2; 1, 0 ]
                    // What a 16-bit instruction gets unless its arm says otherwise.
                    [ io.instr_is_32bit <-- 0UL
                      io.instr_out <-- 0UL
                      io.invalid <-- 0UL
                      in_uop_seq <-- 0UL
                      uop_no_pc_update <-- 0UL
                      uop_ctr_nxt_in_seq <-- uop_ctr ]
                    [ // Upstream's test of instr_in[1:0] ahead of its casez.
                      arm "32bit" (bitPattern "??????????????11") [ io.instr_is_32bit <-- 1UL; io.instr_out <-- io.instr_in ]
                      arm
                          "c_addi4spn"
                          RVOPC_C_ADDI4SPN
                          [ io.instr_out
                            <-- (op RVOPC_NOZ_ADDI
                                 ||| rfmt_rd rd_s
                                 ||| rfmt_rs1 (regnum 2)
                                 ||| fields [ zeros 2; bits 10 7; bits 12 11; bit 5; bit 6; zeros 2; zeros 20 ])
                            io.invalid <-- bnot (anyBitSet (bits 12 2)) ] // Always-invalid all-zeroes instruction
                      expands
                          "c_lw"
                          RVOPC_C_LW
                          (op RVOPC_NOZ_LW
                           ||| rfmt_rd rd_s
                           ||| rfmt_rs1 rs1_s
                           ||| fields [ zeros 5; bit 5; bits 12 10; bit 6; zeros 2; zeros 20 ])
                      expands
                          "c_sw"
                          RVOPC_C_SW
                          (op RVOPC_NOZ_SW
                           ||| rfmt_rs2 rs2_s
                           ||| rfmt_rs1 rs1_s
                           ||| fields [ zeros 5; bit 5; bit 12; zeros 13; bits 11 10; bit 6; zeros 2; zeros 7 ])
                      expands "c_addi" RVOPC_C_ADDI (op RVOPC_NOZ_ADDI ||| rfmt_rd rd_l ||| rfmt_rs1 rs1_l ||| imm_ci)
                      expands "c_jal" RVOPC_C_JAL (op RVOPC_NOZ_JAL ||| rfmt_rd (regnum 1) ||| imm_cj)
                      expands "c_j" RVOPC_C_J (op RVOPC_NOZ_JAL ||| rfmt_rd (regnum 0) ||| imm_cj)
                      expands "c_li" RVOPC_C_LI (op RVOPC_NOZ_ADDI ||| rfmt_rd rd_l ||| imm_ci)
                      arm
                          "c_lui"
                          RVOPC_C_LUI
                          [ io.instr_out
                            <-- mux
                                    (eq rd_l 2UL)
                                    // addi16sp
                                    (op RVOPC_NOZ_ADDI
                                     ||| rfmt_rd (regnum 2)
                                     ||| rfmt_rs1 (regnum 2)
                                     ||| fields [ fill 3 (bit 12); bits 4 3; bit 5; bit 2; bit 6; zeros 24 ])
                                    (op RVOPC_NOZ_LUI ||| rfmt_rd rd_l ||| fields [ fill 15 (bit 12); bits 6 2; zeros 12 ])
                            io.invalid <-- bnot (anyBitSet (cat (bit 12) (bits 6 2))) ] // RESERVED if imm == 0
                      expands "c_slli" RVOPC_C_SLLI (op RVOPC_NOZ_SLLI ||| rfmt_rd rs1_l ||| rfmt_rs1 rs1_l ||| imm_ci)
                      expands "c_srai" RVOPC_C_SRAI (op RVOPC_NOZ_SRAI ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s ||| imm_ci)
                      expands "c_srli" RVOPC_C_SRLI (op RVOPC_NOZ_SRLI ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s ||| imm_ci)
                      expands "c_andi" RVOPC_C_ANDI (op RVOPC_NOZ_ANDI ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s ||| imm_ci)
                      expands "c_and" RVOPC_C_AND (op RVOPC_NOZ_AND ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s ||| rfmt_rs2 rs2_s)
                      expands "c_or" RVOPC_C_OR (op RVOPC_NOZ_OR ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s ||| rfmt_rs2 rs2_s)
                      expands "c_xor" RVOPC_C_XOR (op RVOPC_NOZ_XOR ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s ||| rfmt_rs2 rs2_s)
                      expands "c_sub" RVOPC_C_SUB (op RVOPC_NOZ_SUB ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s ||| rfmt_rs2 rs2_s)
                      expands
                          "c_add"
                          RVOPC_C_ADD
                          (selectFirst
                              (op RVOPC_NOZ_EBREAK) // ebreak
                              [ anyBitSet rs2_l, op RVOPC_NOZ_ADD ||| rfmt_rd rd_l ||| rfmt_rs1 rs1_l ||| rfmt_rs2 rs2_l
                                anyBitSet rs1_l, op RVOPC_NOZ_JALR ||| rfmt_rd (regnum 1) ||| rfmt_rs1 rs1_l ]) // jalr
                      arm
                          "c_mv"
                          RVOPC_C_MV
                          [ io.instr_out
                            <-- mux
                                    (anyBitSet rs2_l)
                                    (op RVOPC_NOZ_ADD ||| rfmt_rd rd_l ||| rfmt_rs2 rs2_l) // mv
                                    (op RVOPC_NOZ_JALR ||| rfmt_rs1 rs1_l) // jr
                            io.invalid <-- (bnot (anyBitSet rs2_l) &&& bnot (anyBitSet rs1_l)) ] // RESERVED
                      arm
                          "c_lwsp"
                          RVOPC_C_LWSP
                          [ io.instr_out
                            <-- (op RVOPC_NOZ_LW
                                 ||| rfmt_rd rd_l
                                 ||| rfmt_rs1 (regnum 2)
                                 ||| fields [ zeros 4; bits 3 2; bit 12; bits 6 4; zeros 2; zeros 20 ])
                            io.invalid <-- bnot (anyBitSet rd_l) ] // RESERVED
                      expands
                          "c_swsp"
                          RVOPC_C_SWSP
                          (op RVOPC_NOZ_SW
                           ||| rfmt_rs2 rs2_l
                           ||| rfmt_rs1 (regnum 2)
                           ||| fields [ zeros 4; bits 8 7; bit 12; zeros 13; bits 11 9; zeros 2; zeros 7 ])
                      expands "c_beqz" RVOPC_C_BEQZ (op RVOPC_NOZ_BEQ ||| rfmt_rs1 rs1_s ||| imm_cb)
                      expands "c_bnez" RVOPC_C_BNEZ (op RVOPC_NOZ_BNE ||| rfmt_rs1 rs1_s ||| imm_cb)

                      // Optional Zcb instructions:
                      optional "c_lbu" RVOPC_C_LBU zcb (op RVOPC_NOZ_LBU ||| rfmt_rd rd_s ||| rfmt_rs1 rs1_s ||| imm_c_lb)
                      optional "c_lhu" RVOPC_C_LHU zcb (op RVOPC_NOZ_LHU ||| rfmt_rd rd_s ||| rfmt_rs1 rs1_s ||| imm_c_lh)
                      optional "c_lh" RVOPC_C_LH zcb (op RVOPC_NOZ_LH ||| rfmt_rd rd_s ||| rfmt_rs1 rs1_s ||| imm_c_lh)
                      optional
                          "c_sb"
                          RVOPC_C_SB
                          zcb
                          (op RVOPC_NOZ_SB ||| rfmt_rs2 rd_s ||| rfmt_rs1 rs1_s ||| shiftedRight 13 imm_c_lb)
                      optional
                          "c_sh"
                          RVOPC_C_SH
                          zcb
                          (op RVOPC_NOZ_SH ||| rfmt_rs2 rd_s ||| rfmt_rs1 rs1_s ||| shiftedRight 13 imm_c_lh)
                      optional
                          "c_zext_b"
                          RVOPC_C_ZEXT_B
                          zcb
                          (op RVOPC_NOZ_ANDI ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s ||| word32 0x0ff00000UL)
                      optional
                          "c_sext_b"
                          RVOPC_C_SEXT_B
                          (zcb && config.EXTENSION_ZBB)
                          (op RVOPC_NOZ_SEXT_B ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s)
                      optional
                          "c_zext_h"
                          RVOPC_C_ZEXT_H
                          (zcb && config.EXTENSION_ZBB)
                          (op RVOPC_NOZ_ZEXT_H ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s)
                      optional
                          "c_sext_h"
                          RVOPC_C_SEXT_H
                          (zcb && config.EXTENSION_ZBB)
                          (op RVOPC_NOZ_SEXT_H ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s)
                      optional
                          "c_not"
                          RVOPC_C_NOT
                          zcb
                          (op RVOPC_NOZ_XORI ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s ||| word32 0xfff00000UL)
                      optional
                          "c_mul"
                          RVOPC_C_MUL
                          (zcb && config.EXTENSION_M)
                          (op RVOPC_NOZ_MUL ||| rfmt_rd rs1_s ||| rfmt_rs1 rs1_s ||| rfmt_rs2 rs2_s)

                      // Optional Zclsd instructions:
                      optional
                          "c_ld"
                          RVOPC_C_LD
                          zclsd
                          (op RVOPC_NOZ_LD
                           ||| rfmt_rd rd_s
                           ||| rfmt_rs1 rs1_s
                           ||| fields [ zeros 4; bits 6 5; bits 12 10; zeros 3; zeros 20 ])
                      optional
                          "c_sd"
                          RVOPC_C_SD
                          zclsd
                          (op RVOPC_NOZ_SD
                           ||| rfmt_rs2 rs2_s
                           ||| rfmt_rs1 rs1_s
                           ||| fields [ zeros 4; bits 6 5; bit 12; zeros 13; bits 11 10; zeros 3; zeros 7 ])
                      arm
                          "c_ldsp"
                          RVOPC_C_LDSP
                          [ io.instr_out
                            <-- (op RVOPC_NOZ_LD
                                 ||| rfmt_rd rd_l
                                 ||| rfmt_rs1 (regnum 2)
                                 ||| fields [ zeros 3; bits 4 2; bit 12; bits 6 5; zeros 3; zeros 20 ])
                            io.invalid <-- (if zclsd then bnot (anyBitSet rd_l) else lit 1UL 1) ] // RESERVED
                      optional
                          "c_sdsp"
                          RVOPC_C_SDSP
                          zclsd
                          (op RVOPC_NOZ_SD
                           ||| rfmt_rs2 rs2_l
                           ||| rfmt_rs1 (regnum 2)
                           ||| fields [ zeros 3; bits 9 7; bit 12; zeros 13; bits 11 10; zeros 3; zeros 7 ])

                      // Optional Zcmp instructions:
                      "cm_push", RVOPC_CM_PUSH, zcmp[0]
                      "cm_pop", RVOPC_CM_POP, zcmp[1]
                      "cm_popret", RVOPC_CM_POPRET, zcmp[2]
                      "cm_popretz", RVOPC_CM_POPRETZ, zcmp[3]
                      "cm_mvsa01", RVOPC_CM_MVSA01, zcmp[4]
                      "cm_mva01s", RVOPC_CM_MVA01S, zcmp[5] ]
                    invalidOnly

            if config.EXTENSION_ZCMP then
                let uop_ctr_r = reg "uop_ctr_r" 4
                uop_ctr_nxt ==> uop_ctr_r
                uop_ctr_r ==> uop_ctr
            else
                0UL ==> uop_ctr)
