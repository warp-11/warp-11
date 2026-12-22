// Copyright (C) 2021-2025 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_core.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.Core

open Warp11

type Io =
    { // Power control signals
      pwrup_req: Expr
      pwrup_ack: Expr
      clk_en: Expr
      unblock_out: Expr
      unblock_in: Expr
      // Instruction fetch port
      bus_aph_req_i: Expr
      bus_aph_panic_i: Expr // e.g. branch mispredict + flush
      bus_aph_ready_i: Expr
      bus_dph_ready_i: Expr
      bus_dph_err_i: Expr
      bus_haddr_i: Expr
      bus_hsize_i: Expr
      bus_priv_i: Expr
      bus_rdata_i: Expr
      // Load/store port
      bus_aph_req_d: Expr
      bus_aph_excl_d: Expr
      bus_aph_ready_d: Expr
      bus_dph_ready_d: Expr
      bus_dph_err_d: Expr
      bus_dph_exokay_d: Expr
      bus_haddr_d: Expr
      bus_hsize_d: Expr
      bus_priv_d: Expr
      bus_hwrite_d: Expr
      bus_wdata_d: Expr
      bus_rdata_d: Expr
      // Memory ordering signals
      fence_i_vld: Expr
      fence_d_vld: Expr
      fence_rdy: Expr
      // Debugger run/halt control
      dbg_req_halt: Expr
      dbg_req_halt_on_reset: Expr
      dbg_req_resume: Expr
      dbg_halted: Expr
      dbg_running: Expr
      // Debugger access to data0 CSR
      dbg_data0_rdata: Expr
      dbg_data0_wdata: Expr
      dbg_data0_wen: Expr
      // Debugger instruction injection
      dbg_instr_data: Expr
      dbg_instr_data_vld: Expr
      dbg_instr_data_rdy: Expr
      dbg_instr_caught_exception: Expr
      dbg_instr_caught_ebreak: Expr
      // Identification CSR values
      mhartid_val: Expr
      eco_version: Expr
      // Level-sensitive interrupt sources
      irq: Expr // -> mip.meip
      soft_irq: Expr // -> mip.msip
      timer_irq: Expr } // -> mip.mtip

// Upstream's core has a second clock, clk_always_on, for what must go on
// running while clk is gated. The port has the one clock
// (notes/HAZARD3_PORT.md, fork 2).
let hazard3_core (config: Config) =
    let A = config.EXTENSION_A
    let DEBUG_SUPPORT = config.DEBUG_SUPPORT

    defClocked
        "hazard3_core"
        (fun p ->
            { pwrup_req = p.outPort "pwrup_req" 1
              pwrup_ack = p.inPort "pwrup_ack" 1
              clk_en = p.outPort "clk_en" 1
              unblock_out = p.outPort "unblock_out" 1
              unblock_in = p.inPort "unblock_in" 1
              bus_aph_req_i = p.outPort "bus_aph_req_i" 1
              bus_aph_panic_i = p.outPort "bus_aph_panic_i" 1
              bus_aph_ready_i = p.inPort "bus_aph_ready_i" 1
              bus_dph_ready_i = p.inPort "bus_dph_ready_i" 1
              bus_dph_err_i = p.inPort "bus_dph_err_i" 1
              bus_haddr_i = p.outPort "bus_haddr_i" W_ADDR
              bus_hsize_i = p.outPort "bus_hsize_i" 3
              bus_priv_i = p.outPort "bus_priv_i" 1
              bus_rdata_i = p.inPort "bus_rdata_i" W_DATA
              bus_aph_req_d = p.outPort "bus_aph_req_d" 1
              bus_aph_excl_d = p.outPort "bus_aph_excl_d" 1
              bus_aph_ready_d = p.inPort "bus_aph_ready_d" 1
              bus_dph_ready_d = p.inPort "bus_dph_ready_d" 1
              bus_dph_err_d = p.inPort "bus_dph_err_d" 1
              bus_dph_exokay_d = p.inPort "bus_dph_exokay_d" 1
              bus_haddr_d = p.outPort "bus_haddr_d" W_ADDR
              bus_hsize_d = p.outPort "bus_hsize_d" 3
              bus_priv_d = p.outPort "bus_priv_d" 1
              bus_hwrite_d = p.outPort "bus_hwrite_d" 1
              bus_wdata_d = p.outPort "bus_wdata_d" W_DATA
              bus_rdata_d = p.inPort "bus_rdata_d" W_DATA
              fence_i_vld = p.outPort "fence_i_vld" 1
              fence_d_vld = p.outPort "fence_d_vld" 1
              fence_rdy = p.inPort "fence_rdy" 1
              dbg_req_halt = p.inPort "dbg_req_halt" 1
              dbg_req_halt_on_reset = p.inPort "dbg_req_halt_on_reset" 1
              dbg_req_resume = p.inPort "dbg_req_resume" 1
              dbg_halted = p.outPort "dbg_halted" 1
              dbg_running = p.outPort "dbg_running" 1
              dbg_data0_rdata = p.inPort "dbg_data0_rdata" W_DATA
              dbg_data0_wdata = p.outPort "dbg_data0_wdata" W_DATA
              dbg_data0_wen = p.outPort "dbg_data0_wen" 1
              dbg_instr_data = p.inPort "dbg_instr_data" W_DATA
              dbg_instr_data_vld = p.inPort "dbg_instr_data_vld" 1
              dbg_instr_data_rdy = p.outPort "dbg_instr_data_rdy" 1
              dbg_instr_caught_exception = p.outPort "dbg_instr_caught_exception" 1
              dbg_instr_caught_ebreak = p.outPort "dbg_instr_caught_ebreak" 1
              mhartid_val = p.inPort "mhartid_val" W_DATA
              eco_version = p.inPort "eco_version" 4
              irq = p.inPort "irq" config.NUM_IRQS
              soft_irq = p.inPort "soft_irq" 1
              timer_irq = p.inPort "timer_irq" 1 })
        (fun (io: Io) ->
            let zero = lit 0UL 1
            let bit (index: int) (value: Expr) = slice index index value
            let word (value: uint64) = lit value W_DATA
            let onlyWith (present: bool) (value: Expr) = if present then value else lit 0UL (width value)
            let is (value: Expr) (code: uint64) = eq value code
            let isnt (value: Expr) (code: uint64) = bnot (eq value code)

            let HSIZE_WORD = 2UL
            let HSIZE_HWORD = 1UL
            let HSIZE_BYTE = 0UL
            // A register number, without the bit RV32E has not got.
            let masked (regnum: Expr) = if config.EXTENSION_E then regnum &&& lit 0xfUL W_REGADDR else regnum

            let x_stall = wireBit "x_stall"
            let m_stall = wireBit "m_stall"
            let debug_mode = wireBit "debug_mode"

            onlyWith DEBUG_SUPPORT debug_mode ==> io.dbg_halted
            onlyWith DEBUG_SUPPORT (bnot debug_mode) ==> io.dbg_running

            // ----------------------------------------------------------------
            // Pipe Stage F

            let f_jump_req = wireBit "f_jump_req"
            let f_jump_target = wire "f_jump_target" W_ADDR
            let f_jump_priv = wireBit "f_jump_priv"
            let x_btb_set = wireBit "x_btb_set"
            let x_btb_set_src_addr = wire "x_btb_set_src_addr" W_ADDR
            let x_btb_set_src_size = wireBit "x_btb_set_src_size"
            let x_btb_set_target_addr = wire "x_btb_set_target_addr" W_ADDR
            let x_btb_clear = wireBit "x_btb_clear"
            let df_cir_use = wire "df_cir_use" 2
            let df_cir_flush_behind = wireBit "df_cir_flush_behind"
            let df_uop_stall = wireBit "df_uop_stall"
            let df_uop_clear = wireBit "df_uop_clear"
            let df_lspair_phase_next = wireBit "df_lspair_phase_next"
            let f_pmp_i_kill = wireBit "f_pmp_i_kill"
            let f_trigger_break_any = wire "f_trigger_break_any" 2
            let f_trigger_break_d_mode = wire "f_trigger_break_d_mode" 2

            0UL ==> io.bus_aph_panic_i

            let frontend = (Frontend.hazard3_frontend config).NewNamed "frontend"
            mux frontend.mem_size (lit HSIZE_WORD 3) (lit HSIZE_HWORD 3) ==> io.bus_hsize_i
            frontend.mem_addr ==> io.bus_haddr_i
            frontend.mem_priv ==> io.bus_priv_i
            frontend.mem_addr_vld ==> io.bus_aph_req_i
            io.bus_aph_ready_i ==> frontend.mem_addr_rdy
            io.bus_rdata_i ==> frontend.mem_data
            io.bus_dph_err_i ==> frontend.mem_data_err
            io.bus_dph_ready_i ==> frontend.mem_data_vld
            f_jump_target ==> frontend.jump_target
            f_jump_priv ==> frontend.jump_priv
            f_jump_req ==> frontend.jump_target_vld
            x_btb_set ==> frontend.btb_set
            x_btb_set_src_addr ==> frontend.btb_set_src_addr
            x_btb_set_src_size ==> frontend.btb_set_src_size
            x_btb_set_target_addr ==> frontend.btb_set_target_addr
            x_btb_clear ==> frontend.btb_clear
            df_cir_use ==> frontend.cir_use
            df_cir_flush_behind ==> frontend.cir_flush_behind
            df_uop_stall ==> frontend.uop_stall
            df_uop_clear ==> frontend.uop_clear
            df_lspair_phase_next ==> frontend.df_lspair_phase_next
            bnot io.pwrup_ack ==> frontend.delay_first_fetch
            debug_mode ==> frontend.debug_mode
            io.dbg_instr_data ==> frontend.dbg_instr_data
            io.dbg_instr_data_vld ==> frontend.dbg_instr_data_vld
            frontend.dbg_instr_data_rdy ==> io.dbg_instr_data_rdy
            f_pmp_i_kill ==> frontend.pmp_i_kill
            f_trigger_break_any ==> frontend.trigger_break_any
            f_trigger_break_d_mode ==> frontend.trigger_break_d_mode

            let f_jump_rdy = named "f_jump_rdy" frontend.jump_target_rdy
            let f_jump_now = named "f_jump_now" (f_jump_req &&& f_jump_rdy)
            let f_frontend_pwrdown_ok = named "f_frontend_pwrdown_ok" frontend.pwrdown_ok
            // Predecoded register numbers, for register file access
            let f_rs1_coarse = named "f_rs1_coarse" frontend.predecode_rs1_coarse
            let f_rs2_coarse = named "f_rs2_coarse" frontend.predecode_rs2_coarse
            let f_rs1_fine = named "f_rs1_fine" frontend.predecode_rs1_fine
            let f_rs2_fine = named "f_rs2_fine" frontend.predecode_rs2_fine
            let fd_cir = named "fd_cir" frontend.cir
            let fd_cir_predbranch = named "fd_cir_predbranch" frontend.cir_predbranch
            let fd_cir_break_any = named "fd_cir_break_any" frontend.cir_break_any
            let fd_cir_break_d_mode = named "fd_cir_break_d_mode" frontend.cir_break_d_mode
            let fd_cir_is_32bit = named "fd_cir_is_32bit" frontend.cir_is_32bit
            let d_btb_target_addr = named "d_btb_target_addr" frontend.btb_target_addr_out
            let f_pmp_i_addr = named "f_pmp_i_addr" frontend.pmp_i_addr
            let f_pmp_i_m_mode = named "f_pmp_i_m_mode" frontend.pmp_i_m_mode
            let f_trigger_addr = named "f_trigger_addr" frontend.trigger_addr
            let f_trigger_m_mode = named "f_trigger_m_mode" frontend.trigger_m_mode

            // ----------------------------------------------------------------
            // Pipe Stage X (Decode Logic)

            let x_jump_not_except = wireBit "x_jump_not_except"
            let x_mmode_execution = wireBit "x_mmode_execution"
            let x_trap_wfi = wireBit "x_trap_wfi"
            let debug_dpc_wdata = wire "debug_dpc_wdata" W_ADDR
            let debug_dpc_wen = wireBit "debug_dpc_wen"

            let decode_u = (Decode.hazard3_decode config).NewNamed "decode_u"
            fd_cir ==> decode_u.fd_cir
            frontend.cir_err ==> decode_u.fd_cir_err
            fd_cir_predbranch ==> decode_u.fd_cir_predbranch
            frontend.cir_vld ==> decode_u.fd_cir_vld
            fd_cir_is_32bit ==> decode_u.fd_cir_is_32bit
            frontend.cir_invalid_16bit ==> decode_u.fd_cir_invalid_16bit
            frontend.cir_is_uop ==> decode_u.fd_cir_is_uop
            frontend.cir_uop_nonfinal ==> decode_u.fd_cir_uop_nonfinal
            frontend.cir_uop_no_pc_update ==> decode_u.fd_cir_uop_no_pc_update
            frontend.cir_uop_atomic ==> decode_u.fd_cir_uop_atomic
            decode_u.df_cir_use ==> df_cir_use
            decode_u.df_cir_flush_behind ==> df_cir_flush_behind
            decode_u.df_uop_stall ==> df_uop_stall
            decode_u.df_uop_clear ==> df_uop_clear
            decode_u.df_lspair_phase_next ==> df_lspair_phase_next
            x_jump_not_except ==> decode_u.x_jump_not_except
            debug_mode ==> decode_u.debug_mode
            x_mmode_execution ==> decode_u.m_mode
            x_trap_wfi ==> decode_u.trap_wfi
            debug_dpc_wdata ==> decode_u.debug_dpc_wdata
            debug_dpc_wen ==> decode_u.debug_dpc_wen
            x_stall ==> decode_u.x_stall
            f_jump_now ==> decode_u.f_jump_now
            f_jump_target ==> decode_u.f_jump_target
            d_btb_target_addr ==> decode_u.d_btb_target_addr

            // To X
            let d_starved = named "d_starved" decode_u.d_starved
            let d_imm = named "d_imm" decode_u.d_imm
            let d_rs1 = named "d_rs1" decode_u.d_rs1
            let d_rs2 = named "d_rs2" decode_u.d_rs2
            let d_rd = named "d_rd" decode_u.d_rd
            let d_funct3_32b = decode_u.d_funct3_32b
            let d_funct7_32b = decode_u.d_funct7_32b
            let d_alusrc_a = decode_u.d_alusrc_a
            let d_alusrc_b = decode_u.d_alusrc_b
            let d_aluop = named "d_aluop" decode_u.d_aluop
            let d_memop = named "d_memop" decode_u.d_memop
            let d_mulop = named "d_mulop" decode_u.d_mulop
            let d_branchcond = named "d_branchcond" decode_u.d_branchcond
            let d_addr_offs = named "d_addr_offs" decode_u.d_addr_offs
            let d_addr_is_regoffs = decode_u.d_addr_is_regoffs
            let d_pc = named "d_pc" decode_u.d_pc
            let d_except = named "d_except" decode_u.d_except
            let d_sleep_wfi = decode_u.d_sleep_wfi
            let d_sleep_block = decode_u.d_sleep_block
            let d_sleep_unblock = decode_u.d_sleep_unblock
            let d_no_pc_increment = decode_u.d_no_pc_increment
            let d_uninterruptible = decode_u.d_uninterruptible
            let d_fence_i = named "d_fence_i" decode_u.d_fence_i
            let d_fence_d = named "d_fence_d" decode_u.d_fence_d
            let d_csr_ren = named "d_csr_ren" decode_u.d_csr_ren
            let d_csr_wen = named "d_csr_wen" decode_u.d_csr_wen
            let d_csr_wtype = decode_u.d_csr_wtype
            let d_csr_w_imm = decode_u.d_csr_w_imm
            let d_lspair_offset = named "d_lspair_offset" decode_u.d_lspair_offset
            let debug_dpc_rdata = named "debug_dpc_rdata" decode_u.debug_dpc_rdata

            // ----------------------------------------------------------------
            // Pipe Stage X (Execution Logic)

            // Register the write which took place to the regfile on previous
            // cycle, and bypass. This is an alternative to a write -> read
            // bypass in the regfile, which we can't implement whilst
            // maintaining BRAM inference compatibility (iCE40).
            let mw_rd = reg "mw_rd" W_REGADDR
            let mw_result = reg "mw_result" W_DATA

            // From register file:
            let x_rdata1 = wire "x_rdata1" W_DATA
            let x_rdata2 = wire "x_rdata2" W_DATA

            let m_trap_addr = wire "m_trap_addr" W_DATA
            let m_trap_is_irq = wireBit "m_trap_is_irq"
            let m_trap_enter_vld = wireBit "m_trap_enter_vld"
            let m_trap_enter_soon = wireBit "m_trap_enter_soon"
            let m_trap_enter_rdy = named "m_trap_enter_rdy" f_jump_rdy
            let x_mmode_loadstore = wireBit "x_mmode_loadstore"
            let m_mmode_trap_entry = wireBit "m_mmode_trap_entry"

            let xm_rs1 = reg "xm_rs1" W_REGADDR
            let xm_rs2 = reg "xm_rs2" W_REGADDR
            let xm_rd = reg "xm_rd" W_REGADDR
            let xm_result = reg "xm_result" W_DATA
            let xm_addr_align = reg "xm_addr_align" 2
            let xm_memop = regInit "xm_memop" W_MEMOP MEMOP_NONE
            let xm_except = regInit "xm_except" W_EXCEPT EXCEPT_NONE
            let xm_except_to_d_mode = regBit "xm_except_to_d_mode"
            let xm_no_pc_increment = regBit "xm_no_pc_increment"
            let xm_sleep_wfi = regBit "xm_sleep_wfi"
            let xm_sleep_block = regBit "xm_sleep_block"
            let xm_delay_irq_entry_on_ls_stagex = regBit "xm_delay_irq_entry_on_ls_stagex"

            let bus_aph_req_d = wireBit "bus_aph_req_d_w"
            let bus_haddr_d = wire "bus_haddr_d_w" W_ADDR
            let bus_hsize_d = wire "bus_hsize_d_w" 3
            let bus_hwrite_d = wireBit "bus_hwrite_d_w"
            bus_aph_req_d ==> io.bus_aph_req_d
            bus_haddr_d ==> io.bus_haddr_d
            bus_hsize_d ==> io.bus_hsize_d
            bus_hwrite_d ==> io.bus_hwrite_d

            // ----------------------------------------------------------------
            // Stall logic

            // IRQs squeeze in between the instructions in X and M, so in this
            // case X stalls but M can continue. -> X always stalls on M trap,
            // M *may* stall.
            let x_stall_on_trap =
                named
                    "x_stall_on_trap"
                    ((m_trap_enter_vld &&& bnot m_trap_enter_rdy) ||| (m_trap_enter_soon &&& bnot m_trap_enter_vld))

            // Stall inserted to avoid illegal pipelining of exclusive accesses
            // on the bus (also gives time to update local monitor on direct
            // lr.w -> sc.w instruction sequences). Note we don't check for
            // AMOs in stage M, because AMOs fully fence off on their own
            // completion before passing down the pipe.
            let d_memop_is_amo = named "d_memop_is_amo" (onlyWith A (is d_memop MEMOP_AMO))

            let x_stall_on_exclusive_overlap =
                named
                    "x_stall_on_exclusive_overlap"
                    (onlyWith
                        A
                        ((d_memop_is_amo ||| is d_memop MEMOP_SC_W ||| is d_memop MEMOP_LR_W)
                         &&& (is xm_memop MEMOP_SC_W ||| is xm_memop MEMOP_LR_W)))

            // AMOs are issued completely from X. We keep X stalled, and pass
            // bubbles into M. Otherwise the exception handling would be even
            // more of a mess. Phases 0-3 are read/write address/data phases.
            // Phase 4 is error, due to HRESP or due to low HEXOKAY response
            // to read.
            // Also need to clear AMO if it follows an excepting instruction.
            // Note we still stall on phase 3 when hready is high if hresp is
            // also high, since we then proceed to phase 4 for the error
            // response.
            let x_amo_phase = reg "x_amo_phase" 3

            let x_stall_on_amo =
                named
                    "x_stall_on_amo"
                    (onlyWith
                        A
                        (d_memop_is_amo
                         &&& bnot m_trap_enter_soon
                         &&& (lt x_amo_phase 3UL
                              ||| (is x_amo_phase 3UL &&& (bnot io.bus_dph_ready_d ||| bnot io.bus_dph_exokay_d ||| io.bus_dph_err_d)))))

            // Read-after-write hazard detection (e.g. load-use)
            let m_fast_mul_result_vld = wireBit "m_fast_mul_result_vld"

            let m_generating_result =
                named
                    "m_generating_result"
                    (lt xm_memop MEMOP_SW
                     ||| onlyWith A (is xm_memop MEMOP_LR_W)
                     ||| onlyWith A (is xm_memop MEMOP_SC_W) // sc.w success result is data phase
                     ||| onlyWith config.EXTENSION_M m_fast_mul_result_vld)

            let xm_rd_is_rs1 = anyBitSet xm_rd &&& eq xm_rd d_rs1
            let xm_rd_is_rs2 = anyBitSet xm_rd &&& eq xm_rd d_rs2
            let d_is_store = is d_memop MEMOP_SW ||| is d_memop MEMOP_SH ||| is d_memop MEMOP_SB

            let x_stall_on_raw =
                named
                    "x_stall_on_raw"
                    (if config.REDUCED_BYPASS then
                         (anyBitSet xm_rd &&& (eq xm_rd d_rs1 ||| eq xm_rd d_rs2))
                         ||| (anyBitSet mw_rd &&& (eq mw_rd d_rs1 ||| eq mw_rd d_rs2))
                     else
                         // With the full bypass network, load-use (or fast
                         // multiply-use) is the only RAW stall. Store
                         // addresses cannot be bypassed later, so there is no
                         // exception for rs1. Store data can be bypassed in M;
                         // any other instructions must stall.
                         m_generating_result &&& selectFirst zero [ xm_rd_is_rs1, lit 1UL 1; xm_rd_is_rs2, bnot d_is_store ])

            let x_stall_on_fence = wireBit "x_stall_on_fence"
            let x_stall_muldiv = wireBit "x_stall_muldiv"
            let x_jump_req = wireBit "x_jump_req"

            m_stall
            ||| x_stall_on_trap
            ||| x_stall_on_exclusive_overlap
            ||| x_stall_on_amo
            ||| x_stall_on_raw
            ||| x_stall_on_fence
            ||| x_stall_muldiv
            ||| (bus_aph_req_d &&& bnot io.bus_aph_ready_d)
            ||| (x_jump_req &&& bnot f_jump_rdy)
            ==> x_stall

            let m_sleep_stall_release = wireBit "m_sleep_stall_release"
            let x_loadstore_pmp_fail = wireBit "x_loadstore_pmp_fail"
            let x_trig_step_break = wireBit "x_trig_step_break"
            let x_trig_break = named "x_trig_break" (fd_cir_break_any ||| x_trig_step_break)
            let x_trig_break_d_mode = fd_cir_break_d_mode

            // ----------------------------------------------------------------
            // Execution logic

            // ALU, operand muxes and bypass

            // Approximate regnums were predecoded in stage 1, for regfile
            // read. (Approximate in the sense that they are invalid when the
            // instruction doesn't *have* a register operand on that port.)
            // These aren't usable for hazard checking but are fine for
            // bypass, and make the bypass mux independent of stage 2 decode.
            let d_rs1_predecoded = reg "d_rs1_predecoded" W_REGADDR
            let d_rs2_predecoded = reg "d_rs2_predecoded" W_REGADDR
            let takes_predecode = named "takes_predecode" (d_starved ||| bnot x_stall)

            If takes_predecode (fun () ->
                masked f_rs1_fine ==> d_rs1_predecoded
                masked f_rs2_fine ==> d_rs2_predecoded)

            let d_rs1_predecoded_nxt = named "d_rs1_predecoded_nxt" (masked (mux takes_predecode f_rs1_fine d_rs1_predecoded))
            let d_rs2_predecoded_nxt = named "d_rs2_predecoded_nxt" (masked (mux takes_predecode f_rs2_fine d_rs2_predecoded))

            let xm_rd_nxt = wire "xm_rd_nxt" W_REGADDR
            let mw_rd_nxt = wire "mw_rd_nxt" W_REGADDR

            let x_rs1_select_regs_xm_mw = reg "x_rs1_select_regs_xm_mw" 3
            let x_rs2_select_regs_xm_mw = reg "x_rs2_select_regs_xm_mw" 3

            // From the register file, from the instruction ahead and from
            // the one ahead of that: which of the three the operand comes
            // from, or none for the zero register.
            let selectFor (next: Expr) =
                selectFirst
                    (lit 4UL 3)
                    [ eq next 0UL, lit 0UL 3
                      eq xm_rd_nxt next, lit 2UL 3
                      eq mw_rd_nxt next, lit 1UL 3 ]

            selectFor d_rs1_predecoded_nxt ==> x_rs1_select_regs_xm_mw
            selectFor d_rs2_predecoded_nxt ==> x_rs2_select_regs_xm_mw

            let bypassed (fromRegfile: Expr) (select: Expr) =
                (fromRegfile &&& fill W_DATA (bit 2 select))
                ||| (xm_result &&& fill W_DATA (bit 1 select))
                ||| (mw_result &&& fill W_DATA (bit 0 select))

            let x_rs1_bypass = named "x_rs1_bypass" (bypassed x_rdata1 x_rs1_select_regs_xm_mw)
            let x_rs2_bypass = named "x_rs2_bypass" (bypassed x_rdata2 x_rs2_select_regs_xm_mw)

            // AMO captures rdata into mw_result at end of read data phase, so
            // we can feed back through the ALU.
            let x_op_a =
                named
                    "x_op_a"
                    (selectFirst
                        x_rs1_bypass
                        [ if A then
                              yield is x_amo_phase 2UL, mw_result
                          yield d_alusrc_a, d_pc ])

            let x_op_b = named "x_op_b" (mux d_alusrc_b d_imm x_rs2_bypass)

            let alu = (Alu.hazard3_alu config).NewNamed "alu"
            d_aluop ==> alu.aluop
            d_funct3_32b ==> alu.funct3_32b
            d_funct7_32b ==> alu.funct7_32b
            x_op_a ==> alu.op_a
            x_op_b ==> alu.op_b
            let x_alu_result = named "x_alu_result" alu.result
            let x_alu_cmp = alu.cmp

            // Load/store bus request
            let x_unaligned_addr =
                named
                    "x_unaligned_addr"
                    (isnt d_memop MEMOP_NONE
                     &&& ((is bus_hsize_d HSIZE_WORD &&& anyBitSet (slice 1 0 bus_haddr_d))
                          ||| (is bus_hsize_d HSIZE_HWORD &&& bit 0 bus_haddr_d)))

            let mw_local_exclusive_reserved = regBit "mw_local_exclusive_reserved"

            let x_memop_vld =
                named
                    "x_memop_vld"
                    (isnt d_memop MEMOP_NONE
                     &&& bnot (
                         onlyWith A (is d_memop MEMOP_SC_W &&& bnot mw_local_exclusive_reserved)
                         ||| onlyWith A (d_memop_is_amo &&& isnt x_amo_phase 0UL &&& isnt x_amo_phase 2UL)
                     ))

            let x_memop_write =
                named
                    "x_memop_write"
                    (d_is_store
                     ||| onlyWith A (is d_memop MEMOP_SC_W)
                     ||| onlyWith A (d_memop_is_amo &&& is x_amo_phase 2UL))

            // Always query the global monitor, except for store-conditional
            // suppressed by local monitor.
            onlyWith A (is d_memop MEMOP_LR_W ||| is d_memop MEMOP_SC_W ||| d_memop_is_amo) ==> io.bus_aph_excl_d

            // AMO stalls the pipe, then generates two bus transfers per
            // 4-cycle iteration, unless it bails out due to a bus fault or
            // failed load reservation.
            if A then
                If
                    (d_memop_is_amo
                     &&& (io.bus_aph_ready_d
                          ||| io.bus_dph_ready_d
                          ||| m_trap_enter_vld
                          ||| x_unaligned_addr
                          ||| x_loadstore_pmp_fail
                          ||| is x_amo_phase 4UL))
                    (fun () ->
                        ifElse
                            [ // Bail out, squash the in-progress AMO.
                              m_trap_enter_vld, (fun () -> 0UL ==> x_amo_phase)
                              // First address phase stalled due to address
                              // dependency on previous load/mul/etc. Shouldn't
                              // be possible in later phases.
                              x_stall_on_raw ||| x_stall_on_exclusive_overlap ||| m_trap_enter_soon,
                              (fun () -> 0UL ==> x_amo_phase)
                              // Clear fault phase once it goes through to
                              // stage 3 and excepts
                              is x_amo_phase 4UL, (fun () -> If (bnot x_stall) (fun () -> 0UL ==> x_amo_phase))
                              x_unaligned_addr ||| x_loadstore_pmp_fail, (fun () -> 4UL ==> x_amo_phase)
                              // Load reserve fail indicates the memory region
                              // does not support exclusives, so we will never
                              // succeed at store. Exception.
                              is x_amo_phase 1UL &&& bnot io.bus_dph_exokay_d, (fun () -> 4UL ==> x_amo_phase)
                              // Bus fault. Exception.
                              (is x_amo_phase 1UL ||| is x_amo_phase 3UL) &&& io.bus_dph_err_d, (fun () -> 4UL ==> x_amo_phase)
                              // Either we're done, or the write failed. Either
                              // way, back to the start.
                              is x_amo_phase 3UL, (fun () -> 0UL ==> x_amo_phase)
                              // Default progression: read addr -> read data ->
                              // write addr -> write data
                              otherwise, (fun () -> x_amo_phase + 1UL ==> x_amo_phase) ])

            // This adder is used for both branch targets and load/store
            // addresses. Supporting all branch types already requires rs1 +
            // I-fmt, and pc + B-fmt. B-fmt are almost identical to S-fmt, so
            // we rs1 + S-fmt is almost free.
            let x_addr_sum =
                named
                    "x_addr_sum"
                    (onlyWith config.EXTENSION_ZILSD d_lspair_offset + mux d_addr_is_regoffs x_rs1_bypass d_pc + d_addr_offs)

            // Need to be careful not to use anything hready-sourced to gate htrans!
            x_addr_sum ==> bus_haddr_d
            x_memop_write ==> bus_hwrite_d
            x_mmode_loadstore ==> io.bus_priv_d

            selectFirst
                (lit HSIZE_WORD 3)
                [ is d_memop MEMOP_LH ||| is d_memop MEMOP_LHU ||| is d_memop MEMOP_SH, lit HSIZE_HWORD 3
                  is d_memop MEMOP_LB ||| is d_memop MEMOP_LBU ||| is d_memop MEMOP_SB, lit HSIZE_BYTE 3 ]
            ==> bus_hsize_d

            let m_sleeping = named "m_sleeping" ((xm_sleep_wfi ||| xm_sleep_block) &&& bnot m_sleep_stall_release)

            x_memop_vld
            &&& bnot (
                x_stall_on_raw
                ||| x_stall_on_exclusive_overlap
                ||| x_loadstore_pmp_fail
                ||| x_trig_break
                ||| x_unaligned_addr
                ||| m_trap_enter_soon
                ||| m_sleeping
            )
            ==> bus_aph_req_d

            // Fences are not issued until relevant buses are quiet.
            let m_dphase_in_flight = wireBit "m_dphase_in_flight"

            (d_fence_i &&& bnot (io.fence_rdy &&& bnot m_dphase_in_flight &&& f_frontend_pwrdown_ok))
            ||| (d_fence_d &&& bnot (io.fence_rdy &&& bnot m_dphase_in_flight))
            ==> x_stall_on_fence

            let x_fence_mask = named "x_fence_mask" (x_trig_break ||| m_dphase_in_flight ||| m_trap_enter_soon ||| m_sleeping)
            let fence_i_vld = named "fence_i_vld_w" (d_fence_i &&& bnot x_fence_mask &&& f_frontend_pwrdown_ok)
            let fence_d_vld = named "fence_d_vld_w" (d_fence_d &&& bnot x_fence_mask)
            fence_i_vld ==> io.fence_i_vld
            fence_d_vld ==> io.fence_d_vld

            // Multiply/divide
            let x_muldiv_result = wire "x_muldiv_result" W_DATA
            let m_fast_mul_result = wire "m_fast_mul_result" W_DATA

            let x_use_fast_mul =
                named
                    "x_use_fast_mul"
                    (is d_aluop ALUOP_MULDIV
                     &&& (onlyWith config.MUL_FAST (is d_mulop M_OP_MUL)
                          ||| onlyWith config.MULH_FAST (is d_mulop M_OP_MULH ||| is d_mulop M_OP_MULHU ||| is d_mulop M_OP_MULHSU)))

            if config.EXTENSION_M then
                let x_muldiv_op_vld = wireBit "x_muldiv_op_vld"
                let x_muldiv_posted = regBit "x_muldiv_posted"
                let x_muldiv_kill = m_trap_enter_soon

                let muldiv = (MuldivSeq.hazard3_muldiv_seq config).NewNamed "muldiv"
                d_mulop ==> muldiv.op
                x_muldiv_op_vld ==> muldiv.op_vld
                x_muldiv_kill ==> muldiv.op_kill
                x_rs1_bypass ==> muldiv.op_a
                x_rs2_bypass ==> muldiv.op_b

                (x_muldiv_posted ||| (x_muldiv_op_vld &&& muldiv.op_rdy)) &&& x_stall ==> x_muldiv_posted

                is d_aluop ALUOP_MULDIV &&& bnot x_use_fast_mul &&& bnot (x_muldiv_posted ||| x_stall_on_raw ||| x_muldiv_kill)
                ==> x_muldiv_op_vld

                let x_muldiv_result_is_high =
                    is d_mulop M_OP_MULH
                    ||| is d_mulop M_OP_MULHSU
                    ||| is d_mulop M_OP_MULHU
                    ||| is d_mulop M_OP_REM
                    ||| is d_mulop M_OP_REMU

                mux x_muldiv_result_is_high muldiv.result_h muldiv.result_l ==> x_muldiv_result
                x_muldiv_op_vld ||| bnot muldiv.result_vld ==> x_stall_muldiv

                if config.MUL_FAST then
                    // If MUL_FASTER is set, the multiplier produces its result
                    // combinatorially, so we never have to post a mul result
                    // to stage 3.
                    let x_issue_fast_mul =
                        named
                            "x_issue_fast_mul"
                            (if config.MUL_FASTER then zero else x_use_fast_mul &&& anyBitSet d_rd &&& bnot x_stall)

                    let mul_fast = (MulFast.hazard3_mul_fast config).NewNamed "mul_fast"
                    x_issue_fast_mul ==> mul_fast.op_vld
                    d_mulop ==> mul_fast.op
                    x_rs1_bypass ==> mul_fast.op_a
                    x_rs2_bypass ==> mul_fast.op_b
                    mul_fast.result ==> m_fast_mul_result
                    mul_fast.result_vld ==> m_fast_mul_result_vld
                else
                    0UL ==> m_fast_mul_result
                    0UL ==> m_fast_mul_result_vld
            else
                0UL ==> x_muldiv_result
                0UL ==> m_fast_mul_result
                0UL ==> m_fast_mul_result_vld
                0UL ==> x_stall_muldiv

            // Branch handling

            // For JALR, the LSB of the result must be cleared by hardware
            let x_jump_target = named "x_jump_target" (x_addr_sum &&& word 0xfffffffeUL)
            let x_jump_misaligned = named "x_jump_misaligned" (if config.EXTENSION_C then zero else bit 1 x_addr_sum)
            let x_branch_was_predicted = named "x_branch_was_predicted" (onlyWith config.BRANCH_PREDICTOR (bit 0 fd_cir_predbranch))

            let x_branch_cmp_noinvert =
                if not config.FAST_BRANCHCMP then
                    named "x_branch_cmp_noinvert" x_alu_cmp
                else
                    let branchcmp_u = Branchcmp.hazard3_branchcmp.NewNamed "branchcmp_u"
                    fd_cir ==> branchcmp_u.cir
                    x_rs1_bypass ==> branchcmp_u.op_a
                    x_rs2_bypass ==> branchcmp_u.op_b
                    named "x_branch_cmp_noinvert" branchcmp_u.cmp

            let x_branch_cmp = named "x_branch_cmp" (x_branch_cmp_noinvert ^^^ x_branch_was_predicted)

            // Be careful not to take branches whose comparisons depend on a load result
            let x_jump_req_unchecked =
                named
                    "x_jump_req_unchecked"
                    (bnot x_stall_on_raw
                     &&& (is d_branchcond BCOND_ALWAYS
                          ||| (is d_branchcond BCOND_ZERO &&& bnot x_branch_cmp)
                          ||| (is d_branchcond BCOND_NZERO &&& x_branch_cmp)))

            x_jump_req_unchecked &&& bnot x_jump_misaligned &&& bnot x_trig_break ==> x_jump_req

            onlyWith
                config.BRANCH_PREDICTOR
                (x_jump_req_unchecked
                 &&& bit (W_ADDR - 1) d_addr_offs
                 &&& bnot x_branch_was_predicted
                 &&& (is d_branchcond BCOND_NZERO ||| is d_branchcond BCOND_ZERO))
            ==> x_btb_set

            d_fence_i
            ||| (m_trap_enter_vld &&& m_trap_enter_rdy)
            ||| onlyWith config.BRANCH_PREDICTOR (x_branch_was_predicted &&& x_jump_req_unchecked)
            ==> x_btb_clear

            d_pc ==> x_btb_set_src_addr
            x_jump_target ==> x_btb_set_target_addr
            fd_cir_is_32bit ==> x_btb_set_src_size

            // Memory protection
            let x_pmp_cfg_addr = wire "x_pmp_cfg_addr" 12
            let x_pmp_cfg_wen = wireBit "x_pmp_cfg_wen"
            let x_pmp_cfg_wdata = wire "x_pmp_cfg_wdata" W_DATA
            let x_pmp_cfg_rdata = wire "x_pmp_cfg_rdata" W_DATA

            if config.PMP_REGIONS > 0 then
                // R and W are enforced at the point the load/store address is
                // generated, in time to mask the address-phase request. X is
                // enforced by checking fetch addresses during fetch data
                // phase (stage F) and promoting PMP fails to bus faults.
                let pmp = (Pmp.hazard3_pmp config).NewNamed "pmp"
                x_pmp_cfg_addr ==> pmp.cfg_addr
                x_pmp_cfg_wen ==> pmp.cfg_wen
                x_pmp_cfg_wdata ==> pmp.cfg_wdata
                pmp.cfg_rdata ==> x_pmp_cfg_rdata
                f_pmp_i_addr ==> pmp.i_addr
                f_pmp_i_m_mode ==> pmp.i_m_mode
                pmp.i_kill ==> f_pmp_i_kill
                bus_haddr_d ==> pmp.d_addr
                x_rs1_bypass ==> pmp.d_addr_addend_rs1
                d_addr_offs ==> pmp.d_addr_addend_imm
                d_lspair_offset ==> pmp.d_addr_addend_lspair_offs
                x_mmode_loadstore ==> pmp.d_m_mode
                bus_hwrite_d ==> pmp.d_write
                let x_loadstore_pmp_badperm = named "x_loadstore_pmp_badperm" pmp.d_kill
                x_loadstore_pmp_badperm &&& x_memop_vld &&& bnot debug_mode ==> x_loadstore_pmp_fail
            else
                0UL ==> x_pmp_cfg_rdata
                0UL ==> x_loadstore_pmp_fail
                0UL ==> f_pmp_i_kill

            // Triggers
            let x_trig_cfg_addr = wire "x_trig_cfg_addr" 12
            let x_trig_cfg_wen = wireBit "x_trig_cfg_wen"
            let x_trig_cfg_wdata = wire "x_trig_cfg_wdata" W_DATA
            let x_trig_cfg_rdata = wire "x_trig_cfg_rdata" W_DATA
            let x_trig_m_en = wireBit "x_trig_m_en"
            let m_trig_event_interrupt = wireBit "m_trig_event_interrupt"
            let m_trig_event_exception = wireBit "m_trig_event_exception"
            let m_trig_event_trap_cause = wire "m_trig_event_trap_cause" 4
            let x_instr_ret = wireBit "x_instr_ret"

            if DEBUG_SUPPORT then
                // Connection of .fetch_d_mode is from the wrong stage: safe
                // because we enter/exit debug mode via exceptions, which
                // flush the frontend.
                let triggers = (Triggers.hazard3_triggers config).NewNamed "triggers"
                x_trig_cfg_addr ==> triggers.cfg_addr
                x_trig_cfg_wen ==> triggers.cfg_wen
                x_trig_cfg_wdata ==> triggers.cfg_wdata
                triggers.cfg_rdata ==> x_trig_cfg_rdata
                x_trig_m_en ==> triggers.trig_m_en
                f_trigger_addr ==> triggers.fetch_addr
                f_trigger_m_mode ==> triggers.fetch_m_mode
                debug_mode ==> triggers.fetch_d_mode
                x_instr_ret ==> triggers.event_instr_ret
                m_trig_event_interrupt ==> triggers.event_interrupt
                m_trig_event_exception ==> triggers.event_exception
                m_trig_event_trap_cause ==> triggers.event_trap_cause
                m_trap_enter_vld &&& m_trap_enter_rdy ==> triggers.event_trap_enter
                triggers.break_any ==> f_trigger_break_any
                triggers.break_d_mode ==> f_trigger_break_d_mode
                triggers.break_m_step ==> x_trig_step_break
                debug_mode ==> triggers.x_d_mode
                x_mmode_execution ==> triggers.x_m_mode
            else
                0UL ==> x_trig_cfg_rdata
                0UL ==> f_trigger_break_any
                0UL ==> f_trigger_break_d_mode
                0UL ==> x_trig_step_break

            // CSRs and Trap Handling

            // Use opcode bits directly because d_rs1 is masked when RVE is enabled:
            let x_csr_wdata =
                named
                    "x_csr_wdata"
                    (mux d_csr_w_imm (cat (lit 0UL (W_DATA - 5)) (slice (RV_RS1_LSB + 4) RV_RS1_LSB fd_cir)) x_rs1_bypass)

            let x_csr_illegal_access = wireBit "x_csr_illegal_access"
            let x_csr_write_is_fetch_ordered = wireBit "x_csr_write_is_fetch_ordered"

            // "Previous" refers to next-most-recent instruction to be in D/X,
            // i.e. the most recent instruction to reach stage M (which may or
            // may not still be in M).
            let prev_instr_was_32_bit = regBit "prev_instr_was_32_bit"

            // Must hold off IRQ if we are in the second cycle of an address
            // phase or later, since at that point the load/store can't be
            // revoked. The IRQ is taken once this load/store moves to the
            // next stage: if another load/store is chasing down the pipeline
            // then this is immediately suppressed by the IRQ entry, before
            // its address phase can begin.
            // Also hold off on AMOs, unless the AMO is transitioning to an
            // address phase or completing. ("completing" excludes transitions
            // to error phase.)
            (bus_aph_req_d &&& bnot io.bus_aph_ready_d)
            ||| (d_memop_is_amo
                 &&& bnot (
                     (is x_amo_phase 3UL &&& io.bus_dph_ready_d &&& bnot io.bus_dph_err_d)
                     // Read reservation failure failure also generates error
                     ||| (is x_amo_phase 1UL &&& io.bus_dph_ready_d &&& bnot io.bus_dph_err_d &&& io.bus_dph_exokay_d)
                 ))
            ||| ((fence_i_vld ||| fence_d_vld) &&& bnot io.fence_rdy)
            ==> xm_delay_irq_entry_on_ls_stagex

            If (bnot x_stall) (fun () -> is df_cir_use 2UL ==> prev_instr_was_32_bit)

            let m_exception_return_addr = wire "m_exception_return_addr" W_ADDR
            let except (code: uint64) = lit code W_EXCEPT

            let x_except =
                named
                    "x_except"
                    (selectFirst
                        d_except
                        [ yield x_trig_break, except EXCEPT_EBREAK
                          yield x_jump_req_unchecked &&& x_jump_misaligned, except EXCEPT_INSTR_MISALIGN
                          yield x_csr_illegal_access, except EXCEPT_INSTR_ILLEGAL
                          if A then
                              yield x_unaligned_addr &&& d_memop_is_amo, except EXCEPT_STORE_ALIGN
                              yield is x_amo_phase 4UL &&& x_unaligned_addr, except EXCEPT_STORE_ALIGN
                              yield is x_amo_phase 4UL, except EXCEPT_STORE_FAULT
                          yield x_unaligned_addr &&& x_memop_write, except EXCEPT_STORE_ALIGN
                          yield x_unaligned_addr &&& bnot x_memop_write, except EXCEPT_LOAD_ALIGN
                          yield x_loadstore_pmp_fail &&& (d_memop_is_amo ||| bus_hwrite_d), except EXCEPT_STORE_FAULT
                          yield x_loadstore_pmp_fail, except EXCEPT_LOAD_FAULT
                          yield x_csr_write_is_fetch_ordered, except EXCEPT_REFETCH ])

            let x_no_except = named "x_no_except" (is x_except EXCEPT_NONE)

            // If an instruction causes an exceptional condition we do not
            // consider it to have retired.
            let x_except_counts_as_retire =
                is x_except EXCEPT_EBREAK
                ||| is x_except EXCEPT_REFETCH
                ||| is x_except EXCEPT_MRET
                ||| is x_except EXCEPT_ECALL_M
                ||| is x_except EXCEPT_ECALL_U

            anyBitSet df_cir_use &&& (x_no_except ||| x_except_counts_as_retire) ==> x_instr_ret

            isnt xm_memop MEMOP_NONE &&& isnt xm_memop MEMOP_AMO ==> m_dphase_in_flight

            // Need to delay IRQ entry on sleep exit because, for deep sleep
            // states, we can't access the bus until the power handshake has
            // completed.
            let m_delay_irq_entry = named "m_delay_irq_entry" (xm_delay_irq_entry_on_ls_stagex ||| m_sleeping)

            // Inhibit CSR read/write side effects; note most stage-X exception
            // sources are excluded as these only apply to CSR instructions.
            let m_csr_access_mask_early = named "m_csr_access_mask_early" (m_trap_enter_soon ||| fd_cir_break_any)
            let m_csr_access_mask = named "m_csr_access_mask" (m_csr_access_mask_early ||| x_stall)

            let csr_u = (Csr.hazard3_csr config).NewNamed "csr_u"
            // Debugger signalling
            csr_u.debug_mode ==> debug_mode
            io.dbg_req_halt ==> csr_u.dbg_req_halt
            io.dbg_req_halt_on_reset ==> csr_u.dbg_req_halt_on_reset
            io.dbg_req_resume ==> csr_u.dbg_req_resume
            csr_u.dbg_instr_caught_exception ==> io.dbg_instr_caught_exception
            csr_u.dbg_instr_caught_ebreak ==> io.dbg_instr_caught_ebreak
            io.dbg_data0_rdata ==> csr_u.dbg_data0_rdata
            csr_u.dbg_data0_wdata ==> io.dbg_data0_wdata
            csr_u.dbg_data0_wen ==> io.dbg_data0_wen
            csr_u.debug_dpc_wdata ==> debug_dpc_wdata
            csr_u.debug_dpc_wen ==> debug_dpc_wen
            debug_dpc_rdata ==> csr_u.debug_dpc_rdata
            // CSR access port
            // *en_soon are early access strobes which are not a function of
            // bus stall. Can generate access faults (hence traps), but do not
            // actually perform access.
            slice 31 20 fd_cir ==> csr_u.addr // Always I-type immediate
            x_csr_wdata ==> csr_u.wdata
            d_csr_wen ==> csr_u.wen_raw
            d_csr_wen &&& bnot m_csr_access_mask_early ==> csr_u.wen_soon
            d_csr_wen &&& bnot m_csr_access_mask ==> csr_u.wen
            d_csr_wtype ==> csr_u.wtype
            let x_csr_rdata = named "x_csr_rdata" csr_u.rdata
            d_csr_ren &&& bnot m_csr_access_mask_early ==> csr_u.ren_soon
            d_csr_ren &&& bnot m_csr_access_mask ==> csr_u.ren
            csr_u.illegal ==> x_csr_illegal_access
            csr_u.write_is_fetch_ordered ==> x_csr_write_is_fetch_ordered
            // Trap signalling
            csr_u.trap_addr ==> m_trap_addr
            csr_u.trap_is_irq ==> m_trap_is_irq
            csr_u.trap_enter_soon ==> m_trap_enter_soon
            csr_u.trap_enter_vld ==> m_trap_enter_vld
            m_trap_enter_rdy ==> csr_u.trap_enter_rdy
            m_dphase_in_flight ==> csr_u.loadstore_dphase_pending
            m_delay_irq_entry ||| d_uninterruptible ==> csr_u.delay_irq_entry
            m_exception_return_addr ==> csr_u.mepc_in
            let m_pwr_allow_clkgate = csr_u.pwr_allow_clkgate
            let m_pwr_allow_power_down = csr_u.pwr_allow_power_down
            let m_pwr_allow_sleep_on_block = csr_u.pwr_allow_sleep_on_block
            let m_wfi_wakeup_req = csr_u.pwr_wfi_wakeup_req
            csr_u.m_mode_execution ==> x_mmode_execution
            csr_u.m_mode_loadstore ==> x_mmode_loadstore
            csr_u.m_mode_trap_entry ==> m_mmode_trap_entry
            // IRQ and exception requests
            io.irq ==> csr_u.irq
            io.soft_irq ==> csr_u.irq_software
            io.timer_irq ==> csr_u.irq_timer
            xm_except ==> csr_u.except
            xm_except_to_d_mode ==> csr_u.except_to_d_mode
            csr_u.pmp_cfg_addr ==> x_pmp_cfg_addr
            csr_u.pmp_cfg_wen ==> x_pmp_cfg_wen
            csr_u.pmp_cfg_wdata ==> x_pmp_cfg_wdata
            x_pmp_cfg_rdata ==> csr_u.pmp_cfg_rdata
            csr_u.trig_cfg_addr ==> x_trig_cfg_addr
            csr_u.trig_cfg_wen ==> x_trig_cfg_wen
            csr_u.trig_cfg_wdata ==> x_trig_cfg_wdata
            x_trig_cfg_rdata ==> csr_u.trig_cfg_rdata
            csr_u.trig_m_en ==> x_trig_m_en
            csr_u.trig_event_interrupt ==> m_trig_event_interrupt
            csr_u.trig_event_exception ==> m_trig_event_exception
            csr_u.trig_event_trap_cause ==> m_trig_event_trap_cause
            // Other CSR-specific signalling
            let m_clear_excl_on_trap_exit = csr_u.clear_excl_on_trap_exit
            csr_u.trap_wfi ==> x_trap_wfi
            x_instr_ret ==> csr_u.instr_ret
            io.mhartid_val ==> csr_u.mhartid_val
            io.eco_version ==> csr_u.eco_version

            // Pipe register

            // Note the d_starved term is required because it is possible
            // (e.g. PMP X permission fail) to except when the frontend is
            // starved, and we get a bad mepc if we let this jump ahead:
            let x_bubble = named "x_bubble" (x_stall ||| d_starved ||| m_trap_enter_soon)

            masked (mux m_stall xm_rd (mux x_bubble (lit 0UL W_REGADDR) d_rd)) ==> xm_rd_nxt

            let unblock_out = regBit "unblock_out_r"
            unblock_out ==> io.unblock_out
            0UL ==> unblock_out

            ifElse
                [ bnot m_stall,
                  (fun () ->
                      masked d_rs1 ==> xm_rs1
                      masked d_rs2 ==> xm_rs2
                      masked d_rd ==> xm_rd
                      // PC increment is suppressed non-final micro-ops, only
                      // needed for Zcmp:
                      onlyWith config.EXTENSION_ZCMP d_no_pc_increment ==> xm_no_pc_increment
                      // If some X-sourced exception has squashed the address
                      // phase, need to squash the data phase too.
                      mux x_no_except d_memop (lit MEMOP_NONE W_MEMOP) ==> xm_memop
                      x_except ==> xm_except
                      x_trig_break_d_mode ==> xm_except_to_d_mode
                      x_no_except &&& d_sleep_wfi ==> xm_sleep_wfi
                      x_no_except &&& d_sleep_block ==> xm_sleep_block
                      x_no_except &&& d_sleep_unblock ==> unblock_out

                      If x_bubble (fun () ->
                          // Insert bubble
                          0UL ==> xm_rd
                          MEMOP_NONE ==> xm_memop
                          EXCEPT_NONE ==> xm_except
                          0UL ==> xm_except_to_d_mode
                          0UL ==> xm_sleep_wfi
                          0UL ==> xm_sleep_block
                          0UL ==> unblock_out))
                  // First phase of 2-phase AHB5 error response. Pass the
                  // exception along on this cycle, and on the next cycle the
                  // trap entry will be asserted, suppressing any load/store
                  // that may currently be in stage X.
                  io.bus_dph_err_d,
                  (fun () ->
                      selectFirst
                          (except EXCEPT_STORE_FAULT)
                          [ if A then
                                yield is xm_memop MEMOP_LR_W, except EXCEPT_LOAD_FAULT
                            yield bnot (lt (lit MEMOP_LBU W_MEMOP) xm_memop), except EXCEPT_LOAD_FAULT ]
                      ==> xm_except) ]

            // Datapath flops

            // AMOs need special attention (of course):
            // - Steer captured read phase data in mw_result back through
            //   xm_result at end of AMO
            // - Make sure xm_result (store data) doesn't transition during
            //   stalled write dphase
            If (bnot m_stall &&& bnot (onlyWith A (is x_amo_phase 3UL &&& bnot io.bus_dph_ready_d))) (fun () ->
                selectFirst
                    x_alu_result
                    [ yield d_csr_ren, x_csr_rdata
                      if A then
                          yield is x_amo_phase 3UL, mw_result
                      if config.MUL_FASTER then
                          yield x_use_fast_mul, m_fast_mul_result
                      if config.EXTENSION_M then
                          yield is d_aluop ALUOP_MULDIV, x_muldiv_result ]
                ==> xm_result

                slice 1 0 x_addr_sum ==> xm_addr_align)

            // ----------------------------------------------------------------
            //                               Pipe Stage M

            x_jump_req ||| m_trap_enter_vld ==> f_jump_req
            mux m_trap_enter_vld m_trap_addr x_jump_target ==> f_jump_target
            mux m_trap_enter_vld m_mmode_trap_entry x_mmode_execution ==> f_jump_priv
            bnot m_trap_enter_vld ==> x_jump_not_except

            // Stalls and sleep control

            // EXCEPT_NONE clause is needed in the following sequence:
            // - Cycle 0: hresp asserted, hready low. We set the exception to
            //   squash behind us. Bus stall high.
            // - Cycle 1: hready high. For whatever reason, the frontend can't
            //   accept the trap address this cycle.
            // - Cycle 2: Our dataphase has ended, so bus_dph_ready_d doesn't
            //   pulse again. m_bus_stall stuck high.
            let m_bus_stall =
                named
                    "m_bus_stall"
                    (m_dphase_in_flight
                     &&& bnot io.bus_dph_ready_d
                     &&& is xm_except EXCEPT_NONE
                     &&& bnot (onlyWith A (is xm_memop MEMOP_SC_W &&& bnot mw_local_exclusive_reserved)))

            m_bus_stall ||| (m_trap_enter_vld &&& bnot m_trap_enter_rdy &&& bnot m_trap_is_irq) ||| m_sleeping
            ==> m_stall

            // Exception is taken against the instruction currently in M, so
            // walk the PC back. IRQ is taken "in between" the instruction in
            // M and the instruction in X, so set return to X program counter.
            // Note that, if taking an exception, we know that the previous
            // instruction to be in X (now in M) was *not* a taken branch,
            // which is why we can just walk back the PC.
            d_pc
            - selectFirst
                (word 2UL)
                [ m_trap_is_irq, word 0UL
                  xm_no_pc_increment, word 0UL
                  prev_instr_was_32_bit, word 4UL ]
            ==> m_exception_return_addr

            let power_ctrl = PowerCtrl.hazard3_power_ctrl.NewNamed "power_ctrl"
            power_ctrl.pwrup_req ==> io.pwrup_req
            io.pwrup_ack ==> power_ctrl.pwrup_ack
            power_ctrl.clk_en ==> io.clk_en
            m_pwr_allow_clkgate ==> power_ctrl.allow_clkgate
            m_pwr_allow_power_down ==> power_ctrl.allow_power_down
            m_pwr_allow_sleep_on_block ==> power_ctrl.allow_sleep_on_block
            f_frontend_pwrdown_ok ==> power_ctrl.frontend_pwrdown_ok
            xm_sleep_wfi ==> power_ctrl.sleeping_on_wfi
            m_wfi_wakeup_req ==> power_ctrl.wfi_wakeup_req
            xm_sleep_block ==> power_ctrl.sleeping_on_block
            io.unblock_in ==> power_ctrl.block_wakeup_req_pulse
            power_ctrl.stall_release ==> m_sleep_stall_release

            // Load/store data handling

            // Local forwarding of store data
            let m_wdata =
                named
                    "m_wdata"
                    (if config.REDUCED_BYPASS then
                         xm_result
                     else
                         mux (anyBitSet mw_rd &&& eq xm_rs2 mw_rd) mw_result xm_result)

            // Replicate store data to ensure appropriate byte lane is driven
            selectFirst
                m_wdata
                [ is xm_memop MEMOP_SH, cat (slice 15 0 m_wdata) (slice 15 0 m_wdata)
                  is xm_memop MEMOP_SB, catAll [ for _ in 1..4 -> slice 7 0 m_wdata ] ]
            ==> io.bus_wdata_d

            let rdata = io.bus_rdata_d
            let upperHalf = bit 1 xm_addr_align
            let half (signed: bool) (upper: bool) =
                let top = if upper then 31 else 15
                cat (if signed then fill 16 (bit top rdata) else lit 0UL 16) (slice top (top - 15) rdata)

            let byteAt (signed: bool) (lane: int) =
                let top = 8 * lane + 7
                cat (if signed then fill 24 (bit top rdata) else lit 0UL 24) (slice top (top - 7) rdata)

            // Upstream's casez over the operation and the address's low bits,
            // whose default is a don't-care. It is zero here.
            let m_rdata_pick_sext =
                named
                    "m_rdata_pick_sext"
                    (selectFirst
                        (word 0UL)
                        [ yield is xm_memop MEMOP_LH, mux upperHalf (half true true) (half true false)
                          yield is xm_memop MEMOP_LHU, mux upperHalf (half false true) (half false false)
                          yield is xm_memop MEMOP_LB, selectIndexed xm_addr_align [ for lane in 0..3 -> byteAt true lane ]
                          yield is xm_memop MEMOP_LBU, selectIndexed xm_addr_align [ for lane in 0..3 -> byteAt false lane ]
                          yield is xm_memop MEMOP_LW, rdata
                          yield is xm_memop MEMOP_LR_W, rdata ])

            let m_result =
                named
                    "m_result"
                    (selectFirst
                        xm_result
                        [ if A then
                              // Capture AMO read data into mw_result for
                              // feeding back through the ALU.
                              yield is x_amo_phase 1UL, rdata
                              // sc.w may fail due to negative response from
                              // either local or global monitor. Note the
                              // polarity of the result: 0 for success, 1 for
                              // failure.
                              yield
                                  is xm_memop MEMOP_SC_W,
                                  cat (lit 0UL 31) (bnot (mw_local_exclusive_reserved &&& io.bus_dph_exokay_d))
                          yield isnt xm_memop MEMOP_NONE &&& isnt xm_memop MEMOP_AMO, m_rdata_pick_sext
                          if config.MUL_FAST then
                              yield m_fast_mul_result_vld, m_fast_mul_result ])

            // Local monitor update.
            // - Set on a load-reserved with good response from global monitor
            // - Cleared by any store-conditional
            // - Cleared by non-debug-related trap exit
            if A then
                If (bnot m_stall ||| io.bus_dph_err_d) (fun () ->
                    ifElse
                        [ d_memop_is_amo, (fun () -> 0UL ==> mw_local_exclusive_reserved)
                          is xm_memop MEMOP_SC_W &&& (io.bus_dph_ready_d ||| io.bus_dph_err_d),
                          (fun () -> 0UL ==> mw_local_exclusive_reserved)
                          // In theory, the bus should never report HEXOKAY
                          // when HRESP is asserted. Still might happen (e.g.
                          // if HEXOKAY is tied high), so mask HEXOKAY with
                          // HRESP to be sure a failed lr.w clears the monitor.
                          is xm_memop MEMOP_LR_W &&& io.bus_dph_ready_d,
                          (fun () -> io.bus_dph_exokay_d &&& bnot io.bus_dph_err_d ==> mw_local_exclusive_reserved) ])

            If m_clear_excl_on_trap_exit (fun () -> 0UL ==> mw_local_exclusive_reserved)

            // Note that exception entry prevents writeback, because the
            // exception entry replaces the instruction in M. Interrupt entry
            // does not prevent writeback, because the interrupt is notionally
            // inserted in between the instruction in M and the instruction in
            // X.
            let m_reg_wen_if_nonzero = named "m_reg_wen_if_nonzero" (bnot m_bus_stall &&& is xm_except EXCEPT_NONE)
            let m_reg_wen = named "m_reg_wen" (anyBitSet xm_rd &&& m_reg_wen_if_nonzero)

            // (don't trash the captured AMO read phase data during stage 2/3
            // of AMO -- we need it!)
            If (m_reg_wen_if_nonzero &&& bnot (onlyWith A (bit 1 x_amo_phase))) (fun () -> m_result ==> mw_result)

            masked (mux m_reg_wen_if_nonzero xm_rd mw_rd) ==> mw_rd_nxt
            If m_reg_wen_if_nonzero (fun () -> masked xm_rd ==> mw_rd)

            let regs = (Regfile.hazard3_regfile_1w2r config).NewNamed "regs"
            // On downstream stall, we feed D's addresses back into regfile so
            // that output does not change.
            let holds_addresses = named "regs_hold" (x_stall &&& bnot d_starved)
            mux holds_addresses d_rs1 f_rs1_coarse ==> regs.raddr1
            regs.rdata1 ==> x_rdata1
            mux holds_addresses d_rs2 f_rs2_coarse ==> regs.raddr2
            regs.rdata2 ==> x_rdata2
            xm_rd ==> regs.waddr
            m_result ==> regs.wdata
            m_reg_wen ==> regs.wen)
