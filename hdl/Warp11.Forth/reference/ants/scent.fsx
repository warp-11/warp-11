// The scent lane (AntsLanes.scentSweep) in the simulator, held to the
// model's `Ants.spread` at every patch after every tick: a world of
// random scent written in, ticks spread, the world read back. Build
// Warp11.Forth first.
//   dotnet fsi scent.fsx <side> <patches a word> <ticks> [--emit <directory>]
#r "../../bin/Debug/net10.0/Warp11.dll"
#r "../../bin/Debug/net10.0/Warp11.Forth.dll"
open System.Numerics
open Warp11
open Warp11.Forth
open Warp11.Forth.Layer
open Warp11.Forth.AntsLanes

let arguments = fsi.CommandLineArgs[1..]
let side, across, ticks = int arguments[0], int arguments[1], int arguments[2]
let settings = { Ants.netLogos with side = side }

let spec =
    { side = side
      across = across
      diffusion = settings.diffusion
      evaporation = settings.evaporation
      storage = InBlock }

match Array.tryFindIndex ((=) "--emit") arguments with
| Some at ->
    let directory = arguments[at + 1]
    System.IO.Directory.CreateDirectory directory |> ignore
    let storage = if Array.contains "--ultra" arguments then InUltra else InBlock
    System.IO.File.WriteAllText(System.IO.Path.Combine(directory, $"scent-%d{side}x%d{across}.v"), emitDesign (scentSweep { spec with storage = storage }).def + "\n")
| None ->
    let words = wordsInRow spec
    let random = System.Random 7
    // Mostly the scents ants leave, some near the top of a cell, so the
    // arithmetic's wrapping is tried too.
    let start =
        Array.init (side * side) (fun _ ->
            match random.Next 10 with
            | 0 -> random.Next()
            | 1
            | 2 -> random.Next(60 * Ants.one)
            | _ -> 0)

    let sim = Sim((scentSweep spec).def, checkAsserts = true)
    sim.Reset()
    let mask = BigInteger(System.UInt32.MaxValue)

    let wordAt (scent: int[]) (row: int) (word: int) =
        [ for i in across - 1 .. -1 .. 0 ->
              let column = word * across + i
              if column < side then BigInteger(uint32 scent[row * side + column]) else BigInteger.Zero ]
        |> List.fold (fun (sum: BigInteger) cell -> (sum <<< 32) ||| cell) BigInteger.Zero

    for row in 0 .. side - 1 do
        for word in 0 .. words - 1 do
            sim.Poke("fill_valid", 1UL)
            sim.Poke("fill_address", uint64 (row * words + word))
            sim.PokeWide("fill_data", wordAt start row word)
            sim.Tick()

    sim.Poke("fill_valid", 0UL)
    let mutable cycles = 0

    for _ in 1..ticks do
        sim.Poke("start", 1UL)
        sim.Tick()
        sim.Poke("start", 0UL)
        cycles <- cycles + 1

        while sim.Peek "busy" = 1UL do
            sim.Tick()
            cycles <- cycles + 1

    let read =
        Array.init (side * side) (fun at ->
            let row, column = at / side, at % side
            sim.Poke("probe_address", uint64 (row * words + column / across))
            sim.Tick()
            let word = sim.PeekWide "probe_data"
            int (uint32 ((word >>> (32 * (column % across))) &&& mask)))

    let wanted = (start, [ 1..ticks ]) ||> List.fold (fun scent _ -> Ants.spread settings scent)
    let wrong = [ for at in 0 .. read.Length - 1 do if read[at] <> wanted[at] then yield at ]
    let perTick = float cycles / float ticks
    printfn $"side %d{side}, %d{across} patches a word, %d{ticks} ticks: %.0f{perTick} cycles a tick, %.2f{float (side * side) / perTick} patches a cycle; violations %d{sim.ViolationCount}"

    match wrong with
    | [] -> printfn "every patch as Ants.spread has it"
    | first :: _ -> printfn $"WRONG at %d{wrong.Length} patches; first row %d{first / side} column %d{first % side}: %d{read[first]}, the model %d{wanted[first]}"
