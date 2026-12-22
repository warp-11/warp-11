// Copyright (C) 2021-2023 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_decode.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.Decode

open Warp11

type Io =
    { fd_cir: Expr
      fd_cir_err: Expr
      fd_cir_predbranch: Expr
      fd_cir_vld: Expr
      fd_cir_is_32bit: Expr
      fd_cir_invalid_16bit: Expr
      fd_cir_is_uop: Expr
      fd_cir_uop_nonfinal: Expr
      fd_cir_uop_no_pc_update: Expr
      fd_cir_uop_atomic: Expr
      df_cir_use: Expr
      df_cir_flush_behind: Expr
      df_uop_stall: Expr
      df_uop_clear: Expr
      df_lspair_phase_next: Expr
      d_pc: Expr
      debug_mode: Expr
      m_mode: Expr
      trap_wfi: Expr
      debug_dpc_wdata: Expr
      debug_dpc_wen: Expr
      debug_dpc_rdata: Expr
      d_starved: Expr
      x_stall: Expr
      f_jump_now: Expr
      f_jump_target: Expr
      x_jump_not_except: Expr
      d_btb_target_addr: Expr
      d_imm: Expr
      d_rs1: Expr
      d_rs2: Expr
      d_rd: Expr
      d_funct3_32b: Expr
      d_funct7_32b: Expr
      d_alusrc_a: Expr
      d_alusrc_b: Expr
      d_aluop: Expr
      d_memop: Expr
      d_mulop: Expr
      d_csr_ren: Expr
      d_csr_wen: Expr
      d_csr_wtype: Expr
      d_csr_w_imm: Expr
      d_branchcond: Expr
      d_addr_offs: Expr
      d_addr_is_regoffs: Expr
      d_except: Expr
      d_sleep_wfi: Expr
      d_sleep_block: Expr
      d_sleep_unblock: Expr
      d_no_pc_increment: Expr
      d_uninterruptible: Expr
      d_lspair_offset: Expr
      d_fence_i: Expr
      d_fence_d: Expr }

let hazard3_decode (config: Config) =
    let HAVE_CSR = config.CSR_M_MANDATORY || config.CSR_M_TRAP || config.CSR_COUNTER

    defClocked
        "hazard3_decode"
        (fun p ->
            { fd_cir = p.inPort "fd_cir" 32
              fd_cir_err = p.inPort "fd_cir_err" 2
              fd_cir_predbranch = p.inPort "fd_cir_predbranch" 2
              fd_cir_vld = p.inPort "fd_cir_vld" 2
              fd_cir_is_32bit = p.inPort "fd_cir_is_32bit" 1
              fd_cir_invalid_16bit = p.inPort "fd_cir_invalid_16bit" 1
              fd_cir_is_uop = p.inPort "fd_cir_is_uop" 1
              fd_cir_uop_nonfinal = p.inPort "fd_cir_uop_nonfinal" 1
              fd_cir_uop_no_pc_update = p.inPort "fd_cir_uop_no_pc_update" 1
              fd_cir_uop_atomic = p.inPort "fd_cir_uop_atomic" 1
              df_cir_use = p.outPort "df_cir_use" 2
              df_cir_flush_behind = p.outPort "df_cir_flush_behind" 1
              df_uop_stall = p.outPort "df_uop_stall" 1
              df_uop_clear = p.outPort "df_uop_clear" 1
              df_lspair_phase_next = p.outPort "df_lspair_phase_next" 1
              d_pc = p.outPort "d_pc" W_ADDR
              debug_mode = p.inPort "debug_mode" 1
              m_mode = p.inPort "m_mode" 1
              trap_wfi = p.inPort "trap_wfi" 1
              debug_dpc_wdata = p.inPort "debug_dpc_wdata" W_ADDR
              debug_dpc_wen = p.inPort "debug_dpc_wen" 1
              debug_dpc_rdata = p.outPort "debug_dpc_rdata" W_ADDR
              d_starved = p.outPort "d_starved" 1
              x_stall = p.inPort "x_stall" 1
              f_jump_now = p.inPort "f_jump_now" 1
              f_jump_target = p.inPort "f_jump_target" W_ADDR
              x_jump_not_except = p.inPort "x_jump_not_except" 1
              d_btb_target_addr = p.inPort "d_btb_target_addr" W_ADDR
              d_imm = p.outPort "d_imm" W_DATA
              d_rs1 = p.outPort "d_rs1" W_REGADDR
              d_rs2 = p.outPort "d_rs2" W_REGADDR
              d_rd = p.outPort "d_rd" W_REGADDR
              d_funct3_32b = p.outPort "d_funct3_32b" 3
              d_funct7_32b = p.outPort "d_funct7_32b" 7
              d_alusrc_a = p.outPort "d_alusrc_a" W_ALUSRC
              d_alusrc_b = p.outPort "d_alusrc_b" W_ALUSRC
              d_aluop = p.outPort "d_aluop" W_ALUOP
              d_memop = p.outPort "d_memop" W_MEMOP
              d_mulop = p.outPort "d_mulop" W_MULOP
              d_csr_ren = p.outPort "d_csr_ren" 1
              d_csr_wen = p.outPort "d_csr_wen" 1
              d_csr_wtype = p.outPort "d_csr_wtype" 2
              d_csr_w_imm = p.outPort "d_csr_w_imm" 1
              d_branchcond = p.outPort "d_branchcond" W_BCOND
              d_addr_offs = p.outPort "d_addr_offs" W_ADDR
              d_addr_is_regoffs = p.outPort "d_addr_is_regoffs" 1
              d_except = p.outPort "d_except" W_EXCEPT
              d_sleep_wfi = p.outPort "d_sleep_wfi" 1
              d_sleep_block = p.outPort "d_sleep_block" 1
              d_sleep_unblock = p.outPort "d_sleep_unblock" 1
              d_no_pc_increment = p.outPort "d_no_pc_increment" 1
              d_uninterruptible = p.outPort "d_uninterruptible" 1
              d_lspair_offset = p.outPort "d_lspair_offset" W_ADDR
              d_fence_i = p.outPort "d_fence_i" 1
              d_fence_d = p.outPort "d_fence_d" 1 })
        (fun (io: Io) ->
            let word32 (value: uint64) = lit value 32

            // ----------------------------------------------------------------

            let d_instr =
                named "d_instr" (if config.EXTENSION_C then io.fd_cir else io.fd_cir ||| word32 3UL)

            let d_invalid_32bit = wireBit "d_invalid_32bit"
            let d_invalid = named "d_invalid" (io.fd_cir_invalid_16bit ||| d_invalid_32bit)

            (if config.EXTENSION_ZCMP then io.fd_cir_uop_atomic else lit 0UL 1) ==> io.d_uninterruptible

            let d_lspair_nonfinal = wireBit "d_lspair_nonfinal"

            // Signal to null the mepc offset when taking an exception on this
            // instruction (because uops in a sequence *which can except*, so
            // excluding the final sp adjust on popret/popretz, will all have
            // the same PC as the next uop, which will be in stage 2 when they
            // take their exception)
            io.fd_cir_uop_nonfinal ||| d_lspair_nonfinal ==> io.d_no_pc_increment

            let instr (hi: int) (lo: int) = slice hi lo d_instr
            let sign = instr 31 31

            // Decode various immediate formats
            let d_imm_i = named "d_imm_i" (cat (fill 21 sign) (instr 30 20))
            let d_imm_s = named "d_imm_s" (catAll [ fill 21 sign; instr 30 25; instr 11 7 ])
            let d_imm_b = named "d_imm_b" (catAll [ fill 20 sign; instr 7 7; instr 30 25; instr 11 8; lit 0UL 1 ])
            let d_imm_u = named "d_imm_u" (cat (instr 31 12) (lit 0UL 12))
            let d_imm_j = named "d_imm_j" (catAll [ fill 12 sign; instr 19 12; instr 20 20; instr 30 21; lit 0UL 1 ])

            // ----------------------------------------------------------------
            // PC/CIR control

            // Must not flag bus error for a valid 16-bit instruction *followed
            // by* an error, because instruction fetch errors are speculative,
            // and can be flushed by e.g. a branch instruction. Note the 16
            // LSBs must be valid for us to know an instruction's size.
            let d_except_instr_bus_fault =
                named
                    "d_except_instr_bus_fault"
                    ((anyBitSet io.fd_cir_vld &&& slice 0 0 io.fd_cir_err)
                     ||| (slice 1 1 io.fd_cir_vld &&& io.fd_cir_is_32bit &&& slice 1 1 io.fd_cir_err))

            let d_starved =
                named "d_starved_w" (bnot (anyBitSet io.fd_cir_vld) ||| (slice 0 0 io.fd_cir_vld &&& io.fd_cir_is_32bit))

            d_starved ==> io.d_starved
            io.x_stall ||| d_starved ==> io.df_uop_stall

            let d_stall = named "d_stall" (io.x_stall ||| d_starved ||| io.fd_cir_uop_nonfinal ||| d_lspair_nonfinal)

            mux (d_starved ||| d_stall) (lit 0UL 2) (mux io.fd_cir_is_32bit (lit 2UL 2) (lit 1UL 2)) ==> io.df_cir_use

            // CIR Locking is required if we successfully assert a jump
            // request, but decode is stalled. It is not possible to gate the
            // jump request if the stall depends on bus stall (as this would
            // create a through-path from bus stall to bus request) so instead
            // we instruct the frontend to preserve the stalled instruction
            // when flushing, and fill in behind it.
            //
            // Once the stall clears, the stalled instruction can execute its
            // remaining side effects e.g. writing a link value to the
            // register file.
            let jump_caused_by_d = named "jump_caused_by_d" (io.f_jump_now &&& io.x_jump_not_except)
            let assert_cir_lock = named "assert_cir_lock" (jump_caused_by_d &&& d_stall)

            // CIR lock ends naturally when an instruction (not just uop)
            // graduates to the next stage:
            let finished_cir_lock = named "finished_cir_lock" (bnot d_stall)

            // CIR lock can meet an untimely end due to trap entry. One way to
            // reach this is a dphase load fault on the final load in a
            // cm.popret: here the `ret` issues a fetch address while stalled
            // on the first dphase cycle, then is flushed by trap on second
            // cycle.
            let deassert_cir_lock =
                named "deassert_cir_lock" (finished_cir_lock ||| (io.f_jump_now &&& bnot io.x_jump_not_except))

            let cir_lock_prev = regBit "cir_lock_prev"
            let cir_lock = named "cir_lock" ((cir_lock_prev &&& bnot deassert_cir_lock) ||| assert_cir_lock)
            let df_cir_flush_behind = named "df_cir_flush_behind_w" (assert_cir_lock &&& bnot cir_lock_prev)
            df_cir_flush_behind ==> io.df_cir_flush_behind
            cir_lock ==> cir_lock_prev

            // Note !df_cir_flush_behind because the jump in cm.popret/popretz
            // is the *penultimate* instruction: we execute the stack
            // adjustment in the fetch bubble to save a cycle, still need to
            // finish the uop sequence.
            //
            // The sp adjust cannot generate an exception (it's an `add` with
            // the same PMP.X and breakpoint comparison results as earlier
            // uops) and interrupts are suppressed for this part of the
            // sequence.
            io.f_jump_now &&& bnot df_cir_flush_behind ==> io.df_uop_clear

            let pc = regInit "pc" W_ADDR config.RESET_VECTOR

            let pc_seq_next =
                named
                    "pc_seq_next"
                    (pc
                     + mux
                         (if config.EXTENSION_ZCMP then
                              io.fd_cir_is_uop &&& io.fd_cir_uop_no_pc_update
                          else
                              lit 0UL 1)
                         (word32 0UL)
                         (mux io.fd_cir_is_32bit (word32 4UL) (word32 2UL)))

            pc ==> io.d_pc
            pc ==> io.debug_dpc_rdata

            // Frontend should mark the whole instruction, and nothing but the
            // instruction, as a predicted branch. This goes wrong when we
            // execute the address containing the predicted branch twice with
            // different 16-bit alignments (!). We need to issue a
            // branch-to-self to get back on a linear path, otherwise PC and
            // CIR will diverge and we will misexecute.
            let partial_predicted_branch =
                named
                    "partial_predicted_branch"
                    (if config.BRANCH_PREDICTOR then
                         bnot d_starved &&& io.fd_cir_is_32bit &&& parity io.fd_cir_predbranch
                     else
                         lit 0UL 1)

            let predicted_branch =
                named "predicted_branch" (if config.BRANCH_PREDICTOR then slice 0 0 io.fd_cir_predbranch else lit 0UL 1)

            // Generally locking takes place on a stalled jump/branch, which
            // may need the original PC available to produce a link address
            // when it unstalls. An exception to this is jumps in micro-op
            // sequences: in this case the jump is the penultimate instruction
            // in the sequence (ret before addi sp) and we need to capture the
            // pc mid-uop-sequence.
            let hold_pc_on_cir_lock =
                named
                    "hold_pc_on_cir_lock"
                    (assert_cir_lock &&& bnot (io.fd_cir_is_uop &&& bnot io.fd_cir_uop_no_pc_update &&& bnot io.x_stall))

            let update_pc_on_cir_unlock =
                named "update_pc_on_cir_unlock" (cir_lock_prev &&& finished_cir_lock &&& bnot io.fd_cir_uop_no_pc_update)

            ifElse
                [ io.debug_dpc_wen, (fun () -> io.debug_dpc_wdata ==> pc)
                  io.debug_mode, ignore
                  (io.f_jump_now &&& bnot hold_pc_on_cir_lock) ||| update_pc_on_cir_unlock, (fun () -> io.f_jump_target ==> pc)
                  // End of previously stalled jr uop in cm.popret and
                  // cm.popretz: safe to update PC as next instruction (addi
                  // sp) cannot trap.
                  bnot io.f_jump_now &&& io.fd_cir_uop_nonfinal &&& bnot io.fd_cir_uop_no_pc_update &&& bnot io.x_stall,
                  (fun () -> io.f_jump_target ==> pc)
                  // If this instruction is a predicted-taken branch (and has
                  // not generated a mispredict recovery jump) then set PC to
                  // the prediction target instead of the sequentially next PC
                  bnot d_stall &&& bnot cir_lock, (fun () -> mux predicted_branch io.d_btb_target_addr pc_seq_next ==> pc) ]

            let branch_offs =
                named
                    "branch_offs"
                    (selectFirst
                        d_imm_b
                        [ bnot io.fd_cir_is_32bit &&& predicted_branch, word32 2UL
                          io.fd_cir_is_32bit &&& predicted_branch, word32 4UL ])

            // Upstream's casez over the A extension and the major opcode,
            // whose default is a don't-care. It is zero here.
            let majorOpcode = instr 6 2

            let addr_offs =
                selectFirst
                    (word32 0UL)
                    [ eq majorOpcode 0b11011UL, d_imm_j // JAL
                      eq majorOpcode 0b11000UL, branch_offs // Branches
                      eq majorOpcode 0b01000UL, d_imm_s // Store
                      eq majorOpcode 0b11001UL, d_imm_i // JALR
                      eq majorOpcode 0b00000UL, d_imm_i ] // Loads; atomics are zero

            mux partial_predicted_branch (word32 0UL) addr_offs ==> io.d_addr_offs

            // ----------------------------------------------------------------
            // Track phase of load/store pair instructions (Zilsd and Zclsd)

            // This could be shared with uop_ctr (for Zcmp) but the two are
            // fundamentally different: Zcmp has 16-bit instructions which
            // expand to sequences of 32-bit, whereas Zilsd has multi-phase
            // 32-bit instructions and Zclsd has direct 16-bit aliases of
            // those instructions. Therefore it's cleaner to separate the
            // phasing from the decompression for Zilsd/Zclsd.

            let d_lspair_phase = wireBit "d_lspair_phase"

            // Reorder accesses to avoid clobbering rs1 (base) in first half of load:
            let d_lspair_reg_sel = named "d_lspair_reg_sel" (eq d_lspair_phase (instr 15 15))

            if config.EXTENSION_ZILSD then
                let d_lspair_phase_r = regBit "d_lspair_phase_r"
                d_lspair_phase_r ==> d_lspair_phase

                let instr_is_lspair =
                    named
                        "instr_is_lspair"
                        (bnot (d_invalid ||| d_starved) &&& (matches RVOPC_LD d_instr ||| matches RVOPC_SD d_instr))

                let df_lspair_phase_next =
                    named
                        "df_lspair_phase_next_w"
                        (selectFirst
                            d_lspair_phase_r
                            [ bnot d_stall ||| io.f_jump_now, lit 0UL 1
                              instr_is_lspair &&& bnot io.x_stall, lit 1UL 1 ])

                df_lspair_phase_next ==> d_lspair_phase_r
                df_lspair_phase_next ==> io.df_lspair_phase_next
                instr_is_lspair &&& bnot d_lspair_phase_r ==> d_lspair_nonfinal
                catAll [ lit 0UL 29; d_lspair_reg_sel &&& instr_is_lspair; lit 0UL 2 ] ==> io.d_lspair_offset
            else
                0UL ==> d_lspair_phase
                0UL ==> io.df_lspair_phase_next
                0UL ==> d_lspair_nonfinal
                0UL ==> io.d_lspair_offset

            // ----------------------------------------------------------------
            // Decode X controls

            let X0 = 0UL

            // First decode the instruction bits, based on available extensions
            // and privilege state, without gating in any stall/exception
            // signals.
            let raw_rs1 = wire "raw_rs1" W_REGADDR
            let raw_rs2 = wire "raw_rs2" W_REGADDR
            let raw_rd = wire "raw_rd" W_REGADDR
            let raw_imm = wire "raw_imm" W_DATA
            let raw_alusrc_a = wire "raw_alusrc_a" W_ALUSRC
            let raw_alusrc_b = wire "raw_alusrc_b" W_ALUSRC
            let raw_aluop = wire "raw_aluop" W_ALUOP
            let raw_memop = wire "raw_memop" W_MEMOP
            let raw_mulop = wire "raw_mulop" W_MULOP
            let raw_csr_ren = wireBit "raw_csr_ren"
            let raw_csr_wen = wireBit "raw_csr_wen"
            let raw_csr_wtype = wire "raw_csr_wtype" 2
            let raw_csr_w_imm = wireBit "raw_csr_w_imm"
            let raw_branchcond = wire "raw_branchcond" W_BCOND
            let raw_addr_is_regoffs = wireBit "raw_addr_is_regoffs"
            let raw_except = wire "raw_except" W_EXCEPT
            let raw_sleep_wfi = wireBit "raw_sleep_wfi"
            let raw_sleep_block = wireBit "raw_sleep_block"
            let raw_sleep_unblock = wireBit "raw_sleep_unblock"
            let raw_fence_i = wireBit "raw_fence_i"
            let raw_fence_d = wireBit "raw_fence_d"

            // The register fields as the instruction has them, which is what
            // an arm reads where upstream reads a raw_ value the arm has not
            // set.
            let rs1_field = named "rs1_field" (instr 19 15)
            let rs2_field = named "rs2_field" (instr 24 20)
            let rd_field = named "rd_field" (instr 11 7)

            // Note this funct3/funct7 are valid only for 32-bit instructions.
            // They are useful for clusters of related ALU ops, such as
            // sh*add, clmul.
            slice 14 12 io.fd_cir ==> io.d_funct3_32b
            slice 31 25 io.fd_cir ==> io.d_funct7_32b
            // What several arms give, said once.
            let debug_invalid = if config.DEBUG_SUPPORT then io.debug_mode else lit 0UL 1
            let link_offset = mux io.fd_cir_is_32bit (word32 4UL) (word32 2UL)
            let fence_i_except = mux io.debug_mode (lit EXCEPT_NONE W_EXCEPT) (lit EXCEPT_REFETCH W_EXCEPT)

            let ecall_except =
                if config.U_MODE then
                    mux io.m_mode (lit EXCEPT_ECALL_M W_EXCEPT) (lit EXCEPT_ECALL_U W_EXCEPT)
                else
                    lit EXCEPT_ECALL_M W_EXCEPT

            // The two power management hints, which are `slt` to the zero
            // register from the zero register.
            let is_h3_hint = bnot (anyBitSet rd_field) &&& bnot (anyBitSet rs1_field)
            let is_h3_block = named "is_h3_block" (is_h3_hint &&& eq rs2_field 0UL)
            let is_h3_unblock = named "is_h3_unblock" (is_h3_hint &&& eq rs2_field 1UL)

            // An arm of upstream's casez over the instruction, and one that
            // is there only with an extension: without it upstream's arm says
            // the instruction is invalid and nothing more, which is what no
            // arm at all says.
            let arm (label: string) (pattern: BitPattern) (drives: Drive list) = label, pattern, Some drives

            let armIf (present: bool) (label: string) (pattern: BitPattern) (drives: Drive list) =
                label, pattern, (if present then Some drives else None)

            casezTable
                d_instr
                // funct7, rs2, rs1, funct3, rd and the opcode
                [ 31, 25; 24, 20; 19, 15; 14, 12; 11, 7; 6, 0 ]
                // Assign some defaults
                [ raw_rs1 <-- rs1_field
                  raw_rs2 <-- rs2_field
                  raw_rd <-- rd_field
                  raw_imm <-- d_imm_i
                  raw_alusrc_a <-- ALUSRCA_RS1
                  raw_alusrc_b <-- ALUSRCB_RS2
                  raw_aluop <-- ALUOP_ADD
                  raw_memop <-- MEMOP_NONE
                  raw_mulop <-- M_OP_MUL
                  raw_csr_ren <-- 0UL
                  raw_csr_wen <-- 0UL
                  raw_csr_wtype <-- CSR_WTYPE_W
                  raw_csr_w_imm <-- 0UL
                  raw_branchcond <-- BCOND_NEVER
                  raw_addr_is_regoffs <-- 0UL
                  raw_except <-- EXCEPT_NONE
                  raw_sleep_wfi <-- 0UL
                  raw_sleep_block <-- 0UL
                  raw_sleep_unblock <-- 0UL
                  raw_fence_i <-- 0UL
                  raw_fence_d <-- 0UL
                  d_invalid_32bit <-- 0UL ]
                [
                  arm "beq" RVOPC_BEQ
                      [ d_invalid_32bit <-- debug_invalid
                        raw_rd <-- X0
                        raw_aluop <-- ALUOP_SUB
                        raw_branchcond <-- BCOND_ZERO ]
                  arm "bne" RVOPC_BNE
                      [ d_invalid_32bit <-- debug_invalid
                        raw_rd <-- X0
                        raw_aluop <-- ALUOP_SUB
                        raw_branchcond <-- BCOND_NZERO ]
                  arm "blt" RVOPC_BLT
                      [ d_invalid_32bit <-- debug_invalid
                        raw_rd <-- X0
                        raw_aluop <-- ALUOP_LT
                        raw_branchcond <-- BCOND_NZERO ]
                  arm "bge" RVOPC_BGE
                      [ d_invalid_32bit <-- debug_invalid
                        raw_rd <-- X0
                        raw_aluop <-- ALUOP_LT
                        raw_branchcond <-- BCOND_ZERO ]
                  arm "bltu" RVOPC_BLTU
                      [ d_invalid_32bit <-- debug_invalid
                        raw_rd <-- X0
                        raw_aluop <-- ALUOP_LTU
                        raw_branchcond <-- BCOND_NZERO ]
                  arm "bgeu" RVOPC_BGEU
                      [ d_invalid_32bit <-- debug_invalid
                        raw_rd <-- X0
                        raw_aluop <-- ALUOP_LTU
                        raw_branchcond <-- BCOND_ZERO ]
                  arm "jalr" RVOPC_JALR
                      [ d_invalid_32bit <-- debug_invalid
                        raw_branchcond <-- BCOND_ALWAYS
                        raw_addr_is_regoffs <-- 1UL
                        raw_rs2 <-- X0
                        raw_aluop <-- ALUOP_ADD
                        raw_alusrc_a <-- ALUSRCA_PC
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_imm <-- link_offset ]
                  arm "jal" RVOPC_JAL
                      [ d_invalid_32bit <-- debug_invalid
                        raw_branchcond <-- BCOND_ALWAYS
                        raw_rs1 <-- X0
                        raw_rs2 <-- X0
                        raw_aluop <-- ALUOP_ADD
                        raw_alusrc_a <-- ALUSRCA_PC
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_imm <-- link_offset ]
                  arm "lui" RVOPC_LUI
                      [ raw_aluop <-- ALUOP_RS2
                        raw_imm <-- d_imm_u
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_rs2 <-- X0
                        raw_rs1 <-- X0 ]
                  arm "auipc" RVOPC_AUIPC
                      [ d_invalid_32bit <-- debug_invalid
                        raw_aluop <-- ALUOP_ADD
                        raw_imm <-- d_imm_u
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_rs2 <-- X0
                        raw_alusrc_a <-- ALUSRCA_PC
                        raw_rs1 <-- X0 ]
                  arm "addi" RVOPC_ADDI
                      [ raw_aluop <-- ALUOP_ADD
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_rs2 <-- X0 ]
                  arm "slli" RVOPC_SLLI
                      [ raw_aluop <-- ALUOP_SLL
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_rs2 <-- X0 ]
                  arm "slti" RVOPC_SLTI
                      [ raw_aluop <-- ALUOP_LT
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_rs2 <-- X0 ]
                  arm "sltiu" RVOPC_SLTIU
                      [ raw_aluop <-- ALUOP_LTU
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_rs2 <-- X0 ]
                  arm "xori" RVOPC_XORI
                      [ raw_aluop <-- ALUOP_XOR
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_rs2 <-- X0 ]
                  arm "srli" RVOPC_SRLI
                      [ raw_aluop <-- ALUOP_SRL
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_rs2 <-- X0 ]
                  arm "srai" RVOPC_SRAI
                      [ raw_aluop <-- ALUOP_SRA
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_rs2 <-- X0 ]
                  arm "ori" RVOPC_ORI
                      [ raw_aluop <-- ALUOP_OR
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_rs2 <-- X0 ]
                  arm "andi" RVOPC_ANDI
                      [ raw_aluop <-- ALUOP_AND
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM
                        raw_rs2 <-- X0 ]
                  arm "add" RVOPC_ADD
                      [ raw_aluop <-- ALUOP_ADD ]
                  arm "sub" RVOPC_SUB
                      [ raw_aluop <-- ALUOP_SUB ]
                  arm "sll" RVOPC_SLL
                      [ raw_aluop <-- ALUOP_SLL ]
                  arm "sltu" RVOPC_SLTU
                      [ raw_aluop <-- ALUOP_LTU ]
                  arm "xor" RVOPC_XOR
                      [ raw_aluop <-- ALUOP_XOR ]
                  arm "srl" RVOPC_SRL
                      [ raw_aluop <-- ALUOP_SRL ]
                  arm "sra" RVOPC_SRA
                      [ raw_aluop <-- ALUOP_SRA ]
                  arm "or" RVOPC_OR
                      [ raw_aluop <-- ALUOP_OR ]
                  arm "and" RVOPC_AND
                      [ raw_aluop <-- ALUOP_AND ]
                  arm "lb" RVOPC_LB
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_rs2 <-- X0
                        raw_memop <-- MEMOP_LB ]
                  arm "lh" RVOPC_LH
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_rs2 <-- X0
                        raw_memop <-- MEMOP_LH ]
                  arm "lw" RVOPC_LW
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_rs2 <-- X0
                        raw_memop <-- MEMOP_LW ]
                  arm "lbu" RVOPC_LBU
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_rs2 <-- X0
                        raw_memop <-- MEMOP_LBU ]
                  arm "lhu" RVOPC_LHU
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_rs2 <-- X0
                        raw_memop <-- MEMOP_LHU ]
                  arm "sb" RVOPC_SB
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_aluop <-- ALUOP_RS2
                        raw_memop <-- MEMOP_SB
                        raw_rd <-- X0 ]
                  arm "sh" RVOPC_SH
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_aluop <-- ALUOP_RS2
                        raw_memop <-- MEMOP_SH
                        raw_rd <-- X0 ]
                  arm "sw" RVOPC_SW
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_aluop <-- ALUOP_RS2
                        raw_memop <-- MEMOP_SW
                        raw_rd <-- X0 ]
                  // h3.block (power management hint) d_invalid_32bit = trap_wfi; raw_sleep_block = !trap_wfi; end else if (raw_rs2 == 5'h01) begin // h3.unblock (power management hint) d_invalid_32bit = trap_wfi; raw_sleep_unblock = !trap_wfi; end end end
                  arm "slt" RVOPC_SLT
                      ([ raw_aluop <-- ALUOP_LT ]
                       @ (if config.EXTENSION_XH3POWER then
                              // h3.block and h3.unblock (power management hints)
                              whenever is_h3_block [ d_invalid_32bit <-- io.trap_wfi; raw_sleep_block <-- (bnot io.trap_wfi) ]
                              @ whenever is_h3_unblock [ d_invalid_32bit <-- io.trap_wfi; raw_sleep_unblock <-- (bnot io.trap_wfi) ]
                          else
                              []))
                  armIf config.EXTENSION_M "mul" RVOPC_MUL
                      [ raw_aluop <-- ALUOP_MULDIV
                        raw_mulop <-- M_OP_MUL ]
                  armIf config.EXTENSION_M "mulh" RVOPC_MULH
                      [ raw_aluop <-- ALUOP_MULDIV
                        raw_mulop <-- M_OP_MULH ]
                  armIf config.EXTENSION_M "mulhsu" RVOPC_MULHSU
                      [ raw_aluop <-- ALUOP_MULDIV
                        raw_mulop <-- M_OP_MULHSU ]
                  armIf config.EXTENSION_M "mulhu" RVOPC_MULHU
                      [ raw_aluop <-- ALUOP_MULDIV
                        raw_mulop <-- M_OP_MULHU ]
                  armIf config.EXTENSION_M "div" RVOPC_DIV
                      [ raw_aluop <-- ALUOP_MULDIV
                        raw_mulop <-- M_OP_DIV ]
                  armIf config.EXTENSION_M "divu" RVOPC_DIVU
                      [ raw_aluop <-- ALUOP_MULDIV
                        raw_mulop <-- M_OP_DIVU ]
                  armIf config.EXTENSION_M "rem" RVOPC_REM
                      [ raw_aluop <-- ALUOP_MULDIV
                        raw_mulop <-- M_OP_REM ]
                  armIf config.EXTENSION_M "remu" RVOPC_REMU
                      [ raw_aluop <-- ALUOP_MULDIV
                        raw_mulop <-- M_OP_REMU ]
                  armIf config.EXTENSION_A "lr_w" RVOPC_LR_W
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_memop <-- MEMOP_LR_W
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_A "sc_w" RVOPC_SC_W
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_memop <-- MEMOP_SC_W
                        raw_aluop <-- ALUOP_RS2 ]
                  armIf config.EXTENSION_A "amoswap_w" RVOPC_AMOSWAP_W
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_memop <-- MEMOP_AMO
                        raw_aluop <-- ALUOP_RS2 ]
                  armIf config.EXTENSION_A "amoadd_w" RVOPC_AMOADD_W
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_memop <-- MEMOP_AMO
                        raw_aluop <-- ALUOP_ADD ]
                  armIf config.EXTENSION_A "amoxor_w" RVOPC_AMOXOR_W
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_memop <-- MEMOP_AMO
                        raw_aluop <-- ALUOP_XOR ]
                  armIf config.EXTENSION_A "amoand_w" RVOPC_AMOAND_W
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_memop <-- MEMOP_AMO
                        raw_aluop <-- ALUOP_AND ]
                  armIf config.EXTENSION_A "amoor_w" RVOPC_AMOOR_W
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_memop <-- MEMOP_AMO
                        raw_aluop <-- ALUOP_OR ]
                  armIf config.EXTENSION_A "amomin_w" RVOPC_AMOMIN_W
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_memop <-- MEMOP_AMO
                        raw_aluop <-- ALUOP_MIN ]
                  armIf config.EXTENSION_A "amomax_w" RVOPC_AMOMAX_W
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_memop <-- MEMOP_AMO
                        raw_aluop <-- ALUOP_MAX ]
                  armIf config.EXTENSION_A "amominu_w" RVOPC_AMOMINU_W
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_memop <-- MEMOP_AMO
                        raw_aluop <-- ALUOP_MINU ]
                  armIf config.EXTENSION_A "amomaxu_w" RVOPC_AMOMAXU_W
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_memop <-- MEMOP_AMO
                        raw_aluop <-- ALUOP_MAXU ]
                  armIf config.EXTENSION_ZILSD "ld" RVOPC_LD
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_rs2 <-- X0
                        raw_memop <-- MEMOP_LW
                        raw_rd <-- (cat (slice 11 8 d_instr) d_lspair_reg_sel) ]
                  armIf config.EXTENSION_ZILSD "sd" RVOPC_SD
                      [ raw_addr_is_regoffs <-- 1UL
                        raw_rd <-- X0
                        raw_memop <-- MEMOP_SW
                        raw_rs2 <-- (cat (slice 24 21 d_instr) d_lspair_reg_sel)
                        raw_aluop <-- ALUOP_RS2 ]
                  armIf config.EXTENSION_ZBA "sh1add" RVOPC_SH1ADD
                      [ raw_aluop <-- ALUOP_SHXADD ]
                  armIf config.EXTENSION_ZBA "sh2add" RVOPC_SH2ADD
                      [ raw_aluop <-- ALUOP_SHXADD ]
                  armIf config.EXTENSION_ZBA "sh3add" RVOPC_SH3ADD
                      [ raw_aluop <-- ALUOP_SHXADD ]
                  armIf config.EXTENSION_ZBB "andn" RVOPC_ANDN
                      [ raw_aluop <-- ALUOP_ANDN ]
                  armIf config.EXTENSION_ZBB "clz" RVOPC_CLZ
                      [ raw_aluop <-- ALUOP_CLZ
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_ZBB "cpop" RVOPC_CPOP
                      [ raw_aluop <-- ALUOP_CPOP
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_ZBB "ctz" RVOPC_CTZ
                      [ raw_aluop <-- ALUOP_CTZ
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_ZBB "max" RVOPC_MAX
                      [ raw_aluop <-- ALUOP_MAX ]
                  armIf config.EXTENSION_ZBB "maxu" RVOPC_MAXU
                      [ raw_aluop <-- ALUOP_MAXU ]
                  armIf config.EXTENSION_ZBB "min" RVOPC_MIN
                      [ raw_aluop <-- ALUOP_MIN ]
                  armIf config.EXTENSION_ZBB "minu" RVOPC_MINU
                      [ raw_aluop <-- ALUOP_MINU ]
                  armIf config.EXTENSION_ZBB "orc_b" RVOPC_ORC_B
                      [ raw_aluop <-- ALUOP_ORC_B
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_ZBB "orn" RVOPC_ORN
                      [ raw_aluop <-- ALUOP_ORN ]
                  armIf config.EXTENSION_ZBB "rev8" RVOPC_REV8
                      [ raw_aluop <-- ALUOP_REV8
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_ZBB "rol" RVOPC_ROL
                      [ raw_aluop <-- ALUOP_ROL ]
                  armIf config.EXTENSION_ZBB "ror" RVOPC_ROR
                      [ raw_aluop <-- ALUOP_ROR ]
                  armIf config.EXTENSION_ZBB "rori" RVOPC_RORI
                      [ raw_aluop <-- ALUOP_ROR
                        raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM ]
                  armIf config.EXTENSION_ZBB "sext_b" RVOPC_SEXT_B
                      [ raw_aluop <-- ALUOP_SEXT_B
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_ZBB "sext_h" RVOPC_SEXT_H
                      [ raw_aluop <-- ALUOP_SEXT_H
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_ZBB "xnor" RVOPC_XNOR
                      [ raw_aluop <-- ALUOP_XNOR ]
                  // Note: ZEXT_H is a subset of PACK from Zbkb. This is fine as long
                  // as this case appears first, since Zbkb implies Zbb on Hazard3.
                  armIf config.EXTENSION_ZBB "zext_h" RVOPC_ZEXT_H
                      [ raw_aluop <-- ALUOP_ZEXT_H
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_ZBC "clmul" RVOPC_CLMUL
                      [ raw_aluop <-- ALUOP_CLMUL ]
                  armIf config.EXTENSION_ZBC "clmulh" RVOPC_CLMULH
                      [ raw_aluop <-- ALUOP_CLMUL ]
                  armIf config.EXTENSION_ZBC "clmulr" RVOPC_CLMULR
                      [ raw_aluop <-- ALUOP_CLMUL ]
                  armIf config.EXTENSION_ZBS "bclr" RVOPC_BCLR
                      [ raw_aluop <-- ALUOP_BCLR ]
                  armIf config.EXTENSION_ZBS "bclri" RVOPC_BCLRI
                      [ raw_aluop <-- ALUOP_BCLR
                        raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM ]
                  armIf config.EXTENSION_ZBS "bext" RVOPC_BEXT
                      [ raw_aluop <-- ALUOP_BEXT ]
                  armIf config.EXTENSION_ZBS "bexti" RVOPC_BEXTI
                      [ raw_aluop <-- ALUOP_BEXT
                        raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM ]
                  armIf config.EXTENSION_ZBS "binv" RVOPC_BINV
                      [ raw_aluop <-- ALUOP_BINV ]
                  armIf config.EXTENSION_ZBS "binvi" RVOPC_BINVI
                      [ raw_aluop <-- ALUOP_BINV
                        raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM ]
                  armIf config.EXTENSION_ZBS "bset" RVOPC_BSET
                      [ raw_aluop <-- ALUOP_BSET ]
                  armIf config.EXTENSION_ZBS "bseti" RVOPC_BSETI
                      [ raw_aluop <-- ALUOP_BSET
                        raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM ]
                  armIf config.EXTENSION_ZBKB "pack" RVOPC_PACK
                      [ raw_aluop <-- ALUOP_PACK ]
                  armIf config.EXTENSION_ZBKB "packh" RVOPC_PACKH
                      [ raw_aluop <-- ALUOP_PACKH ]
                  armIf config.EXTENSION_ZBKB "brev8" RVOPC_BREV8
                      [ raw_aluop <-- ALUOP_BREV8
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_ZBKB "unzip" RVOPC_UNZIP
                      [ raw_aluop <-- ALUOP_UNZIP
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_ZBKB "zip" RVOPC_ZIP
                      [ raw_aluop <-- ALUOP_ZIP
                        raw_rs2 <-- X0 ]
                  armIf config.EXTENSION_ZBKX "xperm8" RVOPC_XPERM8
                      [ raw_aluop <-- ALUOP_XPERM ]
                  armIf config.EXTENSION_ZBKX "xperm4" RVOPC_XPERM4
                      [ raw_aluop <-- ALUOP_XPERM ]
                  armIf config.EXTENSION_XH3BEXTM "h3_bextm" RVOPC_H3_BEXTM
                      [ raw_aluop <-- ALUOP_BEXTM ]
                  armIf config.EXTENSION_XH3BEXTM "h3_bextmi" RVOPC_H3_BEXTMI
                      [ raw_aluop <-- ALUOP_BEXTM
                        raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_alusrc_b <-- ALUSRCB_IMM ]
                  armIf HAVE_CSR "csrrw" RVOPC_CSRRW
                      [ raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_csr_wen <-- 1UL
                        raw_csr_ren <-- (anyBitSet rd_field)
                        raw_csr_wtype <-- CSR_WTYPE_W ]
                  armIf HAVE_CSR "csrrs" RVOPC_CSRRS
                      [ raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_csr_wen <-- (anyBitSet rs1_field)
                        raw_csr_ren <-- 1UL
                        raw_csr_wtype <-- CSR_WTYPE_S ]
                  armIf HAVE_CSR "csrrc" RVOPC_CSRRC
                      [ raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_csr_wen <-- (anyBitSet rs1_field)
                        raw_csr_ren <-- 1UL
                        raw_csr_wtype <-- CSR_WTYPE_C ]
                  armIf HAVE_CSR "csrrwi" RVOPC_CSRRWI
                      [ raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_csr_wen <-- 1UL
                        raw_csr_ren <-- (anyBitSet rd_field)
                        raw_csr_wtype <-- CSR_WTYPE_W
                        raw_csr_w_imm <-- 1UL ]
                  armIf HAVE_CSR "csrrsi" RVOPC_CSRRSI
                      [ raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_csr_wen <-- (anyBitSet rs1_field)
                        raw_csr_ren <-- 1UL
                        raw_csr_wtype <-- CSR_WTYPE_S
                        raw_csr_w_imm <-- 1UL ]
                  armIf HAVE_CSR "csrrci" RVOPC_CSRRCI
                      [ raw_rs2 <-- X0
                        raw_imm <-- d_imm_i
                        raw_csr_wen <-- (anyBitSet rs1_field)
                        raw_csr_ren <-- 1UL
                        raw_csr_wtype <-- CSR_WTYPE_C
                        raw_csr_w_imm <-- 1UL ]
                  // Note rs1/rd are zero in instruction
                  arm "fence" RVOPC_FENCE
                      [ raw_rs2 <-- X0
                        raw_fence_d <-- 1UL ]
                  // note rs1/rs2/rd are zero in instruction
                  armIf config.EXTENSION_ZIFENCEI "fence_i" RVOPC_FENCE_I
                      [ raw_except <-- fence_i_except
                        raw_fence_i <-- 1UL ]
                  armIf HAVE_CSR "ecall" RVOPC_ECALL
                      [ raw_except <-- ecall_except
                        raw_rs2 <-- X0
                        raw_rs1 <-- X0
                        raw_rd <-- X0 ]
                  armIf HAVE_CSR "ebreak" RVOPC_EBREAK
                      [ raw_except <-- EXCEPT_EBREAK
                        raw_rs2 <-- X0
                        raw_rs1 <-- X0
                        raw_rd <-- X0 ]
                  armIf HAVE_CSR "mret" RVOPC_MRET
                      (whenever
                          io.m_mode
                          [ raw_except <-- EXCEPT_MRET
                            raw_rs2 <-- X0
                            raw_rs1 <-- X0
                            raw_rd <-- X0 ]
                       @ whenever (bnot io.m_mode) [ d_invalid_32bit <-- 1UL ])
                  armIf HAVE_CSR "wfi" RVOPC_WFI
                      (whenever
                          (bnot io.trap_wfi)
                          [ raw_sleep_wfi <-- 1UL
                            raw_rs2 <-- X0
                            raw_rs1 <-- X0
                            raw_rd <-- X0 ]
                       @ whenever io.trap_wfi [ d_invalid_32bit <-- 1UL ]) ]
                [ d_invalid_32bit <-- 1UL ]

            if config.EXTENSION_E then
                If (slice 4 4 raw_rd ||| slice 4 4 raw_rs1 ||| slice 4 4 raw_rs2) (fun () -> 1UL ==> d_invalid_32bit)

            // Then gate key signals based on CIR fullness, fetch faults etc.
            // The split helps to avoid an event scheduling feedback loop that
            // makes simulators unhappy and slow, particularly verilator
            let masked (regnum: Expr) = if config.EXTENSION_E then regnum &&& lit 0xfUL W_REGADDR else regnum

            // Pass through by default
            masked raw_rs1 ==> io.d_rs1
            masked raw_rs2 ==> io.d_rs2
            masked raw_rd ==> io.d_rd
            raw_imm ==> io.d_imm
            raw_alusrc_a ==> io.d_alusrc_a
            raw_alusrc_b ==> io.d_alusrc_b
            raw_aluop ==> io.d_aluop
            raw_memop ==> io.d_memop
            raw_mulop ==> io.d_mulop
            raw_csr_ren ==> io.d_csr_ren
            raw_csr_wen ==> io.d_csr_wen
            raw_csr_wtype ==> io.d_csr_wtype
            raw_csr_w_imm ==> io.d_csr_w_imm
            raw_branchcond ==> io.d_branchcond
            raw_addr_is_regoffs ==> io.d_addr_is_regoffs
            raw_except ==> io.d_except
            raw_sleep_wfi ==> io.d_sleep_wfi
            raw_sleep_block ==> io.d_sleep_block
            raw_sleep_unblock ==> io.d_sleep_unblock
            raw_fence_i ==> io.d_fence_i
            raw_fence_d ==> io.d_fence_d

            If (d_invalid ||| d_starved ||| d_except_instr_bus_fault ||| partial_predicted_branch) (fun () ->
                0UL ==> io.d_rs1
                0UL ==> io.d_rs2
                0UL ==> io.d_rd
                MEMOP_NONE ==> io.d_memop
                BCOND_NEVER ==> io.d_branchcond
                0UL ==> io.d_csr_ren
                0UL ==> io.d_csr_wen
                EXCEPT_NONE ==> io.d_except
                0UL ==> io.d_sleep_wfi
                0UL ==> io.d_sleep_block
                0UL ==> io.d_sleep_unblock
                0UL ==> io.d_fence_i
                0UL ==> io.d_fence_d

                if config.EXTENSION_M then
                    ALUOP_ADD ==> io.d_aluop

                ifElse
                    [ d_except_instr_bus_fault, (fun () -> EXCEPT_INSTR_FAULT ==> io.d_except)
                      d_invalid &&& bnot d_starved, (fun () -> EXCEPT_INSTR_ILLEGAL ==> io.d_except) ])

            If partial_predicted_branch (fun () ->
                0UL ==> io.d_addr_is_regoffs
                BCOND_ALWAYS ==> io.d_branchcond)

            If cir_lock_prev (fun () -> BCOND_NEVER ==> io.d_branchcond))
