// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/hazard3_width_const.vh and hdl/hazard3_ops.vh from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
[<AutoOpen>]
module Warp11.Hazard3.Ops

// These really ought to be localparams, but are occasionally needed for
// passing flags around between modules, so are made available as parameters
// instead. It's ugly, but better scope hygiene than the preprocessor. These
// parameters should not be changed from their default values.

let W_REGADDR = 5

let W_ALUOP = 6
let W_ALUSRC = 1
let W_MEMOP = 5
let W_BCOND = 2
let W_SHAMT = 5

let W_EXCEPT = 4
let W_MULOP = 3

// hazard3_config.vh: "Do not modify".
let W_ADDR = 32
let W_DATA = 32

// ALU operation selectors

let ALUOP_ADD = 0x00UL
let ALUOP_SUB = 0x01UL
let ALUOP_LT = 0x02UL
let ALUOP_LTU = 0x04UL
let ALUOP_AND = 0x06UL
let ALUOP_OR = 0x07UL
let ALUOP_XOR = 0x08UL
let ALUOP_SRL = 0x09UL
let ALUOP_SRA = 0x0aUL
let ALUOP_SLL = 0x0bUL
let ALUOP_MULDIV = 0x0cUL
let ALUOP_RS2 = 0x0dUL // differs from AND/OR/XOR in [1:0]
// Bitmanip ALU operations (some also used by AMOs):
let ALUOP_SHXADD = 0x20UL
let ALUOP_CLZ = 0x23UL
let ALUOP_CPOP = 0x24UL
let ALUOP_CTZ = 0x25UL
let ALUOP_ANDN = 0x26UL // Same LSBs as non-inverted
let ALUOP_ORN = 0x27UL // Same LSBs as non-inverted
let ALUOP_XNOR = 0x28UL // Same LSBs as non-inverted
let ALUOP_MAX = 0x29UL
let ALUOP_MAXU = 0x2aUL
let ALUOP_MIN = 0x2bUL
let ALUOP_MINU = 0x2cUL
let ALUOP_ORC_B = 0x2dUL
let ALUOP_REV8 = 0x2eUL
let ALUOP_ROL = 0x2fUL
let ALUOP_ROR = 0x30UL
let ALUOP_SEXT_B = 0x31UL
let ALUOP_SEXT_H = 0x32UL
let ALUOP_ZEXT_H = 0x33UL

let ALUOP_CLMUL = 0x34UL

let ALUOP_BCLR = 0x35UL
let ALUOP_BEXT = 0x36UL
let ALUOP_BINV = 0x37UL
let ALUOP_BSET = 0x38UL

let ALUOP_PACK = 0x39UL
let ALUOP_PACKH = 0x3aUL
let ALUOP_BREV8 = 0x3bUL
let ALUOP_ZIP = 0x3cUL
let ALUOP_UNZIP = 0x3dUL

let ALUOP_BEXTM = 0x3eUL

let ALUOP_XPERM = 0x3fUL

// Parameters to control ALU input muxes. Bypass mux paths are
// controlled by X, so D has no parameters to choose these.

let ALUSRCA_RS1 = 0x0UL
let ALUSRCA_PC = 0x1UL

let ALUSRCB_RS2 = 0x0UL
let ALUSRCB_IMM = 0x1UL

let MEMOP_LW = 0x00UL
let MEMOP_LH = 0x01UL
let MEMOP_LB = 0x02UL
let MEMOP_LHU = 0x03UL
let MEMOP_LBU = 0x04UL
let MEMOP_SW = 0x05UL
let MEMOP_SH = 0x06UL
let MEMOP_SB = 0x07UL

let MEMOP_LR_W = 0x08UL
let MEMOP_SC_W = 0x09UL
let MEMOP_AMO = 0x0aUL
let MEMOP_NONE = 0x10UL

let BCOND_NEVER = 0x0UL
let BCOND_ALWAYS = 0x1UL
let BCOND_ZERO = 0x2UL
let BCOND_NZERO = 0x3UL

// CSR access types

let CSR_WTYPE_W = 0x0UL
let CSR_WTYPE_S = 0x1UL
let CSR_WTYPE_C = 0x2UL

// Exceptional condition signals which travel alongside (or instead of)
// instructions in the pipeline. These are speculative and can be flushed on
// e.g. branch mispredict. These mostly align with mcause values.

let EXCEPT_NONE = 0xfUL

let EXCEPT_INSTR_MISALIGN = 0x0UL
let EXCEPT_INSTR_FAULT = 0x1UL
let EXCEPT_INSTR_ILLEGAL = 0x2UL
let EXCEPT_EBREAK = 0x3UL
let EXCEPT_LOAD_ALIGN = 0x4UL
let EXCEPT_LOAD_FAULT = 0x5UL
let EXCEPT_STORE_ALIGN = 0x6UL
let EXCEPT_STORE_FAULT = 0x7UL
let EXCEPT_ECALL_U = 0x8UL
// MRET, Return from M-mode: not really an exception, but handled like one
let EXCEPT_MRET = 0xaUL
let EXCEPT_ECALL_M = 0xbUL
// spare: c
// spare: d
// REFETCH: flush and refetch sequentially-following instructions, e.g. on
// executing fence.i. Jumps from stage 3 to get ordering against L/S dphase.
let EXCEPT_REFETCH = 0xeUL

// Operations for M extension (these are just instr[14:12])

let M_OP_MUL = 0x0UL
let M_OP_MULH = 0x1UL
let M_OP_MULHSU = 0x2UL
let M_OP_MULHU = 0x3UL
let M_OP_DIV = 0x4UL
let M_OP_DIVU = 0x5UL
let M_OP_REM = 0x6UL
let M_OP_REMU = 0x7UL
