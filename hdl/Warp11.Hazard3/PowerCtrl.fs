// Copyright (C) 2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_power_ctrl.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.PowerCtrl

open Warp11

type Io =
    { // 4-phase (Gray code) req/ack handshake for requesting and releasing
      // power+clock enable on non-processor hardware, e.g. the bus fabric.
      // This can also be used for an external controller to gate the
      // processor's clk input, rather than the clk_en signal below.
      pwrup_req: Expr
      pwrup_ack: Expr
      // Top-level clock enable for an optional clock gate on the processor's
      // clk input. This allows the processor to clock-gate when sleeping.
      // It's acceptable for the clock gate cell to have one cycle of delay
      // when clk_en changes.
      clk_en: Expr
      // Power state controls from CSRs
      allow_clkgate: Expr
      allow_power_down: Expr
      allow_sleep_on_block: Expr
      // Signal from frontend that it has stalled against the WFI pipeline
      // stall, and we are now clear to enter a deep sleep state
      frontend_pwrdown_ok: Expr
      sleeping_on_wfi: Expr
      wfi_wakeup_req: Expr
      sleeping_on_block: Expr
      block_wakeup_req_pulse: Expr
      stall_release: Expr }

// Wake/sleep (power) state machine for Hazard3
//
// Upstream clocks this module on clk_always_on, the clock that a gate on clk
// does not stop. The port has the one clock (notes/HAZARD3_PORT.md, fork 2).
let hazard3_power_ctrl =
    defClocked
        "hazard3_power_ctrl"
        (fun p ->
            { pwrup_req = p.outPort "pwrup_req" 1
              pwrup_ack = p.inPort "pwrup_ack" 1
              clk_en = p.outPort "clk_en" 1
              allow_clkgate = p.inPort "allow_clkgate" 1
              allow_power_down = p.inPort "allow_power_down" 1
              allow_sleep_on_block = p.inPort "allow_sleep_on_block" 1
              frontend_pwrdown_ok = p.inPort "frontend_pwrdown_ok" 1
              sleeping_on_wfi = p.inPort "sleeping_on_wfi" 1
              wfi_wakeup_req = p.inPort "wfi_wakeup_req" 1
              sleeping_on_block = p.inPort "sleeping_on_block" 1
              block_wakeup_req_pulse = p.inPort "block_wakeup_req_pulse" 1
              stall_release = p.outPort "stall_release" 1 })
        (fun (io: Io) ->
            // ----------------------------------------------------------------
            // Wake/sleep state machine

            let W_STATE = 2
            let S_AWAKE = 0UL
            let S_ENTER_ASLEEP = 1UL
            let S_ASLEEP = 2UL

            let state = reg "state" W_STATE
            let block_wakeup_req = regBit "block_wakeup_req"

            // Note: we assert our power up request during reset, and *assume*
            // that the power up acknowledge is also high at reset. If this is
            // a problem, extend the core reset.
            let pwrup_req = regInit "pwrup_req_r" 1 1UL
            let clk_en = regInit "clk_en_r" 1 1UL
            let stall_release = regBit "stall_release_r"
            pwrup_req ==> io.pwrup_req
            clk_en ==> io.clk_en
            stall_release ==> io.stall_release

            let active_wake_req =
                named
                    "active_wake_req"
                    ((io.sleeping_on_block &&& (block_wakeup_req ||| io.wfi_wakeup_req))
                     ||| (io.sleeping_on_wfi &&& io.wfi_wakeup_req))

            0UL ==> stall_release

            ifElse
                [ eq state S_AWAKE,
                  (fun () ->
                      If (io.sleeping_on_wfi ||| io.sleeping_on_block) (fun () ->
                          ifElse
                              [ // The last cycle of an ongoing which we have just
                                // released. Sit tight, this instruction will
                                // move down the pipeline at the end of this
                                // cycle. (There is an assertion that this
                                // doesn't happen twice.)
                                stall_release, ignore
                                // Skip deep sleep if it would immediately fall through.
                                active_wake_req, (fun () -> 1UL ==> stall_release)
                                (io.allow_power_down ||| io.allow_clkgate) &&& (io.sleeping_on_wfi ||| io.allow_sleep_on_block),
                                (fun () ->
                                    // Otherwise stay awake until it is safe to
                                    // power down (i.e. until our instruction
                                    // fetch goes quiet).
                                    If io.frontend_pwrdown_ok (fun () ->
                                        bnot io.allow_power_down ==> pwrup_req
                                        bnot io.allow_clkgate ==> clk_en

                                        mux io.allow_power_down (lit S_ENTER_ASLEEP W_STATE) (lit S_ASLEEP W_STATE)
                                        ==> state)) ]))
                  eq state S_ENTER_ASLEEP, (fun () -> If (bnot io.pwrup_ack) (fun () -> S_ASLEEP ==> state))
                  eq state S_ASLEEP,
                  (fun () ->
                      If active_wake_req (fun () ->
                          1UL ==> pwrup_req
                          1UL ==> clk_en
                          // Still go through the enter state for non-power-down
                          // wakeup, in case the clock gate cell has a 1 cycle
                          // delay.
                          3UL ==> state))
                  // S_ENTER_AWAKE
                  otherwise,
                  (fun () ->
                      If (io.pwrup_ack ||| bnot io.allow_power_down) (fun () ->
                          S_AWAKE ==> state
                          1UL ==> stall_release)) ]

            // ----------------------------------------------------------------
            // Pulse->level for block wakeup

            // Unblock signal is sticky: a prior unblock with no block since
            // will cause the next block to immediately fall through.

            // Note the OR takes precedence over the AND, so we don't miss a
            // second unblock that arrives at the instant we wake up.
            (block_wakeup_req &&& bnot (io.sleeping_on_block &&& stall_release)) ||| io.block_wakeup_req_pulse
            ==> block_wakeup_req)
