// Copyright (C) 2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_pmp.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.Pmp

open Warp11

type Io =
    { // Config interface passed through CSR block
      cfg_addr: Expr
      cfg_wen: Expr
      cfg_wdata: Expr
      cfg_rdata: Expr
      // Fetch address query
      i_addr: Expr
      i_m_mode: Expr
      i_kill: Expr
      // Load/store address query
      d_addr: Expr
      // Broken out separately for carry-save:
      d_addr_addend_rs1: Expr
      d_addr_addend_imm: Expr
      d_addr_addend_lspair_offs: Expr
      d_m_mode: Expr
      d_write: Expr
      d_kill: Expr }

let hazard3_pmp (config: Config) =
    let PMP_REGIONS = config.PMP_REGIONS
    let PMP_GRAIN = config.PMP_GRAIN
    let PMP_A_TOR = 1UL
    let PMP_A_OFF = 0UL

    // Which values are supported in A field (unsupported are mapped to OFF):
    // NAPOT, NA4, TOR and OFF, from the top.
    let PMP_A_SUPPORTED = [ true; config.PMP_MATCH_TOR; config.PMP_MATCH_NAPOT && PMP_GRAIN = 0; config.PMP_MATCH_NAPOT ]

    // The registers are only there with regions.
    let former name io body = if PMP_REGIONS > 0 then defClocked name io body else defModule name io body

    former
        "hazard3_pmp"
        (fun p ->
            { cfg_addr = p.inPort "cfg_addr" 12
              cfg_wen = p.inPort "cfg_wen" 1
              cfg_wdata = p.inPort "cfg_wdata" W_DATA
              cfg_rdata = p.outPort "cfg_rdata" W_DATA
              i_addr = p.inPort "i_addr" W_ADDR
              i_m_mode = p.inPort "i_m_mode" 1
              i_kill = p.outPort "i_kill" 1
              d_addr = p.inPort "d_addr" W_ADDR
              d_addr_addend_rs1 = p.inPort "d_addr_addend_rs1" W_ADDR
              d_addr_addend_imm = p.inPort "d_addr_addend_imm" W_ADDR
              d_addr_addend_lspair_offs = p.inPort "d_addr_addend_lspair_offs" W_ADDR
              d_m_mode = p.inPort "d_m_mode" 1
              d_write = p.inPort "d_write" 1
              d_kill = p.outPort "d_kill" 1 })
        (fun (io: Io) ->
            if PMP_REGIONS = 0 then
                // This should already be stubbed out in core.v, but use a
                // generate here too so that we don't get a warning for
                // elaborating this module with a region count of 0.
                0UL ==> io.cfg_rdata
                0UL ==> io.i_kill
                0UL ==> io.d_kill
            else
                let bit (index: int) (value: Expr) = slice index index value
                let regions = [ 0 .. PMP_REGIONS - 1 ]
                // One bit a region, the highest-numbered first, as a vector.
                let vector (bits: int -> Expr) = catAll [ for i in List.rev regions -> bits i ]
                let W_PMPADDR = W_ADDR - 2
                let ones (bits: int) = (1UL <<< bits) - 1UL
                let hardwired (i: int) = config.PMP_HARDWIRED[i]
                let hardwiredCfg (i: int) (position: int) = (config.PMP_HARDWIRED_CFG[i] >>> position) &&& 1UL
                let hardwiredA (i: int) = (config.PMP_HARDWIRED_CFG[i] >>> 3) &&& 3UL
                let hardwiredAddr (i: int) = config.PMP_HARDWIRED_ADDR[i] &&& ones W_PMPADDR
                // Bits G-2:0, which a grain of more than one makes ones.
                let grainOnes = if PMP_GRAIN > 1 then ones (PMP_GRAIN - 1) else 0UL

                // What a vector register of one bit a region is at reset: a
                // hardwired region's bit of its configuration, and zero.
                let resetBits (position: int) =
                    regions |> List.sumBy (fun i -> if hardwired i then hardwiredCfg i position <<< i else 0UL)

                // ------------------------------------------------------------
                // Config registers and read/write interface

                // Whether a region's configuration is writable; this is
                // non-trivial when TOR is supported because locking region
                // i + 1 can also lock region i.
                let region_locked = wire "region_locked" PMP_REGIONS

                let pmpcfg_l = regInit "pmpcfg_l" PMP_REGIONS (resetBits 7)

                let pmpcfg_a =
                    [ for i in regions -> regInit $"pmpcfg_a_%d{i}" 2 (if hardwired i then hardwiredA i else 0UL) ]

                let pmpcfg_x = regInit "pmpcfg_x" PMP_REGIONS (resetBits 2)
                let pmpcfg_w = regInit "pmpcfg_w" PMP_REGIONS (resetBits 1)
                let pmpcfg_r = regInit "pmpcfg_r" PMP_REGIONS (resetBits 0)

                // Address register contains bits 33:2 of the address (to
                // support 16 GiB physical address space). We don't implement
                // bits 33 or 32.
                let pmpaddr =
                    [ for i in regions ->
                          regInit $"pmpaddr_%d{i}" W_PMPADDR (if hardwired i then hardwiredAddr i else grainOnes) ]

                // Hazard3 extension for applying PMP regions to M-mode without
                // locking. Different from ePMP mseccfg.rlb: low-numbered
                // regions may be locked for security reasons, but
                // higher-numbered regions should stll be available for other
                // purposes e.g. stack guarding, peripheral emulation
                let pmpcfg_m = reg "pmpcfg_m" PMP_REGIONS

                let selects_cfg (i: int) = eq io.cfg_addr (PMPCFG0 + uint64 (i / 4))
                let selects_addr (i: int) = eq io.cfg_addr (PMPADDR0 + uint64 i)
                let writes_cfg = [ for i in regions -> named $"writes_cfg_%d{i}" (selects_cfg i &&& bnot (bit i region_locked)) ]
                let writes_addr = [ for i in regions -> named $"writes_addr_%d{i}" (selects_addr i &&& bnot (bit i region_locked)) ]
                let written (i: int) (position: int) = bit (i % 4 * 8 + position) io.cfg_wdata

                // A configuration bit of each region as it is after a write:
                // a hardwired region keeps its value.
                let afterWrite (current: Expr) (position: int) =
                    vector (fun i ->
                        mux
                            writes_cfg[i]
                            (if hardwired i then lit (hardwiredCfg i position) 1 else written i position)
                            (bit i current))

                If io.cfg_wen (fun () ->
                    afterWrite pmpcfg_l 7 ==> pmpcfg_l
                    afterWrite pmpcfg_x 2 ==> pmpcfg_x
                    afterWrite pmpcfg_w 1 ==> pmpcfg_w
                    afterWrite pmpcfg_r 0 ==> pmpcfg_r

                    for i in regions do
                        If writes_cfg[i] (fun () ->
                            if hardwired i then
                                // Keep tied to hardwired value (but still make
                                // the "register" sensitive to clk)
                                hardwiredA i ==> pmpcfg_a[i]
                                hardwiredAddr i ==> pmpaddr[i]
                            else
                                // Unsupported A values are mapped to OFF (it's
                                // a WARL field).
                                let a = slice (i % 4 * 8 + 4) (i % 4 * 8 + 3) io.cfg_wdata

                                selectIndexed a [ for code in 0..3 -> if PMP_A_SUPPORTED[code] then lit (uint64 code) 2 else lit PMP_A_OFF 2 ]
                                ==> pmpcfg_a[i])

                        // This implements one bit too many when G > 0 and only
                        // PMP_MATCH_TOR is enabled, however that bit is
                        // ignored for both rdata and address matching, so
                        // should be trimmed.
                        If writes_addr[i] (fun () ->
                            slice (W_PMPADDR - 1) 0 io.cfg_wdata ||| lit grainOnes W_PMPADDR ==> pmpaddr[i])

                    If (eq io.cfg_addr PMPCFGM0) (fun () ->
                        (if config.EXTENSION_XH3PMPM then
                             vector (fun i -> if hardwired i then lit 0UL 1 else bit i io.cfg_wdata)
                         else
                             lit 0UL PMP_REGIONS)
                        ==> pmpcfg_m))

                // What a region's address register reads as.
                let addrRead (i: int) =
                    let whole = lit (ones W_PMPADDR) W_PMPADDR

                    if PMP_GRAIN >= 2 then
                        // Bits G-2:0 read back as all-ones when A is NA4 or
                        // NAPOT, and bits G-1:0 as all-zeroes when A is OFF
                        // or TOR.
                        mux
                            (bit 1 pmpcfg_a[i])
                            (pmpaddr[i] ||| lit grainOnes W_PMPADDR)
                            (pmpaddr[i] &&& lit (ones W_PMPADDR &&& ~~~(ones PMP_GRAIN)) W_PMPADDR)
                    elif PMP_GRAIN = 1 then
                        mux (bit 1 pmpcfg_a[i]) pmpaddr[i] (pmpaddr[i] &&& lit (ones W_PMPADDR &&& ~~~1UL) W_PMPADDR)
                    else
                        pmpaddr[i] &&& whole

                // Upstream's loop over the regions, each putting its byte or
                // its address into the word where the address names it: no
                // address names both a configuration and an address register.
                let cfgByte (i: int) =
                    catAll [ bit i pmpcfg_l; lit 0UL 2; pmpcfg_a[i]; bit i pmpcfg_x; bit i pmpcfg_w; bit i pmpcfg_r ]

                let cfgBytes =
                    catAll
                        [ for position in 3..-1..0 ->
                              [ for i in regions do
                                    if i % 4 = position then
                                        fill 8 (selects_cfg i) &&& cfgByte i ]
                              |> function
                                  | [] -> lit 0UL 8
                                  | parts -> List.reduce (|||) parts ]

                let addrWord =
                    [ for i in regions -> fill W_DATA (selects_addr i) &&& cat (lit 0UL 2) (addrRead i) ] |> List.reduce (|||)

                mux
                    (eq io.cfg_addr PMPCFGM0)
                    (if config.EXTENSION_XH3PMPM then
                         cat (lit 0UL (32 - PMP_REGIONS)) pmpcfg_m
                     else
                         lit 0UL W_DATA)
                    (cfgBytes ||| addrWord)
                ==> io.cfg_rdata

                // ------------------------------------------------------------
                // Region locking rules

                let isTor (i: int) = if config.PMP_MATCH_TOR then eq pmpcfg_a[i] PMP_A_TOR else lit 0UL 1
                let pmp_region_is_tor = named "pmp_region_is_tor" (vector isTor)
                let lockedTor = named "locked_tor" (pmpcfg_l &&& pmp_region_is_tor)

                // A locked TOR region also locks the region below it, whose
                // address is its base.
                vector (fun i -> bit i pmpcfg_l ||| (if i + 1 < PMP_REGIONS then bit (i + 1) lockedTor else lit 0UL 1))
                ==> region_locked

                // ------------------------------------------------------------
                // Match addresses against regions

                // What a way of matching that the configuration leaves out matches.
                let none = named "match_none" (lit 0UL PMP_REGIONS)

                let d_match_napot, i_match_napot =
                    if config.PMP_MATCH_NAPOT then
                        // Decode PMPCFGx.A and PMPADDRx into a 32-bit address
                        // mask and address
                        //
                        // Encoding: (noting ADDR is a 4-byte address, not a word address):
                        // CFG.A |  ADDR    | Region size
                        // ------+----------+------------
                        // NA4   | y..yyyyy | 4 bytes
                        // NAPOT | y..yyyy0 | 8 bytes
                        // NAPOT | y..yyy01 | 16 bytes
                        // NAPOT | y..yy011 | 32 bytes
                        // NAPOT | y..y0111 | 64 bytes
                        // etc.
                        //
                        // So, with the exception of NA4, the rule is to check
                        // all bits more significant than the least-significant
                        // 0 bit.
                        let match_mask =
                            [ for i in regions ->
                                  // Bits 1:0 are always 0. Bit 2 is 0 because
                                  // NAPOT is at least 8 bytes.
                                  let napot =
                                      [ 3 .. W_ADDR - 1 ]
                                      |> List.scan (fun below j -> below ||| bnot (bit (j - 3) pmpaddr[i])) (lit 0UL 1)
                                      |> List.tail
                                      |> List.rev
                                      |> catAll

                                  named
                                      $"match_mask_%d{i}"
                                      (mux (bnot (bit 0 pmpcfg_a[i])) (lit (ones W_PMPADDR <<< 2) W_ADDR) (cat napot (lit 0UL 3))) ]

                        let match_addr =
                            [ for i in regions -> named $"match_addr_%d{i}" (cat pmpaddr[i] (lit 0UL 2) &&& match_mask[i]) ]

                        // We check only the least-addressed byte of each
                        // access. See later comments for an argument as to why
                        // this is sufficient.
                        let matching (address: Expr) =
                            vector (fun i -> bit 1 pmpcfg_a[i] &&& eq (address &&& match_mask[i]) match_addr[i])

                        named "d_match_napot" (matching io.d_addr), named "i_match_napot" (matching io.i_addr)
                    else
                        none, none

                let d_match_tor, i_match_tor =
                    if config.PMP_MATCH_TOR then
                        let watermark =
                            [ for i in regions ->
                                  named
                                      $"watermark_%d{i}"
                                      (cat (pmpaddr[i] &&& lit (ones W_PMPADDR &&& ~~~(ones PMP_GRAIN)) W_PMPADDR) (lit 0UL 2)) ]

                        // Bring terms in separately to try to encourage adder merging
                        let d_addr_sum =
                            named "d_addr_sum" (io.d_addr_addend_rs1 + io.d_addr_addend_imm + io.d_addr_addend_lspair_offs)

                        let d_lt = named "d_lt" (vector (fun i -> lt d_addr_sum watermark[i]))
                        let i_lt = named "i_lt" (vector (fun i -> lt io.i_addr watermark[i]))

                        // Below this region's top and not below the one
                        // before's: region 0 has nothing before it.
                        let matching (below: Expr) =
                            vector (fun i ->
                                bit i below &&& (if i = 0 then lit 1UL 1 else bnot (bit (i - 1) below)) &&& eq pmpcfg_a[i] PMP_A_TOR)

                        named "d_match_tor" (matching d_lt), named "i_match_tor" (matching i_lt)
                    else
                        none, none

                // ------------------------------------------------------------
                // Decode permissions from matches

                // For load/stores we assume any non-naturally-aligned
                // transfers trigger a misaligned load/store/AMO exception, so
                // we only need to decode the PMP attribute for the first byte
                // of the access. Note the spec gives us freedom to report
                // *either* a load/store/AMO access fault (mcause = 5, 7) or a
                // load/store/AMO alignment fault (mcause = 4, 6), in the case
                // that both happen, and we choose alignment fault in this
                // case.

                // Lowest-numbered match wins.
                let ofFirstMatch (napot: Expr) (tor: Expr) (attribute: Expr) =
                    selectFirst (lit 0UL 1) [ for i in regions -> bit i napot ||| bit i tor, bit i attribute ]

                let d_of = ofFirstMatch d_match_napot d_match_tor
                let d_m = named "d_m" (d_of pmpcfg_m) // Hazard3 extension (M-mode without locking)
                let d_l = named "d_l" (d_of pmpcfg_l)
                let d_r = named "d_r" (d_of pmpcfg_r)
                let d_w = named "d_w" (d_of pmpcfg_w)

                // Instructions work similarly because we check *fetches*, not
                // instructions. Fetch is always word-sized word-aligned. The
                // spec permits this:
                //
                // "On some implementations, misaligned loads, stores, and
                //  instruction fetches may also be decomposed into multiple
                //  accesses, some of which may succeed before an access-fault
                //  exception occurs."
                //
                // Hazard3 separately checks the naturally-aligned fetches that
                // occur in the course of fetching a non-naturally-aligned
                // instruction. This means instruction fetch spanning two
                // different regions which both grant X permission *is*
                // permitted, unlike the RP2350 version of Hazard3.

                let i_of = ofFirstMatch i_match_napot i_match_tor
                let i_m = named "i_m" (i_of pmpcfg_m) // Hazard3 extension (M-mode without locking)
                let i_l = named "i_l" (i_of pmpcfg_l)
                let i_x = named "i_x" (i_of pmpcfg_x)

                // ------------------------------------------------------------
                // Access rules

                // M-mode gets to ignore protections, unless the lock or M-mode
                // bit is set.

                (bnot io.d_m_mode ||| d_l ||| d_m) &&& ((bnot io.d_write &&& bnot d_r) ||| (io.d_write &&& bnot d_w))
                ==> io.d_kill

                (bnot io.i_m_mode ||| i_l ||| i_m) &&& bnot i_x ==> io.i_kill)
