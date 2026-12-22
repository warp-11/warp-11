// NetLogo's Virus on a Network as every form of it here plays it, and the
// network it is played on: so many nodes placed at random, each linked to
// the nearest it is not yet linked to until there are three links a node
// (six ends), three nodes infected to begin with.
//
// The rule is NetLogo's with its settings as they ship (a 2.5% chance of
// spreading along a link a tick, a check every tick, 5% to recover, 5% of
// those to become resistant), made the same whatever order the nodes are
// taken in: a node draws from a generator of its own, an infected node
// draws for every neighbour and then for itself, and who is infected by a
// tick is settled from how the nodes stood at its start.
//
// Three nodes are infected to begin with for every 150, and no fewer than
// three. For several cores the nodes are numbered so that a core's are one
// run of numbers, either as they were made, which puts a link's two ends
// on different cores nearly always, or by where they are, which keeps
// most links inside a core.
//
// Run as the script it writes the network as a C header and prints the
// answer after so many ticks; <header>.counts has how many were infected
// at each tick's start. With a split and a number of cores it writes a
// header a core instead, core-0/network-of-nodes.h and on, each with that
// core's nodes. Loaded by another it only defines the model. Build
// Warp11.Forth first.
//   dotnet fsi virus.fsx <network-of-nodes.h, or the directory> <nodes> <ticks> [index | place] [cores]
#r "../../bin/Debug/net10.0/Warp11.dll"
#r "../../bin/Debug/net10.0/Warp11.Forth.dll"
open Warp11.Forth.Minority

let endsEach = 6
let seed = 1
let spreadPerMille = 25u
let recoverPercent = 5u
let resistPercent = 5u

let susceptible, infected, resistant = 0, 1, 2

type Network =
    { /// Who each node is linked to, in rising order.
      neighbours: int list[]
      firstState: int[]
      firstGenerator: uint32[] }

/// The network of so many nodes, numbered for `cores` cores as `split`
/// says: "index" as they were made, "place" by where they are.
let networkFor (nodes: int) (split: string) (cores: int) : Network =
    let outbreak = max 3 (nodes / 50)
    let random = System.Random seed
    let places = [| for _ in 1..nodes -> random.NextDouble(), random.NextDouble() |]
    let linked = Array.init nodes (fun _ -> System.Collections.Generic.SortedSet<int>())

    let distance (a: int) (b: int) =
        let (ax, ay), (bx, by) = places[a], places[b]
        (ax - bx) * (ax - bx) + (ay - by) * (ay - by)

    let mutable links = 0

    while links < endsEach * nodes / 2 do
        let from = random.Next nodes
        let others = [ for other in 0 .. nodes - 1 do if other <> from && not (linked[from].Contains other) then other ]

        if not others.IsEmpty then
            let nearest = others |> List.minBy (distance from)
            linked[from].Add nearest |> ignore
            linked[nearest].Add from |> ignore
            links <- links + 1

    let firstState = Array.create nodes susceptible

    while (firstState |> Array.filter ((=) infected) |> Array.length) < outbreak do
        firstState[random.Next nodes] <- infected

    // The node that has each number. By place: the nodes in strips from
    // left to right, each strip cut from bottom to top, a piece a core.
    let numbered =
        match split with
        | "index" -> [| 0 .. nodes - 1 |]
        | "place" ->
            let strips = int (System.Math.Round(sqrt (float cores)))
            if strips * strips <> cores then failwith $"by place wants a square number of cores, not %d{cores}"

            [| 0 .. nodes - 1 |]
            |> Array.sortBy (fun node -> fst places[node])
            |> Array.chunkBySize (nodes / strips)
            |> Array.collect (Array.sortBy (fun node -> snd places[node]))
        | other -> failwith $"a split is index or place, not '{other}'"

    let numberOf = Array.zeroCreate nodes
    numbered |> Array.iteri (fun number node -> numberOf[node] <- number)

    { neighbours = numbered |> Array.map (fun node -> linked[node] |> Seq.map (fun other -> numberOf[other]) |> Seq.sort |> List.ofSeq)
      firstState = numbered |> Array.map (fun node -> firstState[node])
      firstGenerator = [| for node in 0 .. nodes - 1 -> scramble (uint32 seed ^^^ uint32 node) |] }

let networkOf (nodes: int) : Network = networkFor nodes "index" 1

type Played =
    { /// How many were infected as each tick began.
      counts: int list
      /// How each node stood at the end.
      states: int[]
      answer: uint32 }

let play (network: Network) (ticks: int) : Played =
    let nodes = network.neighbours.Length
    let state = Array.copy network.firstState
    let generator = Array.copy network.firstGenerator

    let draw (node: int) (below: uint32) : uint32 =
        generator[node] <- generator[node] + stride
        scale (scramble generator[node]) below

    let counts = ResizeArray<int>()
    let mutable history = 0u

    for _ in 1..ticks do
        let exposed = Array.create nodes false
        let next = Array.copy state
        counts.Add(state |> Array.filter ((=) infected) |> Array.length)
        history <- history * 31u + uint32 counts[counts.Count - 1]

        for node in 0 .. nodes - 1 do
            if state[node] = infected then
                for neighbour in network.neighbours[node] do
                    if draw node 1000u < spreadPerMille then exposed[neighbour] <- true

                if draw node 100u < recoverPercent then
                    next[node] <- (if draw node 100u < resistPercent then resistant else susceptible)

        for node in 0 .. nodes - 1 do
            state[node] <- (if state[node] = susceptible && exposed[node] then infected else next[node])

    { counts = List.ofSeq counts
      states = state
      answer = history ^^^ (state |> Array.mapi (fun node s -> uint32 (node + 1) * uint32 s) |> Array.fold (+) 0u) }

/// Where each node's links start in the one list of them all, and one past
/// the last.
let startsOf (network: Network) : int[] = (0, network.neighbours) ||> Array.scan (fun at list -> at + list.Length)

if System.IO.Path.GetFileName fsi.CommandLineArgs[0] = "virus.fsx" then
    let out = fsi.CommandLineArgs[1]
    let nodes = int fsi.CommandLineArgs[2]
    let ticks = int fsi.CommandLineArgs[3]
    let split = if fsi.CommandLineArgs.Length > 4 then fsi.CommandLineArgs[4] else "index"
    let cores = if fsi.CommandLineArgs.Length > 5 then int fsi.CommandLineArgs[5] else 1
    let network = networkFor nodes split cores
    let played = play network ticks
    let joined (values: seq<string>) = String.concat "," values

    // The header for the nodes from `first`, `count` of them: their links
    // by the nodes' numbers in the whole network.
    let header (defines: string list) (first: int) (count: int) =
        let mine = network.neighbours[first .. first + count - 1]
        let starts = (0, mine) ||> Array.scan (fun at list -> at + list.Length)
        let generators = joined (network.firstGenerator[first .. first + count - 1] |> Seq.map (sprintf "0x%08Xu"))

        String.concat
            "\n"
            ([ "// Written by virus.fsx; do not edit."
               $"#define NODES %d{nodes}"
               $"#define TICKS %d{ticks}"
               $"#define SPREAD_PER_MILLE %d{spreadPerMille}"
               $"#define RECOVER_PERCENT %d{recoverPercent}"
               $"#define RESIST_PERCENT %d{resistPercent}" ]
             @ defines
             @ [ $"static const uint16_t first_link[%d{count + 1}] = {{{joined (starts |> Seq.map string)}}};"
                 $"static const uint16_t linked[%d{starts[count]}] = {{{joined (mine |> Seq.concat |> Seq.map string)}}};"
                 $"static const uint8_t starting_state[%d{count}] = {{{joined (network.firstState[first .. first + count - 1] |> Seq.map string)}}};"
                 $"static const uint32_t starting_generator[%d{count}] = {{{generators}}};"
                 "" ])

    if cores = 1 then
        System.IO.File.WriteAllText(out, header [] 0 nodes)
        System.IO.File.WriteAllLines(out + ".counts", played.counts |> Seq.map string)
        printfn $"virus-%d{nodes}-%d{ticks} %d{played.answer}"
    else
        let each = nodes / cores
        if each * cores <> nodes then failwith $"%d{nodes} nodes do not go into %d{cores} cores evenly"

        for core in 0 .. cores - 1 do
            let directory = System.IO.Path.Combine(out, $"core-%d{core}")
            System.IO.Directory.CreateDirectory directory |> ignore
            let defines = [ $"#define CORES %d{cores}"; $"#define NODE %d{core}"; $"#define NODES_EACH %d{each}" ]
            System.IO.File.WriteAllText(System.IO.Path.Combine(directory, "network-of-nodes.h"), header defines (core * each) each)

        System.IO.File.WriteAllLines(System.IO.Path.Combine(out, "counts"), played.counts |> Seq.map string)
        let inside = network.neighbours |> Array.mapi (fun node list -> list |> List.filter (fun other -> other / each = node / each) |> List.length) |> Array.sum
        let ends = network.neighbours |> Array.sumBy List.length
        printfn $"virus-%d{nodes}-%d{ticks}-{split}-%d{cores} %d{played.answer}"
        printfn $"links-inside-{split}-%d{cores} %.1f{100.0 * float inside / float ends}"
