// Copyright (C) 2021-2022 Luke Wren
// SPDX-License-Identifier: Apache-2.0
//
// A translation into Warp 11 of hdl/arith/hazard3_alu.v from Hazard3
// (https://github.com/Wren6991/Hazard3), commit 8af992930f71a69b0e06c38734c1094f41a05ca0.
module Warp11.Hazard3.Alu

open Warp11

type Io =
    { aluop: Expr
      funct7_32b: Expr
      funct3_32b: Expr
      op_a: Expr
      op_b: Expr
      result: Expr
      cmp: Expr }

let hazard3_alu (config: Config) =
    defModule
        "hazard3_alu"
        (fun p ->
            { aluop = p.inPort "aluop" W_ALUOP
              funct7_32b = p.inPort "funct7_32b" 7
              funct3_32b = p.inPort "funct3_32b" 3
              op_a = p.inPort "op_a" W_DATA
              op_b = p.inPort "op_b" W_DATA
              result = p.outPort "result" W_DATA
              cmp = p.outPort "cmp" 1 })
        (fun (io: Io) ->
            let aluop = io.aluop
            let op_a = io.op_a
            let op_b = io.op_b
            let funct3_32b (bit: int) = slice bit bit io.funct3_32b
            let sign value = slice (W_DATA - 1) (W_DATA - 1) value
            let zeroExtended (value: Expr) = cat (lit 0UL (W_DATA - width value)) value

            // An operation that an extension brings is an operation only where
            // the configuration has the extension.
            let is (enabled: bool) (operation: uint64) = if enabled then eq aluop operation else lit 0UL 1

            // ----------------------------------------------------------------
            // Fiddle around with add/sub, comparisons etc (all related).

            let sub = wireBit "sub"
            bnot (eq aluop ALUOP_ADD ||| is config.EXTENSION_ZBA ALUOP_SHXADD) ==> sub

            let inv_op_b = wireBit "inv_op_b"

            sub &&& bnot (eq aluop ALUOP_AND ||| eq aluop ALUOP_OR ||| eq aluop ALUOP_XOR ||| eq aluop ALUOP_RS2)
            ==> inv_op_b

            let op_a_shifted = wire "op_a_shifted" W_DATA
            let shiftedBy (by: int) = cat (slice (W_DATA - 1 - by) 0 op_a) (lit 0UL by)

            if config.EXTENSION_ZBA then
                mux
                    (eq aluop ALUOP_SHXADD)
                    (mux (bnot (funct3_32b 2)) (shiftedBy 1) (mux (bnot (funct3_32b 1)) (shiftedBy 2) (shiftedBy 3)))
                    op_a
                ==> op_a_shifted
            else
                op_a ==> op_a_shifted

            let op_b_inv = wire "op_b_inv" W_DATA
            op_b ^^^ fill W_DATA inv_op_b ==> op_b_inv

            let sum = wire "sum" W_DATA
            op_a_shifted + op_b_inv + zeroExtended sub ==> sum

            let op_xor = wire "op_xor" W_DATA
            op_a ^^^ op_b ==> op_xor

            let cmp_is_unsigned = wireBit "cmp_is_unsigned"

            eq aluop ALUOP_LTU ||| is config.EXTENSION_ZBB ALUOP_MAXU ||| is config.EXTENSION_ZBB ALUOP_MINU
            ==> cmp_is_unsigned

            let lt = wireBit "lt"
            mux (eq (sign op_a) (sign op_b)) (sign sum) (mux cmp_is_unsigned (sign op_b) (sign op_a)) ==> lt

            mux (eq aluop ALUOP_SUB) (anyBitSet op_xor) lt ==> io.cmp

            // ----------------------------------------------------------------
            // Separate units for shift, ctz etc

            let shift_dout = wire "shift_dout" W_DATA
            let shift_right_nleft = wireBit "shift_right_nleft"

            eq aluop ALUOP_SRL
            ||| eq aluop ALUOP_SRA
            ||| is config.EXTENSION_ZBB ALUOP_ROR
            ||| is config.EXTENSION_ZBS ALUOP_BEXT
            ||| is config.EXTENSION_XH3BEXTM ALUOP_BEXTM
            ==> shift_right_nleft

            let shift_arith = wireBit "shift_arith"
            eq aluop ALUOP_SRA ==> shift_arith

            let shift_rotate = wireBit "shift_rotate"
            is config.EXTENSION_ZBB ALUOP_ROR ||| is config.EXTENSION_ZBB ALUOP_ROL ==> shift_rotate

            let shifter = (ShiftBarrel.hazard3_shift_barrel config).NewNamed "shifter"
            op_a ==> shifter.din
            slice (W_SHAMT - 1) 0 op_b ==> shifter.shamt
            shift_right_nleft ==> shifter.right_nleft
            shift_rotate ==> shifter.rotate
            shift_arith ==> shifter.arith
            shifter.dout ==> shift_dout

            let op_a_rev = wire "op_a_rev" W_DATA
            reverse op_a ==> op_a_rev

            // What the bit-manipulation extensions add is built only where one
            // of them is on. Upstream writes it all and leaves what is unused
            // for synthesis to drop.

            // "leading" means starting at MSB. This is an LSB-first priority
            // encoder, so "leading" is reversed and "trailing" is not.
            let ctz_clz () =
                let ctz_search_mask = wire "ctz_search_mask" W_DATA
                mux (eq aluop ALUOP_CLZ) op_a_rev op_a ==> ctz_search_mask

                let ctz_priority_encode =
                    (PriorityEncode.hazard3_priority_encode W_DATA false).NewNamed "ctz_priority_encode"

                ctz_search_mask ==> ctz_priority_encode.req
                // Special case: all-zeroes returns XLEN
                let ctz_clz = wire "ctz_clz" (W_SHAMT + 1)
                cat (bnot (anyBitSet op_a)) ctz_priority_encode.gnt ==> ctz_clz
                ctz_clz

            let cpop () =
                let cpop = wire "cpop" (W_SHAMT + 1)

                [ 0 .. W_DATA - 1 ]
                |> List.fold (fun count i -> count + cat (lit 0UL W_SHAMT) (slice i i op_a)) (lit 0UL (W_SHAMT + 1))
                ==> cpop

                cpop

            // funct3: 1=clmul, 2=clmulr, 3=clmulh, never 0.
            let clmul () =
                let clmul64 = wire "clmul64" (2 * W_DATA)

                [ for i in 0 .. W_DATA - 1 ->
                      let shifted =
                          if i = 0 then
                              cat (lit 0UL W_DATA) op_a
                          else
                              cat (cat (lit 0UL (W_DATA - i)) op_a) (lit 0UL i)

                      shifted &&& fill (2 * W_DATA) (slice i i op_b) ]
                |> List.reduce (^^^)
                ==> clmul64

                mux (bnot (funct3_32b 1)) (slice 31 0 clmul64) (mux (bnot (funct3_32b 0)) (slice 62 31 clmul64) (slice 63 32 clmul64))

            let bitOf (index: int) = slice index index op_a
            // Alternate high/low halves
            let zip () = catAll [ for i in W_DATA - 1 .. -1 .. 0 -> bitOf (((i &&& 1) <<< 4) ||| (i >>> 1)) ]
            // All even then all odd
            let unzip () = catAll [ for i in W_DATA - 1 .. -1 .. 0 -> bitOf (((i &&& 15) <<< 1) ||| (i >>> 4)) ]

            let xperm8 () =
                catAll
                    [ for i in W_DATA - 8 .. -8 .. 0 ->
                          mux
                              (anyBitSet (slice (i + 7) (i + 2) op_b))
                              (lit 0UL 8)
                              (selectIndexed (slice (i + 1) i op_b) [ for part in 0..3 -> slice (8 * part + 7) (8 * part) op_a ]) ]

            let xperm4 () =
                catAll
                    [ for i in W_DATA - 4 .. -4 .. 0 ->
                          mux
                              (slice (i + 3) (i + 3) op_b)
                              (lit 0UL 4)
                              (selectIndexed (slice (i + 2) i op_b) [ for part in 0..7 -> slice (4 * part + 3) (4 * part) op_a ]) ]

            // ----------------------------------------------------------------
            // Output mux, with simple operations inline

            // iCE40: We can implement all bitwise ops with 1 LUT4/bit total,
            // since each result bit uses only two operand bits. Much better
            // than feeding each into main mux tree. Doesn't matter for big-LUT
            // FPGAs or for implementations with bitmanip extensions enabled.

            let bitwise = wire "bitwise" W_DATA

            let bitwiseOf =
                dict
                    [ ALUOP_AND &&& 3UL, op_a &&& op_b_inv
                      ALUOP_OR &&& 3UL, op_a ||| op_b_inv
                      ALUOP_XOR &&& 3UL, op_a ^^^ op_b_inv
                      ALUOP_RS2 &&& 3UL, op_b_inv ]

            selectIndexed (slice 1 0 aluop) [ for low in 0UL .. 3UL -> bitwiseOf[low] ] ==> bitwise

            let zbs_mask () =
                let zbs_mask = wire "zbs_mask" W_DATA
                catAll [ for i in W_DATA - 1 .. -1 .. 0 -> eq (slice (W_SHAMT - 1) 0 op_b) (uint64 i) ] ==> zbs_mask
                zbs_mask

            let ltWord = zeroExtended lt
            let aOrZbb = config.EXTENSION_A || config.EXTENSION_ZBB

            // Upstream's casez over the extensions and the operation: an arm is
            // here where its extension is, and no two arms have one operation.
            let arms (enabled: bool) (values: unit -> (uint64 * Expr) list) = if enabled then values () else []

            let results =
                List.concat
                    [ // Base ISA
                      [ ALUOP_ADD, sum
                        ALUOP_SUB, sum
                        ALUOP_LT, ltWord
                        ALUOP_LTU, ltWord
                        ALUOP_SRL, shift_dout
                        ALUOP_SRA, shift_dout
                        ALUOP_SLL, shift_dout ]
                      // A or Zbb
                      arms aOrZbb (fun () ->
                          [ ALUOP_MAX, mux lt op_b op_a
                            ALUOP_MIN, mux lt op_a op_b
                            ALUOP_MAXU, mux lt op_b op_a
                            ALUOP_MINU, mux lt op_a op_b ])
                      // Zba
                      arms config.EXTENSION_ZBA (fun () -> [ ALUOP_SHXADD, sum ])
                      // Zbb
                      arms config.EXTENSION_ZBB (fun () ->
                          let ctz_clz = zeroExtended (ctz_clz ())
                          let byte (index: int) = slice (8 * index + 7) (8 * index) op_a

                          [ ALUOP_ANDN, bitwise
                            ALUOP_ORN, bitwise
                            ALUOP_XNOR, bitwise
                            ALUOP_CLZ, ctz_clz
                            ALUOP_CTZ, ctz_clz
                            ALUOP_CPOP, zeroExtended (cpop ())
                            ALUOP_SEXT_B, cat (fill (W_DATA - 8) (slice 7 7 op_a)) (slice 7 0 op_a)
                            ALUOP_SEXT_H, cat (fill (W_DATA - 16) (slice 15 15 op_a)) (slice 15 0 op_a)
                            ALUOP_ZEXT_H, zeroExtended (slice 15 0 op_a)
                            ALUOP_ORC_B, catAll [ for index in 3..-1..0 -> fill 8 (anyBitSet (byte index)) ]
                            ALUOP_REV8, catAll [ for index in 0..3 -> byte index ]
                            ALUOP_ROL, shift_dout
                            ALUOP_ROR, shift_dout ])
                      // Zbc
                      arms config.EXTENSION_ZBC (fun () -> [ ALUOP_CLMUL, clmul () ])
                      // Zbs
                      arms config.EXTENSION_ZBS (fun () ->
                          let zbs_mask = zbs_mask ()

                          [ ALUOP_BCLR, op_a &&& bnot zbs_mask
                            ALUOP_BSET, op_a ||| zbs_mask
                            ALUOP_BINV, op_a ^^^ zbs_mask
                            ALUOP_BEXT, zeroExtended (slice 0 0 shift_dout) ])
                      // Zbkb
                      arms config.EXTENSION_ZBKB (fun () ->
                          let reversedByte (index: int) = slice (8 * index + 7) (8 * index) op_a_rev

                          [ ALUOP_PACK, cat (slice 15 0 op_b) (slice 15 0 op_a)
                            ALUOP_PACKH, zeroExtended (cat (slice 7 0 op_b) (slice 7 0 op_a))
                            ALUOP_BREV8, catAll [ for index in 0..3 -> reversedByte index ]
                            ALUOP_UNZIP, unzip ()
                            ALUOP_ZIP, zip () ])
                      // Zbkx
                      arms config.EXTENSION_ZBKX (fun () -> [ ALUOP_XPERM, mux (funct3_32b 2) (xperm8 ()) (xperm4 ()) ])
                      // Xh3bextm: the low bits, one more than funct7_32b[3:1] says
                      arms config.EXTENSION_XH3BEXTM (fun () ->
                          let kept =
                              selectIndexed
                                  (slice 3 1 io.funct7_32b)
                                  [ for size in 0..7 -> lit (~~~(0xfeUL <<< size) &&& 0xffUL) 8 ]

                          [ ALUOP_BEXTM, shift_dout &&& zeroExtended kept ]) ]

            selectFirst bitwise [ for operation, value in results -> eq aluop operation, value ] ==> io.result)
