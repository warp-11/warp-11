// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_config.vh from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
[<AutoOpen>]
module Warp11.Hazard3.Config

/// Hazard3's parameters, with upstream's names. A flag upstream writes as 0
/// or 1 is a `bool`; a vector with an element a region or an interrupt is a
/// list, element 0 first. What each one does is said in upstream's
/// `hazard3_config.vh`.
type Config =
    { RESET_VECTOR: uint64
      MTVEC_INIT: uint64
      EXTENSION_A: bool
      EXTENSION_C: bool
      EXTENSION_E: bool
      EXTENSION_M: bool
      EXTENSION_ZBA: bool
      EXTENSION_ZBB: bool
      EXTENSION_ZBC: bool
      EXTENSION_ZBKB: bool
      EXTENSION_ZBKX: bool
      EXTENSION_ZBS: bool
      EXTENSION_ZCB: bool
      EXTENSION_ZCLSD: bool
      EXTENSION_ZCMP: bool
      EXTENSION_ZIFENCEI: bool
      EXTENSION_ZILSD: bool
      EXTENSION_XH3BEXTM: bool
      EXTENSION_XH3IRQ: bool
      EXTENSION_XH3PMPM: bool
      EXTENSION_XH3POWER: bool
      CSR_M_MANDATORY: bool
      CSR_M_TRAP: bool
      CSR_COUNTER: bool
      U_MODE: bool
      PMP_REGIONS: int
      PMP_GRAIN: int
      PMP_MATCH_NAPOT: bool
      PMP_MATCH_TOR: bool
      PMP_HARDWIRED: bool list
      PMP_HARDWIRED_ADDR: uint64 list
      PMP_HARDWIRED_CFG: uint64 list
      DEBUG_SUPPORT: bool
      BREAKPOINT_TRIGGERS: int
      NUM_IRQS: int
      IRQ_PRIORITY_BITS: int
      IRQ_INPUT_BYPASS: bool list
      MVENDORID_VAL: uint64
      MCONFIGPTR_VAL: uint64
      REDUCED_BYPASS: bool
      MULDIV_UNROLL: int
      MUL_FAST: bool
      MUL_FASTER: bool
      MULH_FAST: bool
      FAST_BRANCHCMP: bool
      RESET_REGFILE: bool
      BRANCH_PREDICTOR: bool
      MTVEC_WMASK: uint64 }

/// The defaults of `hazard3_config.vh`.
let defaults =
    { RESET_VECTOR = 0x00000000UL
      MTVEC_INIT = 0x00000000UL
      EXTENSION_A = true
      EXTENSION_C = true
      EXTENSION_E = false
      EXTENSION_M = true
      EXTENSION_ZBA = false
      EXTENSION_ZBB = false
      EXTENSION_ZBC = false
      EXTENSION_ZBKB = false
      EXTENSION_ZBKX = false
      EXTENSION_ZBS = false
      EXTENSION_ZCB = false
      EXTENSION_ZCLSD = false
      EXTENSION_ZCMP = false
      EXTENSION_ZIFENCEI = false
      EXTENSION_ZILSD = false
      EXTENSION_XH3BEXTM = false
      EXTENSION_XH3IRQ = false
      EXTENSION_XH3PMPM = false
      EXTENSION_XH3POWER = false
      CSR_M_MANDATORY = true
      CSR_M_TRAP = true
      CSR_COUNTER = false
      U_MODE = false
      PMP_REGIONS = 0
      PMP_GRAIN = 0
      PMP_MATCH_NAPOT = true
      PMP_MATCH_TOR = false
      PMP_HARDWIRED = []
      PMP_HARDWIRED_ADDR = []
      PMP_HARDWIRED_CFG = []
      DEBUG_SUPPORT = false
      BREAKPOINT_TRIGGERS = 0
      NUM_IRQS = 1
      IRQ_PRIORITY_BITS = 0
      IRQ_INPUT_BYPASS = [ false ]
      MVENDORID_VAL = 0x0UL
      MCONFIGPTR_VAL = 0x0UL
      REDUCED_BYPASS = false
      MULDIV_UNROLL = 1
      MUL_FAST = false
      MUL_FASTER = false
      MULH_FAST = false
      FAST_BRANCHCMP = true
      RESET_REGFILE = false
      BRANCH_PREDICTOR = false
      MTVEC_WMASK = 0xfffffffdUL }

/// So many PMP regions, none of them hardwired, which is what every
/// configuration here has.
let private pmpRegions (regions: int) (config: Config) =
    { config with
        PMP_REGIONS = regions
        PMP_HARDWIRED = List.replicate regions false
        PMP_HARDWIRED_ADDR = List.replicate regions 0UL
        PMP_HARDWIRED_CFG = List.replicate regions 0UL }

/// Upstream's `test/sim/tb_common/hdl/config_default.vh`: nearly everything on.
let upstreamDefault =
    { defaults with
        RESET_VECTOR = 0x80000040UL
        MTVEC_INIT = 0x80000000UL
        EXTENSION_ZBA = true
        EXTENSION_ZBB = true
        EXTENSION_ZBC = true
        EXTENSION_ZBKB = true
        EXTENSION_ZBKX = true
        EXTENSION_ZBS = true
        EXTENSION_ZCB = true
        EXTENSION_ZCLSD = true
        EXTENSION_ZCMP = true
        EXTENSION_ZIFENCEI = true
        EXTENSION_ZILSD = true
        EXTENSION_XH3BEXTM = true
        EXTENSION_XH3IRQ = true
        EXTENSION_XH3PMPM = true
        EXTENSION_XH3POWER = true
        CSR_COUNTER = true
        U_MODE = true
        PMP_MATCH_TOR = true
        DEBUG_SUPPORT = true
        BREAKPOINT_TRIGGERS = 4
        NUM_IRQS = 32
        IRQ_PRIORITY_BITS = 4
        IRQ_INPUT_BYPASS = List.replicate 32 false
        MVENDORID_VAL = 0xdeadbeefUL
        MCONFIGPTR_VAL = 0x9abcdef0UL
        MULDIV_UNROLL = 2
        MUL_FAST = true
        MUL_FASTER = true
        MULH_FAST = true
        RESET_REGFILE = true
        BRANCH_PREDICTOR = true }
    |> pmpRegions 4

/// `config_late_mul.vh`.
let upstreamLateMul =
    { upstreamDefault with
        MULDIV_UNROLL = 1
        MUL_FASTER = false
        MULH_FAST = false }

/// `config_default_rve.vh`.
let upstreamDefaultRve = { upstreamDefault with EXTENSION_E = true }

/// `config_pmpfull.vh`, which upstream's riscv-arch-test run is built with.
let upstreamPmpFull = upstreamDefault |> pmpRegions 16

/// `config_min_debug.vh`.
let upstreamMinDebug =
    { upstreamDefault with
        EXTENSION_A = false
        EXTENSION_C = false
        EXTENSION_M = false
        EXTENSION_ZBA = false
        EXTENSION_ZBB = false
        EXTENSION_ZBC = false
        EXTENSION_ZBKB = false
        EXTENSION_ZBKX = false
        EXTENSION_ZBS = false
        EXTENSION_ZCB = false
        EXTENSION_ZCLSD = false
        EXTENSION_ZCMP = false
        EXTENSION_ZIFENCEI = false
        EXTENSION_ZILSD = false
        EXTENSION_XH3BEXTM = false
        EXTENSION_XH3IRQ = false
        EXTENSION_XH3PMPM = false
        EXTENSION_XH3POWER = false
        CSR_COUNTER = false
        PMP_MATCH_TOR = false
        BREAKPOINT_TRIGGERS = 0
        IRQ_PRIORITY_BITS = 0
        REDUCED_BYPASS = true
        MULDIV_UNROLL = 1
        MUL_FAST = false
        MUL_FASTER = false
        MULH_FAST = false
        FAST_BRANCHCMP = false
        BRANCH_PREDICTOR = false }

/// `config_min.vh`.
let upstreamMin =
    { upstreamMinDebug with
        CSR_M_MANDATORY = false
        CSR_M_TRAP = false
        U_MODE = false
        DEBUG_SUPPORT = false
        BREAKPOINT_TRIGGERS = 4 }
    |> pmpRegions 0

/// RV32I as `reference/riscv/bench_hazard3.v` builds it with `MULTIPLY` 0: the
/// core whose area and cycles `hdl/Warp11.Forth/BENCHMARKS.md` has on record.
let benchRv32i =
    { defaults with
        EXTENSION_A = false
        EXTENSION_C = false
        EXTENSION_M = false
        CSR_M_MANDATORY = false
        CSR_M_TRAP = false
        BRANCH_PREDICTOR = true }

/// The same with `MULTIPLY` 1: RV32IM, the product in one cycle.
let benchRv32im =
    { benchRv32i with
        EXTENSION_M = true
        MUL_FAST = true
        MULH_FAST = true }

/// Every configuration the port is checked at, by the name its checks go
/// under: the defaults of `hazard3_config.vh`, upstream's test configurations
/// (as `test/sim/test.yml` names them) and the benchmarks' two.
let configurations =
    [ "config_vh", defaults
      "default", upstreamDefault
      "late_mul", upstreamLateMul
      "default_rve", upstreamDefaultRve
      "pmpfull", upstreamPmpFull
      "min", upstreamMin
      "min_debug", upstreamMinDebug
      "bench_rv32i", benchRv32i
      "bench_rv32im", benchRv32im ]

/// The configuration as the parameters an instance of an upstream module is
/// given, each a name and its value as Verilog.
let verilogParameters (config: Config) : (string * string) list =
    let flag (value: bool) = if value then "1" else "0"
    let word (value: uint64) = $"32'h%08x{value}"

    let vector (elementBits: int) (elements: uint64 list) =
        match elements with
        | [] -> $"%d{elementBits}'h0"
        | _ ->
            let digits = (elementBits + 3) / 4

            let parts =
                elements
                |> List.rev
                |> List.map (fun element -> string elementBits + "'h" + element.ToString("x" + string digits))

            "{" + String.concat ", " parts + "}"

    let bits (elements: bool list) = vector 1 [ for element in elements -> if element then 1UL else 0UL ]

    [ "RESET_VECTOR", word config.RESET_VECTOR
      "MTVEC_INIT", word config.MTVEC_INIT
      "EXTENSION_A", flag config.EXTENSION_A
      "EXTENSION_C", flag config.EXTENSION_C
      "EXTENSION_E", flag config.EXTENSION_E
      "EXTENSION_M", flag config.EXTENSION_M
      "EXTENSION_ZBA", flag config.EXTENSION_ZBA
      "EXTENSION_ZBB", flag config.EXTENSION_ZBB
      "EXTENSION_ZBC", flag config.EXTENSION_ZBC
      "EXTENSION_ZBKB", flag config.EXTENSION_ZBKB
      "EXTENSION_ZBKX", flag config.EXTENSION_ZBKX
      "EXTENSION_ZBS", flag config.EXTENSION_ZBS
      "EXTENSION_ZCB", flag config.EXTENSION_ZCB
      "EXTENSION_ZCLSD", flag config.EXTENSION_ZCLSD
      "EXTENSION_ZCMP", flag config.EXTENSION_ZCMP
      "EXTENSION_ZIFENCEI", flag config.EXTENSION_ZIFENCEI
      "EXTENSION_ZILSD", flag config.EXTENSION_ZILSD
      "EXTENSION_XH3BEXTM", flag config.EXTENSION_XH3BEXTM
      "EXTENSION_XH3IRQ", flag config.EXTENSION_XH3IRQ
      "EXTENSION_XH3PMPM", flag config.EXTENSION_XH3PMPM
      "EXTENSION_XH3POWER", flag config.EXTENSION_XH3POWER
      "CSR_M_MANDATORY", flag config.CSR_M_MANDATORY
      "CSR_M_TRAP", flag config.CSR_M_TRAP
      "CSR_COUNTER", flag config.CSR_COUNTER
      "U_MODE", flag config.U_MODE
      "PMP_REGIONS", string config.PMP_REGIONS
      "PMP_GRAIN", string config.PMP_GRAIN
      "PMP_MATCH_NAPOT", flag config.PMP_MATCH_NAPOT
      "PMP_MATCH_TOR", flag config.PMP_MATCH_TOR
      "PMP_HARDWIRED", bits config.PMP_HARDWIRED
      "PMP_HARDWIRED_ADDR", vector 32 config.PMP_HARDWIRED_ADDR
      "PMP_HARDWIRED_CFG", vector 8 config.PMP_HARDWIRED_CFG
      "DEBUG_SUPPORT", flag config.DEBUG_SUPPORT
      "BREAKPOINT_TRIGGERS", string config.BREAKPOINT_TRIGGERS
      "NUM_IRQS", string config.NUM_IRQS
      "IRQ_PRIORITY_BITS", string config.IRQ_PRIORITY_BITS
      "IRQ_INPUT_BYPASS", bits config.IRQ_INPUT_BYPASS
      "MVENDORID_VAL", word config.MVENDORID_VAL
      "MCONFIGPTR_VAL", word config.MCONFIGPTR_VAL
      "REDUCED_BYPASS", flag config.REDUCED_BYPASS
      "MULDIV_UNROLL", string config.MULDIV_UNROLL
      "MUL_FAST", flag config.MUL_FAST
      "MUL_FASTER", flag config.MUL_FASTER
      "MULH_FAST", flag config.MULH_FAST
      "FAST_BRANCHCMP", flag config.FAST_BRANCHCMP
      "RESET_REGFILE", flag config.RESET_REGFILE
      "BRANCH_PREDICTOR", flag config.BRANCH_PREDICTOR
      "MTVEC_WMASK", word config.MTVEC_WMASK ]
