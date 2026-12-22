// Copyright (C) 2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_triggers.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.Triggers

open Warp11

type Io =
    { // Config interface passed through CSR block
      cfg_addr: Expr
      cfg_wen: Expr
      cfg_wdata: Expr
      cfg_rdata: Expr
      // Global trigger-to-M-mode enable from tcontrol
      trig_m_en: Expr
      // Fetch address query from stage F
      fetch_addr: Expr
      fetch_m_mode: Expr
      fetch_d_mode: Expr
      // Trap trigger events from stage X
      event_instr_ret: Expr
      // Trap trigger events from stage M
      event_interrupt: Expr
      event_exception: Expr
      event_trap_cause: Expr
      event_trap_enter: Expr
      // F-aligned break request (for each halfword of word-sized word-aligned fetch)
      break_any: Expr
      break_d_mode: Expr
      // X-aligned step break request (to M-mode only)
      break_m_step: Expr
      // Stage-X debug mode flag, for CSR protection (may or may not be the
      // same as the query debug mode flag)
      x_d_mode: Expr
      // Stage-X M-mode flag, for enables on interrupt/exception triggers
      x_m_mode: Expr }

let hazard3_triggers (config: Config) =
    let BREAKPOINT_TRIGGERS = config.BREAKPOINT_TRIGGERS
    let former name io body = if config.DEBUG_SUPPORT then defClocked name io body else defModule name io body

    former
        "hazard3_triggers"
        (fun p ->
            { cfg_addr = p.inPort "cfg_addr" 12
              cfg_wen = p.inPort "cfg_wen" 1
              cfg_wdata = p.inPort "cfg_wdata" W_DATA
              cfg_rdata = p.outPort "cfg_rdata" W_DATA
              trig_m_en = p.inPort "trig_m_en" 1
              fetch_addr = p.inPort "fetch_addr" W_ADDR
              fetch_m_mode = p.inPort "fetch_m_mode" 1
              fetch_d_mode = p.inPort "fetch_d_mode" 1
              event_instr_ret = p.inPort "event_instr_ret" 1
              event_interrupt = p.inPort "event_interrupt" 1
              event_exception = p.inPort "event_exception" 1
              event_trap_cause = p.inPort "event_trap_cause" 4
              event_trap_enter = p.inPort "event_trap_enter" 1
              break_any = p.outPort "break_any" 2
              break_d_mode = p.outPort "break_d_mode" 2
              break_m_step = p.outPort "break_m_step" 1
              x_d_mode = p.inPort "x_d_mode" 1
              x_m_mode = p.inPort "x_m_mode" 1 })
        (fun (io: Io) ->
            if not config.DEBUG_SUPPORT then
                // The instantiation of this block should already be stubbed
                // out in core.v if there are no triggers, but we still get
                // warnings for elaborating this module with zero triggers, so
                // add a generate block here too.
                0UL ==> io.cfg_rdata
                0UL ==> io.break_any
                0UL ==> io.break_d_mode
                // Upstream leaves this one undriven here.
                0UL ==> io.break_m_step
            else
                let bit (index: int) (value: Expr) = slice index index value
                let zero = lit 0UL 1
                let userOnly (value: Expr) = if config.U_MODE then value else zero
                let TINDEX_ICOUNT = BREAKPOINT_TRIGGERS + 0
                let TINDEX_INTERRUPT = BREAKPOINT_TRIGGERS + 1
                let TINDEX_EXCEPTION = BREAKPOINT_TRIGGERS + 2
                let N_TRIGGERS = BREAKPOINT_TRIGGERS + 3
                let breakpoints = [ 0 .. BREAKPOINT_TRIGGERS - 1 ]

                // ------------------------------------------------------------
                // Configuration state

                let W_TSELECT = ceilLog2 N_TRIGGERS
                let tselect = reg "tselect" W_TSELECT

                // Note tdata1 and mcontrol are the same CSR. tdata1 refers to
                // the universal fields (type/dmode) and mcontrol refers to
                // those fields specific to type=2 (address/data match), the
                // only trigger type we implement.

                // State for instruction address match triggers (breakpoints).
                // Upstream keeps one of each, tied to zero, where there are no
                // breakpoints; it does nothing and is not here.
                let bp_tdata1_dmode = [ for i in breakpoints -> regBit $"bp_tdata1_dmode_%d{i}" ]
                let mcontrol_action = [ for i in breakpoints -> regBit $"mcontrol_action_%d{i}" ]
                let mcontrol_m = [ for i in breakpoints -> regBit $"mcontrol_m_%d{i}" ]
                let mcontrol_u = [ for i in breakpoints -> regBit $"mcontrol_u_%d{i}" ]
                let mcontrol_execute = [ for i in breakpoints -> regBit $"mcontrol_execute_%d{i}" ]
                let bp_tdata2 = [ for i in breakpoints -> reg $"bp_tdata2_%d{i}" W_DATA ]

                // State for instruction count trigger
                // (hardwired: count=1 dmode=0 action=0; Debug mode single step
                // is already available via dcsr)
                let icount_m = regBit "icount_m"
                let icount_u = regBit "icount_u"

                // State for interrupt trigger
                // (hardwired: action=1; M-mode trap-on-trap is useless as you
                // lose the original trap state)
                let trigger_irq_m = regBit "trigger_irq_m"
                let trigger_irq_u = regBit "trigger_irq_u"
                let trigger_irq_dmode = regBit "trigger_irq_dmode"
                let trigger_irq_cause = reg "trigger_irq_cause" 16

                // meip, mtip and msip; the rest reserved or unimplemented
                let IMPLEMENTED_IRQ_CAUSES = 0x0888UL

                // State for exception trigger
                // (hardwired: action=1; M-mode trap-on-trap is useless as you
                // lose the original trap state)
                let trigger_exception_m = regBit "trigger_exception_m"
                let trigger_exception_u = regBit "trigger_exception_u"
                let trigger_exception_dmode = regBit "trigger_exception_dmode"
                let trigger_exception_cause = reg "trigger_exception_cause" 16

                let IMPLEMENTED_EXCEPTION_CAUSES =
                    0x0800UL // 11 -> ecall from M-mode
                    ||| (if config.U_MODE then 0x0100UL else 0UL) // 8  -> ecall from U-mode
                    ||| 0x00f0UL // 7 to 4 -> store/AMO fault, store/AMO align, load fault, load align
                    // 3  -> breakpoint; seems useless and risky so disallow
                    ||| 0x0006UL // 2 and 1 -> illegal opcode, fetch fault
                    ||| (if config.EXTENSION_C then 0UL else 1UL) // 0  -> fetch align (only when IALIGN is 32-bit)

                // ------------------------------------------------------------
                // Configuration write port

                let selected (index: int) = named $"tselect_is_%d{index}" (eq tselect (uint64 index))
                let selects_icount = selected TINDEX_ICOUNT
                let selects_interrupt = selected TINDEX_INTERRUPT
                let selects_exception = selected TINDEX_EXCEPTION
                let selects_breakpoint = [ for i in breakpoints -> selected i ]

                // A trigger the debugger has taken (dmode) is written only from debug mode.
                let writable (dmode: Expr) = bnot (dmode &&& bnot io.x_d_mode)
                let irq_writable = named "irq_writable" (selects_interrupt &&& writable trigger_irq_dmode)
                let exception_writable = named "exception_writable" (selects_exception &&& writable trigger_exception_dmode)

                let breakpoint_writable =
                    [ for i in breakpoints -> named $"breakpoint_writable_%d{i}" (selects_breakpoint[i] &&& writable bp_tdata1_dmode[i]) ]

                let break_on_step = regBit "break_on_step"

                ifElse
                    [ io.cfg_wen &&& eq io.cfg_addr TSELECT, (fun () -> slice (W_TSELECT - 1) 0 io.cfg_wdata ==> tselect)
                      io.cfg_wen &&& eq io.cfg_addr TDATA1,
                      (fun () ->
                          // This trigger does not implement a dmode bit, as
                          // Debug-mode break on single-step is already
                          // provided by dcsr.step
                          If selects_icount (fun () ->
                              bit 9 io.cfg_wdata ==> icount_m
                              userOnly (bit 6 io.cfg_wdata) ==> icount_u)

                          If irq_writable (fun () ->
                              bit 27 io.cfg_wdata ==> trigger_irq_dmode
                              bit 9 io.cfg_wdata ==> trigger_irq_m
                              userOnly (bit 6 io.cfg_wdata) ==> trigger_irq_u)

                          If exception_writable (fun () ->
                              bit 27 io.cfg_wdata ==> trigger_exception_dmode
                              bit 9 io.cfg_wdata ==> trigger_exception_m
                              userOnly (bit 6 io.cfg_wdata) ==> trigger_exception_u)

                          for i in breakpoints do
                              If breakpoint_writable[i] (fun () ->
                                  If io.x_d_mode (fun () -> bit 27 io.cfg_wdata ==> bp_tdata1_dmode[i])
                                  bit 12 io.cfg_wdata ==> mcontrol_action[i]
                                  bit 6 io.cfg_wdata ==> mcontrol_m[i]
                                  userOnly (bit 3 io.cfg_wdata) ==> mcontrol_u[i]
                                  bit 2 io.cfg_wdata ==> mcontrol_execute[i]))
                      io.cfg_wen &&& eq io.cfg_addr TDATA2,
                      (fun () ->
                          If irq_writable (fun () ->
                              slice 15 0 io.cfg_wdata &&& lit IMPLEMENTED_IRQ_CAUSES 16 ==> trigger_irq_cause)

                          If exception_writable (fun () ->
                              slice 15 0 io.cfg_wdata &&& lit IMPLEMENTED_EXCEPTION_CAUSES 16 ==> trigger_exception_cause)

                          for i in breakpoints do
                              If breakpoint_writable[i] (fun () ->
                                  io.cfg_wdata &&& lit (if config.EXTENSION_C then 0xfffffffeUL else 0xfffffffcUL) W_DATA
                                  ==> bp_tdata2[i])) ]

                // count field is hardwired, so the trigger is required to
                // disable itself by clearing its own enables
                If ((io.x_d_mode ||| io.event_trap_enter) &&& break_on_step) (fun () ->
                    0UL ==> icount_m
                    0UL ==> icount_u)

                // ------------------------------------------------------------
                // Configuration read port

                let word32 (value: uint64) = lit value W_DATA

                // Fields put side by side, most significant first, which must
                // come to a whole register.
                let fields (parts: Expr list) =
                    let joined = catAll parts

                    if width joined <> W_DATA then
                        failwith $"hazard3_triggers: fields that come to %d{width joined} bits, not %d{W_DATA}"

                    joined

                let N_TRIGGERS_PADDED = 1 <<< W_TSELECT

                // What each trigger's three registers read as. Unimplemented
                // triggers read zero, and type 0 (no trigger) in tinfo.
                let readouts =
                    [ for index in 0 .. N_TRIGGERS_PADDED - 1 ->
                          if index < BREAKPOINT_TRIGGERS then
                              // Breakpoints are the first n triggers
                              fields
                                  [ lit 2UL 4 // type = address/data match
                                    bp_tdata1_dmode[index]
                                    lit 0UL 6 // maskmax = 0, exact match only
                                    zero // hit = 0, not implemented
                                    zero // select = 0, address match only
                                    zero // timing = 0, trigger before execution
                                    lit 0UL 2 // sizelo = 0, unsized
                                    cat (lit 0UL 3) mcontrol_action[index] // action = 0/1, break to M-mode/D-mode
                                    zero // chain = 0, chaining is useless for exact matches
                                    lit 0UL 4 // match = 0, exact match only
                                    mcontrol_m[index]
                                    zero
                                    zero // s = 0, no S-mode
                                    mcontrol_u[index]
                                    mcontrol_execute[index]
                                    zero // store = 0, this is not a watchpoint
                                    zero ], // load = 0, this is not a watchpoint
                              bp_tdata2[index],
                              word32 (1UL <<< 2) // type = 2, address/data match
                          elif index = TINDEX_ICOUNT then
                              fields
                                  [ lit 3UL 4 // type = instruction count
                                    zero // dmode = 0 (Debug mode already has dcsr.step)
                                    lit 0UL 2 // reserved
                                    zero // hit = 0
                                    lit 1UL 14 // count = 1, single-step only
                                    icount_m
                                    zero // reserved
                                    zero // s = 0, no S-mode
                                    icount_u
                                    lit 0UL 6 ], // action = 0, break to M-mode
                              word32 0UL,
                              word32 (1UL <<< 3) // type = 3, instruction count
                          elif index = TINDEX_INTERRUPT then
                              fields
                                  [ lit 4UL 4 // type = interrupt
                                    trigger_irq_dmode
                                    zero // hit = 0
                                    lit 0UL 16 // reserved
                                    trigger_irq_m
                                    zero // reserved
                                    zero // s = 0, no S-mode
                                    trigger_irq_u
                                    lit 1UL 6 ], // action = 1, break to Debug mode (if dmode=1)
                              cat (lit 0UL 16) (trigger_irq_cause &&& lit IMPLEMENTED_IRQ_CAUSES 16),
                              word32 (1UL <<< 4)
                          elif index = TINDEX_EXCEPTION then
                              fields
                                  [ lit 5UL 4 // type = exception
                                    trigger_exception_dmode
                                    zero // hit = 0
                                    lit 0UL 16 // reserved
                                    trigger_exception_m
                                    zero // reserved
                                    zero // s = 0, no S-mode
                                    trigger_exception_u
                                    lit 1UL 6 ], // action = 1, break to Debug mode (if dmode=1)
                              cat (lit 0UL 16) (trigger_exception_cause &&& lit IMPLEMENTED_EXCEPTION_CAUSES 16),
                              word32 (1UL <<< 5)
                          else
                              word32 0UL, word32 0UL, word32 1UL ]

                let ofSelected (register: Expr * Expr * Expr -> Expr) = selectIndexed tselect (readouts |> List.map register)

                selectFirst
                    (word32 0UL)
                    [ eq io.cfg_addr TSELECT, cat (lit 0UL (W_DATA - W_TSELECT)) tselect
                      eq io.cfg_addr TDATA1, ofSelected (fun (tdata1, _, _) -> tdata1)
                      eq io.cfg_addr TDATA2, ofSelected (fun (_, tdata2, _) -> tdata2)
                      eq io.cfg_addr TINFO, ofSelected (fun (_, _, tinfo) -> tinfo) ]
                ==> io.cfg_rdata

                // ------------------------------------------------------------
                // Interrupt/exception trigger logic

                // The bit of a cause register the trap's cause names, where
                // the cause is implemented.
                let causeBit (causes: Expr) (implemented: uint64) =
                    selectIndexed
                        io.event_trap_cause
                        [ for cause in 0..15 -> if (implemented >>> cause) &&& 1UL = 1UL then bit cause causes else zero ]

                // Ignore tcontrol.mte as these triggers never target M-mode.
                let exception_trigger_match =
                    named
                        "exception_trigger_match"
                        (bnot io.x_d_mode
                         &&& trigger_exception_dmode
                         &&& mux io.x_m_mode trigger_exception_m trigger_exception_u
                         &&& io.event_exception
                         &&& causeBit trigger_exception_cause IMPLEMENTED_EXCEPTION_CAUSES)

                let interrupt_trigger_match =
                    named
                        "interrupt_trigger_match"
                        (bnot io.x_d_mode
                         &&& trigger_irq_dmode
                         &&& mux io.x_m_mode trigger_irq_m trigger_irq_u
                         &&& io.event_interrupt
                         &&& causeBit trigger_irq_cause IMPLEMENTED_IRQ_CAUSES)

                // Asserted no later than the end of the aphase for the
                // instruction fetch at mtvec. Tags the dphase of trap handler
                // instruction fetches as containing breakpoints.
                let break_ie = regBit "break_ie"
                bnot io.x_d_mode &&& (break_ie ||| exception_trigger_match ||| interrupt_trigger_match) ==> break_ie

                // ------------------------------------------------------------
                // Instruction count trigger logic (single-step under M-mode control)

                let step_break_enabled =
                    named "step_break_enabled" (io.trig_m_en &&& bnot io.x_d_mode &&& mux io.x_m_mode icount_m icount_u)

                // Note icount triggers differ from dcsr.step in that they
                // ignore exceptions, only triggering on retired instructions.
                bnot (io.x_d_mode ||| io.event_trap_enter) &&& (break_on_step ||| (io.event_instr_ret &&& step_break_enabled))
                ==> break_on_step

                break_on_step ==> io.break_m_step

                // ------------------------------------------------------------
                // Breakpoint trigger logic

                // To reduce the fanin of jump and load/store gating in stage X,
                // the address lookup is in stage F (fetch data phase). We check
                // *fetch addresses*, not program counter values. Fetches are
                // always word-sized and word-aligned.
                //
                // To ensure it is safe to do this, non-debug-mode writes to the
                // TDATA1 and TDATA2 CSRs cause a prefetch flush, to maintain
                // write-to-fetch ordering.
                //
                // It's possible for different breakpoints to match different
                // halfwords of the fetch word. The trigger unit must report
                // both matches separately, because it is not known at this
                // point where the instruction boundaries are (we don't have
                // the instruction data yet).

                let wants =
                    [ for g in breakpoints ->
                          // Detect tripped breakpoints
                          let breakpoint_enabled =
                              mcontrol_execute[g] &&& bnot io.fetch_d_mode &&& mux io.fetch_m_mode mcontrol_m[g] mcontrol_u[g]

                          let breakpoint_match =
                              named
                                  $"breakpoint_match_%d{g}"
                                  (breakpoint_enabled &&& eq io.fetch_addr (cat (slice (W_DATA - 1) 2 bp_tdata2[g]) (lit 0UL 2)))

                          // Decide the type of break implied by the trip
                          let want_d_mode_break = breakpoint_match &&& mcontrol_action[g] &&& bp_tdata1_dmode[g]
                          let want_m_mode_break = breakpoint_match &&& bnot mcontrol_action[g] &&& io.trig_m_en
                          // Report separately for each halfword, so the
                          // frontend can pass this through the prefetch
                          // buffer. A breakpoint exception is taken when the
                          // first halfword of an instruction (of any size) is
                          // flagged with a breakpoint, implying an exact
                          // match.
                          let upper = bit 1 bp_tdata2[g]
                          // To debug mode and to M-mode, each for the lower
                          // halfword and for the upper.
                          (want_d_mode_break &&& bnot upper, want_d_mode_break &&& upper),
                          (want_m_mode_break &&& bnot upper, want_m_mode_break &&& upper) ]

                // Break flags to frontend (tag the current fetch dphase as
                // containing a breakpoint), where there are breakpoints:
                if BREAKPOINT_TRIGGERS > 0 then
                    let any (bits: Expr list) = List.reduce (|||) bits
                    let d_hw0 = any [ for (lower, _), _ in wants -> lower ]
                    let d_hw1 = any [ for (_, upper), _ in wants -> upper ]
                    let m_hw0 = any [ for _, (lower, _) in wants -> lower ]
                    let m_hw1 = any [ for _, (_, upper) in wants -> upper ]
                    cat (m_hw1 ||| d_hw1 ||| break_ie) (m_hw0 ||| d_hw0 ||| break_ie) ==> io.break_any
                    cat (d_hw1 ||| break_ie) (d_hw0 ||| break_ie) ==> io.break_d_mode
                else
                    0UL ==> io.break_any
                    0UL ==> io.break_d_mode)
