// The ants model's board design (AntsBoard) driven the way a host drives
// it, through its registers: in the simulator on a world of any size, or on
// the KV260 through warp11_forward. A world from tick.fsx --dump is put in,
// run, read back and held to what tick.fsx's model made of it; then the
// core runs ticks; then a long run is timed. Build Warp11.Forth first.
//   dotnet fsi board.fsx <dump directory> sim <patches a word>
//   dotnet fsi board.fsx <dump directory> board <address> [ticks to time]
#r "../../bin/Debug/net10.0/Warp11.dll"
#r "../../bin/Debug/net10.0/Warp11.Host.dll"
#r "../../bin/Debug/net10.0/Warp11.Forth.dll"
open Warp11
open Warp11.Forth
open Warp11.Forth.Layer
open Warp11.Forth.AntsLanes

let arguments = fsi.CommandLineArgs[1..]
let directory = arguments[0]

type World =
    { side: int
      ants: int
      ticks: int
      stored: int
      scent: int[]
      food: int[]
      ant: (int * int * int * int * uint32)[] }

let worldIn (path: string) =
    let lines = System.IO.File.ReadAllLines path
    let head = lines[0].Split ' ' |> Array.map int
    let numbers (line: string) = line.Split ' ' |> Array.map int

    { side = head[0]
      ants = head[1]
      ticks = head[2]
      stored = head[3]
      scent = numbers lines[1]
      food = numbers lines[2]
      ant =
        [| for line in lines[3..] ->
               let fields = line.Split ' '
               int fields[0], int fields[1], int fields[2], int fields[3], uint32 fields[4] |] }

let start = worldIn (System.IO.Path.Combine(directory, "start.txt"))
let finish = worldIn (System.IO.Path.Combine(directory, "end.txt"))
let ticksRun = finish.ticks - start.ticks

let spec, reach =
    match arguments[1] with
    | "sim" ->
        { AntsBoard.boardSpec with
            scent = { AntsBoard.boardSpec.scent with side = start.side; across = int arguments[2]; storage = InBlock }
            ants = start.ants },
        None
    | _ -> AntsBoard.boardSpec, Some arguments[2]

if spec.scent.side <> start.side || spec.ants <> start.ants then
    failwith $"the board holds %d{spec.scent.side} x %d{spec.scent.side} and %d{spec.ants} ants; the dump is %d{start.side} and %d{start.ants}"

let top = AntsBoard.top spec

let client: AxiLiteClient =
    match reach with
    | None ->
        let sim = Sim(top.top, checkAsserts = true)
        sim.Reset()
        SimAxi.client sim
    | Some address -> (Warp11.Host.Network.openForMap address Warp11.Host.Network.defaultPort top.map).Client

let entry (name: string) =
    match top.registers |> List.tryFind (fst >> (=) name) with
    | Some(_, entry) -> entry
    | None -> failwith $"no register called '{name}'"

let set (name: string) (value: uint64) =
    let e = entry name
    client.write32 e.offset value

let pulse (name: string) =
    let e = entry name

    match e.kind with
    | PulseBit bit -> client.write32 e.offset (1UL <<< bit)
    | _ -> failwith $"'{name}' is not a pulse"

let get (name: string) =
    let e = entry name

    match e.kind with
    | RoField(low, bits) -> (client.read32 e.offset >>> low) &&& ((1UL <<< bits) - 1UL)
    | _ -> client.read32 e.offset

let waitIdle () =
    while get "running" = 1UL do
        ()

let words = wordsInRow spec.scent
let across = spec.scent.across
let clock = System.Diagnostics.Stopwatch.StartNew()

pulse "clear"
waitIdle ()

for at in 0 .. start.scent.Length - 1 do
    if start.scent[at] <> 0 || start.food[at] <> 0 then
        let row, column = at / start.side, at % start.side
        set "patch_at" (uint64 (row * words + column / across))
        set "patch_cell" (uint64 (column % across))
        set "patch_scent" (uint64 (uint32 start.scent[at]))
        set "patch_food" (uint64 start.food[at])
        pulse "patch_write"

for number, (x, y, heading, carrying, generator) in Array.indexed start.ant do
    set "ant_at" (uint64 number)
    set "ant_x" (uint64 (uint32 x))
    set "ant_y" (uint64 (uint32 y))
    set "ant_heading" (uint64 heading)
    set "ant_carrying" (uint64 carrying)
    set "ant_generator" (uint64 generator)
    pulse "ant_write"

set "ticks_value" (uint64 start.ticks)
pulse "ticks_write"
pulse "relist"
waitIdle ()
printfn $"world written in %.1f{clock.Elapsed.TotalSeconds} s"

set "run_count" (uint64 ticksRun)
pulse "run_start"
waitIdle ()
let cycles = get "run_cycles"
printfn $"%d{ticksRun} ticks in %d{cycles} cycles"
clock.Restart()

let signed (value: uint64) = int (int32 (uint32 value))

// The sums the hardware keeps, of the model's world.
let sums (world: World) =
    let mutable total, mixed, food = 0UL, 0u, 0u

    for row in 0 .. world.side - 1 do
        for word in 0 .. words - 1 do
            let wordSum =
                [ for i in 0 .. across - 1 -> let column = word * across + i in if column < world.side then uint64 (uint32 world.scent[row * world.side + column]) else 0UL ]
                |> List.sum

            total <- total + wordSum
            mixed <- mixed + uint32 wordSum * (uint32 (row * words + word) ||| 1u)

    for value in world.food do
        food <- food + uint32 value

    total, mixed, food

let wantedTotal, wantedMix, wantedFood = sums finish
let gotTotal = (get "scent_sum_high" <<< 32) ||| get "scent_sum"
let gotMix, gotFood = uint32 (get "scent_mix"), uint32 (get "food_sum")

let sumsWrong =
    if gotTotal <> wantedTotal || gotMix <> wantedMix || gotFood <> wantedFood then
        [ $"sums: scent %d{gotTotal} mixed %d{gotMix} food %d{gotFood}, the model %d{wantedTotal} %d{wantedMix} %d{wantedFood}" ]
    else
        []

// Every patch in the simulator; on the board, where it is slow, a
// sample, the sums standing for the rest.
let patchesRead =
    match reach with
    | None -> [ 0 .. finish.scent.Length - 1 ]
    | Some _ -> let random = System.Random 3 in [ for _ in 1..2000 -> random.Next finish.scent.Length ]

let wrongs =
    sumsWrong @
    [ for at in patchesRead do
          let row, column = at / start.side, at % start.side
          set "patch_at" (uint64 (row * words + column / across))
          set "patch_cell" (uint64 (column % across))
          let scent, food = signed (get "patch_scent_read"), int (get "patch_food_read")

          if scent <> finish.scent[at] || food <> finish.food[at] then
              yield $"patch row %d{row} column %d{column}: scent %d{scent} food %d{food}, the model %d{finish.scent[at]} and %d{finish.food[at]}"

      for number, (x, y, heading, carrying, generator) in Array.indexed finish.ant do
          set "ant_at" (uint64 number)

          let got =
              signed (get "ant_x_read"), signed (get "ant_y_read"), int (get "ant_heading_read"), int (get "ant_carrying_read"), uint32 (get "ant_generator_read")

          if got <> (x, y, heading, carrying, generator) then
              yield $"ant %d{number}: %A{got}, the model %A{(x, y, heading, carrying, generator)}"

      let stored, ticks = int (get "stored"), int (get "ticks")

      if stored <> finish.stored || ticks <> finish.ticks then
          yield $"stored %d{stored} and ticks %d{ticks}, the model %d{finish.stored} and %d{finish.ticks}" ]

printfn $"world read back in %.1f{clock.Elapsed.TotalSeconds} s"

match wrongs with
| [] -> printfn $"the sums over every patch, %d{patchesRead.Length} patches read one by one, every ant, the food stored and the ticks as the model has them after %d{ticksRun} ticks"
| first :: _ -> printfn $"WRONG at %d{wrongs.Length}: {first}"

// The core runs ticks, and says how many there are.
let console = AntsBoard.console client spec
let said = console.Session.Line "3 run-ticks ticks stored"
printfn $"the core ran 3 ticks and says ticks, stored: %A{said}"

match reach with
| Some _ ->
    let timed = if arguments.Length > 3 then int arguments[3] else 2000
    clock.Restart()
    set "run_count" (uint64 timed)
    pulse "run_start"
    waitIdle ()
    let seconds = clock.Elapsed.TotalSeconds
    let runCycles = get "run_cycles"
    let perTick = float runCycles / float timed
    printfn $"%d{timed} ticks: %d{runCycles} cycles, %.0f{perTick} a tick, at %d{AntsBoard.boardClockHz / 1_000_000} MHz %.0f{float AntsBoard.boardClockHz / perTick} ticks a second; %.2f{seconds} s by the host's clock"
| None -> ()
