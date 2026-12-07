/// The programs the checks run: each a core kind, Forth text for it, and
/// what the result must be for any input.
module Warp11.Forth.Programs

open Warp11
open Warp11.Forth.Ports

/// Greatest common divisor by subtraction: loops, a branch, comparisons, a
/// call.
let gcdKind =
    { name = "ForthGcd"
      cellWidth = 16
      ports =
        [ StreamIn("pair", [ "a", unsignedInt 16; "b", unsignedInt 16 ])
          StreamOut("result", [ "divisor", unsignedInt 16 ]) ] }

let gcdSource =
    """
: gcd ( a b -- n )
  begin 2dup <> while
    2dup u< if swap then
    tuck -
  repeat drop ;

: main
  begin pair in gcd result out again ;
"""

/// A running sum of squares with a count: a socket, variables in the data
/// window, a signed field narrower than the cell, a two-field stream out.
let squaresKind =
    { name = "ForthSquares"
      cellWidth = 32
      ports =
        [ StreamIn("sample", [ "value", signedInt 12 ])
          Socket("multiply", [ "a", signedInt 32; "b", signedInt 32 ], ("product", signedInt 32))
          Window(dataWindow, 4, unsignedInt 32, ReadWrite)
          StreamOut("sum", [ "total", unsignedInt 32; "count", unsignedInt 16 ]) ] }

let squaresSource =
    """
variable total
variable count

: square ( n -- n ) dup * ;

: main
  0 total !  0 count !
  begin
    sample in square total @ + dup total !
    count @ 1+ dup count !
    sum out
  again ;
"""

/// Every operation and library word over a pair of cells, one result a
/// beat, in the order `operationsExpected` lists them.
let operationsKind (cellWidth: int) =
    { name = $"ForthOperations%d{cellWidth}"
      cellWidth = cellWidth
      ports =
        [ StreamIn("pair", [ "a", unsignedInt cellWidth; "b", unsignedInt cellWidth ])
          StreamOut("answer", [ "cell", unsignedInt cellWidth ]) ] }

let operationsSource =
    """
$12345 constant wide
-7 constant minus

: say ( n -- ) answer out ;

: binary ( a b -- )
  2dup + say   2dup - say   2dup and say   2dup or say   2dup xor say
  2dup = say   2dup < say   2dup u< say    2dup <> say   2dup > say
  2dup u> say  2dup min say 2dup max say   2drop ;

: unary ( a -- )
  dup invert say  dup 0= say   dup 2* say   dup 2/ say   dup u2/ say
  dup negate say  dup 1+ say   dup 1- say   dup 0< say   dup 0<> say
  abs say ;

: shuffles ( a b -- )
  2dup swap say say      2dup over say say say   2dup nip say
  2dup tuck say say say  2dup 7 rot say say say  2dup 7 -rot say say say
  2dup >r say r@ say r> say   2drop ;

: tests ( a b -- )
  over ?dup if say else 9 say then
  dup ?dup 0= if 8 say else say then
  nip begin 1- dup 3 and ?dup until say
  begin dup 3 and ?dup while drop 1- repeat say ;

: main
  begin
    pair in
    2dup binary  over unary  2dup shuffles  2dup tests
    2drop  wide say  minus say  true say  false say
  again ;
"""

/// What `operationsSource` must say for one pair, computed with ordinary
/// integers rather than the instruction set's own evaluator.
let operationsExpected (cellWidth: int) (a: uint64) (b: uint64) : uint64 list =
    let mask = if cellWidth = 64 then System.UInt64.MaxValue else (1UL <<< cellWidth) - 1UL
    let signed (cell: uint64) = (int64 (cell <<< (64 - cellWidth))) >>> (64 - cellWidth)
    let cell (value: int64) = uint64 value &&& mask
    let flag (condition: bool) = if condition then mask else 0UL
    let sa, sb = signed a, signed b

    let binary =
        [ cell (sa + sb); cell (sa - sb); a &&& b; a ||| b; a ^^^ b
          flag (a = b); flag (sa < sb); flag (a < b); flag (a <> b); flag (sa > sb)
          flag (a > b); cell (min sa sb); cell (max sa sb) ]

    let unary =
        [ ~~~a &&& mask; flag (a = 0UL); (a <<< 1) &&& mask; cell (sa >>> 1); a >>> 1
          cell (-sa); cell (sa + 1L); cell (sa - 1L); flag (sa < 0L); flag (a <> 0UL)
          cell (if sa < 0L then -sa else sa) ]

    let shuffles = [ a; b ] @ [ a; b; a ] @ [ b ] @ [ b; a; b ] @ [ a; 7UL; b ] @ [ b; a; 7UL ] @ [ a; b; b ]

    let countedDown =
        let rec down (n: uint64) = let n = (n - 1UL) &&& mask in if n &&& 3UL <> 0UL then n else down n
        down b

    let settled =
        let rec down (n: uint64) = if n &&& 3UL = 0UL then n else down ((n - 1UL) &&& mask)
        down countedDown

    let tests = [ (if a <> 0UL then a else 9UL); (if b = 0UL then 8UL else b); countedDown &&& 3UL; settled ]

    binary @ unary @ shuffles @ tests @ [ 0x12345UL &&& mask; cell -7L; mask; 0UL ]
