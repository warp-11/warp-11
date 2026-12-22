// Copyright (C) 2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_csr_addr.vh from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
[<AutoOpen>]
module Warp11.Hazard3.CsrAddr

// List of addresses for CSRs implemented by Hazard3, including custom CSRs.

// ----------------------------------------------------------------------------
// M-mode CSRs

// Machine Information Registers (RO)
let MVENDORID = 0xf11UL // Vendor ID.
let MARCHID = 0xf12UL // Architecture ID.
let MIMPID = 0xf13UL // Implementation ID.
let MHARTID = 0xf14UL // Hardware thread ID.
let MCONFIGPTR = 0xf15UL // Pointer to configuration data structure.

// Machine Trap Setup (RW)
let MSTATUS = 0x300UL // Machine status register.
let MSTATUSH = 0x310UL // As of priv-1.12 this must be present even if tied 0.
let MISA = 0x301UL // ISA and extensions
let MEDELEG = 0x302UL // Machine exception delegation register.
let MIDELEG = 0x303UL // Machine interrupt delegation register.
let MIE = 0x304UL // Machine interrupt-enable register.
let MTVEC = 0x305UL // Machine trap-handler base address.
let MCOUNTEREN = 0x306UL // Machine counter enable.

// Machine Trap Handling (RW)
let MSCRATCH = 0x340UL // Scratch register for machine trap handlers.
let MEPC = 0x341UL // Machine exception program counter.
let MCAUSE = 0x342UL // Machine trap cause.
let MTVAL = 0x343UL // Machine bad address or instruction.
let MIP = 0x344UL // Machine interrupt pending.

// Machine Memory Protection (RW)
let PMPCFG0 = 0x3a0UL // Physical memory protection configuration.
let PMPCFG1 = 0x3a1UL // Physical memory protection configuration, RV32 only.
let PMPCFG2 = 0x3a2UL // Physical memory protection configuration.
let PMPCFG3 = 0x3a3UL // Physical memory protection configuration, RV32 only.
let PMPADDR0 = 0x3b0UL // Physical memory protection address register.
let PMPADDR1 = 0x3b1UL // ...
let PMPADDR2 = 0x3b2UL
let PMPADDR3 = 0x3b3UL
let PMPADDR4 = 0x3b4UL
let PMPADDR5 = 0x3b5UL
let PMPADDR6 = 0x3b6UL
let PMPADDR7 = 0x3b7UL
let PMPADDR8 = 0x3b8UL
let PMPADDR9 = 0x3b9UL
let PMPADDR10 = 0x3baUL
let PMPADDR11 = 0x3bbUL
let PMPADDR12 = 0x3bcUL
let PMPADDR13 = 0x3bdUL
let PMPADDR14 = 0x3beUL
let PMPADDR15 = 0x3bfUL

let MSECCFG = 0x747UL
let MSECCFGH = 0x757UL

// Performance counters (RW)
let MCYCLE = 0xb00UL // Raw cycles since start of day
let MINSTRET = 0xb02UL // Instruction retire count since start of day
let MHPMCOUNTER3 = 0xb03UL // WARL (we tie to 0)
let MHPMCOUNTER4 = 0xb04UL // WARL (we tie to 0)
let MHPMCOUNTER5 = 0xb05UL // WARL (we tie to 0)
let MHPMCOUNTER6 = 0xb06UL // WARL (we tie to 0)
let MHPMCOUNTER7 = 0xb07UL // WARL (we tie to 0)
let MHPMCOUNTER8 = 0xb08UL // WARL (we tie to 0)
let MHPMCOUNTER9 = 0xb09UL // WARL (we tie to 0)
let MHPMCOUNTER10 = 0xb0aUL // WARL (we tie to 0)
let MHPMCOUNTER11 = 0xb0bUL // WARL (we tie to 0)
let MHPMCOUNTER12 = 0xb0cUL // WARL (we tie to 0)
let MHPMCOUNTER13 = 0xb0dUL // WARL (we tie to 0)
let MHPMCOUNTER14 = 0xb0eUL // WARL (we tie to 0)
let MHPMCOUNTER15 = 0xb0fUL // WARL (we tie to 0)
let MHPMCOUNTER16 = 0xb10UL // WARL (we tie to 0)
let MHPMCOUNTER17 = 0xb11UL // WARL (we tie to 0)
let MHPMCOUNTER18 = 0xb12UL // WARL (we tie to 0)
let MHPMCOUNTER19 = 0xb13UL // WARL (we tie to 0)
let MHPMCOUNTER20 = 0xb14UL // WARL (we tie to 0)
let MHPMCOUNTER21 = 0xb15UL // WARL (we tie to 0)
let MHPMCOUNTER22 = 0xb16UL // WARL (we tie to 0)
let MHPMCOUNTER23 = 0xb17UL // WARL (we tie to 0)
let MHPMCOUNTER24 = 0xb18UL // WARL (we tie to 0)
let MHPMCOUNTER25 = 0xb19UL // WARL (we tie to 0)
let MHPMCOUNTER26 = 0xb1aUL // WARL (we tie to 0)
let MHPMCOUNTER27 = 0xb1bUL // WARL (we tie to 0)
let MHPMCOUNTER28 = 0xb1cUL // WARL (we tie to 0)
let MHPMCOUNTER29 = 0xb1dUL // WARL (we tie to 0)
let MHPMCOUNTER30 = 0xb1eUL // WARL (we tie to 0)
let MHPMCOUNTER31 = 0xb1fUL // WARL (we tie to 0)

let MCYCLEH = 0xb80UL // High halves of each counter
let MINSTRETH = 0xb82UL
let MHPMCOUNTER3H = 0xb83UL
let MHPMCOUNTER4H = 0xb84UL
let MHPMCOUNTER5H = 0xb85UL
let MHPMCOUNTER6H = 0xb86UL
let MHPMCOUNTER7H = 0xb87UL
let MHPMCOUNTER8H = 0xb88UL
let MHPMCOUNTER9H = 0xb89UL
let MHPMCOUNTER10H = 0xb8aUL
let MHPMCOUNTER11H = 0xb8bUL
let MHPMCOUNTER12H = 0xb8cUL
let MHPMCOUNTER13H = 0xb8dUL
let MHPMCOUNTER14H = 0xb8eUL
let MHPMCOUNTER15H = 0xb8fUL
let MHPMCOUNTER16H = 0xb90UL
let MHPMCOUNTER17H = 0xb91UL
let MHPMCOUNTER18H = 0xb92UL
let MHPMCOUNTER19H = 0xb93UL
let MHPMCOUNTER20H = 0xb94UL
let MHPMCOUNTER21H = 0xb95UL
let MHPMCOUNTER22H = 0xb96UL
let MHPMCOUNTER23H = 0xb97UL
let MHPMCOUNTER24H = 0xb98UL
let MHPMCOUNTER25H = 0xb99UL
let MHPMCOUNTER26H = 0xb9aUL
let MHPMCOUNTER27H = 0xb9bUL
let MHPMCOUNTER28H = 0xb9cUL
let MHPMCOUNTER29H = 0xb9dUL
let MHPMCOUNTER30H = 0xb9eUL
let MHPMCOUNTER31H = 0xb9fUL

let MCOUNTINHIBIT = 0x320UL // Count inhibit register for mcycle/minstret
let MHPMEVENT3 = 0x323UL // WARL (we tie to 0)
let MHPMEVENT4 = 0x324UL // WARL (we tie to 0)
let MHPMEVENT5 = 0x325UL // WARL (we tie to 0)
let MHPMEVENT6 = 0x326UL // WARL (we tie to 0)
let MHPMEVENT7 = 0x327UL // WARL (we tie to 0)
let MHPMEVENT8 = 0x328UL // WARL (we tie to 0)
let MHPMEVENT9 = 0x329UL // WARL (we tie to 0)
let MHPMEVENT10 = 0x32aUL // WARL (we tie to 0)
let MHPMEVENT11 = 0x32bUL // WARL (we tie to 0)
let MHPMEVENT12 = 0x32cUL // WARL (we tie to 0)
let MHPMEVENT13 = 0x32dUL // WARL (we tie to 0)
let MHPMEVENT14 = 0x32eUL // WARL (we tie to 0)
let MHPMEVENT15 = 0x32fUL // WARL (we tie to 0)
let MHPMEVENT16 = 0x330UL // WARL (we tie to 0)
let MHPMEVENT17 = 0x331UL // WARL (we tie to 0)
let MHPMEVENT18 = 0x332UL // WARL (we tie to 0)
let MHPMEVENT19 = 0x333UL // WARL (we tie to 0)
let MHPMEVENT20 = 0x334UL // WARL (we tie to 0)
let MHPMEVENT21 = 0x335UL // WARL (we tie to 0)
let MHPMEVENT22 = 0x336UL // WARL (we tie to 0)
let MHPMEVENT23 = 0x337UL // WARL (we tie to 0)
let MHPMEVENT24 = 0x338UL // WARL (we tie to 0)
let MHPMEVENT25 = 0x339UL // WARL (we tie to 0)
let MHPMEVENT26 = 0x33aUL // WARL (we tie to 0)
let MHPMEVENT27 = 0x33bUL // WARL (we tie to 0)
let MHPMEVENT28 = 0x33cUL // WARL (we tie to 0)
let MHPMEVENT29 = 0x33dUL // WARL (we tie to 0)
let MHPMEVENT30 = 0x33eUL // WARL (we tie to 0)
let MHPMEVENT31 = 0x33fUL // WARL (we tie to 0)

// Other standard M-mode CSRs:
let MENVCFG = 0x30aUL
let MENVCFGH = 0x31aUL

// Custom M-mode CSRs:
let PMPCFGM0 = 0xbd0UL // Make PMP regions M-mode without locking
//                              bd1  // (reserved for >32 regions)

let MEIEA = 0xbe0UL // External interrupt pending array
let MEIPA = 0xbe1UL // External interrupt enable array
let MEIFA = 0xbe2UL // External interrupt force array
let MEIPRA = 0xbe3UL // External interrupt priority array
let MEINEXT = 0xbe4UL // Next external interrupt
let MEICONTEXT = 0xbe5UL // External interrupt context register

let MSLEEP = 0xbf0UL // M-mode sleep control register
let H3MISA = 0xbf1UL // Hazard3 M-mode ISA identification register

// ----------------------------------------------------------------------------
// U-mode CSRs

// Read-only aliases of M-mode counter CSRs:
let CYCLE = 0xc00UL
let TIME = 0xc01UL
let INSTRET = 0xc02UL
let CYCLEH = 0xc80UL
let TIMEH = 0xc81UL
let INSTRETH = 0xc82UL

// Custom U-mode CSRs
let SLEEP = 0x8f0UL // U-mode subset of M-mode sleep control

// ----------------------------------------------------------------------------
// Trigger Module

let TSELECT = 0x7a0UL
let TDATA1 = 0x7a1UL
let TDATA2 = 0x7a2UL
let TDATA3 = 0x7a3UL
let TINFO = 0x7a4UL
let TCONTROL = 0x7a5UL
let MCONTEXT = 0x7a8UL

// ----------------------------------------------------------------------------
// D-mode CSRs

let DCSR = 0x7b0UL
let DPC = 0x7b1UL
let DMDATA0 = 0xbffUL // Custom read/write
