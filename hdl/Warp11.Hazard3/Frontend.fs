// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_frontend.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.Frontend

open Warp11

type Io =
    { // Fetch interface
      // addr_vld may be asserted at any time, but after assertion,
      // neither addr nor addr_vld may change until the cycle after addr_rdy.
      // There is no backpressure on the data interface; the front end
      // must ensure it does not request data it cannot receive.
      // addr_rdy and dat_vld may be functions of hready, and
      // may not be used to compute combinational outputs.
      mem_size: Expr // 1'b1 -> 32 bit access
      mem_addr: Expr
      mem_priv: Expr
      mem_addr_vld: Expr
      mem_addr_rdy: Expr
      mem_data: Expr
      mem_data_err: Expr
      mem_data_vld: Expr
      // Jump/flush interface
      // Processor may assert vld at any time. The request will not go through
      // unless rdy is high. Processor *may* alter request during this time.
      // Inputs must not be a function of hready.
      jump_target: Expr
      jump_priv: Expr
      jump_target_vld: Expr
      jump_target_rdy: Expr
      // Interface to the branch target buffer. `src_addr` is the address of
      // the last halfword of a taken backward branch. The frontend redirects
      // fetch such that `src_addr` appears to be sequentially followed by
      // `target`.
      btb_set: Expr
      btb_set_src_addr: Expr
      btb_set_src_size: Expr
      btb_set_target_addr: Expr
      btb_clear: Expr
      btb_target_addr_out: Expr
      // Interface to Decode
      cir: Expr // Current instruction register; pre-expanded to 32-bit
      cir_raw: Expr // Unexpanded instruction data
      cir_vld: Expr // number of valid halfwords in CIR
      cir_use: Expr // number of halfwords D intends to consume; *may* be a function of hready
      cir_err: Expr // Bus error on upper/lower halfword of CIR.
      cir_predbranch: Expr // Set for last halfword of a predicted-taken branch
      cir_break_any: Expr // Set for exact match of a breakpoint address on CIR LSB
      cir_break_d_mode: Expr // As above but specifically break to debug mode
      cir_is_32bit: Expr // Can't be decoded from CIR due to pre-expansion
      cir_invalid_16bit: Expr // Expanded an invalid 32-bit instruction
      cir_is_uop: Expr // Current instruction is part of a micro-op sequence
      cir_uop_nonfinal: Expr // ...and there are more to follow in this instruction
      cir_uop_no_pc_update: Expr // Suppress PC increment or jump (note the jump in cm.popret is not the final uop!)
      cir_uop_atomic: Expr // Prevent IRQ entry, so intermediate states are not observed
      uop_stall: Expr
      uop_clear: Expr
      // "flush_behind": do not flush the oldest instruction when accepting a
      //  jump request (but still flush younger instructions). Sometimes a
      //  stalled instruction may assert a jump request, because e.g. the stall
      //  is dependent on a bus stall signal so can't gate the request.
      cir_flush_behind: Expr
      // Required for regnum predecode when Zilsd is enabled:
      df_lspair_phase_next: Expr
      // Signal to power controller that power down is safe. (When going to
      // sleep, first the pipeline is stalled, and then the power controller
      // waits for the frontend to naturally come to a halt before releasing
      // its power request. This avoids manually halting the frontend.)
      pwrdown_ok: Expr
      // Signal to delay the first instruction fetch following reset, because
      // powerup has not yet been negotiated.
      delay_first_fetch: Expr
      // Provide the rs1/rs2 register numbers which will be in CIR next cycle.
      // Coarse: valid if this instruction has a nonzero register operand.
      // (Suitable for regfile read)
      predecode_rs1_coarse: Expr
      predecode_rs2_coarse: Expr
      // Fine: like coarse, but accurate zeroing when the operand is implicit.
      // (Suitable for bypass. Still not precise enough for stall logic.)
      predecode_rs1_fine: Expr
      predecode_rs2_fine: Expr
      // Debugger instruction injection: instruction fetch is suppressed when
      // in debug halt state, and the DM can then inject instructions into the
      // last entry of the prefetch queue using the vld/rdy handshake.
      debug_mode: Expr
      dbg_instr_data: Expr
      dbg_instr_data_vld: Expr
      dbg_instr_data_rdy: Expr
      // PMP query->kill interface for X permission checks
      pmp_i_addr: Expr
      pmp_i_m_mode: Expr
      pmp_i_kill: Expr
      // Trigger unit query->break interface for breakpoints
      trigger_addr: Expr
      trigger_m_mode: Expr
      trigger_break_any: Expr
      trigger_break_d_mode: Expr }

let hazard3_frontend (config: Config) =
    let W_BUNDLE = 16
    // This is the minimum for full throughput (enough to avoid dropping data
    // when decode stalls) and there is no significant advantage to going
    // larger.
    let FIFO_DEPTH = 2
    let C = config.EXTENSION_C
    let BRANCH_PREDICTOR = config.BRANCH_PREDICTOR
    let DEBUG_SUPPORT = config.DEBUG_SUPPORT

    defClocked
        "hazard3_frontend"
        (fun p ->
            { mem_size = p.outPort "mem_size" 1
              mem_addr = p.outPort "mem_addr" W_ADDR
              mem_priv = p.outPort "mem_priv" 1
              mem_addr_vld = p.outPort "mem_addr_vld" 1
              mem_addr_rdy = p.inPort "mem_addr_rdy" 1
              mem_data = p.inPort "mem_data" W_DATA
              mem_data_err = p.inPort "mem_data_err" 1
              mem_data_vld = p.inPort "mem_data_vld" 1
              jump_target = p.inPort "jump_target" W_ADDR
              jump_priv = p.inPort "jump_priv" 1
              jump_target_vld = p.inPort "jump_target_vld" 1
              jump_target_rdy = p.outPort "jump_target_rdy" 1
              btb_set = p.inPort "btb_set" 1
              btb_set_src_addr = p.inPort "btb_set_src_addr" W_ADDR
              btb_set_src_size = p.inPort "btb_set_src_size" 1
              btb_set_target_addr = p.inPort "btb_set_target_addr" W_ADDR
              btb_clear = p.inPort "btb_clear" 1
              btb_target_addr_out = p.outPort "btb_target_addr_out" W_ADDR
              cir = p.outPort "cir" 32
              cir_raw = p.outPort "cir_raw" 32
              cir_vld = p.outPort "cir_vld" 2
              cir_use = p.inPort "cir_use" 2
              cir_err = p.outPort "cir_err" 2
              cir_predbranch = p.outPort "cir_predbranch" 2
              cir_break_any = p.outPort "cir_break_any" 1
              cir_break_d_mode = p.outPort "cir_break_d_mode" 1
              cir_is_32bit = p.outPort "cir_is_32bit" 1
              cir_invalid_16bit = p.outPort "cir_invalid_16bit" 1
              cir_is_uop = p.outPort "cir_is_uop" 1
              cir_uop_nonfinal = p.outPort "cir_uop_nonfinal" 1
              cir_uop_no_pc_update = p.outPort "cir_uop_no_pc_update" 1
              cir_uop_atomic = p.outPort "cir_uop_atomic" 1
              uop_stall = p.inPort "uop_stall" 1
              uop_clear = p.inPort "uop_clear" 1
              cir_flush_behind = p.inPort "cir_flush_behind" 1
              df_lspair_phase_next = p.inPort "df_lspair_phase_next" 1
              pwrdown_ok = p.outPort "pwrdown_ok" 1
              delay_first_fetch = p.inPort "delay_first_fetch" 1
              predecode_rs1_coarse = p.outPort "predecode_rs1_coarse" 5
              predecode_rs2_coarse = p.outPort "predecode_rs2_coarse" 5
              predecode_rs1_fine = p.outPort "predecode_rs1_fine" 5
              predecode_rs2_fine = p.outPort "predecode_rs2_fine" 5
              debug_mode = p.inPort "debug_mode" 1
              dbg_instr_data = p.inPort "dbg_instr_data" W_DATA
              dbg_instr_data_vld = p.inPort "dbg_instr_data_vld" 1
              dbg_instr_data_rdy = p.outPort "dbg_instr_data_rdy" 1
              pmp_i_addr = p.outPort "pmp_i_addr" W_ADDR
              pmp_i_m_mode = p.outPort "pmp_i_m_mode" 1
              pmp_i_kill = p.inPort "pmp_i_kill" 1
              trigger_addr = p.outPort "trigger_addr" W_ADDR
              trigger_m_mode = p.outPort "trigger_m_mode" 1
              trigger_break_any = p.inPort "trigger_break_any" 2
              trigger_break_d_mode = p.inPort "trigger_break_d_mode" 2 })
        (fun (io: Io) ->
            let zero = lit 0UL 1
            let one = lit 1UL 1
            let bit (index: int) (value: Expr) = slice index index value
            let word32 (value: uint64) = lit value 32
            let two (value: uint64) = lit value 2

            // What a configuration has not got is a constant here.
            let onlyWith (present: bool) (value: Expr) = if present then value else lit 0UL (width value)
            let debug_mode_here = onlyWith DEBUG_SUPPORT io.debug_mode
            let jump_priv_here = if config.U_MODE then io.jump_priv else one

            // ----------------------------------------------------------------
            // Fetch queue

            let jump_target_rdy = wireBit "jump_target_rdy_w"
            let jump_now = named "jump_now" (io.jump_target_vld &&& jump_target_rdy)

            let mem_data_hwvld = regInit "mem_data_hwvld" 2 3UL

            // PMP X faults are checked in parallel with the fetch (fine if
            // executable memory is read-idempotent) and failures are promoted
            // to bus errors:
            let pmp_kill_fetch_dph = wireBit "pmp_kill_fetch_dph"
            let mem_or_pmp_err = named "mem_or_pmp_err" (io.mem_data_err ||| pmp_kill_fetch_dph)

            // Similarly, breakpoint matches are checked during fetch data
            // phase. These are called mem_xxx because they are the breakpoint
            // metadata for the data coming back from memory in this dphase.
            let mem_break_any = wire "mem_break_any" 2
            let mem_break_d_mode = wire "mem_break_d_mode" 2

            // Mark data as containing a predicted-taken branch instruction so
            // that mispredicts can be recovered -- need to track both
            // halfwords so that we can mark the entire instruction, and
            // nothing but the instruction:
            let mem_data_predbranch = reg "mem_data_predbranch" 2

            // Bus errors (and other metadata) travel alongside data. They
            // cause an exception if the core decodes the instruction, but
            // until then can be flushed harmlessly.
            //
            // Upstream's arrays have one element more than the queue is deep,
            // for what comes after the last: the data arriving, and nothing
            // else. Here an element is a register and that last one is wires,
            // but for its valid bits, which upstream keeps a register too.
            let entry (index: int) (name: string) (bits: int) (beyond: Expr) =
                if index < FIFO_DEPTH then
                    reg $"{name}_%d{index}" bits
                else
                    named $"{name}_%d{index}" beyond

            let entries = [ 0..FIFO_DEPTH ]
            let fifo_mem = [ for i in entries -> entry i "fifo_mem" W_DATA io.mem_data ]
            let fifo_err = [ for i in entries -> entry i "fifo_err" 1 zero ]
            let fifo_break_any = [ for i in entries -> entry i "fifo_break_any" 2 (two 0UL) ]
            let fifo_break_d_mode = [ for i in entries -> entry i "fifo_break_d_mode" 2 (two 0UL) ]
            let fifo_predbranch = [ for i in entries -> entry i "fifo_predbranch" 2 (two 0UL) ]
            let fifo_valid_hw = [ for i in entries -> reg $"fifo_valid_hw_%d{i}" 2 ]

            let fifo_valid =
                [ for i in entries ->
                      named $"fifo_valid_%d{i}" (if C then anyBitSet fifo_valid_hw[i] else bit 0 fifo_valid_hw[i]) ]

            // valid-to-right condition
            let fifo_valid_m1 = [ for i in entries -> named $"fifo_valid_m1_%d{i}" (if i = 0 then one else fifo_valid[i - 1]) ]

            let fifo_rdata = fifo_mem[0]
            let fifo_full = fifo_valid[FIFO_DEPTH - 1]
            let fifo_empty = named "fifo_empty" (bnot fifo_valid[0])
            let fifo_almost_full = fifo_valid[FIFO_DEPTH - 2]
            let fifo_push = wireBit "fifo_push"
            let fifo_pop = wireBit "fifo_pop"
            let dbg_instr_data_rdy = wireBit "dbg_instr_data_rdy_w"
            let fifo_dbg_inject = named "fifo_dbg_inject" (onlyWith DEBUG_SUPPORT (io.dbg_instr_data_vld &&& dbg_instr_data_rdy))

            for i in 0 .. FIFO_DEPTH - 1 do
                let next (elements: Expr list) (arriving: Expr) = mux fifo_valid[i + 1] elements[i + 1] arriving

                If (fifo_pop ||| (fifo_push &&& bnot fifo_valid[i])) (fun () ->
                    next fifo_mem io.mem_data ==> fifo_mem[i]
                    next fifo_err mem_or_pmp_err ==> fifo_err[i]
                    next fifo_break_any mem_break_any ==> fifo_break_any[i]
                    next fifo_break_d_mode mem_break_d_mode ==> fifo_break_d_mode[i]
                    next fifo_predbranch mem_data_predbranch ==> fifo_predbranch[i])

                selectFirst
                    (two 0UL)
                    [ jump_now, two 0UL
                      fifo_valid[i + 1] &&& fifo_pop, fifo_valid_hw[i + 1]
                      fifo_valid[i] &&& fifo_pop, mem_data_hwvld &&& fill 2 fifo_push
                      fifo_valid[i], fifo_valid_hw[i]
                      fifo_push &&& bnot fifo_pop &&& fifo_valid_m1[i], mem_data_hwvld ]
                ==> fifo_valid_hw[i]

            // Allow DM to inject instructions directly into the lowest-numbered
            // queue entry. This mux should not extend critical path since it
            // is balanced with the instruction-assembly muxes on the queue
            // bypass path. Note that flush takes precedence over debug
            // injection (and the debug module design must account for this)
            if DEBUG_SUPPORT then
                If fifo_dbg_inject (fun () ->
                    io.dbg_instr_data ==> fifo_mem[0]
                    0UL ==> fifo_err[0]
                    0UL ==> fifo_predbranch[0]
                    0UL ==> fifo_break_any[0]
                    0UL ==> fifo_break_d_mode[0]
                    mux jump_now (two 0UL) (two 3UL) ==> fifo_valid_hw[0])

            0UL ==> fifo_valid_hw[FIFO_DEPTH]

            (fifo_full &&& bnot io.jump_target_vld) ||| io.debug_mode ==> io.pwrdown_ok

            // ----------------------------------------------------------------
            // Branch target buffer

            let btb_src_addr = wire "btb_src_addr" W_ADDR
            let btb_src_size = wireBit "btb_src_size"
            let btb_target_addr = wire "btb_target_addr" W_ADDR
            let btb_valid = wireBit "btb_valid"

            if BRANCH_PREDICTOR then
                let btb_src_addr_r = reg "btb_src_addr_r" W_ADDR
                let btb_src_size_r = regBit "btb_src_size_r"
                let btb_target_addr_r = reg "btb_target_addr_r" W_ADDR
                let btb_valid_r = regBit "btb_valid_r"
                btb_src_addr_r ==> btb_src_addr
                btb_src_size_r ==> btb_src_size
                btb_target_addr_r ==> btb_target_addr
                btb_valid_r ==> btb_valid

                ifElse
                    [ // Clear takes precedences over set. E.g. if a taken
                      // branch is in stage 2 and an exception is in stage 3,
                      // we must clear the BTB.
                      io.btb_clear, (fun () -> 0UL ==> btb_valid_r)
                      io.btb_set,
                      (fun () ->
                          io.btb_set_src_addr ==> btb_src_addr_r
                          io.btb_set_src_size ==> btb_src_size_r
                          io.btb_set_target_addr ==> btb_target_addr_r
                          1UL ==> btb_valid_r) ]
            else
                0UL ==> btb_src_addr
                0UL ==> btb_src_size
                0UL ==> btb_target_addr
                0UL ==> btb_valid

            // Decode uses the target address to set the PC to the correct
            // branch target value following a predicted-taken branch (as
            // normally it would update PC by following an X jump request, and
            // in this case there is none).
            //
            // Note this assumes the BTB target has not changed by the time the
            // predicted branch arrives at decode! This is always true because
            // the only way for the target address to change is when an older
            // branch is taken, which would flush the younger predicted-taken
            // branch before it reaches decode.
            btb_target_addr ==> io.btb_target_addr_out

            // ----------------------------------------------------------------
            // Fetch request generation

            // Fetch addr runs ahead of the PC, in word increments.
            let fetch_addr = regInit "fetch_addr" W_ADDR config.RESET_VECTOR
            // M-mode at reset:
            let fetch_priv = regInit "fetch_priv" 1 1UL
            let btb_prev_start_of_overhanging = regBit "btb_prev_start_of_overhanging"
            let mem_aph_hwvld = regInit "mem_aph_hwvld" 2 3UL
            let mem_addr_hold = regBit "mem_addr_hold"

            let btb_match_word =
                named
                    "btb_match_word"
                    (onlyWith BRANCH_PREDICTOR (btb_valid &&& eq (slice (W_ADDR - 1) 2 fetch_addr) (slice (W_ADDR - 1) 2 btb_src_addr)))

            // Catch case where predicted-taken branch instruction extends into next word:
            let btb_src_overhanging = named "btb_src_overhanging" (btb_src_size &&& bit 1 btb_src_addr)

            // Suppress case where we have jumped immediately after a
            // word-aligned halfword-sized branch, and the jump target went
            // into fetch_addr due to an address-phase hold:
            let btb_jumped_beyond =
                named "btb_jumped_beyond" (bnot btb_src_size &&& bnot (bit 1 btb_src_addr) &&& bnot (bit 0 mem_aph_hwvld))

            let btb_match_current_addr =
                named "btb_match_current_addr" (btb_match_word &&& bnot btb_src_overhanging &&& bnot btb_jumped_beyond)

            let btb_match_next_addr = named "btb_match_next_addr" (btb_match_word &&& btb_src_overhanging)
            let btb_match_now = named "btb_match_now" (btb_match_current_addr ||| btb_prev_start_of_overhanging)

            let wordOf (address: Expr) = cat (slice (W_ADDR - 1) 2 address) (two 0UL)
            let jump_target_word = named "jump_target_word" (wordOf io.jump_target)

            // Post-increment if jump request is going straight through
            let jump_target_post_increment =
                named
                    "jump_target_post_increment"
                    (jump_target_word + catAll [ lit 0UL (W_ADDR - 3); io.mem_addr_rdy &&& bnot mem_addr_hold; two 0UL ])

            let mem_addr_vld = wireBit "mem_addr_vld_w"
            let mem_addr_taken = named "mem_addr_taken" (mem_addr_vld &&& io.mem_addr_rdy)

            ifElse
                [ jump_now,
                  (fun () ->
                      jump_target_post_increment ==> fetch_addr
                      jump_priv_here ==> fetch_priv
                      0UL ==> btb_prev_start_of_overhanging)
                  mem_addr_taken,
                  (fun () ->
                      (if BRANCH_PREDICTOR then
                           mux btb_match_now (wordOf btb_target_addr) (fetch_addr + 4UL)
                       else
                           fetch_addr + 4UL)
                      ==> fetch_addr

                      btb_match_next_addr ==> btb_prev_start_of_overhanging) ]

            // Combinatorially generate the address-phase request
            let reset_holdoff = regInit "reset_holdoff" 1 1UL

            (if config.EXTENSION_XH3POWER then io.delay_first_fetch &&& reset_holdoff else zero)
            ==> reset_holdoff

            let fetch_stall = wireBit "fetch_stall"

            // Upstream's case (1'b1): the first of these that holds decides.
            let redirected = named "mem_addr_redirected" (bnot mem_addr_hold &&& (io.jump_target_vld ||| reset_holdoff))
            let mem_addr_r = named "mem_addr_r" (mux redirected jump_target_word fetch_addr)
            let mem_priv_r = named "mem_priv_r" (mux redirected jump_priv_here fetch_priv)

            let mem_addr_vld_r =
                named
                    "mem_addr_vld_r"
                    (selectFirst
                        zero
                        [ mem_addr_hold, one
                          io.jump_target_vld ||| reset_holdoff, one
                          debug_mode_here, zero
                          bnot fetch_stall, one ])

            // Downstream accesses are always word-sized word-aligned.
            mem_addr_r ==> io.mem_addr
            mem_priv_r ==> io.mem_priv
            mem_addr_vld_r &&& bnot reset_holdoff ==> mem_addr_vld
            mem_addr_vld ==> io.mem_addr_vld
            1UL ==> io.mem_size

            bnot mem_addr_hold ==> jump_target_rdy
            jump_target_rdy ==> io.jump_target_rdy

            // ----------------------------------------------------------------
            // Bus Pipeline Tracking

            // Keep track of some useful state of the memory interface

            let pending_fetches = reg "pending_fetches" 2
            let ctr_flush_pending = reg "ctr_flush_pending" 2
            let asCount (flag: Expr) = cat zero flag

            let pending_fetches_next =
                named
                    "pending_fetches_next"
                    (pending_fetches + asCount (mem_addr_vld &&& bnot mem_addr_hold) - asCount io.mem_data_vld)

            // Using the non-registered version of pending_fetches would
            // improve FIFO utilisation, but create a combinatorial path from
            // hready to address phase! This means at least a 2-word FIFO is
            // required for full fetch throughput.
            fifo_full ||| (fifo_almost_full &&& anyBitSet pending_fetches) ||| bit 1 pending_fetches ==> fetch_stall

            // Debugger only injects instructions when the frontend is at rest and empty.
            onlyWith DEBUG_SUPPORT (bnot fifo_valid[0] &&& bnot (anyBitSet ctr_flush_pending)) ==> dbg_instr_data_rdy
            dbg_instr_data_rdy ==> io.dbg_instr_data_rdy

            let cir_room_for_fetch = wireBit "cir_room_for_fetch"

            // If fetch data is forwarded past the FIFO, ensure it is not also written to it.
            io.mem_data_vld
            &&& bnot (anyBitSet ctr_flush_pending)
            &&& bnot (cir_room_for_fetch &&& fifo_empty)
            &&& bnot debug_mode_here
            ==> fifo_push

            mem_addr_vld &&& bnot io.mem_addr_rdy ==> mem_addr_hold
            pending_fetches_next ==> pending_fetches

            ifElse
                [ jump_now, (fun () -> pending_fetches - asCount io.mem_data_vld ==> ctr_flush_pending)
                  anyBitSet ctr_flush_pending &&& io.mem_data_vld, (fun () -> ctr_flush_pending - 1UL ==> ctr_flush_pending) ]

            let jump_to_upper_half = bit 1 io.jump_target

            ifElse
                [ jump_now,
                  (fun () ->
                      if C then
                          ifElse
                              [ io.mem_addr_rdy,
                                (fun () ->
                                    3UL ==> mem_aph_hwvld
                                    cat one (bnot jump_to_upper_half) ==> mem_data_hwvld)
                                otherwise, (fun () -> cat one (bnot jump_to_upper_half) ==> mem_aph_hwvld) ]

                      0UL ==> mem_data_predbranch)
                  mem_addr_taken,
                  (fun () ->
                      if C then
                          // If a predicted-taken branch instruction only spans
                          // the first half of a word, need to flag the second
                          // half as invalid.
                          mem_aph_hwvld
                          &&& cat
                                  (bnot (onlyWith BRANCH_PREDICTOR (btb_match_now &&& eq (bit 1 btb_src_addr) btb_src_size)))
                                  one
                          ==> mem_data_hwvld

                          // Also need to take the alignment of the destination into account.
                          cat one (bnot (onlyWith BRANCH_PREDICTOR (btb_match_now &&& bit 1 btb_target_addr)))
                          ==> mem_aph_hwvld

                      (if BRANCH_PREDICTOR then
                           selectFirst
                               (two 0UL)
                               [ btb_match_word, mux (bit 1 btb_src_addr) (two 2UL) (mux btb_src_size (two 3UL) (two 1UL))
                                 btb_prev_start_of_overhanging, two 1UL ]
                       else
                           two 0UL)
                      ==> mem_data_predbranch) ]

            // ----------------------------------------------------------------
            // PMP and trigger unit interfacing: query -> kill/break

            let pmp_trigger_check_dph_addr = wire "pmp_trigger_check_dph_addr" W_ADDR
            let pmp_trigger_check_dph_m_mode = wireBit "pmp_trigger_check_dph_m_mode"

            // Register the fetch address into stage F so that the PMP can
            // check it in parallel with the bus data phase. Feels wasteful to
            // have a separate register, but using the fetch_addr counter is
            // fraught due to the way that new addresses go into it or past it
            // (depending on aphase hold).
            if config.PMP_REGIONS > 0 || DEBUG_SUPPORT then
                let check_addr_dph = reg "check_addr_dph" W_ADDR
                let check_m_mode_dph = regBit "check_m_mode_dph"

                If mem_addr_taken (fun () ->
                    mem_addr_r ==> check_addr_dph
                    mem_priv_r ==> check_m_mode_dph)

                check_addr_dph ==> pmp_trigger_check_dph_addr
                check_m_mode_dph ==> pmp_trigger_check_dph_m_mode
            else
                0UL ==> pmp_trigger_check_dph_addr
                0UL ==> pmp_trigger_check_dph_m_mode

            if config.PMP_REGIONS = 0 then
                0UL ==> io.pmp_i_addr
                0UL ==> io.pmp_i_m_mode
                0UL ==> pmp_kill_fetch_dph
            else
                pmp_trigger_check_dph_addr ==> io.pmp_i_addr
                pmp_trigger_check_dph_m_mode ==> io.pmp_i_m_mode
                io.pmp_i_kill &&& bnot io.debug_mode ==> pmp_kill_fetch_dph

            if not DEBUG_SUPPORT then
                0UL ==> io.trigger_addr
                0UL ==> io.trigger_m_mode
                0UL ==> mem_break_any
                0UL ==> mem_break_d_mode
            else
                // Only the lower halfword can start an instruction without C.
                let halves = two (if C then 3UL else 1UL)
                pmp_trigger_check_dph_addr ==> io.trigger_addr
                pmp_trigger_check_dph_m_mode ==> io.trigger_m_mode
                io.trigger_break_any &&& halves ==> mem_break_any
                io.trigger_break_d_mode &&& halves ==> mem_break_d_mode

            // ----------------------------------------------------------------
            // Instruction buffer

            // The instruction buffer is a 3 x ~16-bit shift register:
            //
            // * 2 x 16-bit entries form the 32-bit current instruction
            //   register (CIR) which is the processor's decode window
            //
            // * 1 x 16-bit entry allows the decode window to be
            //   non-32-bit-aligned with respect to the 2 x 32-bit prefetch
            //   queue entries, which are always naturally aligned in memory
            //   (if fully populated).
            //
            // The third entry should be trimmed for non-RVC configurations due
            // to constant-folding on EXTENSION_C; it is unnecessary here
            // because the instructions are always 32-bit-aligned.

            // The entries ("slots") are slightly larger than 16 bits because
            // they also contain metadata like bus errors:
            let W_SLOT = 4 + W_BUNDLE
            let SLOT_BREAK_ANY_BIT = 3 + W_BUNDLE
            let SLOT_BREAK_D_MODE_BIT = 2 + W_BUNDLE
            let SLOT_ERR_BIT = 1 + W_BUNDLE
            let SLOT_PREDBRANCH_BIT = 0 + W_BUNDLE

            // Mysterious reset value ensures address buses are zero in reset
            // (see definition of d_addr_offs in hazard3_decode)
            let buf_contents = regInit "buf_contents" (3 * W_SLOT) 3UL
            let buf_level = reg "buf_level" 2
            let cir_vld = reg "cir_vld_r" 2
            cir_vld ==> io.cir_vld

            // So many slots of a buffer, from the slot given.
            let slots (count: int) (from: int) (contents: Expr) = slice ((from + count) * W_SLOT - 1) (from * W_SLOT) contents

            let fetch_data_vld =
                named
                    "fetch_data_vld"
                    (bnot fifo_empty ||| (io.mem_data_vld &&& bnot (anyBitSet ctr_flush_pending) &&& bnot io.debug_mode))

            let fetched name (arriving: Expr) (queued: Expr) = named name (mux fifo_empty arriving queued)
            let fetch_data = fetched "fetch_data" io.mem_data fifo_rdata
            let fetch_data_hwvld = fetched "fetch_data_hwvld" mem_data_hwvld fifo_valid_hw[0]
            let fetch_bus_err = fetched "fetch_bus_err" mem_or_pmp_err fifo_err[0]
            let fetch_break_any = fetched "fetch_break_any" mem_break_any fifo_break_any[0]
            let fetch_break_d_mode = fetched "fetch_break_d_mode" mem_break_d_mode fifo_break_d_mode[0]
            let fetch_predbranch = fetched "fetch_predbranch" mem_data_predbranch fifo_predbranch[0]

            let fetch_contents (half: int) =
                named
                    $"fetch_contents_hw%d{half}"
                    (catAll
                        [ bit half fetch_break_any
                          bit half fetch_break_d_mode
                          fetch_bus_err
                          bit half fetch_predbranch
                          slice ((half + 1) * W_BUNDLE - 1) (half * W_BUNDLE) fetch_data ])

            let fetch_contents_hw1 = fetch_contents 1
            let fetch_contents_hw0 = fetch_contents 0

            let fetch_contents_aligned =
                named
                    "fetch_contents_aligned"
                    (cat
                        fetch_contents_hw1
                        (if C then
                             mux (bit 0 fetch_data_hwvld) fetch_contents_hw0 fetch_contents_hw1
                         else
                             fetch_contents_hw0))

            // Shift not-yet-used contents down to backfill D's consumption. We
            // don't care about anything which is invalid or will be overlaid
            // with fresh data, so choose these values in a way that minimises
            // muxes.
            let buf_shifted =
                named
                    "buf_shifted"
                    (selectFirst
                        buf_contents
                        [ yield bit 1 io.cir_use, cat (slots 2 1 buf_contents) (slots 1 2 buf_contents)
                          if C then
                              yield bit 0 io.cir_use, cat (slots 1 2 buf_contents) (slots 2 1 buf_contents) ])

            let level_next_no_fetch = named "level_next_no_fetch" (buf_level - io.cir_use)

            // Overlay fresh fetch data onto the shifted/recycled buffer
            // contents. Again, if something won't be looked at, generate the
            // cheapest possible garbage.
            let room = if C then mux (bnot (allBitsSet fetch_data_hwvld)) (two 2UL) (two 1UL) else two 1UL
            bnot (lt room level_next_no_fetch) ==> cir_room_for_fetch
            cir_room_for_fetch &&& bnot fifo_empty ==> fifo_pop

            let buf_shifted_plus_fetch =
                named
                    "buf_shifted_plus_fetch"
                    (selectFirst
                        (cat (slots 1 2 buf_shifted) fetch_contents_aligned)
                        [ yield bnot cir_room_for_fetch, buf_shifted
                          if C then
                              yield bit 1 level_next_no_fetch, cat (slots 1 0 fetch_contents_aligned) (slots 2 0 buf_shifted)
                              yield bit 0 level_next_no_fetch, cat fetch_contents_aligned (slots 1 0 buf_shifted) ])

            let fetch_fill_amount =
                named
                    "fetch_fill_amount"
                    (mux
                        (cir_room_for_fetch &&& fetch_data_vld)
                        (if C then mux (allBitsSet fetch_data_hwvld) (two 2UL) (two 1UL) else two 2UL)
                        (two 0UL))

            let cir_is_32bit = wireBit "cir_is_32bit_w"

            let buf_level_next =
                named
                    "buf_level_next"
                    (two (if C then 3UL else 2UL)
                     &&& selectFirst
                             (level_next_no_fetch + fetch_fill_amount)
                             [ jump_now &&& io.cir_flush_behind, mux cir_is_32bit (two 2UL) (two 1UL)
                               jump_now, two 0UL ])

            buf_level_next ==> buf_level
            buf_level_next &&& bnot (cat zero (bit 1 buf_level_next)) ==> cir_vld
            buf_shifted_plus_fetch ==> buf_contents

            let slotBit (slot: int) (position: int) = bit (slot * W_SLOT + position) buf_contents
            cat (slotBit 1 SLOT_ERR_BIT) (slotBit 0 SLOT_ERR_BIT) ==> io.cir_err
            cat (slotBit 1 SLOT_PREDBRANCH_BIT) (slotBit 0 SLOT_PREDBRANCH_BIT) ==> io.cir_predbranch
            slotBit 0 SLOT_BREAK_ANY_BIT &&& anyBitSet cir_vld ==> io.cir_break_any
            slotBit 0 SLOT_BREAK_D_MODE_BIT &&& anyBitSet cir_vld ==> io.cir_break_d_mode

            // The instruction's two halves, from a buffer's first two slots.
            let instruction (contents: Expr) =
                cat (slice (W_SLOT + W_BUNDLE - 1) W_SLOT contents) (slice (W_BUNDLE - 1) 0 contents)

            // ----------------------------------------------------------------
            // Register number predecode

            let next_instr = named "next_instr" (instruction buf_shifted_plus_fetch)
            let next (hi: int) (lo: int) = slice hi lo next_instr
            let next_instr_is_32bit = if C then named "next_instr_is_32bit" (eq (next 1 0) 3UL) else one
            let next_instr_low = named "next_instr_low" (next 15 0)
            let low (text: string) = matches (bitPattern text) next_instr_low
            let regnum (n: int) = lit (uint64 n) 5

            let decomp_uop_step = wire "decomp_uop_step" 4
            let uop_ctr = onlyWith config.EXTENSION_ZCMP decomp_uop_step

            let zcmp_pushpop_rs2 () =
                selectFirst
                    (regnum 15 + cat zero uop_ctr) // s2-s11
                    [ eq uop_ctr 0UL, regnum 1 // ra
                      eq uop_ctr 1UL, regnum 8 // s0
                      eq uop_ctr 2UL, regnum 9 ] // s1

            let zcmp_pushpop_rs1 () =
                selectFirst
                    (regnum 2) // sp   (stack adj)
                    [ lt uop_ctr 0xdUL, regnum 2 // sp   (addr base reg)
                      eq uop_ctr 0xdUL, regnum 0 // zero (clear a0)
                      eq uop_ctr 0xeUL, regnum 1 ] // ra   (ret)

            let zcmp_sa01_r1s () = catAll [ anyBitSet (next 9 8); bnot (anyBitSet (next 9 8)); next 9 7 ]
            let zcmp_sa01_r2s () = catAll [ anyBitSet (next 4 3); bnot (anyBitSet (next 4 3)); next 4 2 ]
            let zcmp_mvsa01_rs1 () = cat (lit 5UL 4) (bit 0 uop_ctr)
            let zcmp_mva01s_rs1 () = mux (bit 0 uop_ctr) (zcmp_sa01_r2s ()) (zcmp_sa01_r1s ())

            // "coarse" because the mapping of pair (x0, x1) -> (x0, x0) is not yet applied
            let zilsd_rs2_coarse () = cat (next 24 21) (io.df_lspair_phase_next ^^^ bnot (next 15 15))
            let zclsd_sd_rs2_coarse () = catAll [ two 1UL; next 4 3; io.df_lspair_phase_next ^^^ bnot (next 7 7) ]
            let zclsd_sdsp_rs2_coarse () = cat (next 6 3) (bnot io.df_lspair_phase_next)

            let zclsd = config.EXTENSION_ZILSD && config.EXTENSION_ZCLSD
            let is16 = bnot next_instr_is_32bit

            // Upstream's four casez blocks. Their arms are tried in order, an
            // arm for an extension only where the extension is, and without
            // the C extension every instruction is the first arm's.
            let rs1_coarse =
                named
                    "rs1_coarse"
                    (if not C then
                         next 19 15
                     else
                         selectFirst
                             (cat (two 1UL) (next 9 7))
                             [ yield next_instr_is_32bit, next 19 15 // 32-bit R, S, B formats
                               yield is16 &&& low "00????????????00", regnum 2 // c.addi4spn + don't care
                               yield is16 &&& low "0?????????????01", next 11 7 // c.addi, c.addi16sp + don't care (jal, li)
                               yield is16 &&& low "?1????????????10", regnum 2 // c.lwsp, c.swsp, c.ldsp, c.sdsp
                               yield is16 &&& low "?00???????????10", next 11 7 // c.slli, c.mv, c.add
                               if config.EXTENSION_ZCMP then
                                   yield is16 &&& low "1011??????????10", zcmp_pushpop_rs1 () // cm.push, cm.pop*
                                   yield is16 &&& low "1010?????0????10", zcmp_mvsa01_rs1 () // cm.mvsa01
                                   yield is16 &&& low "1010?????1????10", zcmp_mva01s_rs1 () ]) // cm.mva01s

            let rs2_coarse =
                named
                    "rs2_coarse"
                    (selectFirst
                        (cat (two 1UL) (next 4 2))
                        [ if config.EXTENSION_ZILSD then
                              yield next_instr_is_32bit &&& low "??11?????0?0????", zilsd_rs2_coarse () // ld, sd (Zilsd)
                          yield next_instr_is_32bit, next 24 20
                          if C then
                              if zclsd then
                                  yield is16 &&& low "??1???????????00", zclsd_sd_rs2_coarse ()
                              yield is16 &&& low "??0???????????10", next 6 2 // c.add, c.swsp
                              if config.EXTENSION_ZCMP then
                                  yield is16 &&& low "?01???????????10", zcmp_pushpop_rs2 () // cm.push
                              if zclsd then
                                  yield is16 &&& low "?11???????????10", zclsd_sdsp_rs2_coarse () ])

            // The "fine" predecode targets those instructions which either:
            // - Have an implicit zero-register operand in their expanded form (e.g. c.beqz)
            // - Do not have a register operand on that port, but rely on the port being 0
            // We don't care about instructions which ignore the reg ports, e.g. ebreak
            let rs1_fine =
                if not C then
                    rs1_coarse
                else
                    selectFirst
                        rs1_coarse
                        [ matches RVOPC_C_LI next_instr_low, regnum 0 // -> addi rd, x0, imm
                          // c.jr has rs1 as normal; otherwise -> add rd, x0, rs2
                          matches RVOPC_C_MV next_instr_low, mux (eq (next 6 2) 0UL) rs1_coarse (regnum 0) ]

            let rs2_fine =
                if not C then
                    rs2_coarse
                else
                    selectFirst
                        rs2_coarse
                        [ yield matches RVOPC_C_BEQZ next_instr_low, regnum 0 // -> beq rs1, x0, label
                          yield matches RVOPC_C_BNEZ next_instr_low, regnum 0 // -> bne rs1, x0, label
                          if config.EXTENSION_ZILSD then
                              yield matches RVOPC_SD next_instr, rs2_coarse &&& fill 5 (anyBitSet (next 24 21))
                          if zclsd then
                              yield matches RVOPC_C_SDSP next_instr_low, rs2_coarse &&& fill 5 (anyBitSet (next 6 3)) ]

            let regnumOut (value: Expr) = if config.EXTENSION_E then value &&& regnum 0xf else value
            regnumOut rs1_coarse ==> io.predecode_rs1_coarse
            regnumOut rs2_coarse ==> io.predecode_rs2_coarse
            regnumOut rs1_fine ==> io.predecode_rs1_fine
            regnumOut rs2_fine ==> io.predecode_rs2_fine

            // ----------------------------------------------------------------
            // Instruction decompression

            // Instructions are decompressed at the end of stage 1 (fetch data
            // phase). On ASIC, where the register file is synthesised with
            // muxes, this puts decompression somewhat in parallel with
            // register file read, which uses approximately decoded regnums.

            let cir_raw = named "cir_raw_w" (instruction buf_contents)
            cir_raw ==> io.cir_raw

            if not C then
                // No decompression; instructions decoded directly from prefetch buffer
                cir_raw ||| word32 3UL ==> io.cir
                1UL ==> cir_is_32bit
                bnot (allBitsSet (slice 1 0 buf_contents)) ==> io.cir_invalid_16bit
                0UL ==> io.cir_is_uop
                0UL ==> io.cir_uop_nonfinal
                0UL ==> io.cir_uop_no_pc_update
                0UL ==> io.cir_uop_atomic
                0UL ==> decomp_uop_step
            else
                let cir = regInit "cir_r" 32 3UL
                let cir_is_32bit_r = regBit "cir_is_32bit_r"
                let cir_invalid_16bit = regBit "cir_invalid_16bit_r"
                let cir_is_uop = regBit "cir_is_uop_r"
                let cir_uop_nonfinal = regBit "cir_uop_nonfinal_r"
                let cir_uop_no_pc_update = regBit "cir_uop_no_pc_update_r"
                let cir_uop_atomic = regBit "cir_uop_atomic_r"

                let first_uop = named "first_uop" (bnot (anyBitSet decomp_uop_step))

                // Ensure the first uop goes straight through, as it is registered into CIR:
                let uop_stall_non_first = named "uop_stall_non_first" (mux first_uop (bnot (anyBitSet buf_level_next)) io.uop_stall)

                // Ensure the uop counter stops at 0 after rolling over once:
                let uop_stall_on_repeat =
                    named "uop_stall_on_repeat" (cir_is_uop &&& bnot cir_uop_nonfinal &&& bnot (anyBitSet io.cir_use))

                let decomp = (InstrDecompress.hazard3_instr_decompress config).NewNamed "decomp"
                next_instr ==> decomp.instr_in
                uop_stall_non_first ||| uop_stall_on_repeat ==> decomp.instr_out_uop_stall
                io.uop_clear ==> decomp.instr_out_uop_clear
                decomp.df_uop_step ==> decomp_uop_step

                let zcmp (value: Expr) = onlyWith config.EXTENSION_ZCMP value

                let cir_clken =
                    named
                        "cir_clken"
                        (bnot (anyBitSet cir_vld)
                         ||| (bnot (bit 1 cir_vld) &&& allBitsSet (slice 1 0 buf_contents))
                         ||| anyBitSet io.cir_use
                         ||| zcmp (cir_is_uop &&& bnot io.uop_stall)
                         ||| zcmp io.uop_clear)

                let cir_is_uop_next = named "cir_is_uop_next" (decomp.instr_out_is_uop &&& anyBitSet buf_level_next)
                let cir_uop_nonfinal_next = named "cir_uop_nonfinal_next" (cir_is_uop_next &&& bnot decomp.instr_out_is_final_uop)

                If cir_clken (fun () ->
                    decomp.instr_out ||| word32 3UL ==> cir
                    decomp.instr_is_32bit ==> cir_is_32bit_r
                    decomp.invalid ==> cir_invalid_16bit
                    zcmp (bnot io.uop_clear &&& cir_is_uop_next) ==> cir_is_uop
                    zcmp (bnot io.uop_clear &&& cir_uop_nonfinal_next) ==> cir_uop_nonfinal
                    zcmp (bnot io.uop_clear &&& decomp.instr_out_uop_no_pc_update) ==> cir_uop_no_pc_update
                    zcmp (bnot io.uop_clear &&& decomp.instr_out_uop_atomic) ==> cir_uop_atomic)

                cir ==> io.cir
                cir_is_32bit_r ==> cir_is_32bit
                cir_invalid_16bit ==> io.cir_invalid_16bit
                cir_is_uop ==> io.cir_is_uop
                cir_uop_nonfinal ==> io.cir_uop_nonfinal
                cir_uop_no_pc_update ==> io.cir_uop_no_pc_update
                cir_uop_atomic ==> io.cir_uop_atomic

            cir_is_32bit ==> io.cir_is_32bit)
