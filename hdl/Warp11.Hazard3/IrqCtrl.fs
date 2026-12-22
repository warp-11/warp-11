// Copyright (C) 2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_irq_ctrl.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.IrqCtrl

open Warp11

type Io =
    { // CSR interface
      addr: Expr
      wtype: Expr
      wen_m_mode: Expr
      ren_m_mode: Expr
      wdata_raw: Expr
      wdata: Expr
      rdata: Expr
      // Trap entry/exit signals for context update
      trapreg_update_enter: Expr
      trapreg_update_exit: Expr
      trap_entry_is_eirq: Expr
      // Interface for clearing and saving mie.mtie/msie via meicontext
      meicontext_clearts: Expr
      mie_mtie: Expr
      mie_msie: Expr
      // External IRQ inputs:
      irq: Expr
      // mip.meip:
      external_irq_pending: Expr }

// Upstream clocks the IRQ input flops on clk_always_on and the rest on clk.
// The port has the one clock (notes/HAZARD3_PORT.md, fork 2).
let hazard3_irq_ctrl (config: Config) =
    let NUM_IRQS = config.NUM_IRQS
    let MAX_IRQS = 512
    let IRQ_PRIORITY_MASK = ~~~(0xfUL >>> config.IRQ_PRIORITY_BITS) &&& 0xfUL
    let W_IRQ_INDEX = ceilLog2 MAX_IRQS

    defClocked
        "hazard3_irq_ctrl"
        (fun p ->
            { addr = p.inPort "addr" 12
              wtype = p.inPort "wtype" 2
              wen_m_mode = p.inPort "wen_m_mode" 1
              ren_m_mode = p.inPort "ren_m_mode" 1
              wdata_raw = p.inPort "wdata_raw" W_DATA
              wdata = p.inPort "wdata" W_DATA
              rdata = p.outPort "rdata" W_DATA
              trapreg_update_enter = p.inPort "trapreg_update_enter" 1
              trapreg_update_exit = p.inPort "trapreg_update_exit" 1
              trap_entry_is_eirq = p.inPort "trap_entry_is_eirq" 1
              meicontext_clearts = p.outPort "meicontext_clearts" 1
              mie_mtie = p.inPort "mie_mtie" 1
              mie_msie = p.inPort "mie_msie" 1
              irq = p.inPort "irq" NUM_IRQS
              external_irq_pending = p.outPort "external_irq_pending" 1 })
        (fun (io: Io) ->
            let bit (index: int) (value: Expr) = slice index index value
            let priorityMask = lit IRQ_PRIORITY_MASK 4
            let irqs = [ 0 .. NUM_IRQS - 1 ]
            // One bit an IRQ, the highest-numbered first, as a vector.
            let vector (bits: int -> Expr) = catAll [ for i in List.rev irqs -> bits i ]

            // ----------------------------------------------------------------
            // IRQ input flops

            // Register external IRQ signals (mainly to avoid a through-path
            // from IRQs to bus request signals). Always clocked, as it's used
            // to generate a wakeup. Input registers can be removed on a
            // per-IRQ basis, but this should be done with care as it does
            // create a through-path from the IRQ to the bus.

            let irq_r =
                named
                    "irq_r"
                    (vector (fun g ->
                        if config.IRQ_INPUT_BYPASS[g] then
                            bit g io.irq
                        else
                            let q = regBit $"irq_q_%d{g}"
                            bit g io.irq ==> q
                            q))

            // ----------------------------------------------------------------
            // CSR write

            // Assigned later:
            let meinext_irq = wire "meinext_irq" W_IRQ_INDEX
            let meinext_noirq = wireBit "meinext_noirq"
            let eirq_highest_priority = wire "eirq_highest_priority" 4

            // Interrupt array registers:
            let meiea = reg "meiea" NUM_IRQS
            let meifa = reg "meifa" NUM_IRQS
            let meipra = reg "meipra" (4 * NUM_IRQS)
            let priorityOf (i: int) = slice (4 * i + 3) (4 * i) meipra

            let writes (csr: uint64) = named $"writes_%03x{csr}" (io.wen_m_mode &&& eq io.addr csr)
            let writes_meiea = writes MEIEA
            let writes_meifa = writes MEIFA
            let writes_meipra = writes MEIPRA
            let reads_meinext = named "reads_meinext" (io.ren_m_mode &&& eq io.addr MEINEXT &&& bnot meinext_noirq)

            // CSR write update. Note raw wdata is used for array indexing --
            // necessary for correctness, and also avoid a loop with rdata.
            let window = slice 4 0 io.wdata_raw
            let priorityWindow = slice 6 0 io.wdata_raw

            vector (fun i -> mux (writes_meiea &&& eq window (uint64 (i / 16))) (bit (16 + i % 16) io.wdata) (bit i meiea))
            ==> meiea

            // Clear IRQ force when the corresponding IRQ is sampled from
            // meinext (so that an IRQ can be posted *once* without modifying
            // the ISR source)
            vector (fun i ->
                selectFirst
                    (bit i meifa)
                    [ reads_meinext &&& eq meinext_irq (uint64 i), lit 0UL 1
                      writes_meifa &&& eq window (uint64 (i / 16)), bit (16 + i % 16) io.wdata ])
            ==> meifa

            vector (fun i ->
                mux
                    (writes_meipra &&& eq priorityWindow (uint64 (i / 4)))
                    (slice (16 + 4 * (i % 4) + 3) (16 + 4 * (i % 4)) io.wdata &&& priorityMask)
                    (priorityOf i))
            ==> meipra

            let meicontext_pppreempt = reg "meicontext_pppreempt" 4
            let meicontext_ppreempt = reg "meicontext_ppreempt" 4
            let meicontext_preempt = reg "meicontext_preempt" 5
            let meicontext_noirq = regInit "meicontext_noirq" 1 1UL
            let meicontext_irq = reg "meicontext_irq" W_IRQ_INDEX
            let meicontext_mreteirq = regBit "meicontext_mreteirq"

            let preempt_level_next =
                named
                    "preempt_level_next"
                    (mux
                        meinext_noirq
                        (lit 0x10UL 5)
                        (lit (1UL <<< (4 - config.IRQ_PRIORITY_BITS)) 5 + cat (lit 0UL 1) eirq_highest_priority))

            let preemptMask = cat (lit 1UL 1) priorityMask

            ifElse
                [ io.trapreg_update_enter,
                  (fun () ->
                      ifElse
                          [ io.trap_entry_is_eirq,
                            (fun () ->
                                // Priority save. Note the MSB of preempt needn't
                                // be saved since, when it is set, preemption is
                                // impossible, so we won't be here.
                                meicontext_ppreempt &&& priorityMask ==> meicontext_pppreempt
                                slice 3 0 meicontext_preempt &&& priorityMask ==> meicontext_ppreempt
                                // Setting preempt isn't strictly necessary, since
                                // an updating read of meinext ought to be
                                // performed before re-enabling IRQs via
                                // mstatus.mie, but it seems the least surprising
                                // thing to do:
                                preempt_level_next &&& preemptMask ==> meicontext_preempt
                                1UL ==> meicontext_mreteirq)
                            otherwise, (fun () -> 0UL ==> meicontext_mreteirq) ])
                  io.trapreg_update_exit,
                  (fun () ->
                      0UL ==> meicontext_mreteirq

                      If meicontext_mreteirq (fun () ->
                          // Priority restore
                          0UL ==> meicontext_pppreempt
                          meicontext_pppreempt &&& priorityMask ==> meicontext_ppreempt
                          cat (lit 0UL 1) (meicontext_ppreempt &&& priorityMask) ==> meicontext_preempt))
                  io.wen_m_mode &&& eq io.addr MEICONTEXT,
                  (fun () ->
                      slice 31 28 io.wdata &&& priorityMask ==> meicontext_pppreempt
                      slice 27 24 io.wdata &&& priorityMask ==> meicontext_ppreempt
                      slice 20 16 io.wdata &&& preemptMask ==> meicontext_preempt
                      bit 15 io.wdata ==> meicontext_noirq
                      slice 12 4 io.wdata ==> meicontext_irq
                      bit 0 io.wdata ==> meicontext_mreteirq)
                  io.wen_m_mode &&& eq io.addr MEINEXT &&& bit 0 io.wdata,
                  (fun () ->
                      // Interrupt has been sampled, with the update request set,
                      // so update the context (including preemption level)
                      // appropriately.
                      preempt_level_next &&& preemptMask ==> meicontext_preempt
                      meinext_noirq ==> meicontext_noirq
                      meinext_irq ==> meicontext_irq) ]

            let meicontext_clearts =
                named
                    "meicontext_clearts_w"
                    (io.wen_m_mode &&& bnot (eq io.wtype CSR_WTYPE_C) &&& eq io.addr MEICONTEXT &&& bit 1 io.wdata_raw)

            meicontext_clearts ==> io.meicontext_clearts

            // ----------------------------------------------------------------
            // External interrupt logic

            // Trap request is asserted when there is an interrupt at or above
            // our current preemption level. meinext displays interrupts at or
            // above our *previous* preemption level: this masking helps avoid
            // re-taking IRQs in frames that you have preempted.

            let meipa = named "meipa" (irq_r ||| meifa)
            let atLeast (level: Expr) (threshold: Expr) = bnot (lt level threshold)

            let eirq_active_above_preempt =
                named
                    "eirq_active_above_preempt"
                    (vector (fun i -> bit i meipa &&& bit i meiea &&& atLeast (cat (lit 0UL 1) (priorityOf i)) meicontext_preempt))

            let eirq_active_above_ppreempt =
                named
                    "eirq_active_above_ppreempt"
                    (vector (fun i -> bit i meipa &&& bit i meiea &&& atLeast (priorityOf i) meicontext_ppreempt))

            anyBitSet eirq_active_above_preempt ==> io.external_irq_pending
            bnot (anyBitSet eirq_active_above_ppreempt) ==> meinext_noirq

            // Two things remaining to calculate:
            //
            // - What is the IRQ number of the highest-priority pending IRQ that
            //   is above meicontext.ppreempt
            // - What is the priority of that IRQ
            //
            // In the second case we can relax the calculation to ignore
            // ppreempt, since it only needs to be valid if such an IRQ exists.
            // Currently we choose to reuse the same priority selector
            // (possibly longer critpath while saving area), but we could use a
            // second priority selector that ignores ppreempt masking.

            let highest_eirq_onehot = wire "highest_eirq_onehot" NUM_IRQS

            let eirq_priority_u =
                (OnehotPriorityDynamic.hazard3_onehot_priority_dynamic NUM_IRQS 16 true false).NewNamed "eirq_priority_u"

            vector (fun i -> priorityOf i &&& priorityMask) ==> eirq_priority_u.pri
            eirq_active_above_ppreempt ==> eirq_priority_u.req
            eirq_priority_u.gnt ==> highest_eirq_onehot

            [ for i in irqs -> priorityOf i &&& fill 4 (bit i highest_eirq_onehot) ] |> List.reduce (|||)
            ==> eirq_highest_priority

            let eirq_encode_u = (OnehotEncode.hazard3_onehot_encode NUM_IRQS).NewNamed "eirq_encode_u"
            highest_eirq_onehot ==> eirq_encode_u.req
            let unpadded = ceilLog2 NUM_IRQS

            // It is unnecessary to mask meinext_irq based on meinext_noirq because:
            // - The value of the CSR field is unimportant when noirq is set
            // - There are no IRQ inputs to the priority selector when there
            //   are no IRQs, so result is already 0.
            (if unpadded = W_IRQ_INDEX then
                 eirq_encode_u.gnt
             else
                 cat (lit 0UL (W_IRQ_INDEX - unpadded)) eirq_encode_u.gnt)
            ==> meinext_irq

            // ----------------------------------------------------------------
            // CSR read

            // Upstream pads each array to MAX_IRQS and takes sixteen bits of
            // it by the window the write data names. Here a window past the
            // IRQs there are is zero without the padding being built.
            let windowed (width: int) (windows: int) (selector: Expr) (source: Expr) =
                selectIndexed
                    selector
                    [ for w in 0 .. windows - 1 ->
                          catAll
                              [ for b in 15 .. -1 .. 0 ->
                                    let index = 16 * w + b
                                    if index < width then bit index source else lit 0UL 1 ] ]

            let upperHalf (value: Expr) = cat value (lit 0UL 16)

            selectFirst
                (lit 0UL W_DATA)
                [ eq io.addr MEIEA, upperHalf (windowed NUM_IRQS 32 window meiea)
                  eq io.addr MEIPA, upperHalf (windowed NUM_IRQS 32 window meipa)
                  eq io.addr MEIFA, upperHalf (windowed NUM_IRQS 32 window meifa)
                  eq io.addr MEIPRA, upperHalf (windowed (4 * NUM_IRQS) 128 priorityWindow meipra)
                  eq io.addr MEINEXT, catAll [ meinext_noirq; lit 0UL 20; meinext_irq; lit 0UL 2 ]
                  eq io.addr MEICONTEXT,
                  catAll
                      [ meicontext_pppreempt
                        meicontext_ppreempt
                        lit 0UL 3
                        meicontext_preempt
                        meicontext_noirq
                        lit 0UL 2
                        meicontext_irq
                        io.mie_mtie &&& meicontext_clearts
                        io.mie_msie &&& meicontext_clearts
                        lit 0UL 1
                        meicontext_mreteirq ] ]
            ==> io.rdata)
