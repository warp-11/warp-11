// The turn lane (AntsLanes.turnLane) in the simulator, an ant a cycle,
// every ant held to the model's `Ants.antsTurn`: random ants on a world of
// random scent, the patches each looks at answered from that world. Build
// Warp11.Forth first.
//   dotnet fsi turn.fsx <side> <ants> [--emit <directory>]
#r "../../bin/Debug/net10.0/Warp11.dll"
#r "../../bin/Debug/net10.0/Warp11.Forth.dll"
open Warp11
open Warp11.Forth
open Warp11.Forth.AntsLanes

let arguments = fsi.CommandLineArgs[1..]
let side, count = int arguments[0], int arguments[1]

match Array.tryFindIndex ((=) "--emit") arguments with
| Some at ->
    let directory = arguments[at + 1]
    System.IO.Directory.CreateDirectory directory |> ignore
    System.IO.File.WriteAllText(System.IO.Path.Combine(directory, $"turn-%d{side}.v"), emitDesign (turnLane side 16).def + "\n")
| None ->
    let settings = { Ants.netLogos with side = side }
    let random = System.Random 11
    // Scent around the levels an ant follows between, so every way is taken.
    let scent =
        Array.init (side * side) (fun _ ->
            match random.Next 4 with
            | 0 -> 0
            | 1 -> random.Next(Ants.faintest * 2)
            | 2 -> random.Next(Ants.strongest * 2)
            | _ -> random.Next(Ants.strongest))

    let middle = Ants.middle settings * Ants.one

    let ants =
        Array.init count (fun _ ->
            // A share near the nest, where carrying ants turn back.
            let near = random.Next 5 = 0
            let place () = if near then middle + random.Next(-6 * Ants.one, 6 * Ants.one) else random.Next(side * Ants.one)

            ({ x = place ()
               y = place ()
               heading = random.Next 360
               carrying = random.Next 2 = 0
               generator = uint32 (random.Next()) ^^^ (uint32 (random.Next 2) <<< 31) }: Ants.Ant),
            random.Next 2 = 0)

    let sim = Sim((turnLane side 16).def, checkAsserts = true)
    sim.Reset()
    let signed (value: uint64) = int (int32 (uint32 value))
    let wrong = ResizeArray<string>()
    let mutable fed = 0
    let mutable looked = 0
    let mutable finished = 0
    let mutable cycles = 0

    while finished < count && cycles < count + 100 do
        if fed < count then
            let ant, _ = ants[fed]
            sim.Poke("ant_valid", 1UL)
            sim.Poke("ant_x", uint64 (uint32 ant.x))
            sim.Poke("ant_y", uint64 (uint32 ant.y))
            sim.Poke("ant_heading", uint64 ant.heading)
            sim.Poke("ant_carrying", (if ant.carrying then 1UL else 0UL))
            sim.Poke("ant_generator", uint64 ant.generator)
            sim.Poke("ant_number", uint64 (fed % 65536))
            fed <- fed + 1
        else
            sim.Poke("ant_valid", 0UL)

        if sim.Peek "look_valid" = 1UL then
            let ant, takes = ants[looked]
            let x, y = signed (sim.Peek "looking_x"), signed (sim.Peek "looking_y")
            let here = (y >>> Ants.fractionBits) * side + (x >>> Ants.fractionBits)
            sim.Poke("scent_here", uint64 (uint32 scent[here]))
            sim.Poke("takes", (if takes && not ant.carrying then 1UL else 0UL))

            for name in [ "straight"; "right"; "left" ] do
                let column, row = int (int16 (uint16 (sim.Peek $"look_{name}_column"))), int (int16 (uint16 (sim.Peek $"look_{name}_row")))
                let smell = if sim.Peek $"look_{name}_in" = 1UL then scent[row * side + column] else 0
                sim.Poke($"smell_{name}", uint64 (uint32 smell))

            looked <- looked + 1

        if sim.Peek "done_valid" = 1UL then
            let ant, takes = ants[finished]
            let takes = takes && not ant.carrying
            let after, drops = Ants.antsTurn settings (fun at -> scent[at]) takes ant

            let got =
                signed (sim.Peek "done_x"), signed (sim.Peek "done_y"), int (sim.Peek "done_heading"), sim.Peek "done_carrying" = 1UL, uint32 (sim.Peek "done_generator"),
                sim.Peek "drops" = 1UL, sim.Peek "took" = 1UL, sim.Peek "stores" = 1UL

            let wanted = after.x, after.y, after.heading, after.carrying, after.generator, drops, takes, ant.carrying && not after.carrying

            if got <> wanted && wrong.Count < 5 then
                wrong.Add $"ant %d{finished} %A{ant} takes %b{takes}: the lane %A{got}, the model %A{wanted}"

            if got <> wanted then wrong.Add ""
            finished <- finished + 1

        sim.Tick()
        cycles <- cycles + 1

    // Which way of the turn each ant took, as the model decides it.
    let ways =
        ants
        |> Array.countBy (fun (ant, takes) ->
            let here = (ant.y >>> Ants.fractionBits) * side + (ant.x >>> Ants.fractionBits)
            let column, row = ant.x >>> Ants.fractionBits, ant.y >>> Ants.fractionBits

            if ant.carrying then
                if Ants.isNest settings column row then "carrying, at the nest" else "carrying, toward the nest"
            elif takes then "takes food"
            elif scent[here] >= Ants.faintest && scent[here] < Ants.strongest then "follows scent"
            else "wanders")
        |> Array.sortBy fst

    printfn "%s" (String.concat "; " [ for way, ants in ways -> $"{way} %d{ants}" ])
    let failures = wrong |> Seq.filter ((<>) "") |> List.ofSeq
    let wrongAnts = wrong |> Seq.filter ((=) "") |> Seq.length
    printfn $"side %d{side}: %d{finished} ants in %d{cycles} cycles; violations %d{sim.ViolationCount}"

    if wrong.Count = 0 then
        printfn "every ant as Ants.antsTurn has it"
    else
        printfn $"WRONG at %d{wrongAnts} ants"

        for failure in failures do
            printfn $"  {failure}"
