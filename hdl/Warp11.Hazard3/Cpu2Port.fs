// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_cpu_2port.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.Cpu2Port

open Warp11

type Io =
    { // Power control signals
      pwrup_req: Expr
      pwrup_ack: Expr
      clk_en: Expr
      unblock_out: Expr
      unblock_in: Expr
      // Instruction fetch port
      i_haddr: Expr
      i_hwrite: Expr
      i_htrans: Expr
      i_hsize: Expr
      i_hburst: Expr
      i_hprot: Expr
      i_hmastlock: Expr
      i_hmaster: Expr
      i_hready: Expr
      i_hresp: Expr
      i_hwdata: Expr
      i_hrdata: Expr
      // Load/store port
      d_haddr: Expr
      d_hwrite: Expr
      d_htrans: Expr
      d_hsize: Expr
      d_hburst: Expr
      d_hprot: Expr
      d_hmastlock: Expr
      d_hmaster: Expr
      d_hexcl: Expr
      d_hready: Expr
      d_hresp: Expr
      d_hexokay: Expr
      d_hwdata: Expr
      d_hrdata: Expr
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
      // Optional debug system bus access patch-through
      dbg_sbus_addr: Expr
      dbg_sbus_write: Expr
      dbg_sbus_size: Expr
      dbg_sbus_vld: Expr
      dbg_sbus_rdy: Expr
      dbg_sbus_err: Expr
      dbg_sbus_wdata: Expr
      dbg_sbus_rdata: Expr
      // Identification CSR values
      mhartid_val: Expr
      eco_version: Expr
      // Level-sensitive interrupt sources
      irq: Expr // -> mip.meip
      soft_irq: Expr // -> mip.msip
      timer_irq: Expr } // -> mip.mtip

// Dual-ported top level file for Hazard3 CPU. This file instantiates the
// Hazard3 core, and interfaces its instruction fetch and load/store signals
// to a pair of AHB5 master ports.
let hazard3_cpu_2port (config: Config) =
    defClocked
        "hazard3_cpu_2port"
        (fun p ->
            { pwrup_req = p.outPort "pwrup_req" 1
              pwrup_ack = p.inPort "pwrup_ack" 1
              clk_en = p.outPort "clk_en" 1
              unblock_out = p.outPort "unblock_out" 1
              unblock_in = p.inPort "unblock_in" 1
              i_haddr = p.outPort "i_haddr" W_ADDR
              i_hwrite = p.outPort "i_hwrite" 1
              i_htrans = p.outPort "i_htrans" 2
              i_hsize = p.outPort "i_hsize" 3
              i_hburst = p.outPort "i_hburst" 3
              i_hprot = p.outPort "i_hprot" 4
              i_hmastlock = p.outPort "i_hmastlock" 1
              i_hmaster = p.outPort "i_hmaster" 8
              i_hready = p.inPort "i_hready" 1
              i_hresp = p.inPort "i_hresp" 1
              i_hwdata = p.outPort "i_hwdata" W_DATA
              i_hrdata = p.inPort "i_hrdata" W_DATA
              d_haddr = p.outPort "d_haddr" W_ADDR
              d_hwrite = p.outPort "d_hwrite" 1
              d_htrans = p.outPort "d_htrans" 2
              d_hsize = p.outPort "d_hsize" 3
              d_hburst = p.outPort "d_hburst" 3
              d_hprot = p.outPort "d_hprot" 4
              d_hmastlock = p.outPort "d_hmastlock" 1
              d_hmaster = p.outPort "d_hmaster" 8
              d_hexcl = p.outPort "d_hexcl" 1
              d_hready = p.inPort "d_hready" 1
              d_hresp = p.inPort "d_hresp" 1
              d_hexokay = p.inPort "d_hexokay" 1
              d_hwdata = p.outPort "d_hwdata" W_DATA
              d_hrdata = p.inPort "d_hrdata" W_DATA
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
              dbg_sbus_addr = p.inPort "dbg_sbus_addr" W_ADDR
              dbg_sbus_write = p.inPort "dbg_sbus_write" 1
              dbg_sbus_size = p.inPort "dbg_sbus_size" 2
              dbg_sbus_vld = p.inPort "dbg_sbus_vld" 1
              dbg_sbus_rdy = p.outPort "dbg_sbus_rdy" 1
              dbg_sbus_err = p.outPort "dbg_sbus_err" 1
              dbg_sbus_wdata = p.inPort "dbg_sbus_wdata" W_DATA
              dbg_sbus_rdata = p.outPort "dbg_sbus_rdata" W_DATA
              mhartid_val = p.inPort "mhartid_val" W_DATA
              eco_version = p.inPort "eco_version" 4
              irq = p.inPort "irq" config.NUM_IRQS
              soft_irq = p.inPort "soft_irq" 1
              timer_irq = p.inPort "timer_irq" 1 })
        (fun (io: Io) ->
            let zero = lit 0UL 1
            let bit (index: int) (value: Expr) = slice index index value

            // ----------------------------------------------------------------
            // Processor core

            let core = (Core.hazard3_core config).NewNamed "core"
            core.pwrup_req ==> io.pwrup_req
            io.pwrup_ack ==> core.pwrup_ack
            core.clk_en ==> io.clk_en
            core.unblock_out ==> io.unblock_out
            io.unblock_in ==> core.unblock_in
            core.fence_i_vld ==> io.fence_i_vld
            core.fence_d_vld ==> io.fence_d_vld
            io.fence_rdy ==> core.fence_rdy
            io.dbg_req_halt ==> core.dbg_req_halt
            io.dbg_req_halt_on_reset ==> core.dbg_req_halt_on_reset
            io.dbg_req_resume ==> core.dbg_req_resume
            core.dbg_halted ==> io.dbg_halted
            core.dbg_running ==> io.dbg_running
            io.dbg_data0_rdata ==> core.dbg_data0_rdata
            core.dbg_data0_wdata ==> io.dbg_data0_wdata
            core.dbg_data0_wen ==> io.dbg_data0_wen
            io.dbg_instr_data ==> core.dbg_instr_data
            io.dbg_instr_data_vld ==> core.dbg_instr_data_vld
            core.dbg_instr_data_rdy ==> io.dbg_instr_data_rdy
            core.dbg_instr_caught_exception ==> io.dbg_instr_caught_exception
            core.dbg_instr_caught_ebreak ==> io.dbg_instr_caught_ebreak
            io.mhartid_val ==> core.mhartid_val
            io.eco_version ==> core.eco_version
            io.irq ==> core.irq
            io.soft_irq ==> core.soft_irq
            io.timer_irq ==> core.timer_irq

            // Instruction fetch signals
            let core_aph_req_i = named "core_aph_req_i" core.bus_aph_req_i
            let core_aph_ready_i = wireBit "core_aph_ready_i"
            let core_dph_ready_i = wireBit "core_dph_ready_i"
            let core_dph_err_i = wireBit "core_dph_err_i"
            let core_haddr_i = named "core_haddr_i" core.bus_haddr_i
            let core_hsize_i = named "core_hsize_i" core.bus_hsize_i
            let core_priv_i = named "core_priv_i" core.bus_priv_i
            core_aph_ready_i ==> core.bus_aph_ready_i
            core_dph_ready_i ==> core.bus_dph_ready_i
            core_dph_err_i ==> core.bus_dph_err_i

            // Load/store signals
            let core_aph_req_d = named "core_aph_req_d" core.bus_aph_req_d
            let core_aph_excl_d = named "core_aph_excl_d" core.bus_aph_excl_d
            let core_aph_ready_d = wireBit "core_aph_ready_d"
            let core_dph_ready_d = wireBit "core_dph_ready_d"
            let core_dph_err_d = wireBit "core_dph_err_d"
            let core_dph_exokay_d = wireBit "core_dph_exokay_d"
            let core_haddr_d = named "core_haddr_d" core.bus_haddr_d
            let core_hsize_d = named "core_hsize_d" core.bus_hsize_d
            let core_priv_d = named "core_priv_d" core.bus_priv_d
            let core_hwrite_d = named "core_hwrite_d" core.bus_hwrite_d
            let core_wdata_d = named "core_wdata_d" core.bus_wdata_d
            core_aph_ready_d ==> core.bus_aph_ready_d
            core_dph_ready_d ==> core.bus_dph_ready_d
            core_dph_err_d ==> core.bus_dph_err_d
            core_dph_exokay_d ==> core.bus_dph_exokay_d

            // ----------------------------------------------------------------
            // Instruction port

            let HTRANS_IDLE = lit 0b00UL 2
            let HTRANS_NSEQ = lit 0b10UL 2

            core_haddr_i ==> io.i_haddr
            mux core_aph_req_i HTRANS_NSEQ HTRANS_IDLE ==> io.i_htrans
            core_hsize_i ==> io.i_hsize

            let dphase_active_i = regBit "dphase_active_i"
            If io.i_hready (fun () -> core_aph_req_i ==> dphase_active_i)

            io.i_hready &&& core_aph_req_i ==> core_aph_ready_i
            io.i_hready &&& dphase_active_i ==> core_dph_ready_i
            io.i_hready &&& dphase_active_i &&& io.i_hresp ==> core_dph_err_i

            io.i_hrdata ==> core.bus_rdata_i

            lit 0UL 1 ==> io.i_hwrite
            lit 0UL 3 ==> io.i_hburst
            lit 0UL 1 ==> io.i_hmastlock
            lit 0UL 8 ==> io.i_hmaster
            lit 0UL W_DATA ==> io.i_hwdata

            catAll
                [ lit 0UL 2 // Noncacheable/nonbufferable
                  core_priv_i // Privileged or Normal as per core state
                  zero ] // Instruction access
            ==> io.i_hprot

            // ----------------------------------------------------------------
            // Load/store port

            // The debug module has optional System Bus Access support, which
            // can be muxed into the processor's D port here (or connected to
            // a standalone AHB shim). This confers absolutely no advantage
            // for debugger bus throughput, but allows the debugger to access
            // the bus with minimal disturbance to the processor.

            let bus_gnt_ds = wire "bus_gnt_ds" 2
            let bus_gnt_d = named "bus_gnt_d" (bit 1 bus_gnt_ds)
            let bus_gnt_s = named "bus_gnt_s" (bit 0 bus_gnt_ds)

            // Upstream clocks these on clk_always_on, because SBA may access
            // the bus through this arbiter whilst the core is asleep (same is
            // not true for I-side interface).
            let bus_hold_aph = regBit "bus_hold_aph"
            let bus_gnt_ds_prev = reg "bus_gnt_ds_prev" 2
            let bus_active_dph_d = regBit "bus_active_dph_d"
            let bus_active_dph_s = regBit "bus_active_dph_s"

            let d_htrans = named "d_htrans_w" (mux (bus_gnt_d ||| bus_gnt_s) HTRANS_NSEQ HTRANS_IDLE)

            bit 1 d_htrans &&& bnot io.d_hready &&& bnot io.d_hresp ==> bus_hold_aph
            bus_gnt_ds ==> bus_gnt_ds_prev

            selectFirst
                (lit 0b00UL 2)
                [ bus_hold_aph, bus_gnt_ds_prev
                  core_aph_req_d, lit 0b10UL 2
                  io.dbg_sbus_vld &&& bnot bus_active_dph_s, lit 0b01UL 2 ]
            ==> bus_gnt_ds

            If io.d_hready (fun () ->
                bus_gnt_d ==> bus_active_dph_d
                bus_gnt_s ==> bus_active_dph_s)

            d_htrans ==> io.d_htrans

            mux bus_gnt_s io.dbg_sbus_addr core_haddr_d ==> io.d_haddr
            mux bus_gnt_s io.dbg_sbus_write core_hwrite_d ==> io.d_hwrite
            mux bus_gnt_s (cat zero io.dbg_sbus_size) core_hsize_d ==> io.d_hsize
            mux bus_gnt_s zero core_aph_excl_d ==> io.d_hexcl

            catAll
                [ lit 0UL 2 // Noncacheable/nonbufferable
                  bus_gnt_s ||| core_priv_d // Privileged or Normal as per core state
                  lit 1UL 1 ] // Data access
            ==> io.d_hprot

            mux bus_active_dph_s io.dbg_sbus_wdata core_wdata_d ==> io.d_hwdata

            // D-side errors are reported even when not ready, so that the
            // core can make use of the two-phase error response to cleanly
            // squash a second load/store chasing the faulting one down the
            // pipeline.
            io.d_hready &&& bus_gnt_d ==> core_aph_ready_d
            bus_active_dph_d &&& io.d_hready ==> core_dph_ready_d
            bus_active_dph_d &&& io.d_hresp ==> core_dph_err_d
            bus_active_dph_d &&& io.d_hexokay ==> core_dph_exokay_d
            io.d_hrdata ==> core.bus_rdata_d

            bus_active_dph_s &&& io.d_hresp ==> io.dbg_sbus_err
            bus_active_dph_s &&& io.d_hready ==> io.dbg_sbus_rdy
            io.d_hrdata ==> io.dbg_sbus_rdata

            lit 0UL 3 ==> io.d_hburst
            lit 0UL 1 ==> io.d_hmastlock
            mux bus_gnt_s (lit 0x01UL 8) (lit 0x00UL 8) ==> io.d_hmaster)
