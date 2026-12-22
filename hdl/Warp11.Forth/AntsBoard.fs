/// The ants model on the KV260 (`notes/ANTS_IN_LANES.md`): the lanes of
/// `AntsLanes` holding the world, a Forth core beside them that runs
/// ticks and reads the counts, its debug port behind the host's bridge,
/// and the host reaching every patch and ant through registers.
module Warp11.Forth.AntsBoard

open Warp11
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer
open Warp11.Forth.AntsLanes

let private cell = unsignedInt 32

/// What the core reaches of the lanes.
type SteerPorts =
    { /// Ticks to run, a count a beat.
      run: StreamOutputPorts<Expr list>
      /// What the lanes say: the ticks done, the food stored, whether
      /// ticks are running, the cycles the last run took.
      counts: ForthWindow }

let steerDepths = { data = 15; returns = 15; mailbox = 7; message = 4; outgoing = 128; incoming = 2 }

let steerKind =
    forthKind "AntsSteer" 32 steerDepths (fun k ->
        { run = k.streamOut "run" [ "count", cell ]
          counts = k.window "counts" 4 cell ReadOnly })

let steerSource =
    """
: ticks ( -- n ) 0 counts@ ;
: stored ( -- n ) 1 counts@ ;
: running? ( -- flag ) 2 counts@ ;
: cycles ( -- n ) 3 counts@ ;
: run-ticks ( n -- ) run out begin running? 0= until ;
: main ;
"""

let steerBuild = { ForthBuild.allBlock 2 with debug = true; codeWords = 1024 }

/// The world the board holds: as large as its UltraRAM keeps at 32
/// patches a word, with NetLogo's ants to the patch.
let boardSpec =
    { scent =
        { side = 701
          across = 32
          diffusion = Ants.netLogos.diffusion
          evaporation = Ants.netLogos.evaporation
          storage = InUltra }
      ants = 12_185
      foodBits = 2 }

let boardClockHz = 125_000_000

type AntsBoardIo =
    { debug: OnBoard.ReplIo
      patchAt: Expr
      patchCell: Expr
      patchScent: Expr
      patchFood: Expr
      patchWrite: Expr
      patchScentRead: Expr -> unit
      patchFoodRead: Expr -> unit
      antAt: Expr
      antX: Expr
      antY: Expr
      antHeading: Expr
      antCarrying: Expr
      antGenerator: Expr
      antWrite: Expr
      antXRead: Expr -> unit
      antYRead: Expr -> unit
      antHeadingRead: Expr -> unit
      antCarryingRead: Expr -> unit
      antGeneratorRead: Expr -> unit
      ticksValue: Expr
      ticksWrite: Expr
      relist: Expr
      clear: Expr
      runCount: Expr
      runStart: Expr
      ticks: Expr -> unit
      stored: Expr -> unit
      running: Expr -> unit
      runCycles: Expr -> unit
      scentSum: Expr -> unit
      scentSumHigh: Expr -> unit
      scentMix: Expr -> unit
      foodSum: Expr -> unit }

let design (spec: AntsSpec) : BoardTop.Design =
    let scent = spec.scent
    let across = scent.across
    let addressBits = addressWidth scent
    let cellBits = max 1 (ceilLog2 across)
    let antBits = bitsToHold (spec.ants + 1)
    let program = compileWith steerKind.kind steerSource (Repl.definedIn steerSource)

    BoardTop.design
        "AntsLanes"
        (fun n ->
            { debug = OnBoard.debugNeeds n 32
              patchAt = n.valueIn ("patch_at", unsignedInt addressBits)
              patchCell = n.valueIn ("patch_cell", unsignedInt cellBits)
              patchScent = n.valueIn ("patch_scent", cell)
              patchFood = n.valueIn ("patch_food", unsignedInt spec.foodBits)
              patchWrite = n.pulseIn "patch_write"
              patchScentRead = n.valueOut ("patch_scent_read", cell)
              patchFoodRead = n.valueOut ("patch_food_read", unsignedInt spec.foodBits)
              antAt = n.valueIn ("ant_at", unsignedInt antBits)
              antX = n.valueIn ("ant_x", cell)
              antY = n.valueIn ("ant_y", cell)
              antHeading = n.valueIn ("ant_heading", unsignedInt 9)
              antCarrying = n.valueIn ("ant_carrying", unsignedInt 1)
              antGenerator = n.valueIn ("ant_generator", cell)
              antWrite = n.pulseIn "ant_write"
              antXRead = n.valueOut ("ant_x_read", cell)
              antYRead = n.valueOut ("ant_y_read", cell)
              antHeadingRead = n.valueOut ("ant_heading_read", unsignedInt 9)
              antCarryingRead = n.valueOut ("ant_carrying_read", unsignedInt 1)
              antGeneratorRead = n.valueOut ("ant_generator_read", cell)
              ticksValue = n.valueIn ("ticks_value", cell)
              ticksWrite = n.pulseIn "ticks_write"
              relist = n.pulseIn "relist"
              clear = n.pulseIn "clear"
              runCount = n.valueIn ("run_count", cell)
              runStart = n.pulseIn "run_start"
              ticks = n.valueOut ("ticks", cell)
              stored = n.valueOut ("stored", cell)
              running = n.valueOut ("running", unsignedInt 1)
              runCycles = n.valueOut ("run_cycles", cell)
              scentSum = n.valueOut ("scent_sum", cell)
              scentSumHigh = n.valueOut ("scent_sum_high", cell)
              scentMix = n.valueOut ("scent_mix", cell)
              foodSum = n.valueOut ("food_sum", cell) })
        (fun io ->
            let world = antsWorld spec |> instanceNamed "world"
            let core = forthCore steerBuild steerKind program |> instanceNamed "core"
            lit 0UL steerBuild.nodeBits ==> core.messages.node
            let arriving = core.messages.arriving.layout.pack core.messages.arriving.payload
            lit 0UL 1 ==> core.messages.arriving.valid
            lit 0UL 32 ==> arriving[0]
            lit 0UL 1 ==> arriving[1]
            lit 1UL 1 ==> (streamOfOutputPorts core.messages.leaving).ready
            OnBoard.debugBehind io.debug steerBuild 32 core
            io.debug.fault core.fault

            // ---- runs of ticks, asked by the core or the host ----
            let runLeft = reg "run_left" 32
            let runCycles = reg "run_cycles_count" 32
            let justStarted = regBit "run_just_started"
            let running = wireBit "running_now"
            (bnot (eq runLeft 0UL) ||| world.busy ||| justStarted) ==> running
            let asked = streamOfOutputPorts core.ports.run
            bnot running ==> asked.ready
            let fromCore = wireBit "run_from_core"
            (asked.valid &&& bnot running) ==> fromCore
            let fromHost = wireBit "run_from_host"
            (io.runStart &&& bnot running &&& bnot fromCore) ==> fromHost
            let startsTick = wireBit "run_starts_tick"
            (bnot (eq runLeft 0UL) &&& bnot world.busy &&& bnot justStarted) ==> startsTick
            startsTick ==> world.start
            startsTick ==> justStarted

            ifElse
                [ fromCore,
                  (fun () ->
                      (asked.layout.pack asked.payload)[0] ==> runLeft
                      0UL ==> runCycles)
                  fromHost,
                  (fun () ->
                      io.runCount ==> runLeft
                      0UL ==> runCycles)
                  startsTick, (fun () -> (runLeft - 1UL) ==> runLeft) ]

            If (running &&& bnot fromCore &&& bnot fromHost) (fun () -> (runCycles + 1UL) ==> runCycles)

            let countsWindow: ReadWindow =
                { words = 4
                  wordWidth = 32
                  read =
                    fun requests ->
                        requests
                        |> streamMapTo (layout1 ("word", 32)) (fun index ->
                            let at = wire "counts_at" 2
                            slice 1 0 index ==> at
                            selectIndexed at [ world.ticks; world.stored; pad 32 running; runCycles ]) }

            serveReadWindow core.ports.counts countsWindow

            // ---- a patch, read and written by the host: its word read,
            // the cell changed, the word written ----
            let patchStep = reg "patch_step" 2
            io.patchAt ==> world.probeAddress

            ifElse
                [ io.patchWrite &&& eq patchStep 0UL, (fun () -> 1UL ==> patchStep)
                  eq patchStep 1UL, (fun () -> 2UL ==> patchStep)
                  eq patchStep 2UL, (fun () -> 0UL ==> patchStep) ]

            let scentCells = [ for i in 0 .. across - 1 -> slice (32 * i + 31) (32 * i) world.probeScent ]
            let foodCells = [ for i in 0 .. across - 1 -> slice (spec.foodBits * i + spec.foodBits - 1) (spec.foodBits * i) world.probeFood ]
            let cellAt = wire "patch_cell_at" cellBits
            io.patchCell ==> cellAt
            io.patchScentRead (selectIndexed cellAt scentCells)
            io.patchFoodRead (selectIndexed cellAt foodCells)
            eq patchStep 2UL ==> world.fillValid
            io.patchAt ==> world.fillAddress
            catAll (List.rev [ for i, old in List.indexed scentCells -> mux (eq cellAt (uint64 i)) io.patchScent old ]) ==> world.fillScent
            catAll (List.rev [ for i, old in List.indexed foodCells -> mux (eq cellAt (uint64 i)) io.patchFood old ]) ==> world.fillFood

            // ---- an ant, read and written by the host ----
            io.antWrite ==> world.antFillValid
            io.antAt ==> world.antFill.number
            io.antX ==> world.antFill.x
            io.antY ==> world.antFill.y
            io.antHeading ==> world.antFill.heading
            io.antCarrying ==> world.antFill.carrying
            io.antGenerator ==> world.antFill.generator
            io.antAt ==> world.antProbeNumber
            io.antXRead world.antProbe.x
            io.antYRead world.antProbe.y
            io.antHeadingRead world.antProbe.heading
            io.antCarryingRead world.antProbe.carrying
            io.antGeneratorRead world.antProbe.generator

            io.ticksWrite ==> world.ticksFillValid
            io.ticksValue ==> world.ticksFill
            io.relist ==> world.relist
            io.clear ==> world.clear
            io.ticks world.ticks
            io.stored world.stored
            io.running running
            io.runCycles runCycles
            io.scentSum world.scentSum
            io.scentSumHigh world.scentSumHigh
            io.scentMix world.scentMix
            io.foodSum world.foodSum)

let top (spec: AntsSpec) : BoardTop.BoardTop = BoardTop.boardTop (kv260At boardClockHz) viaRegisters (design spec)

/// The console at the core of `top`, through `client`.
let console (client: AxiLiteClient) (spec: AntsSpec) : Repl.Console =
    OnBoard.debugConsoleLaid client (top spec) steerKind.kind steerBuild steerSource (Repl.definedIn steerSource)
