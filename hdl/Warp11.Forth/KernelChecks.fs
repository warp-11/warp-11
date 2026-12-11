/// The kernel language's claims: the Mandelbrot kernel gives software's
/// picture, a sum kernel gives what the sums are, and what a lane cannot
/// run is refused by name.
module Warp11.Forth.KernelChecks

open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Kernels
open Warp11.Forth.Benchmarks

/// The numbers the board's arrays work in: the cores' cell and its point.
let boardFormat = { width = boardCellWidth; fractionBits = boardFractionBits }

/// Whether a point of the Mandelbrot picture never leaves.
let escapeSource =
    """
kernel escape
  given  fixed left spacing cy
         whole limit
  first  cx = left + index * spacing
         zx = 0.0
         zy = 0.0
  step   xx = zx * zx
         yy = zy * zy
         xy = zx * zy
         zx = xx - yy + cx
         zy = xy + xy + cy
  until  xx + yy >= 4.0 or steps = limit
  gives  xx + yy < 4.0
end
"""

/// A matrix times a vector.
let layerSource (kind: string) =
    $"""
kernel layer
  given  {kind} matrix w
         {kind} vector x
  gives  y[i] = sum over j of w[i][j] * x[j]
end
"""

let private only (source: string) : Kernel =
    match kernelsIn source |> snd with
    | [ kernel ] -> kernel
    | kernels -> failwith $"%d{kernels.Length} kernels where one is written"

let private mapOnly (source: string) : MapProgram =
    match only source with
    | MapOver map -> stepsOf boardFormat map
    | SumOver sum -> failwith $"'{sum.name}' is a sum kernel"

/// The rows of `picture` from `first`, as the kernel works them out: the
/// cells, and the passes they took.
let private rowsOf (picture: Picture) (first: int) (rows: int) : uint32[] * int64 =
    let program = mapOnly escapeSource

    let runs =
        [| for row in first .. first + rows - 1 ->
               runMap
                   program
                   [ "left", int64 picture.left
                     "spacing", int64 picture.step
                     "cy", int64 (picture.top + int32 row * picture.step)
                     "limit", int64 picture.limit ]
                   0
                   picture.columns |]

    runs |> Array.collect (fun run -> packed run.results), runs |> Array.sumBy (fun run -> run.passes)

let private pictureHolds (picture: Picture) () =
    let cells, passes = rowsOf picture 0 picture.rows
    let expected = Mandelbrot.pictureCells picture
    let wrong = Seq.zip cells expected |> Seq.filter (fun (a, b) -> a <> b) |> Seq.length

    if cells.Length <> expected.Length then Some $"%d{cells.Length} cells, and the picture has %d{expected.Length}"
    elif wrong <> 0 then Some $"%d{wrong} of %d{cells.Length} cells differ"
    elif passes <> Mandelbrot.lapsOf picture then Some $"%d{passes} passes, and the ring's laps are %d{Mandelbrot.lapsOf picture}"
    else None

/// Three rows of the Benchmarks Game's picture, the middle among them.
let private gameRowsHold () =
    let picture = gamePicture
    let perRow = Mandelbrot.cellsARow picture

    [ 0; 5000; 8000 ]
    |> List.tryPick (fun row ->
        let cells, _ = rowsOf picture row 1

        let expected =
            Mandelbrot.pictureCells { picture with rows = 1; top = picture.top + int32 row * picture.step }

        if cells.Length <> perRow then Some $"row %d{row}: %d{cells.Length} cells"
        elif cells <> expected then Some $"row %d{row} differs"
        else None)

let private sumHolds (kind: string) (scale: int64) (shift: int) () =
    let random = System.Random 11
    let rows, columns = 7, 13
    let number () = int64 (random.Next(-1000, 1000)) * scale
    let w = [| for _ in 1..rows -> [| for _ in 1..columns -> number () |] |]
    let x = [| for _ in 1..columns -> number () |]

    match only (layerSource kind) with
    | MapOver map -> Some $"'{map.name}' is a map kernel"
    | SumOver sum ->
        let got = runSum boardFormat sum { ones = []; vectors = [ "x", x ]; matrices = [ "w", w ] }
        let expected = [| for row in w -> Array.fold2 (fun total a b -> total + ((a * b) >>> shift)) 0L row x |]
        if got = expected then None else Some $"%A{got} where the sums are %A{expected}"

/// A kernel stays out of the Forth around it: the words compile as they
/// did, and a refusal in either names the line it is on.
let private besideForth () =
    let kind = Programs.operationsKind 16
    let source = ": twice dup + ;\n" + escapeSource + ": main begin 1 twice drop again ;"
    let program = compile kind source
    let alone = compile kind ": twice dup + ;\n: main begin 1 twice drop again ;"

    let broken = ": twice dup + ;\n" + escapeSource + ": main begin 1 twice unknown-word again ;"
    let brokenLine = broken.Split('\n').Length

    let refusal =
        try
            compile kind broken |> ignore
            "it was accepted"
        with ForthError message ->
            message

    if program.kernels |> List.map nameOf <> [ "escape" ] then Some "the program does not hold its kernel"
    elif program.instructions <> alone.instructions then Some "the words compile differently beside a kernel"
    elif not (refusal.StartsWith $"line %d{brokenLine}:") then Some $"a word on line %d{brokenLine}, after a kernel, was refused with: {refusal}"
    else None

let private refusals =
    let kernel (body: string) = "kernel k\n" + body + "\nend"

    [ "a name used before it has a value", kernel "first a = b + 1\ngives a", "no value yet"
      "a whole number added to a number with a point", kernel "given fixed x\ngives x + 2", "written with a point"
      "a name that changes its kind", kernel "first a = 0\nstep a = a * 1.5\nuntil steps = 3\ngives a", "was a whole number"
      "a `step` with no `until`", kernel "first a = 0\nstep a = a + 1\ngives a", "needs an `until`"
      "an `until` that is not a test", kernel "first a = 0\nstep a = a + 1\nuntil a + 1\ngives a", "`until` is a test"
      "parts out of order", kernel "gives 1\nfirst a = 0", "order"
      "a kernel that gives nothing", kernel "first a = 0", "no `gives`"
      "`steps` before any step", kernel "first a = steps\ngives a", "no meaning here"
      "a formula for what is given", kernel "given whole n\nfirst n = 1\ngives n", "is given"
      "a loop", kernel "first a = 0\nfor i in 1 to 3\ngives a", "a formula is"
      "a number read out of many in a map kernel", kernel "given whole vector x\ngives x[index]", "only a sum kernel"
      "a number too large for the array", kernel "gives 9.0", "does not fit"
      "a sum over the index of its result", kernel "given whole vector x\ngives y[i] = sum over i of x[i]", "already the index"
      "a matrix read by one index", kernel "given whole matrix w\ngives y[i] = sum over j of w[j]", "is a matrix"
      "a kernel with no `end`", "kernel k\ngives 1", "no line that is only `end`" ]

let private refuses (source: string) (phrase: string) () =
    try
        match only source with
        | MapOver map -> stepsOf boardFormat map |> ignore
        | SumOver _ -> ()

        Some "it was accepted"
    with KernelError(line, message) ->
        if message.Contains phrase then None else Some $"refused at line %d{line} without '{phrase}': {message}"

let checks: (string * (unit -> string option)) list =
    [ yield "the Mandelbrot kernel gives software's picture, 32 by 24", pictureHolds smallPicture
      yield "the Mandelbrot kernel gives software's picture, 64 by 48", pictureHolds Mandelbrot.smallShape.picture
      yield "the Mandelbrot kernel gives three rows of the Benchmarks Game's picture", gameRowsHold
      yield "a sum kernel of whole numbers gives a matrix times a vector", sumHolds "whole" 1L 0
      yield "a sum kernel of numbers with a point gives a matrix times a vector", sumHolds "fixed" 100_000L boardFractionBits
      yield "a kernel stays out of the Forth around it", besideForth

      for label, source, phrase in refusals do
          yield $"a kernel is refused: {label}", refuses source phrase ]

/// Every kernel of `source`, as the steps a lane of the board's array runs.
let report (source: string) : string list =
    [ for kernel in kernelsIn source |> snd do
          match kernel with
          | MapOver map -> yield! describe (stepsOf boardFormat map)
          | SumOver sum ->
              yield $"kernel {sum.name}: {sum.result}[{sum.each}] is a sum over {sum.over}; its steps wait for the sum array" ]
