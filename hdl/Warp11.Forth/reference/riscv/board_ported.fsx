// The cores and their network as a design for the KV260 with nothing
// standing in: the cores are the port of Hazard3 to the DSL
// (hdl/Warp11.Hazard3, Cluster.fs), each on its memory with its program in
// it, and what this writes is the whole design. Build Warp11.Hazard3 first.
//   dotnet fsi board_ported.fsx <cores> <the directory of the cores' images> <build directory>
//
// Being all the DSL's, the design also runs in the Sim, driven through its
// registers as the host drives it on the board:
//   dotnet fsi board_ported.fsx <cores> <the directory of the cores' images> sim <rounds>...
#r "../../../Warp11.Hazard3/bin/Debug/net10.0/Warp11.dll"
#r "../../../Warp11.Hazard3/bin/Debug/net10.0/Warp11.Hazard3.dll"
#load "board.fsx"
open Warp11
open Warp11.Hazard3

/// Words of memory a core has, as hazard3_cores.v gives it.
let words = 4096

let cores = int fsi.CommandLineArgs[1]
let images = fsi.CommandLineArgs[2]

/// The cores, with the ports the stand-in has.
let ported () : Board.ClusterIo =
    let programs =
        [ for core in 0 .. cores - 1 -> Bench.readImage (System.IO.Path.Combine(images, $"image-%02d{core}.mem")) ]

    let cluster = Cluster.cluster benchRv32im words programs |> instanceNamed "cluster"

    { run = cluster.run
      setting = cluster.setting
      fromPort = cluster.from_port
      select = cluster.select
      write = cluster.write
      read = cluster.read
      written = cluster.written
      answered = cluster.answered
      answer = cluster.answer }

match List.ofArray fsi.CommandLineArgs[3..] with
| "sim" :: games ->
    let top = BoardTop.boardTop kv260 viaRegisters (Board.design "Hazard3Minority" cores ported)
    let sim = Sim(top.top)
    sim.Reset()
    let host = SimAxi.client sim
    let at (name: string) = top.registers |> List.find (fun (register, _) -> register = name) |> snd |> fun entry -> uint64 entry.offset

    for rounds in games do
        let clock = System.Diagnostics.Stopwatch.StartNew()
        host.write32 (at "rounds") (uint64 rounds)
        host.write32 (at "start") 1UL

        while host.read32 (at "finished") = 0UL do
            for _ in 1..1000 do
                sim.Tick()

        let cycles = (host.read32 (at "cycles_high") <<< 32) ||| host.read32 (at "cycles")
        let rate = float cycles / clock.Elapsed.TotalSeconds
        let answer = host.read32 (at "answer")
        let undelivered = host.read32 (at "undelivered")
        printfn $"{rounds} %d{cycles} %d{answer} %d{undelivered} (%.0f{rate} cycles a second)"
| [ directory ] -> Board.write directory (Board.design "Hazard3Minority" cores ported)
| _ -> failwith "board_ported.fsx <cores> <images> <build directory> | <cores> <images> sim <rounds>..."
