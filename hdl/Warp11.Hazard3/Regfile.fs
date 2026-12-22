// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_regfile_1w2r.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.Regfile

open Warp11

type Io =
    { raddr1: Expr
      rdata1: Expr
      raddr2: Expr
      rdata2: Expr
      waddr: Expr
      wdata: Expr
      wen: Expr }

// Register file
// Single write port, dual read port
let hazard3_regfile_1w2r (config: Config) =
    let N_REGS = if config.EXTENSION_E then 16 else 32
    let W_REGNUM = ceilLog2 N_REGS

    defClocked
        "hazard3_regfile_1w2r"
        (fun p ->
            { raddr1 = p.inPort "raddr1" 5
              rdata1 = p.outPort "rdata1" W_DATA
              raddr2 = p.inPort "raddr2" 5
              rdata2 = p.outPort "rdata2" W_DATA
              waddr = p.inPort "waddr" 5
              wdata = p.inPort "wdata" W_DATA
              wen = p.inPort "wen" 1 })
        (fun (io: Io) ->
            // Upstream masks a register number with {~|EXTENSION_E, 4'hf};
            // here the bit the mask would clear is not taken.
            let raddr1_masked = named "raddr1_masked" (slice (W_REGNUM - 1) 0 io.raddr1)
            let raddr2_masked = named "raddr2_masked" (slice (W_REGNUM - 1) 0 io.raddr2)
            let waddr_masked = named "waddr_masked" (slice (W_REGNUM - 1) 0 io.waddr)

            if config.RESET_REGFILE then
                // This will presumably always be implemented with flops
                let mem = [ for i in 0 .. N_REGS - 1 -> reg $"mem_%d{i}" W_DATA ]

                for i, word in List.indexed mem do
                    If (io.wen &&& eq waddr_masked (uint64 i)) (fun () -> io.wdata ==> word)

                let rdata1_r = reg "rdata1_r" W_DATA
                let rdata2_r = reg "rdata2_r" W_DATA
                selectIndexed raddr1_masked mem ==> rdata1_r
                selectIndexed raddr2_masked mem ==> rdata2_r
                rdata1_r ==> io.rdata1
                rdata2_r ==> io.rdata2
            else
                // Upstream leaves the storage to the tool unless a define asks
                // for distributed RAM; a memory here says which it is.
                let mem = distributedMem "mem" W_REGNUM W_DATA
                memWrite mem waddr_masked io.wdata io.wen

                let rdata1_r = regNoReset "rdata1_r" W_DATA
                let rdata2_r = regNoReset "rdata2_r" W_DATA
                memRead mem raddr1_masked ==> rdata1_r
                memRead mem raddr2_masked ==> rdata2_r
                rdata1_r ==> io.rdata1
                rdata2_r ==> io.rdata2)
