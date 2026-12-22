// Whole ticks of the ants model on the lanes (AntsLanes.antsWorld) in the
// simulator, held to the model: the hardware's ants take their turns in
// the order it walks them, and the model plays the same tick in that order
// (`Ants.tickIn`, the world one tile), then every patch's scent and food,
// every ant and the food stored are compared. Build Warp11.Forth first.
// With --scattered the world starts with every ant out of the nest, at a
// random place and heading, the tick count set to the ants': a world in
// full swing to measure, held to the model the same way.
//   dotnet fsi tick.fsx <side> <ants> <patches a word> <ticks> [every] [--scattered] [--emit <directory>] [--dump <directory>]
#r "../../bin/Debug/net10.0/Warp11.dll"
#r "../../bin/Debug/net10.0/Warp11.Forth.dll"
open System.Numerics
open Warp11
open Warp11.Forth
open Warp11.Forth.Layer
open Warp11.Forth.AntsLanes

let arguments = fsi.CommandLineArgs[1..]
let side, antCount, across, ticks = int arguments[0], int arguments[1], int arguments[2], int arguments[3]
let every = if arguments.Length > 4 && not (arguments[4].StartsWith "--") then int arguments[4] else 1
let scattered = Array.contains "--scattered" arguments
let settings = { Ants.netLogos with side = side; ants = antCount }
let foodBits = 2

let spec =
    { scent =
        { side = side
          across = across
          diffusion = settings.diffusion
          evaporation = settings.evaporation
          storage = InBlock }
      ants = antCount
      foodBits = foodBits }

let words = wordsInRow spec.scent

match Array.tryFindIndex ((=) "--emit") arguments with
| Some at ->
    let directory = arguments[at + 1]
    System.IO.Directory.CreateDirectory directory |> ignore
    let placed = { spec with scent = { spec.scent with storage = InUltra } }
    System.IO.File.WriteAllText(System.IO.Path.Combine(directory, $"ants-%d{side}x%d{across}.v"), emitDesign (antsWorld placed).def + "\n")
    exit 0
| None -> ()

let sim = Sim((antsWorld spec).def, checkAsserts = true)
sim.Reset()

let packed (bits: int) (values: int list) =
    values |> List.rev |> List.fold (fun (sum: BigInteger) value -> (sum <<< bits) ||| BigInteger(uint32 value &&& uint32 ((1UL <<< bits) - 1UL))) BigInteger.Zero

let wordOf (values: int[]) (row: int) (word: int) =
    [ for i in 0 .. across - 1 -> let column = word * across + i in if column < side then values[row * side + column] else 0 ]

sim.Poke("clear", 1UL)
sim.Tick()
sim.Poke("clear", 0UL)

while sim.Peek "busy" = 1UL do
    sim.Tick()

let start =
    let world = Ants.worldOf settings 1

    if scattered then
        let random = System.Random 5

        { world with
            ticks = antCount
            ants =
                [| for ant in world.ants ->
                       { ant with
                           x = random.Next(side * Ants.one)
                           y = random.Next(side * Ants.one)
                           heading = random.Next 360
                           carrying = random.Next 4 = 0 } |] }
    else
        world

for row in 0 .. side - 1 do
    for word in 0 .. words - 1 do
        sim.Poke("fill_valid", 1UL)
        sim.Poke("fill_address", uint64 (row * words + word))
        sim.PokeWide("fill_scent", packed 32 (wordOf start.scent row word))
        sim.PokeWide("fill_food", packed foodBits (wordOf start.food row word))
        sim.Tick()

sim.Poke("fill_valid", 0UL)

for number, ant in Array.indexed start.ants do
    sim.Poke("ant_fill_valid", 1UL)
    sim.Poke("ant_fill_number", uint64 number)
    sim.Poke("ant_fill_x", uint64 (uint32 ant.x))
    sim.Poke("ant_fill_y", uint64 (uint32 ant.y))
    sim.Poke("ant_fill_heading", uint64 ant.heading)
    sim.Poke("ant_fill_carrying", (if ant.carrying then 1UL else 0UL))
    sim.Poke("ant_fill_generator", uint64 ant.generator)
    sim.Tick()

sim.Poke("ant_fill_valid", 0UL)
sim.Poke("ticks_fill_valid", 1UL)
sim.Poke("ticks_fill", uint64 start.ticks)
sim.Tick()
sim.Poke("ticks_fill_valid", 0UL)
sim.Poke("relist", 1UL)
sim.Tick()
sim.Poke("relist", 0UL)

while sim.Peek "busy" = 1UL do
    sim.Tick()

let signed (value: uint64) = int (int32 (uint32 value))

let readWorld () =
    let scent = Array.zeroCreate (side * side)
    let food = Array.zeroCreate (side * side)

    for row in 0 .. side - 1 do
        for word in 0 .. words - 1 do
            sim.Poke("probe_address", uint64 (row * words + word))
            sim.Tick()
            let scentWord = sim.PeekWide "probe_scent"
            let foodWord = sim.PeekWide "probe_food"

            for i in 0 .. across - 1 do
                let column = word * across + i

                if column < side then
                    scent[row * side + column] <- int (uint32 ((scentWord >>> (32 * i)) &&& BigInteger(System.UInt32.MaxValue)))
                    food[row * side + column] <- int ((foodWord >>> (foodBits * i)) &&& BigInteger((1 <<< foodBits) - 1))

    let ants =
        [| for number in 0 .. antCount - 1 ->
               sim.Poke("ant_probe_at", uint64 number)
               sim.Tick()

               ({ x = signed (sim.Peek "ant_probe_x")
                  y = signed (sim.Peek "ant_probe_y")
                  heading = int (sim.Peek "ant_probe_heading")
                  carrying = sim.Peek "ant_probe_carrying" = 1UL
                  generator = uint32 (sim.Peek "ant_probe_generator") }: Ants.Ant) |]

    scent, food, ants

let mutable model = start
let mutable wrong = None
let mutable cycles = 0L
let mutable tick = 0
let spans = ResizeArray<int64>()

while tick < ticks && wrong.IsNone do
    let order = ResizeArray<int>()
    sim.Poke("start", 1UL)
    sim.Tick()
    sim.Poke("start", 0UL)
    cycles <- cycles + 1L

    let began = cycles

    while sim.Peek "busy" = 1UL do
        if sim.Peek "turned_valid" = 1UL then order.Add(int (sim.Peek "turned_number"))
        sim.Tick()
        cycles <- cycles + 1L

    spans.Add(cycles - began)

    let out = min antCount model.ticks
    let turned = Set.ofSeq order

    if order.Count <> out || turned <> Set.ofList [ 0 .. out - 1 ] then
        wrong <- Some $"tick %d{tick + 1}: %d{order.Count} turns taken, by %d{turned.Count} ants; %d{out} ants are out"
    else
        model <- Ants.tickIn (order.ToArray()) (fun _ -> 0) model
        tick <- tick + 1

        if tick % every = 0 || tick = ticks then
            let scent, food, ants = readWorld ()
            let stored = int (sim.Peek "stored")
            let firstWrong (name: string) (got: 'a[]) (wanted: 'a[]) =
                Array.zip got wanted |> Array.tryFindIndex (fun (a, b) -> a <> b) |> Option.map (fun at -> $"{name} %d{at}: %A{got[at]}, the model %A{wanted[at]}")

            wrong <-
                firstWrong "patch's scent" scent model.scent
                |> Option.orElse (firstWrong "patch's food" food model.food)
                |> Option.orElse (firstWrong "ant" ants model.ants)
                |> Option.orElse (if stored <> model.stored then Some $"stored %d{stored}, the model %d{model.stored}" else None)
                |> Option.orElse (let counted = int (sim.Peek "ticks") in if counted <> model.ticks then Some $"ticks %d{counted}, the model %d{model.ticks}" else None)
                |> Option.map (fun problem -> $"after tick %d{tick}: {problem}")

let carrying = model.ants |> Array.filter (fun ant -> ant.carrying) |> Array.length

/// A world as a file for board.fsx: the side, the ants, the ticks done and
/// the food stored, then every patch's scent and food, then every ant.
let dump (path: string) (world: Ants.World) =
    let lines = ResizeArray<string>()
    lines.Add $"%d{side} %d{antCount} %d{world.ticks} %d{world.stored}"
    lines.Add(String.concat " " [ for value in world.scent -> string value ])
    lines.Add(String.concat " " [ for value in world.food -> string value ])

    for ant in world.ants do
        lines.Add $"%d{ant.x} %d{ant.y} %d{ant.heading} %d{if ant.carrying then 1 else 0} %d{ant.generator}"

    System.IO.File.WriteAllLines(path, lines)

match Array.tryFindIndex ((=) "--dump") arguments with
| Some at when wrong.IsNone ->
    let directory = arguments[at + 1]
    System.IO.Directory.CreateDirectory directory |> ignore
    dump (System.IO.Path.Combine(directory, "start.txt")) start
    dump (System.IO.Path.Combine(directory, "end.txt")) model
| _ -> ()
let last = spans |> Seq.skip (max 0 (spans.Count - 10)) |> Seq.map float |> Seq.average
printfn $"side %d{side}, %d{antCount} ants (%d{min antCount model.ticks} out), %d{across} patches a word: %d{tick} ticks; the last ten %.0f{last} cycles a tick; violations %d{sim.ViolationCount}; stored %d{model.stored}, carrying %d{carrying}"

match wrong with
| None -> printfn $"every patch, every ant and the food stored as Ants.tickIn has them, compared every %d{every} ticks and at the last"
| Some problem -> printfn $"WRONG {problem}"
