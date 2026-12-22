// The cores and their network as a design for the KV260, for board.sh:
// the host's registers (the rounds to play, start, the cycles the game
// took, its answer), the network, and a module that stands where the
// cores go. The DSL cannot hold Verilog it did not write, so the module is
// only its ports here, and board.sh puts hazard3_cores in its place in the
// build directory this writes. Build Warp11 first.
//   dotnet fsi board.fsx <cores> <build directory>
//
// The design takes its name and what goes where the cores go, so that
// board_ported.fsx gives it cores the DSL did write, and is then the whole
// design, an app of its own on the board.
#r "../../bin/Debug/net10.0/Warp11.dll"
#load "network.fsx"
open Warp11
open Network

type ClusterIo =
    { run: Expr
      setting: Expr
      fromPort: Expr
      select: Expr
      write: Expr
      read: Expr
      written: Expr
      answered: Expr
      answer: Expr }

/// hazard3_cores.v's ports, and nothing behind them.
let standIn (cores: int) =
    defModule
        "Hazard3Cluster"
        (fun p ->
            { run = p.inPort "run" 1
              setting = p.inPort "setting" cellWidth
              fromPort = p.inPort "from_port" (cellWidth * cores)
              select = p.outPort "select" (selectBits * cores)
              write = p.outPort "write" cores
              read = p.outPort "read" cores
              written = p.outPort "written" (cellWidth * cores)
              answered = p.outPort "answered" 1
              answer = p.outPort "answer" cellWidth })
        (fun (io: ClusterIo) ->
            // A register, so that the module has the clock and the reset
            // hazard3_cores is to be given.
            let never = regBit "never"
            If io.run (fun () -> 0UL ==> never)
            never ==> io.answered

            for port in [ io.select; io.write; io.read; io.written; io.answer ] do
                lit 0UL (width port) ==> port)

type HostIo =
    { rounds: Expr
      start: Expr
      cycles: Expr -> unit
      cyclesHigh: Expr -> unit
      answer: Expr -> unit
      finished: Expr -> unit
      undelivered: Expr -> unit }

/// Cycles the cores are held in reset after `start`.
let holdCycles = 7UL

let design (name: string) (cores: int) (place: unit -> ClusterIo) : BoardTop.Design =
    BoardTop.design
        name
        (fun n ->
            { rounds = n.valueIn ("rounds", unsignedInt cellWidth)
              start = n.pulseIn "start"
              cycles = n.valueOut ("cycles", unsignedInt 32)
              cyclesHigh = n.valueOut ("cycles_high", unsignedInt 32)
              answer = n.valueOut ("answer", unsignedInt cellWidth)
              finished = n.valueOut ("finished", unsignedInt 1)
              undelivered = n.valueOut ("undelivered", unsignedInt 1) })
        (fun (io: HostIo) ->
            let between = network cores |> instanceNamed "between"
            let cluster = place ()
            cluster.select ==> between.selects
            cluster.write ==> between.writes
            cluster.read ==> between.reads
            cluster.written ==> between.writtens
            between.answers ==> cluster.fromPort
            io.rounds ==> cluster.setting

            // `start` resets the cores and lets them go; the count runs
            // from there until one of them answers.
            let holding = reg "game_holding" 3
            let running = regBit "game_running"
            let finished = regBit "game_finished"
            let cycles = reg "game_cycles" 64
            let answer = reg "game_answer" cellWidth
            running ==> cluster.run

            ifElse
                [ io.start,
                  (fun () ->
                      holdCycles ==> holding
                      0UL ==> running
                      0UL ==> finished
                      0UL ==> cycles)
                  bnot (eq holding (lit 0UL 3)),
                  (fun () ->
                      (holding - 1UL) ==> holding
                      If (eq holding (lit 1UL 3)) (fun () -> 1UL ==> running))
                  running &&& bnot finished &&& cluster.answered,
                  (fun () ->
                      1UL ==> finished
                      cluster.answer ==> answer)
                  running &&& bnot finished, (fun () -> (cycles + 1UL) ==> cycles) ]

            io.cycles (slice 31 0 cycles)
            io.cyclesHigh (slice 63 32 cycles)
            io.answer answer
            io.finished finished
            io.undelivered between.undelivered)

/// The build directory for a design, and what board.sh reads of it: where
/// each register is, and the top's name.
let write (directory: string) (design: BoardTop.Design) =
    let top = BoardTop.boardTop kv260 viaRegisters design
    Build.write directory top |> ignore

    for name, entry in top.registers do
        printfn $"register {name} %d{entry.offset}"

    printfn $"top {top.name}"

// Run as the script it writes the design with the stand-in; loaded by
// another it only defines it.
if System.IO.Path.GetFileName fsi.CommandLineArgs[0] = "board.fsx" then
    let cores = int fsi.CommandLineArgs[1]
    write fsi.CommandLineArgs[2] (design "RiscvMinority" cores (fun () -> standIn cores |> instanceNamed "cluster"))
