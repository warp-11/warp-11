/// Ants that carry food to a nest and lay a scent others follow, after
/// NetLogo's model of that name (Wilensky 1997), written from its
/// description: the second model, and the first with a world. Here so far
/// is the model in plain F#, which everything else is to be held to.
///
/// A tick has two halves. The ants take their turns one after another: an
/// ant on a patch with food takes a piece, and the scent an ant drops is
/// there for the ants after it. Then the scent spreads and fades. So the
/// order of the turns matters where ants meet, and `tickIn` is given it.
module Warp11.Forth.Ants

open Warp11.Forth.Minority

/// Bits after the point, of a place in the world and of a scent.
let fractionBits = 16
let one = 1 <<< fractionBits

/// Numbers with a point, multiplied: the product's whole bits are cut to
/// the cell's, its fraction rounded down.
let times (a: int) (b: int) : int = int ((int64 a * int64 b) >>> fractionBits)

/// The way forward for a heading in degrees, 0 up and 90 to the right.
let sines = [| for degree in 0..359 -> int (System.Math.Round(sin (float degree * System.Math.PI / 180.0) * float one)) |]
let turned (heading: int) (by: int) = (heading + by + 360) % 360
let across (heading: int) = sines[heading]
let up (heading: int) = sines[turned heading 90]

type Settings =
    { /// Patches along a side; odd, the nest in the middle.
      side: int
      ants: int
      /// Per cent of a patch's scent that goes to its eight neighbours.
      diffusion: int
      /// Per cent of a patch's scent that fades.
      evaporation: int }

/// What NetLogo's sliders start at.
let netLogos = { side = 71; ants = 125; diffusion = 50; evaporation = 10 }

type Ant =
    { /// Where it is, the world's corner at 0; the patch is the whole part.
      x: int
      y: int
      heading: int
      carrying: bool
      generator: uint32 }

type World =
    { settings: Settings
      ants: Ant[]
      /// By patch, a row after a row.
      scent: int[]
      food: int[]
      /// Pieces brought to the nest.
      stored: int
      ticks: int }

/// Scent an ant with food drops, and the two levels between which one
/// without follows it.
let dropped = 60 * one
let faintest = one / 20
let strongest = 2 * one

let middle (settings: Settings) = settings.side / 2

let private squared (a: int) (b: int) = a * a + b * b

/// How far a patch is from the nest, squared. Ants going home take the
/// way that makes it least.
let fromNest (settings: Settings) (column: int) (row: int) = squared (column - middle settings) (row - middle settings)

/// Patches within five of a place are the place's.
let private near = 25
let isNest (settings: Settings) (column: int) (row: int) = fromNest settings column row < near

/// The middles of the three piles, the nearest to the nest first.
let piles (settings: Settings) : (int * int) list =
    let half = middle settings
    [ half + 6 * half / 10, half
      half - 6 * half / 10, half - 6 * half / 10
      half - 8 * half / 10, half + 8 * half / 10 ]

/// Which pile a patch is of, where it is of one.
let pileOf (settings: Settings) (column: int) (row: int) : int option =
    piles settings |> List.tryFindIndexBack (fun (x, y) -> squared (column - x) (row - y) < near)

let draw (generator: uint32) (below: int) : uint32 * int =
    let next = generator + stride
    next, int (scale (scramble next) (uint32 below))

let worldOf (settings: Settings) (seed: int) : World =
    let random = System.Random seed
    let centre = middle settings * one + one / 2

    { settings = settings
      ants =
        [| for number in 0 .. settings.ants - 1 ->
               let generator, heading = draw (scramble (uint32 seed * 0x10001u ^^^ uint32 number)) 360
               { x = centre; y = centre; heading = heading; carrying = false; generator = generator } |]
      scent = Array.zeroCreate (settings.side * settings.side)
      food =
        [| for row in 0 .. settings.side - 1 do
               for column in 0 .. settings.side - 1 -> if (pileOf settings column row).IsSome then 1 + random.Next 2 else 0 |]
      stored = 0
      ticks = 0 }

/// The patch a step of one ahead, at `by` degrees from where the ant
/// faces; none past the world's edge.
let private ahead (settings: Settings) (ant: Ant) (by: int) : (int * int) option =
    let heading = turned ant.heading by
    let column, row = (ant.x + across heading) >>> fractionBits, (ant.y + up heading) >>> fractionBits
    if column >= 0 && column < settings.side && row >= 0 && row < settings.side then Some(column, row) else None

/// Turned 45 degrees to the side that is better than straight on, the
/// left where neither side is better than the other.
let private uphill (better: int option -> int option -> bool) (smell: int -> int option) (heading: int) =
    let straight, right, left = smell 0, smell 45, smell -45

    if better right straight || better left straight then
        turned heading (if better right left then 45 else -45)
    else
        heading

/// One ant's turn, and whether it drops scent where it stood. `scentAt`
/// is the scent it smells on a patch; `takes` says it takes a piece of the
/// food on its own.
let antsTurn (settings: Settings) (scentAt: int -> int) (takes: bool) (ant: Ant) : Ant * bool =
    let column, row = ant.x >>> fractionBits, ant.y >>> fractionBits
    let here = row * settings.side + column

    let heading, carrying, drops =
        if ant.carrying then
            if isNest settings column row then
                turned ant.heading 180, false, false
            else
                // Off the edge is further than anywhere.
                let closer (a: int option) (b: int option) = (a |> Option.defaultValue System.Int32.MaxValue) < (b |> Option.defaultValue System.Int32.MaxValue)
                uphill closer (fun by -> ahead settings ant by |> Option.map (fun (column, row) -> fromNest settings column row)) ant.heading, true, true
        elif takes then
            turned ant.heading 180, true, false
        elif scentAt here >= faintest && scentAt here < strongest then
            let more (a: int option) (b: int option) = (a |> Option.defaultValue 0) > (b |> Option.defaultValue 0)
            uphill more (fun by -> ahead settings ant by |> Option.map (fun (column, row) -> scentAt (row * settings.side + column))) ant.heading, false, false
        else
            ant.heading, false, false

    let generator, right = draw ant.generator 40
    let generator, left = draw generator 40
    let heading = turned (turned heading right) -left
    let faced = { ant with heading = heading; carrying = carrying; generator = generator }
    let faced = if (ahead settings faced 0).IsSome then faced else { faced with heading = turned heading 180 }

    // Turned back from a corner, the way may be shut too; it then stays.
    match ahead settings faced 0 with
    | Some _ -> { faced with x = faced.x + across faced.heading; y = faced.y + up faced.heading }, drops
    | None -> faced, drops

/// Each patch hands an eighth of its share to each neighbour there is and
/// keeps the rest; then all of it fades.
let spread (settings: Settings) (scent: int[]) : int[] =
    let side = settings.side
    let share = one * settings.diffusion / 800
    let kept = one * (100 - settings.evaporation) / 100

    Array.init scent.Length (fun at ->
        let column, row = at % side, at / side
        let mutable arriving = 0
        let mutable neighbours = 0

        for down in max 0 (row - 1) .. min (side - 1) (row + 1) do
            for along in max 0 (column - 1) .. min (side - 1) (column + 1) do
                if down <> row || along <> column then
                    arriving <- arriving + times scent[down * side + along] share
                    neighbours <- neighbours + 1

        times (scent[at] - neighbours * times scent[at] share + arriving) kept)

/// A tick with the ants taking their turns in `order`, in a world cut into
/// tiles: `tileOf` says which tile a patch is on. An ant smells what was
/// dropped this tick only on its own tile; on another it smells the patch
/// as the tick found it.
let tickIn (order: int[]) (tileOf: int -> int) (world: World) : World =
    let settings = world.settings
    let patchOf (ant: Ant) = (ant.y >>> fractionBits) * settings.side + (ant.x >>> fractionBits)

    // Ants leave one a tick.
    let out = min settings.ants world.ticks
    let scent, food, ants = Array.copy world.scent, Array.copy world.food, Array.copy world.ants
    let mutable stored = world.stored

    for number in order do
        if number < out then
            let ant = ants[number]
            let here = patchOf ant
            let home = tileOf here
            let scentAt (at: int) = if tileOf at = home then scent[at] else world.scent[at]
            let takes = not ant.carrying && food[here] > 0
            let after, drops = antsTurn settings scentAt takes ant
            if takes then food[here] <- food[here] - 1
            if drops then scent[here] <- scent[here] + dropped
            if ant.carrying && not after.carrying then stored <- stored + 1
            ants[number] <- after

    { world with ants = ants; scent = spread settings scent; food = food; stored = stored; ticks = world.ticks + 1 }

/// A tick of a world that is all one tile, the ants in the order of their
/// numbers.
let tick (world: World) : World = tickIn [| 0 .. world.ants.Length - 1 |] (fun _ -> 0) world

/// Pieces left in each pile, the nearest first.
let left (world: World) : int list =
    let side = world.settings.side

    [ for pile in 0 .. (piles world.settings).Length - 1 ->
          world.food |> Array.indexed |> Array.sumBy (fun (at, food) -> if pileOf world.settings (at % side) (at / side) = Some pile then food else 0) ]

// ---- what the model holds to -------------------------------------------------

/// Food is only ever moved: what is in the piles, on ants and in the nest
/// adds up to what there was.
let private foodIsKept () : string option =
    let count (world: World) = Array.sum world.food + world.stored + (world.ants |> Array.filter (fun ant -> ant.carrying) |> Array.length)
    let start = worldOf netLogos 1

    (start, [ 1..600 ])
    ||> List.scan (fun world _ -> tick world)
    |> List.tryPick (fun world ->
        if count world <> count start then Some $"at tick %d{world.ticks} there are %d{count world} pieces of food where there were %d{count start}"
        elif world.ticks = 600 && world.stored = 0 then Some "after 600 ticks no ant has brought any food home"
        else None)

/// With nothing fading, scent spreads and is not lost: rounding down takes
/// less than nine of the smallest parts a patch a tick.
let private scentIsKept () : string option =
    let settings = { netLogos with evaporation = 0 }
    let start = Array.zeroCreate (settings.side * settings.side)
    start[0] <- 1000 * one
    start[settings.side * 35 + 35] <- 1000 * one
    let total (scent: int[]) = scent |> Array.sumBy int64
    let after = (start, [ 1..100 ]) ||> List.fold (fun scent _ -> spread settings scent)
    let lost = total start - total after

    if lost < 0L || lost > 9L * int64 (start.Length * 100) then Some $"a hundred ticks of spreading lost %d{lost} of %d{total start}"
    elif after[settings.side * 35 + 36] <> after[settings.side * 35 + 34] then Some "scent did not spread the same to both sides"
    else None

let checks: (string * (unit -> string option)) list =
    [ "ants: food is in the piles, on ants or in the nest, and none is made or lost in 600 ticks", foodIsKept
      "ants: scent that does not fade spreads evenly and is not lost", scentIsKept ]
