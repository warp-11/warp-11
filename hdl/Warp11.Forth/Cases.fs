/// The check programs with their inputs and what must come out, for the
/// twin alone and for the layer.
module Warp11.Forth.Cases

open Warp11.Forth.Instructions
open Warp11.Forth.Ports
open Warp11.Forth.Programs

/// A unit behind a socket: its result, as the port's own bits.
type Served = uint64 list -> uint64

let random (seed: int) = System.Random seed

let cellsOf (width: int) (generator: System.Random) =
    uint64 (generator.NextInt64()) &&& cellMask width

let gcdOf (a: uint64) (b: uint64) =
    let rec go a b = if b = 0UL then a else go b (a % b)
    go a b

let gcdPairs =
    let generator = random 7
    [ for _ in 1..24 -> [ uint64 (generator.Next(1, 2000)); uint64 (generator.Next(1, 2000)) ] ]

let squaresSamples =
    let generator = random 11
    [ for _ in 1..40 -> [ uint64 (generator.Next(-2048, 2048)) &&& 0xFFFUL ] ]

let squaresExpected =
    let signed (bits: uint64) = if bits >= 0x800UL then int64 bits - 0x1000L else int64 bits

    (([], 0UL), List.indexed squaresSamples)
    ||> List.fold (fun (beats, total) (count, sample) ->
        let value = signed sample.Head
        let total = (total + uint64 (value * value)) &&& 0xFFFFFFFFUL
        beats @ [ [ total; uint64 (count + 1) ] ], total)
    |> fst

let multiply: Served =
    fun operands -> uint64 (int64 (int32 operands[0]) * int64 (int32 operands[1])) &&& 0xFFFFFFFFUL

let operationsPairs (cellWidth: int) =
    let generator = random (100 + cellWidth)
    let edge = [ 0UL; 1UL; cellMask cellWidth; 1UL <<< (cellWidth - 1) ]
    [ for a in edge do for b in edge -> [ a; b ] ] @ [ for _ in 1..24 -> [ cellsOf cellWidth generator; cellsOf cellWidth generator ] ]

/// One program, its inputs, and what must come out.
type Case =
    { label: string
      kind: ForthKind
      source: string
      feeds: (string * uint64 list list) list
      served: (string * Served) list
      output: string
      expected: uint64 list list }

let cases =
    [ { label = "gcd"
        kind = gcdKind
        source = gcdSource
        feeds = [ "pair", gcdPairs ]
        served = []
        output = "result"
        expected = [ for pair in gcdPairs -> [ gcdOf pair[0] pair[1] ] ] }
      { label = "sum of squares"
        kind = squaresKind
        source = squaresSource
        feeds = [ "sample", squaresSamples ]
        served = [ "multiply", multiply ]
        output = "sum"
        expected = squaresExpected }
      for cellWidth in [ 16; 32; 64 ] do
          let pairs = operationsPairs cellWidth

          { label = $"every operation, %d{cellWidth}-bit cells"
            kind = operationsKind cellWidth
            source = operationsSource
            feeds = [ "pair", pairs ]
            served = []
            output = "answer"
            expected = [ for pair in pairs do for cell in operationsExpected cellWidth pair[0] pair[1] -> [ cell ] ] } ]

let firstDifference (expected: uint64 list list) (actual: uint64 list list) =
    if actual.Length < expected.Length then
        Some $"%d{actual.Length} of %d{expected.Length} beats came out"
    else
        List.zip expected (List.take expected.Length actual)
        |> List.indexed
        |> List.tryPick (fun (beat, (wanted, got)) -> if wanted = got then None else Some $"beat %d{beat}: wanted %A{wanted}, got %A{got}")
