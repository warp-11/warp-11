// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_csr.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.Csr

open Warp11

type Io =
    { // Debug signalling
      debug_mode: Expr
      dbg_req_halt: Expr
      dbg_req_halt_on_reset: Expr
      dbg_req_resume: Expr
      dbg_instr_caught_exception: Expr
      dbg_instr_caught_ebreak: Expr
      dbg_data0_rdata: Expr
      dbg_data0_wdata: Expr
      dbg_data0_wen: Expr
      debug_dpc_wdata: Expr
      debug_dpc_wen: Expr
      debug_dpc_rdata: Expr
      // Read port is combinatorial.
      // Write port is synchronous, and write effects will be observed on the
      // next clock cycle.
      // The *_soon strobes are versions which the core does not gate with its
      // stall signal. These are needed because:
      // - Core stall is a function of bus stall
      // - Illegal CSR accesses produce trap entry
      // - Trap entry (not necessarily caused by CSR access) gates outgoing bus accesses
      // - Through-paths from e.g. hready to htrans are problematic for timing/implementation
      addr: Expr
      wdata: Expr
      wen: Expr
      wen_soon: Expr // wen will be asserted once some stall condition clears
      wen_raw: Expr // raw, ungated instruction decode signal, for D-mode regs
      wtype: Expr
      rdata: Expr
      ren: Expr
      ren_soon: Expr // ren will be asserted once some stall condition clears
      illegal: Expr
      write_is_fetch_ordered: Expr
      // Trap signalling
      // *We* tell the core that we are taking a trap, and where to, based on:
      // - Synchronous exception inputs from the core
      // - External IRQ signals
      // - Masking etc based on the state of CSRs like mie
      //
      // We do this by raising trap_enter_vld, and keeping it raised until
      // trap_enter_rdy goes high. trap_addr has the absolute value of trap
      // target address. Once trap_enter_vld && _rdy, mepc_in is copied to
      // mepc, and other trap state is set.
      //
      // Note that an exception input can go away, e.g. if the pipe gets
      // flushed. In this case we lower trap_enter_vld.
      trap_addr: Expr
      trap_is_irq: Expr
      trap_enter_vld: Expr
      trap_enter_rdy: Expr
      // True when we are about to trap, but are waiting for an excepting or
      // potentially-excepting instruction to clear M first. The instruction
      // in X is suppressed, X PC does not increment but still tracks
      // exception addresses.
      trap_enter_soon: Expr
      // We need to know about load/stores in data phase because their
      // exception status is still unknown, so fence them off before entering
      // debug mode.
      loadstore_dphase_pending: Expr
      // Asserted when the instruction in stage 2 can't be squashed (e.g. to
      // keep an AHB address phase stable), or instruction fetch request can't
      // be issued (e.g. waiting for wake from wfi state).
      delay_irq_entry: Expr
      mepc_in: Expr
      // Power control signalling
      pwr_allow_clkgate: Expr
      pwr_allow_power_down: Expr
      pwr_allow_sleep_on_block: Expr
      pwr_wfi_wakeup_req: Expr
      // Each of these may be performed at a different privilege level from the others:
      m_mode_execution: Expr
      m_mode_trap_entry: Expr
      m_mode_loadstore: Expr
      // Exceptions must *not* be a function of bus stall.
      except: Expr
      except_to_d_mode: Expr
      // Level-sensitive interrupt sources
      irq: Expr
      irq_software: Expr
      irq_timer: Expr
      // PMP config interface
      pmp_cfg_addr: Expr
      pmp_cfg_wen: Expr
      pmp_cfg_wdata: Expr
      pmp_cfg_rdata: Expr
      // Trigger config interface
      trig_cfg_addr: Expr
      trig_cfg_wen: Expr
      trig_cfg_wdata: Expr
      trig_cfg_rdata: Expr
      trig_m_en: Expr
      // Interrupt/exception trigger events
      trig_event_interrupt: Expr
      trig_event_exception: Expr
      trig_event_trap_cause: Expr
      // Other CSR-specific signalling
      clear_excl_on_trap_exit: Expr
      trap_wfi: Expr
      instr_ret: Expr
      mhartid_val: Expr
      eco_version: Expr }

// Upstream clocks the registers that can wake a sleeping core (the interrupt
// inputs and the debugger's halt request) on clk_always_on, and the rest on
// clk. The port has the one clock (notes/HAZARD3_PORT.md, fork 2).
let hazard3_csr (config: Config) =
    let XLEN = 32
    let CSR_M_MANDATORY = config.CSR_M_MANDATORY
    let CSR_M_TRAP = config.CSR_M_TRAP
    let CSR_COUNTER = config.CSR_COUNTER
    let U_MODE = config.U_MODE
    let DEBUG_SUPPORT = config.DEBUG_SUPPORT
    let PMP_REGIONS = config.PMP_REGIONS

    defClocked
        "hazard3_csr"
        (fun p ->
            { debug_mode = p.outPort "debug_mode" 1
              dbg_req_halt = p.inPort "dbg_req_halt" 1
              dbg_req_halt_on_reset = p.inPort "dbg_req_halt_on_reset" 1
              dbg_req_resume = p.inPort "dbg_req_resume" 1
              dbg_instr_caught_exception = p.outPort "dbg_instr_caught_exception" 1
              dbg_instr_caught_ebreak = p.outPort "dbg_instr_caught_ebreak" 1
              dbg_data0_rdata = p.inPort "dbg_data0_rdata" W_DATA
              dbg_data0_wdata = p.outPort "dbg_data0_wdata" W_DATA
              dbg_data0_wen = p.outPort "dbg_data0_wen" 1
              debug_dpc_wdata = p.outPort "debug_dpc_wdata" W_ADDR
              debug_dpc_wen = p.outPort "debug_dpc_wen" 1
              debug_dpc_rdata = p.inPort "debug_dpc_rdata" W_ADDR
              addr = p.inPort "addr" 12
              wdata = p.inPort "wdata" XLEN
              wen = p.inPort "wen" 1
              wen_soon = p.inPort "wen_soon" 1
              wen_raw = p.inPort "wen_raw" 1
              wtype = p.inPort "wtype" 2
              rdata = p.outPort "rdata" XLEN
              ren = p.inPort "ren" 1
              ren_soon = p.inPort "ren_soon" 1
              illegal = p.outPort "illegal" 1
              write_is_fetch_ordered = p.outPort "write_is_fetch_ordered" 1
              trap_addr = p.outPort "trap_addr" XLEN
              trap_is_irq = p.outPort "trap_is_irq" 1
              trap_enter_vld = p.outPort "trap_enter_vld" 1
              trap_enter_rdy = p.inPort "trap_enter_rdy" 1
              trap_enter_soon = p.outPort "trap_enter_soon" 1
              loadstore_dphase_pending = p.inPort "loadstore_dphase_pending" 1
              delay_irq_entry = p.inPort "delay_irq_entry" 1
              mepc_in = p.inPort "mepc_in" XLEN
              pwr_allow_clkgate = p.outPort "pwr_allow_clkgate" 1
              pwr_allow_power_down = p.outPort "pwr_allow_power_down" 1
              pwr_allow_sleep_on_block = p.outPort "pwr_allow_sleep_on_block" 1
              pwr_wfi_wakeup_req = p.outPort "pwr_wfi_wakeup_req" 1
              m_mode_execution = p.outPort "m_mode_execution" 1
              m_mode_trap_entry = p.outPort "m_mode_trap_entry" 1
              m_mode_loadstore = p.outPort "m_mode_loadstore" 1
              except = p.inPort "except" W_EXCEPT
              except_to_d_mode = p.inPort "except_to_d_mode" 1
              irq = p.inPort "irq" config.NUM_IRQS
              irq_software = p.inPort "irq_software" 1
              irq_timer = p.inPort "irq_timer" 1
              pmp_cfg_addr = p.outPort "pmp_cfg_addr" 12
              pmp_cfg_wen = p.outPort "pmp_cfg_wen" 1
              pmp_cfg_wdata = p.outPort "pmp_cfg_wdata" W_DATA
              pmp_cfg_rdata = p.inPort "pmp_cfg_rdata" W_DATA
              trig_cfg_addr = p.outPort "trig_cfg_addr" 12
              trig_cfg_wen = p.outPort "trig_cfg_wen" 1
              trig_cfg_wdata = p.outPort "trig_cfg_wdata" W_DATA
              trig_cfg_rdata = p.inPort "trig_cfg_rdata" W_DATA
              trig_m_en = p.outPort "trig_m_en" 1
              trig_event_interrupt = p.outPort "trig_event_interrupt" 1
              trig_event_exception = p.outPort "trig_event_exception" 1
              trig_event_trap_cause = p.outPort "trig_event_trap_cause" 4
              clear_excl_on_trap_exit = p.outPort "clear_excl_on_trap_exit" 1
              trap_wfi = p.outPort "trap_wfi" 1
              instr_ret = p.inPort "instr_ret" 1
              mhartid_val = p.inPort "mhartid_val" W_DATA
              eco_version = p.inPort "eco_version" 4 })
        (fun (io: Io) ->
            let zero = lit 0UL 1
            let one = lit 1UL 1
            let bit (index: int) (value: Expr) = slice index index value
            let word (value: uint64) = lit value XLEN
            let addr = io.addr
            let except = io.except

            // A register, which where the configuration has not got it is
            // given its reset value on every clock, as upstream gives it:
            // "should match the rst_n case above so that flops are
            // constant-propagated away". It is kept, and not made a constant,
            // because the proof pairs it with upstream's.
            let state (present: bool) (name: string) (bits: int) (atReset: uint64) =
                let register = regInit name bits atReset

                if not present then
                    atReset ==> register

                register

            // Fields put side by side, most significant first, which must
            // come to a whole register.
            let fields (parts: Expr list) =
                let joined = catAll parts

                if width joined <> XLEN then
                    failwith $"hazard3_csr: fields that come to %d{width joined} bits, not %d{XLEN}"

                joined

            // ----------------------------------------------------------------
            // CSR state + update logic
            // ----------------------------------------------------------------

            // Names are (reg)_(field)

            let rdata = wire "rdata_w" XLEN
            rdata ==> io.rdata

            // Generic update logic for write/set/clear of an entire CSR:
            let wdata_update =
                named
                    "wdata_update"
                    (selectFirst io.wdata [ eq io.wtype CSR_WTYPE_C, rdata &&& bnot io.wdata; eq io.wtype CSR_WTYPE_S, rdata ||| io.wdata ])

            let update_nonconst (prev: Expr) (nonconst: uint64) =
                (wdata_update &&& word nonconst) ||| (prev &&& word (~~~nonconst &&& 0xffffffffUL))

            let enter_debug_mode = wireBit "enter_debug_mode"
            let exit_debug_mode = wireBit "exit_debug_mode"

            let debug_mode = state DEBUG_SUPPORT "debug_mode_r" 1 0UL
            debug_mode ==> io.debug_mode

            if DEBUG_SUPPORT then
                (debug_mode &&& bnot exit_debug_mode) ||| enter_debug_mode ==> debug_mode

            // Core execution state, 1 -> M-mode, 0 -> U-mode (if implemented)
            let m_mode = state (CSR_M_TRAP && U_MODE) "m_mode" 1 1UL
            let wen_m_mode = named "wen_m_mode" (io.wen &&& (m_mode ||| debug_mode))
            let ren_m_mode = named "ren_m_mode" (io.ren &&& (m_mode ||| debug_mode))
            let writes (csr: uint64) = wen_m_mode &&& eq addr csr

            // ----------------------------------------------------------------
            // Standard trap-handling CSRs

            let trap_enter_vld = wireBit "trap_enter_vld_w"
            trap_enter_vld ==> io.trap_enter_vld

            let debug_suppresses_trap_update =
                named "debug_suppresses_trap_update" (if DEBUG_SUPPORT then debug_mode ||| enter_debug_mode else zero)

            let trapreg_update =
                named "trapreg_update" (trap_enter_vld &&& io.trap_enter_rdy &&& bnot debug_suppresses_trap_update)

            let trapreg_update_enter =
                named
                    "trapreg_update_enter"
                    (trapreg_update &&& bnot (eq except EXCEPT_MRET) &&& bnot (eq except EXCEPT_REFETCH))

            let trapreg_update_exit = named "trapreg_update_exit" (trapreg_update &&& eq except EXCEPT_MRET)

            // Local monitor flag cleared on trap exit (but not on debug-mode
            // exit, to permit stepping through LR/SC sequences):
            trapreg_update_exit ==> io.clear_excl_on_trap_exit

            let mstatus_mpie = state CSR_M_TRAP "mstatus_mpie" 1 0UL
            let mstatus_mie = state CSR_M_TRAP "mstatus_mie" 1 0UL
            let mstatus_mpp = state (CSR_M_TRAP && U_MODE) "mstatus_mpp" 1 1UL // only MSB is implemented
            let mstatus_mprv = state CSR_M_TRAP "mstatus_mprv" 1 0UL
            let mstatus_tw = state CSR_M_TRAP "mstatus_tw" 1 0UL

            // Spec text from priv-1.12:
            // "An MRET or SRET instruction is used to return from a trap in
            //  M-mode or S-mode respectively. When executing an xRET
            //  instruction, supposing xPP holds the value y, xIE is set to
            //  xPIE; the privilege mode is changed to y; xPIE is set to 1; and
            //  xPP is set to the least-privileged supported mode (U if U-mode
            //  is implemented, else M). If xPP=M, xRET also sets MPRV=0."
            if CSR_M_TRAP then
                ifElse
                    [ yield
                          trapreg_update_exit,
                          (fun () ->
                              1UL ==> mstatus_mpie
                              mstatus_mpie ==> mstatus_mie

                              if U_MODE then
                                  mstatus_mpp ==> m_mode
                                  0UL ==> mstatus_mpp
                                  If (bnot mstatus_mpp) (fun () -> 0UL ==> mstatus_mprv))
                      yield
                          trapreg_update_enter,
                          (fun () ->
                              mstatus_mie ==> mstatus_mpie
                              0UL ==> mstatus_mie

                              if U_MODE then
                                  1UL ==> m_mode
                                  m_mode ==> mstatus_mpp)
                      yield
                          writes MSTATUS,
                          (fun () ->
                              bit 7 wdata_update ==> mstatus_mpie
                              bit 3 wdata_update ==> mstatus_mie
                              bit 17 wdata_update ==> mstatus_mprv

                              // Note only the MSB of MPP is implemented. It
                              // reads back as 11 or 00.
                              if U_MODE then
                                  bit 12 wdata_update ==> mstatus_mpp

                              (if U_MODE then bit 21 wdata_update else zero) ==> mstatus_tw)
                      if U_MODE && DEBUG_SUPPORT then
                          // Debugger can change/observe core state directly
                          // through dcsr.prv (this doesn't affect debugger
                          // operation, as all operations have an effective
                          // level of M-mode whilst the core is halted for
                          // debug.)
                          yield io.wen_raw &&& debug_mode &&& eq addr DCSR, (fun () -> bit 1 wdata_update ==> m_mode) ]

            // Trap all U-mode WFIs if timeout bit is set. Note that the debug
            // spec says "The `wfi` instruction acts as a `nop`" during
            // program buffer execution, and nops do not trap, so in debug
            // mode we allow WFIs but immediately wake them.
            mstatus_tw &&& bnot (debug_mode ||| m_mode) ==> io.trap_wfi

            let mscratch = state CSR_M_TRAP "mscratch" XLEN 0UL

            if CSR_M_TRAP then
                If (writes MSCRATCH) (fun () -> wdata_update ==> mscratch)

            // Trap vector base
            let mtvec_reg = state CSR_M_TRAP "mtvec_reg" XLEN config.MTVEC_INIT
            let mtvec = named "mtvec" (mtvec_reg &&& word 0xfffffffcUL)
            let irq_vector_enable = named "irq_vector_enable" (bit 0 mtvec_reg)

            if CSR_M_TRAP then
                If (writes MTVEC) (fun () -> update_nonconst mtvec_reg config.MTVEC_WMASK ==> mtvec_reg)

            // Exception program counter
            let mepc = state CSR_M_TRAP "mepc" XLEN 0UL
            // mepc only holds values aligned to instruction alignment
            let MEPC_MASK = if config.EXTENSION_C then 0xfffffffeUL else 0xfffffffcUL

            if CSR_M_TRAP then
                ifElse
                    [ trapreg_update_enter, (fun () -> io.mepc_in &&& word MEPC_MASK ==> mepc)
                      writes MEPC, (fun () -> wdata_update &&& word MEPC_MASK ==> mepc) ]

            // Interrupt enable (reserved bits are tied to 0)
            let mie = state CSR_M_TRAP "mie" XLEN 0UL
            let MIE_WMASK = 0x00000888UL // meie, mtie, msie
            let meicontext_clearts = wireBit "meicontext_clearts"

            if CSR_M_TRAP then
                ifElse
                    [ writes MIE, (fun () -> update_nonconst mie MIE_WMASK ==> mie)
                      // meicontext.clearts/mtiesave/msiesave can be used to
                      // clear and save standard timer and soft IRQ enables,
                      // simultaneously with saving external interrupt
                      // context.
                      writes MEICONTEXT,
                      (fun () ->
                          catAll
                              [ slice 31 8 mie
                                (bit 7 mie ||| bit 3 wdata_update) &&& bnot meicontext_clearts
                                slice 6 4 mie
                                (bit 3 mie ||| bit 2 wdata_update) &&& bnot meicontext_clearts
                                slice 2 0 mie ]
                          ==> mie) ]

            // Interrupt pending register (assigned later). In our
            // implementation this register is entirely read-only.
            let mip = wire "mip" XLEN

            // Trap cause registers. The non-constant bits can be written by
            // software, and update automatically on trap entry. The `code`
            // field need only be large enough to support causes that will be
            // set by hardware, in our case 4 bits. (Note this is different to
            // scause which always has a hard minimum of 5 bits.)
            let mcause_irq = state CSR_M_TRAP "mcause_irq" 1 0UL
            let mcause_code = state CSR_M_TRAP "mcause_code" 4 0UL
            let mcause_irq_next = wireBit "mcause_irq_next"
            let mcause_code_next = wire "mcause_code_next" 4

            if CSR_M_TRAP then
                ifElse
                    [ trapreg_update_enter,
                      (fun () ->
                          mcause_irq_next ==> mcause_irq
                          mcause_code_next ==> mcause_code)
                      writes MCAUSE,
                      (fun () ->
                          bit 31 wdata_update ==> mcause_irq
                          slice 3 0 wdata_update ==> mcause_code) ]

            // ----------------------------------------------------------------
            // Standard identification CSRs

            // mimpid records the Hazard3 release version. This is updated
            // manually with each release.

            // Set to 1 if this RTL has not been released to the stable branch:
            let MIMPID_PRERELEASE = 0UL
            // Major version, e.g the 1 in v1.2.3:
            let MIMPID_MAJOR = 1UL
            // Minor version, e.g. the 2 in v1.2.3:
            let MIMPID_MINOR = 1UL
            // Patch version, e.g. the 3 in v1.2.3:
            let MIMPID_PATCH = 1UL

            // Note the eco_version field is connected externally -- on ASIC
            // this may be connected to tie cells so it can be incremented
            // following a metal ECO.
            let mimpid_rdata =
                fields
                    [ lit MIMPID_PRERELEASE 1
                      lit 0UL 3
                      lit MIMPID_MAJOR 4
                      lit MIMPID_MINOR 8
                      lit MIMPID_PATCH 8
                      io.eco_version
                      lit 0UL 4 ]

            let flagAt (position: int) (present: bool) = if present then 1UL <<< position else 0UL
            // B is a shorthand for ZbaZbbZbs:
            let EXTENSION_B = config.EXTENSION_ZBA && config.EXTENSION_ZBB && config.EXTENSION_ZBS

            let MISA_VAL =
                (1UL <<< 30) // MXL: 32-bit
                ||| flagAt 23 true // X is always set due to (at least) Xh3misa
                ||| flagAt 20 U_MODE
                ||| flagAt 12 config.EXTENSION_M
                ||| flagAt 8 (not config.EXTENSION_E) // RVI base ISA
                ||| flagAt 4 config.EXTENSION_E // RVE base ISA
                ||| flagAt 2 config.EXTENSION_C
                ||| flagAt 1 EXTENSION_B
                ||| flagAt 0 config.EXTENSION_A

            // ----------------------------------------------------------------
            // Custom external IRQ controller

            let external_irq_pending = wireBit "external_irq_pending"

            let irq_ctrl_rdata =
                if config.EXTENSION_XH3IRQ then
                    let irq_ctrl = (IrqCtrl.hazard3_irq_ctrl config).NewNamed "irq_ctrl"
                    addr ==> irq_ctrl.addr
                    io.wtype ==> irq_ctrl.wtype
                    wen_m_mode ==> irq_ctrl.wen_m_mode
                    ren_m_mode ==> irq_ctrl.ren_m_mode
                    io.wdata ==> irq_ctrl.wdata_raw
                    wdata_update ==> irq_ctrl.wdata
                    trapreg_update_enter ==> irq_ctrl.trapreg_update_enter
                    trapreg_update_exit ==> irq_ctrl.trapreg_update_exit
                    mcause_irq_next &&& eq mcause_code_next 0xbUL ==> irq_ctrl.trap_entry_is_eirq
                    irq_ctrl.meicontext_clearts ==> meicontext_clearts
                    bit 7 mie ==> irq_ctrl.mie_mtie
                    bit 3 mie ==> irq_ctrl.mie_msie
                    io.irq ==> irq_ctrl.irq
                    irq_ctrl.external_irq_pending ==> external_irq_pending
                    irq_ctrl.rdata
                else
                    let external_irq_pending_r = regBit "external_irq_pending_r"
                    anyBitSet io.irq ==> external_irq_pending_r
                    0UL ==> meicontext_clearts
                    external_irq_pending_r ==> external_irq_pending
                    named "irq_ctrl_rdata" (word 0UL)

            // ----------------------------------------------------------------
            // Custom sleep/power control CSRs

            let power = config.EXTENSION_XH3POWER
            let msleep_sleeponblock = state power "msleep_sleeponblock" 1 0UL
            let msleep_powerdown = state power "msleep_powerdown" 1 0UL
            let msleep_deepsleep = state power "msleep_deepsleep" 1 0UL

            if power then
                If (writes MSLEEP) (fun () ->
                    bit 2 wdata_update ==> msleep_sleeponblock
                    bit 1 wdata_update ==> msleep_powerdown
                    bit 0 wdata_update ==> msleep_deepsleep)

            msleep_sleeponblock ==> io.pwr_allow_sleep_on_block
            msleep_powerdown ==> io.pwr_allow_power_down
            msleep_deepsleep ==> io.pwr_allow_clkgate

            // ----------------------------------------------------------------
            // Custom identification CSRs

            // Derive implied extensions:
            // RV32I and RV32E are complementary:
            let EXTENSION_I = not config.EXTENSION_E
            // We have data-independent timing for all Zkt instructions except
            // for mulh, mulhsu executed on the sequential multiply/divide
            // circuit:
            let EXTENSION_ZKT = not (config.EXTENSION_M && not (config.MUL_FAST && config.MULH_FAST))

            // The standard extensions, a bit each in 128, as upstream numbers
            // them. Zbkc is a subset of Zbc, Zca of C and Zmmul of M.
            let standardExtensions =
                [ 0, config.EXTENSION_A
                  1, EXTENSION_B
                  2, config.EXTENSION_C
                  4, config.EXTENSION_E
                  8, EXTENSION_I
                  12, config.EXTENSION_M
                  27, config.EXTENSION_ZBA
                  28, config.EXTENSION_ZBB
                  29, config.EXTENSION_ZBC
                  30, config.EXTENSION_ZBKB
                  31, config.EXTENSION_ZBC
                  32, config.EXTENSION_ZBKX
                  33, config.EXTENSION_ZBS
                  46, EXTENSION_ZKT
                  66, config.EXTENSION_C
                  67, config.EXTENSION_ZCB
                  72, config.EXTENSION_ZILSD
                  73, config.EXTENSION_ZCLSD
                  74, config.EXTENSION_ZCMP
                  75, config.EXTENSION_ZIFENCEI
                  76, config.EXTENSION_M ]

            let h3misa_standard_extensions =
                [ for index in 0..3 ->
                      standardExtensions
                      |> List.sumBy (fun (position, present) -> if present && position / 32 = index then 1UL <<< (position % 32) else 0UL) ]

            let h3misa_standard_len = 77UL
            let h3misa_custom_len = 5UL
            let custom (present: bool) = if present then 0x01000000UL else 0UL

            let h3misa_custom_extensions =
                [ custom CSR_M_MANDATORY // Xh3misa
                  custom config.EXTENSION_XH3IRQ // Xh3irq
                  custom config.EXTENSION_XH3PMPM // Xh3pmpm
                  custom config.EXTENSION_XH3POWER // Xh3power
                  custom config.EXTENSION_XH3BEXTM // Xh3bextm
                  0UL // Reserved
                  0UL // Reserved
                  0UL ] // Reserved

            let words (values: uint64 list) = values |> List.map word

            let h3misa_rdata =
                selectFirst
                    (selectIndexed (slice 2 0 io.wdata) (words h3misa_custom_extensions))
                    [ bnot (bit 10 io.wdata), selectIndexed (slice 1 0 io.wdata) (words h3misa_standard_extensions)
                      bnot (bit 8 io.wdata), selectIndexed (bit 0 io.wdata) (words [ h3misa_standard_len; h3misa_custom_len ]) ]

            // ----------------------------------------------------------------
            // Counters

            // Counters inhibited by default to save energy
            let mcountinhibit_cy = state CSR_COUNTER "mcountinhibit_cy" 1 1UL
            let mcountinhibit_ir = state CSR_COUNTER "mcountinhibit_ir" 1 1UL
            let mcycleh = state CSR_COUNTER "mcycleh" XLEN 0UL
            let mcycle = state CSR_COUNTER "mcycle" XLEN 0UL
            let minstreth = state CSR_COUNTER "minstreth" XLEN 0UL
            let minstret = state CSR_COUNTER "minstret" XLEN 0UL

            if CSR_COUNTER then
                // Writing to either half suppresses increment of the entire
                // 64-bit register. It doesn't just replace the value of one
                // 32-bit half. See:
                //   https://github.com/riscv/riscv-isa-manual/issues/1255
                let mcycle_stopped =
                    named "mcycle_stopped" (mcountinhibit_cy ||| debug_mode ||| (wen_m_mode &&& (eq addr MCYCLEH ||| eq addr MCYCLE)))

                let minstret_stopped =
                    named
                        "minstret_stopped"
                        (mcountinhibit_ir ||| debug_mode ||| (wen_m_mode &&& (eq addr MINSTRETH ||| eq addr MINSTRET)))

                let mcycle_next = named "mcycle_next" (cat mcycleh mcycle + 1UL)
                let minstret_next = named "minstret_next" (cat minstreth minstret + 1UL)

                If (bnot mcycle_stopped) (fun () ->
                    slice 63 32 mcycle_next ==> mcycleh
                    slice 31 0 mcycle_next ==> mcycle)

                If (io.instr_ret &&& bnot minstret_stopped) (fun () ->
                    slice 63 32 minstret_next ==> minstreth
                    slice 31 0 minstret_next ==> minstret)

                If wen_m_mode (fun () ->
                    ifElse
                        [ eq addr MCYCLEH, (fun () -> wdata_update ==> mcycleh)
                          eq addr MCYCLE, (fun () -> wdata_update ==> mcycle)
                          eq addr MINSTRETH, (fun () -> wdata_update ==> minstreth)
                          eq addr MINSTRET, (fun () -> wdata_update ==> minstret)
                          eq addr MCOUNTINHIBIT,
                          (fun () ->
                              bit 2 wdata_update ==> mcountinhibit_ir
                              bit 0 wdata_update ==> mcountinhibit_cy) ])

            // Note we still implement tm, even though the time/timeh CSRs are
            // unimplemented. The tm bit provides a standard way to configure
            // whether M-mode software permits the trapped access to reach
            // the timer registers. (This is in fact required by the RVM-CSI
            // platform spec.)
            let counterEnables = CSR_COUNTER && U_MODE
            let mcounteren_cy = state counterEnables "mcounteren_cy" 1 0UL
            let mcounteren_tm = state counterEnables "mcounteren_tm" 1 0UL
            let mcounteren_ir = state counterEnables "mcounteren_ir" 1 0UL

            if counterEnables then
                If (writes MCOUNTEREN) (fun () ->
                    bit 0 wdata_update ==> mcounteren_cy
                    bit 1 wdata_update ==> mcounteren_tm
                    bit 2 wdata_update ==> mcounteren_ir)

            // ----------------------------------------------------------------
            // Debug-mode CSRs

            // The following DCSR bits are read/writable as normal:
            // - ebreakm (bit 15)
            // - ebreaku (bit 12) if U-mode is supported
            // - step (bit 2)
            // The following are read-only volatile:
            // - cause (bits 8:6)
            // All others are hardwired constants.

            let dcsr_ebreakm = state DEBUG_SUPPORT "dcsr_ebreakm" 1 0UL
            let dcsr_ebreaku = state (DEBUG_SUPPORT && U_MODE) "dcsr_ebreaku" 1 0UL
            let dcsr_step = state DEBUG_SUPPORT "dcsr_step" 1 0UL
            let dcsr_cause = state DEBUG_SUPPORT "dcsr_cause" 3 0UL
            let dcause_next = wire "dcause_next" 3

            if DEBUG_SUPPORT then
                // Note we can use the ungated write enable in debug mode since
                // a CSR write to a valid D-mode CSR address is guaranteed not
                // to generate an exception (of any kind, including PMP) in
                // D-mode.
                If (debug_mode &&& io.wen_raw &&& eq addr DCSR) (fun () ->
                    bit 15 wdata_update ==> dcsr_ebreakm

                    if U_MODE then
                        bit 12 wdata_update ==> dcsr_ebreaku

                    bit 2 wdata_update ==> dcsr_step)

                If enter_debug_mode (fun () -> dcause_next ==> dcsr_cause)

            // DPC is mapped to the real PC in the decode module. We set it to
            // the exception return address when entering Debug Mode, and
            // whilst in Debug Mode we can write to it as though it were a
            // CSR. Note only IALIGN'd values can be written to dpc.
            mux debug_mode wdata_update io.mepc_in &&& word MEPC_MASK ==> io.debug_dpc_wdata
            mux debug_mode (io.wen_raw &&& eq addr DPC) enter_debug_mode ==> io.debug_dpc_wen

            // Debug Module's data0 register is mapped into the core's CSR space:
            io.wdata ==> io.dbg_data0_wdata
            debug_mode &&& io.wen_raw &&& eq addr DMDATA0 ==> io.dbg_data0_wen

            let tcontrol_mte = state DEBUG_SUPPORT "tcontrol_mte" 1 0UL
            let tcontrol_mpte = state DEBUG_SUPPORT "tcontrol_mpte" 1 0UL

            if DEBUG_SUPPORT then
                ifElse
                    [ writes TCONTROL,
                      (fun () ->
                          bit 7 wdata_update ==> tcontrol_mpte
                          bit 3 wdata_update ==> tcontrol_mte)
                      trapreg_update_enter,
                      (fun () ->
                          0UL ==> tcontrol_mte
                          tcontrol_mte ==> tcontrol_mpte)
                      // Unlike mstatus.mie/mpie, tcontrol.mpte is unchanged by trap exit.
                      trapreg_update_exit, (fun () -> tcontrol_mpte ==> tcontrol_mte) ]

            // ----------------------------------------------------------------
            // Read port + detect addressing of unmapped CSRs
            // ----------------------------------------------------------------

            let decode_match = wireBit "decode_match"

            // Address match conditions -- certain CSRs are inaccessible if
            // their conditions are not met:
            let match_drw = named "match_drw" (if DEBUG_SUPPORT then debug_mode else zero)
            let match_mrw = named "match_mrw" (m_mode ||| debug_mode)
            let match_mro = named "match_mro" ((m_mode ||| debug_mode) &&& bnot io.wen_soon)
            let match_uro = named "match_uro" (if U_MODE then bnot io.wen_soon else zero)

            // Upstream's case over the address, as the table the decoder's is
            // (Clocked.fs): a CSR the configuration has is an arm, and one it
            // has not is no arm at all.
            let exactly (address: uint64) =
                { patternWidth = 12
                  patternMask = 0xfffUL
                  patternBits = address }

            let csr (present: bool) (label: string) (address: uint64) (matched: Expr) (drives: Drive list) =
                label, exactly address, (if present then Some((decode_match <-- matched) :: drives) else None)

            let reads (value: Expr) = [ rdata <-- value ]
            let pmp_wen = named "pmp_wen" (match_mrw &&& io.wen)
            let trig_wen = named "trig_wen" (match_mrw &&& io.wen)
            let trap = CSR_M_TRAP
            let irqArrays = CSR_M_TRAP && config.EXTENSION_XH3IRQ

            casezTable
                addr
                [ 11, 8; 7, 4; 3, 0 ]
                [ decode_match <-- 0UL; rdata <-- 0UL; io.pmp_cfg_wen <-- 0UL; io.trig_cfg_wen <-- 0UL ]
                [ // ------------------------------------------------------------
                  // Mandatory CSRs

                  // WARL, so it is legal to be tied constant
                  yield csr CSR_M_MANDATORY "misa" MISA match_mrw (reads (word MISA_VAL))
                  yield csr CSR_M_MANDATORY "mvendorid" MVENDORID match_mro (reads (word config.MVENDORID_VAL))
                  // Hazard3's open source architecture ID
                  yield csr CSR_M_MANDATORY "marchid" MARCHID match_mro (reads (word 27UL))
                  yield csr CSR_M_MANDATORY "mimpid" MIMPID match_mro (reads mimpid_rdata)
                  yield csr CSR_M_MANDATORY "mhartid" MHARTID match_mro (reads io.mhartid_val)
                  yield csr CSR_M_MANDATORY "mconfigptr" MCONFIGPTR match_mro (reads (word config.MCONFIGPTR_VAL))
                  yield
                      csr
                          (CSR_M_MANDATORY || CSR_M_TRAP)
                          "mstatus"
                          MSTATUS
                          match_mrw
                          (reads (
                              fields
                                  [ zero // Never any dirty state besides GPRs
                                    lit 0UL 8 // (WPRI)
                                    zero // TSR (Trap SRET), tied 0 if no S mode.
                                    mstatus_tw // TW (Timeout Wait)
                                    zero // TVM (trap virtual memory), tied 0 if no S mode.
                                    zero // MXR (Make eXecutable Readable), tied 0 if no S mode.
                                    zero // SUM, tied 0 if no S mode
                                    mstatus_mprv // MPRV (modify privilege)
                                    lit 0UL 4 // XS, FS always "off" (no extension state to clear!)
                                    fill 2 mstatus_mpp // MPP (M-mode previous privilege), only M and U supported
                                    lit 0UL 2 // (WPRI)
                                    zero // SPP, tied 0 if S mode not supported
                                    mstatus_mpie // Previous interrupt enable
                                    lit 0UL 3 // No S, U
                                    mstatus_mie // Interrupt enable
                                    lit 0UL 3 ] // No S, U
                          ))
                  // MSTATUSH is all zeroes (fields are MBE and SBE, which are
                  // zero because we are pure little-endian.) Prior to
                  // priv-1.12 MSTATUSH could be left unimplemented in this
                  // case, but now it must be decoded even if hardwired to 0.
                  yield csr (CSR_M_MANDATORY || CSR_M_TRAP) "mstatush" MSTATUSH match_mrw []
                  // MEDELEG, MIDELEG should not exist for no-S-mode
                  // implementations. Will raise illegal instruction exception
                  // if accessed.

                  // MENVCFG is seemingly mandatory as of M-mode v1.12, if
                  // U-mode is implemented. All of its fields are tied to 0 in
                  // our implementation.
                  yield csr U_MODE "menvcfgh" MENVCFGH match_mrw []
                  yield csr U_MODE "menvcfg" MENVCFG match_mrw []

                  // ------------------------------------------------------------
                  // Trap-handling CSRs

                  // This is a 32 bit synthesised register with
                  // set/clear/write/read, don't turn it on unless we really
                  // have to
                  yield csr (trap && CSR_M_MANDATORY) "mscratch" MSCRATCH match_mrw (reads mscratch)
                  yield csr trap "mepc" MEPC match_mrw (reads mepc)
                  // Sign bit is 1 for IRQ, 0 for exception; the code is enough
                  // for 16 external IRQs, which is all we have room for in
                  // mip/mie
                  yield csr trap "mcause" MCAUSE match_mrw (reads (fields [ mcause_irq; lit 0UL 27; mcause_code ]))
                  // Hardwired to 0
                  yield csr trap "mtval" MTVAL match_mrw []
                  yield csr trap "mie" MIE match_mrw (reads mie)
                  // Writes are permitted, but ignored.
                  yield csr trap "mip" MIP match_mrw (reads mip)
                  // BASE, the reserved mode bit WARL'd to 0, and MODE:
                  // vectored (2'h1) or direct (2'h0)
                  yield csr trap "mtvec" MTVEC match_mrw (reads (fields [ slice (XLEN - 1) 2 mtvec; zero; irq_vector_enable ]))

                  // ------------------------------------------------------------
                  // Counter CSRs

                  // Get the tied WARLs out the way first
                  for address in MHPMCOUNTER3..MHPMCOUNTER31 do
                      yield csr CSR_COUNTER $"mhpmcounter%d{address - MHPMCOUNTER3 + 3UL}" address match_mrw []

                  for address in MHPMCOUNTER3H..MHPMCOUNTER31H do
                      yield csr CSR_COUNTER $"mhpmcounter%d{address - MHPMCOUNTER3H + 3UL}h" address match_mrw []

                  for address in MHPMEVENT3..MHPMEVENT31 do
                      yield csr CSR_COUNTER $"mhpmevent%d{address - MHPMEVENT3 + 3UL}" address match_mrw []

                  yield
                      csr
                          CSR_COUNTER
                          "mcountinhibit"
                          MCOUNTINHIBIT
                          match_mrw
                          (reads (fields [ lit 0UL 29; mcountinhibit_ir; zero; mcountinhibit_cy ]))
                  yield csr CSR_COUNTER "mcycle" MCYCLE match_mrw (reads mcycle)
                  yield csr CSR_COUNTER "minstret" MINSTRET match_mrw (reads minstret)
                  yield csr CSR_COUNTER "mcycleh" MCYCLEH match_mrw (reads mcycleh)
                  yield csr CSR_COUNTER "minstreth" MINSTRETH match_mrw (reads minstreth)
                  yield
                      csr
                          (CSR_COUNTER && U_MODE)
                          "mcounteren"
                          MCOUNTEREN
                          match_mrw
                          (reads (fields [ lit 0UL 29; mcounteren_ir; mcounteren_tm; mcounteren_cy ]))

                  // ------------------------------------------------------------
                  // PMP CSRs (bridge to PMP config interface)

                  // If PMP is present, all 16 registers are present, but some
                  // may be WARL'd to 0 depending on how many regions are
                  // actually implemented.
                  for address in PMPCFG0..PMPCFG3 do
                      yield
                          csr
                              (PMP_REGIONS > 0)
                              $"pmpcfg%d{address - PMPCFG0}"
                              address
                              match_mrw
                              [ io.pmp_cfg_wen <-- pmp_wen; rdata <-- io.pmp_cfg_rdata ]

                  for address in PMPADDR0..PMPADDR15 do
                      yield
                          csr
                              (PMP_REGIONS > 0)
                              $"pmpaddr%d{address - PMPADDR0}"
                              address
                              match_mrw
                              [ io.pmp_cfg_wen <-- pmp_wen; rdata <-- io.pmp_cfg_rdata ]

                  // MSECCFG is strictly optional, and we don't implement any of
                  // its features (ePMP etc) so we don't decode it.

                  // ------------------------------------------------------------
                  // U-mode CSRs

                  // The read-only counters are always visible to M mode, and
                  // are visible to U mode if the corresponding mcounteren bit
                  // is set.
                  yield csr CSR_COUNTER "cycle" CYCLE (mux mcounteren_cy match_uro match_mro) (reads mcycle)
                  yield csr CSR_COUNTER "cycleh" CYCLEH (mux mcounteren_cy match_uro match_mro) (reads mcycleh)
                  yield csr CSR_COUNTER "instret" INSTRET (mux mcounteren_ir match_uro match_mro) (reads minstret)
                  yield csr CSR_COUNTER "instreth" INSTRETH (mux mcounteren_ir match_uro match_mro) (reads minstreth)

                  // ------------------------------------------------------------
                  // Trigger Module CSRs

                  // When debug support is enabled, we always have basic trigger
                  // support (instruction count, interrupt and exception).
                  // Breakpoints are optional.
                  let trigger = [ io.trig_cfg_wen <-- trig_wen; rdata <-- io.trig_cfg_rdata ]
                  yield csr DEBUG_SUPPORT "tselect" TSELECT match_mrw trigger
                  yield csr DEBUG_SUPPORT "tdata1" TDATA1 match_mrw trigger
                  yield csr DEBUG_SUPPORT "tdata2" TDATA2 match_mrw trigger
                  // Unimplemented but must be accessible, so hardwired to 0.
                  yield csr DEBUG_SUPPORT "tdata3" TDATA3 match_mrw []
                  // Note tinfo is a read-write CSR (writes don't trap) even
                  // though it is entirely read-only.
                  yield csr DEBUG_SUPPORT "tinfo" TINFO match_mrw trigger
                  yield
                      csr
                          DEBUG_SUPPORT
                          "tcontrol"
                          TCONTROL
                          match_mrw
                          (reads (fields [ lit 0UL 24; tcontrol_mpte; lit 0UL 3; tcontrol_mte; lit 0UL 3 ]))

                  // ------------------------------------------------------------
                  // Debug CSRs

                  yield
                      csr
                          DEBUG_SUPPORT
                          "dcsr"
                          DCSR
                          match_drw
                          (reads (
                              fields
                                  [ lit 4UL 4 // xdebugver = 4, for 0.13.2 debug spec
                                    lit 0UL 12 // reserved
                                    dcsr_ebreakm
                                    lit 0UL 2 // No mode 2/1
                                    dcsr_ebreaku
                                    zero // stepie = 0, no interrupts in single-step mode
                                    one // stopcount = 1, no counter increment in debug mode
                                    one // stoptime = 0, no core-local timer increment in debug mode
                                    dcsr_cause
                                    zero // reserved
                                    zero // mprven = 0, debugger always acts as M-mode
                                    zero // nmip = 0, we have no NMI
                                    dcsr_step
                                    fill 2 m_mode ] // priv = M or U, report the core state directly
                          ))
                  yield csr DEBUG_SUPPORT "dpc" DPC match_drw (reads io.debug_dpc_rdata)
                  yield csr DEBUG_SUPPORT "dmdata0" DMDATA0 match_drw (reads io.dbg_data0_rdata)

                  // ------------------------------------------------------------
                  // Custom CSRs

                  yield
                      csr
                          (PMP_REGIONS > 0 && config.EXTENSION_XH3PMPM)
                          "pmpcfgm0"
                          PMPCFGM0
                          match_mrw
                          [ io.pmp_cfg_wen <-- pmp_wen; rdata <-- io.pmp_cfg_rdata ]
                  yield csr irqArrays "meiea" MEIEA match_mrw (reads irq_ctrl_rdata)
                  yield csr irqArrays "meipa" MEIPA match_mrw (reads irq_ctrl_rdata)
                  yield csr irqArrays "meifa" MEIFA match_mrw (reads irq_ctrl_rdata)
                  yield csr irqArrays "meipra" MEIPRA match_mrw (reads irq_ctrl_rdata)
                  yield csr irqArrays "meinext" MEINEXT match_mrw (reads irq_ctrl_rdata)
                  yield csr irqArrays "meicontext" MEICONTEXT match_mrw (reads irq_ctrl_rdata)
                  yield
                      csr
                          power
                          "msleep"
                          MSLEEP
                          match_mrw
                          (reads (fields [ lit 0UL 29; msleep_sleeponblock; msleep_powerdown; msleep_deepsleep ]))
                  yield csr CSR_M_MANDATORY "h3misa" H3MISA match_mrw (reads h3misa_rdata) ]
                []

            (io.wen_soon ||| io.ren_soon) &&& bnot decode_match ==> io.illegal

            // Trigger refetch of sequentially-next instructions on certain CSR updates:
            let between (first: uint64) (last: uint64) = bnot (lt addr first) &&& bnot (lt (lit last 12) addr)

            io.wen_raw
            &&& bnot debug_mode
            &&& ([ if PMP_REGIONS > 0 then
                       yield between PMPADDR0 PMPADDR15
                       yield between PMPCFG0 PMPCFG3
                   if DEBUG_SUPPORT then
                       yield eq addr TDATA1
                       yield eq addr TDATA2
                       yield eq addr TCONTROL ]
                 |> function
                     | [] -> zero
                     | terms -> List.reduce (|||) terms)
            ==> io.write_is_fetch_ordered

            // ----------------------------------------------------------------
            // Debug run/halt

            // req_resume_prev is to cut an in->out path from request to trap addr.
            let have_just_reset = state DEBUG_SUPPORT "have_just_reset" 1 (if DEBUG_SUPPORT then 1UL else 0UL)
            let step_halt_req = state DEBUG_SUPPORT "step_halt_req" 1 0UL
            let dbg_req_resume_prev = state DEBUG_SUPPORT "dbg_req_resume_prev" 1 0UL
            let dbg_req_halt_prev = state DEBUG_SUPPORT "dbg_req_halt_prev" 1 0UL
            let dbg_req_halt_on_reset_sticky = state DEBUG_SUPPORT "dbg_req_halt_on_reset_sticky" 1 0UL
            let pending_dbg_resume_prev = state DEBUG_SUPPORT "pending_dbg_resume_prev" 1 0UL

            let pending_dbg_resume =
                named "pending_dbg_resume" ((pending_dbg_resume_prev ||| dbg_req_resume_prev) &&& debug_mode)

            // Note exception entry is also considered a step -- in this case
            // we are supposed to take the trap and then break to debug mode
            // before executing the first trap instruction. *IRQ* entry does
            // not occur when step is 1 (because we hardwire dcsr.stepie to 0)
            let step_event = named "step_event" (io.instr_ret ||| (trap_enter_vld &&& io.trap_enter_rdy))

            if DEBUG_SUPPORT then
                // Just a delayed version of the request from outside of the
                // core. Delay is fine because the DM awaits ack before
                // deasserting.
                io.dbg_req_halt ==> dbg_req_halt_prev

                0UL ==> have_just_reset

                // One-cycle delay on assertion of reset halt req is harmless
                // because of a matching delay on the first instruction fetch
                // (reset_holdoff).
                ifElse
                    [ have_just_reset &&& io.dbg_req_halt_on_reset, (fun () -> 1UL ==> dbg_req_halt_on_reset_sticky)
                      enter_debug_mode, (fun () -> 0UL ==> dbg_req_halt_on_reset_sticky) ]

                io.dbg_req_resume ==> dbg_req_resume_prev

                ifElse
                    [ debug_mode, (fun () -> 0UL ==> step_halt_req)
                      dcsr_step &&& step_event, (fun () -> 1UL ==> step_halt_req) ]

                pending_dbg_resume ==> pending_dbg_resume_prev

            // We can enter the halted state in an IRQ-like manner (squeeze in
            // between the instructions in stage 2 and stage 3) or in an
            // exception-like manner (replace the instruction in stage 3).
            //
            // Halt request and step-break are IRQ-like. We need to be careful
            // when a halt request lines up with an instruction in M which
            // either has generated an exception (e.g. an ecall) or may yet
            // generate an exception (a load). In this case the correct thing
            // to do is to:
            //
            // - Squash whatever instruction may be in X, and inhibit X PC increment
            // - Wait until after the exception entry is taken (or the
            //   load/store completes successfully)
            // - Immediately trigger an IRQ-like debug entry.
            //
            // This ensures the debugger sees mcause/mepc set correctly, with
            // dpc pointing to the handler entry point, if the instruction
            // excepts.

            let exception_req_any = wireBit "exception_req_any"
            let is_ebreak = named "except_is_ebreak" (eq except EXCEPT_EBREAK)

            let halt_delayed_by_exception =
                named "halt_delayed_by_exception" (exception_req_any ||| io.loadstore_dphase_pending)

            let want_halt_except =
                named
                    "want_halt_except"
                    (if DEBUG_SUPPORT then
                         bnot debug_mode
                         &&& is_ebreak
                         &&& ((dcsr_ebreakm &&& m_mode) ||| (dcsr_ebreaku &&& bnot m_mode) ||| io.except_to_d_mode)
                     else
                         zero)

            // Note exception-like causes (trigger, ebreak) are higher priority
            // than IRQ-like.
            //
            // We must mask halt_req with delay_irq_entry (true on cycle 2 and
            // beyond of load/store address phase) because at that point we
            // can't suppress the bus access. Others are fine because they are
            // never mid-instruction in stage 2.
            let want_halt_irq_if_no_exception =
                named
                    "want_halt_irq_if_no_exception"
                    (if DEBUG_SUPPORT then
                         bnot debug_mode
                         &&& bnot want_halt_except
                         &&& ((dbg_req_halt_prev &&& bnot io.delay_irq_entry) ||| dbg_req_halt_on_reset_sticky ||| step_halt_req)
                     else
                         zero)

            // Exception (or potential exception due to load/store) in M delays
            // halt entry. The halt intention still blocks X, so we can't get
            // blocked forever by a string of load/stores. This is just here
            // to get sequencing between an exception (or potential exception)
            // in M, and debug mode entry.
            let want_halt_irq = named "want_halt_irq" (want_halt_irq_if_no_exception &&& bnot halt_delayed_by_exception)

            selectFirst
                (lit 4UL 3) // single-step (priority 0)
                [ is_ebreak &&& io.except_to_d_mode, lit 2UL 3 // trigger (priority 4)
                  is_ebreak, lit 1UL 3 // ebreak (priority 3)
                  dbg_req_halt_prev ||| io.dbg_req_halt_on_reset, lit 3UL 3 ] // halt or reset-halt (priority 1, 2)
            ==> dcause_next

            let trap_is_debug_entry =
                named
                    "trap_is_debug_entry"
                    (if DEBUG_SUPPORT then bnot debug_mode &&& (want_halt_irq ||| want_halt_except) else zero)

            trap_is_debug_entry &&& io.trap_enter_rdy ==> enter_debug_mode
            debug_mode &&& pending_dbg_resume &&& io.trap_enter_rdy ==> exit_debug_mode

            // Report back to DM instruction injector to tell it its
            // instruction sequence has finished (ebreak) or crashed out
            debug_mode &&& is_ebreak &&& io.trap_enter_rdy ==> io.dbg_instr_caught_ebreak

            // Note we exclude ebreak from here regardless of dcsr.ebreakm,
            // since we are already in debug mode at this point
            debug_mode &&& bnot (eq except EXCEPT_NONE) &&& bnot is_ebreak &&& io.trap_enter_rdy
            ==> io.dbg_instr_caught_exception

            // ----------------------------------------------------------------
            // Trap request generation

            // Always clocked, as it's used to generate a wakeup.
            let irq_software_r = regBit "irq_software_r"
            let irq_timer_r = regBit "irq_timer_r"
            io.irq_software ==> irq_software_r
            io.irq_timer ==> irq_timer_r

            fields
                [ lit 0UL 20 // Reserved
                  external_irq_pending // meip, Global pending bit for external IRQs
                  lit 0UL 3 // Reserved
                  irq_timer_r // mtip, interrupt from memory-mapped timer peripheral
                  lit 0UL 3 // Reserved
                  irq_software_r // msip, software interrupt from memory-mapped register
                  lit 0UL 3 ] // Reserved
            ==> mip

            let pending_and_enabled = named "mip_and_mie" (mip &&& mie)
            let any_irq = named "any_irq" (anyBitSet pending_and_enabled)
            let irq_active = named "irq_active" (any_irq &&& (mstatus_mie ||| bnot m_mode) &&& bnot dcsr_step)

            // WFI clear respects individual interrupt enables but ignores
            // mstatus.mie. Additionally, wfi is treated as a nop during
            // single-stepping and D-mode. Note that the IRQs and debug halt
            // request input registers are clocked by clk_always_on, so that a
            // wakeup can be generated when asleep. Note also that
            // want_halt_irq_if_no_exception can be masked while asleep, so
            // also feed in the raw halt request as a wakeup source.
            any_irq ||| dcsr_step ||| debug_mode ||| want_halt_irq_if_no_exception ||| dbg_req_halt_prev
            ==> io.pwr_wfi_wakeup_req

            // Priority order from priv spec: external > software > timer
            let standard_irq_num =
                named
                    "standard_irq_num"
                    (selectFirst
                        (lit 0UL 4)
                        [ bit 11 pending_and_enabled, lit 11UL 4
                          bit 3 pending_and_enabled, lit 3UL 4
                          bit 7 pending_and_enabled, lit 7UL 4 ])

            // ebreak may be treated as a halt-to-debugger or a regular M-mode
            // exception, depending on dcsr.ebreakm.
            bnot (eq except EXCEPT_NONE) &&& bnot (is_ebreak &&& mux m_mode dcsr_ebreakm dcsr_ebreaku)
            ==> exception_req_any

            let mcause_irq_num = named "mcause_irq_num" (mux irq_active standard_irq_num (lit 0UL 4))

            let vector_sel =
                named "vector_sel" (mux (bnot exception_req_any &&& irq_vector_enable) mcause_irq_num (lit 0UL 4))

            // Note in the refetch case we're relying on the aliasing of dpc
            // and pc (The intent is to fetch the sequentially-next
            // instruction again)
            selectFirst
                (mtvec ||| catAll [ lit 0UL 26; vector_sel; lit 0UL 2 ])
                [ eq except EXCEPT_MRET, mepc
                  eq except EXCEPT_REFETCH, io.debug_dpc_rdata
                  pending_dbg_resume, io.debug_dpc_rdata ]
            ==> io.trap_addr

            // Check for exception-like or IRQ-like trap entry; any debug mode
            // entry takes priority over any regular trap.
            let trap_is_irq =
                named
                    "trap_is_irq_w"
                    (if DEBUG_SUPPORT then
                         mux (want_halt_except ||| want_halt_irq) (bnot want_halt_except) (bnot exception_req_any)
                     else
                         bnot exception_req_any)

            trap_is_irq ==> io.trap_is_irq

            // When there is a loadstore dphase pending, we block off the IRQ
            // trap request, but still assert the trap_enter_soon flag. This
            // blocks issue of further load/stores which have not yet been
            // locked into aphase, so the IRQ can eventually go through. It's
            // not safe to enter an IRQ when a dphase is in progress, because
            // that dphase could subsequently except, and sample the IRQ
            // vector PC instead of the load/store instruction PC.
            let irq_wanted = named "irq_wanted" (bnot io.delay_irq_entry &&& bnot debug_mode &&& irq_active)

            ([ if CSR_M_TRAP then
                   yield exception_req_any ||| (irq_wanted &&& bnot io.loadstore_dphase_pending)
               if DEBUG_SUPPORT then
                   yield (bnot io.delay_irq_entry &&& want_halt_irq) ||| want_halt_except ||| pending_dbg_resume ]
             |> function
                 | [] -> zero
                 | terms -> List.reduce (|||) terms)
            ==> trap_enter_vld

            trap_enter_vld
            ||| (if DEBUG_SUPPORT then want_halt_irq_if_no_exception else zero)
            ||| (irq_wanted &&& io.loadstore_dphase_pending)
            ==> io.trap_enter_soon

            bnot exception_req_any ==> mcause_irq_next
            mux exception_req_any except mcause_irq_num ==> mcause_code_next

            // Report trap entry to trigger unit
            (if DEBUG_SUPPORT then trapreg_update_enter &&& bnot trap_is_irq else zero) ==> io.trig_event_exception
            (if DEBUG_SUPPORT then trapreg_update_enter &&& trap_is_irq else zero) ==> io.trig_event_interrupt
            (if DEBUG_SUPPORT then mcause_code_next else lit 0UL 4) ==> io.trig_event_trap_cause

            // ----------------------------------------------------------------
            // Privilege state outputs

            addr ==> io.pmp_cfg_addr
            wdata_update ==> io.pmp_cfg_wdata
            addr ==> io.trig_cfg_addr
            wdata_update ==> io.trig_cfg_wdata
            tcontrol_mte ==> io.trig_m_en

            // Effective privilege for execution. Used for:
            // - Privilege level of branch target fetches (frontend keeps
            //   fetch privilege constant during sequential fetch)
            // - Checking PC against PMP execute permission
            (if U_MODE then debug_mode ||| m_mode else one) ==> io.m_mode_execution

            // Effective privilege for trap entry. Used for:
            // - Privilege level of trap target fetches (frontend keeps fetch
            //   privilege constant during sequential fetch)
            (if U_MODE then mux (eq except EXCEPT_MRET) mstatus_mpp one else one) ==> io.m_mode_trap_entry

            // Effective privilege for load/stores. Used for:
            // - Privilege level of load/stores on the bus
            // - Checking load/stores against PMP read/write permission
            (if U_MODE then debug_mode ||| mux mstatus_mprv mstatus_mpp m_mode else one) ==> io.m_mode_loadstore)
