// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_cpu_1port.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.Cpu1Port

open Warp11

type Io =
    { // Power control signals
      pwrup_req: Expr
      pwrup_ack: Expr
      clk_en: Expr
      unblock_out: Expr
      unblock_in: Expr
      // AHB5 Master port
      haddr: Expr
      hwrite: Expr
      htrans: Expr
      hsize: Expr
      hburst: Expr
      hprot: Expr
      hmastlock: Expr
      hmaster: Expr
      hexcl: Expr
      hready: Expr
      hresp: Expr
      hexokay: Expr
      hwdata: Expr
      hrdata: Expr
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

// Single-ported top level file for Hazard3 CPU. This file instantiates the
// Hazard3 core, and arbitrates its instruction fetch and load/store signals
// down to a single AHB5 master port.
let hazard3_cpu_1port (config: Config) =
    defClocked
        "hazard3_cpu_1port"
        (fun p ->
            { pwrup_req = p.outPort "pwrup_req" 1
              pwrup_ack = p.inPort "pwrup_ack" 1
              clk_en = p.outPort "clk_en" 1
              unblock_out = p.outPort "unblock_out" 1
              unblock_in = p.inPort "unblock_in" 1
              haddr = p.outPort "haddr" W_ADDR
              hwrite = p.outPort "hwrite" 1
              htrans = p.outPort "htrans" 2
              hsize = p.outPort "hsize" 3
              hburst = p.outPort "hburst" 3
              hprot = p.outPort "hprot" 4
              hmastlock = p.outPort "hmastlock" 1
              hmaster = p.outPort "hmaster" 8
              hexcl = p.outPort "hexcl" 1
              hready = p.inPort "hready" 1
              hresp = p.inPort "hresp" 1
              hexokay = p.inPort "hexokay" 1
              hwdata = p.outPort "hwdata" W_DATA
              hrdata = p.inPort "hrdata" W_DATA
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
            let core_aph_panic_i = named "core_aph_panic_i" core.bus_aph_panic_i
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
            // Arbitration state machine

            let bus_gnt_ids = wire "bus_gnt_ids" 3
            let bus_gnt_i = named "bus_gnt_i" (bit 2 bus_gnt_ids)
            let bus_gnt_d = named "bus_gnt_d" (bit 1 bus_gnt_ids)
            let bus_gnt_s = named "bus_gnt_s" (bit 0 bus_gnt_ids)

            // Upstream clocks these on clk_always_on: SBA may use this
            // arbiter to access the bus whilst the core is asleep.
            let bus_hold_aph = regBit "bus_hold_aph"
            let bus_gnt_ids_prev = reg "bus_gnt_ids_prev" 3

            let HTRANS_IDLE = lit 0b00UL 2
            let HTRANS_NSEQ = lit 0b10UL 2

            let htrans = wire "htrans_w" 2

            bit 1 htrans &&& bnot io.hready &&& bnot io.hresp ==> bus_hold_aph
            bus_gnt_ids ==> bus_gnt_ids_prev

            // Debug SBA access is lower priority than load/store, but higher
            // than instruction fetch. This isn't ideal, but in a tight loop
            // the core may be performing an instruction fetch or load/store
            // on every single cycle, and this is a simple way to guarantee
            // eventual success of debugger accesses. A more complex way would
            // be to add a "panic timer" to boost a stalled sbus access over
            // an instruction fetch.

            // Note that, often, the sbus will be disconnected: it doesn't
            // provide any increase in debugger bus throughput compared with
            // the program buffer and autoexec. It's useful for "minimally
            // intrusive" debug bus access(i.e. less intrusive than halting
            // the core and resuming it) e.g. for Segger RTT.

            let bus_active_dph_s = regBit "bus_active_dph_s"

            selectFirst
                (lit 0b000UL 3)
                [ bus_hold_aph, bus_gnt_ids_prev
                  core_aph_panic_i, lit 0b100UL 3
                  core_aph_req_d, lit 0b010UL 3
                  io.dbg_sbus_vld &&& bnot bus_active_dph_s, lit 0b001UL 3
                  core_aph_req_i, lit 0b100UL 3 ]
            ==> bus_gnt_ids

            let bus_active_dph_i = regBit "bus_active_dph_i"
            let bus_active_dph_d = regBit "bus_active_dph_d"

            If io.hready (fun () ->
                bus_gnt_i ==> bus_active_dph_i
                bus_gnt_d ==> bus_active_dph_d
                bus_gnt_s ==> bus_active_dph_s)

            // ----------------------------------------------------------------
            // Address phase request muxing

            let hprot_data =
                catAll
                    [ lit 0UL 2 // Noncacheable/nonbufferable
                      core_priv_d // Privileged or Normal as per core state
                      lit 1UL 1 ] // Data access

            let hprot_instr =
                catAll
                    [ lit 0UL 2 // Noncacheable/nonbufferable
                      core_priv_i // Privileged or Normal as per core state
                      zero ] // Instruction access

            let hprot_sbus =
                catAll
                    [ lit 0UL 2 // Noncacheable/nonbufferable
                      lit 1UL 1 // Always privileged
                      lit 1UL 1 ] // Data access

            lit 0b000UL 3 ==> io.hburst // HBURST_SINGLE
            lit 0UL 1 ==> io.hmastlock

            ifElse
                [ bus_gnt_s,
                  (fun () ->
                      HTRANS_NSEQ ==> htrans
                      zero ==> io.hexcl
                      io.dbg_sbus_addr ==> io.haddr
                      cat zero io.dbg_sbus_size ==> io.hsize
                      io.dbg_sbus_write ==> io.hwrite
                      hprot_sbus ==> io.hprot
                      lit 0x01UL 8 ==> io.hmaster)
                  bus_gnt_d,
                  (fun () ->
                      HTRANS_NSEQ ==> htrans
                      core_aph_excl_d ==> io.hexcl
                      core_haddr_d ==> io.haddr
                      core_hsize_d ==> io.hsize
                      core_hwrite_d ==> io.hwrite
                      hprot_data ==> io.hprot
                      lit 0x00UL 8 ==> io.hmaster)
                  bus_gnt_i,
                  (fun () ->
                      HTRANS_NSEQ ==> htrans
                      zero ==> io.hexcl
                      core_haddr_i ==> io.haddr
                      core_hsize_i ==> io.hsize
                      zero ==> io.hwrite
                      hprot_instr ==> io.hprot
                      lit 0x00UL 8 ==> io.hmaster)
                  otherwise,
                  (fun () ->
                      HTRANS_IDLE ==> htrans
                      zero ==> io.hexcl
                      lit 0UL W_ADDR ==> io.haddr
                      lit 0UL 3 ==> io.hsize
                      zero ==> io.hwrite
                      lit 0UL 4 ==> io.hprot
                      lit 0x00UL 8 ==> io.hmaster) ]

            htrans ==> io.htrans

            mux bus_active_dph_s io.dbg_sbus_wdata core_wdata_d ==> io.hwdata

            // ----------------------------------------------------------------
            // Response routing

            // Data buses directly connected
            io.hrdata ==> core.bus_rdata_d
            io.hrdata ==> core.bus_rdata_i
            io.hrdata ==> io.dbg_sbus_rdata

            // Handhshake based on grant and bus stall
            io.hready &&& bus_gnt_i ==> core_aph_ready_i
            bus_active_dph_i &&& io.hready ==> core_dph_ready_i
            bus_active_dph_i &&& io.hresp ==> core_dph_err_i

            // D-side errors are reported even when not ready, so that the
            // core can make use of the two-phase error response to cleanly
            // squash a second load/store chasing the faulting one down the
            // pipeline.
            io.hready &&& bus_gnt_d ==> core_aph_ready_d
            bus_active_dph_d &&& io.hready ==> core_dph_ready_d
            bus_active_dph_d &&& io.hresp ==> core_dph_err_d
            bus_active_dph_d &&& io.hexokay ==> core_dph_exokay_d

            bus_active_dph_s &&& io.hresp ==> io.dbg_sbus_err
            bus_active_dph_s &&& io.hready ==> io.dbg_sbus_rdy)
