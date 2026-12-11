/// The Mandelbrot picture by a Forth program and a farm of hardware lanes.
/// Threads that ask send the farm a row each to work out, and name a thread
/// that stores; a lane works a row out and sends that thread the row a cell
/// at a time, a bit a point, each with its place in the picture. A message
/// is all that passes between them.
module Warp11.Forth.Mandelbrot

open Warp11
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer
open Warp11.Forth.Benchmarks

let private cellWidth = boardCellWidth
let private cell = unsignedInt cellWidth

/// Points a cell of the picture holds: point `c` of a row is bit `c mod
/// 32` of the row's cell `c / 32`, set when the point never left.
let pointsACell = cellWidth

/// Cells in a row of `picture`.
let cellsARow (picture: Picture) =
    if picture.columns % pointsACell <> 0 then
        failwith $"a row is whole cells of %d{pointsACell} points, and %d{picture.columns} columns is not"

    picture.columns / pointsACell

/// Cells in the whole of `picture`.
let cellsOf (picture: Picture) = cellsARow picture * picture.rows

/// The picture in software: its cells, a row after a row.
let pictureCells (picture: Picture) : uint32[] =
    let perRow = cellsARow picture

    Array.Parallel.init (cellsOf picture) (fun at ->
        let cy = picture.top + int32 (at / perRow) * picture.step
        let first = at % perRow * pointsACell
        let mutable bits = 0u

        for point in 0 .. pointsACell - 1 do
            if escapeCount picture.limit (picture.left + int32 (first + point) * picture.step) cy = picture.limit then
                bits <- bits ||| (1u <<< point)

        bits)

/// Laps of a ring the picture takes: an iteration a lap, and one more for
/// a point that leaves, to find that it has.
let lapsOf (picture: Picture) : int64 =
    Array.Parallel.init picture.rows (fun row ->
        let cy = picture.top + int32 row * picture.step
        let mutable laps = 0L

        for column in 0 .. picture.columns - 1 do
            let count = escapeCount picture.limit (picture.left + int32 column * picture.step) cy
            laps <- laps + int64 (if count = picture.limit then count else count + 1)

        laps)
    |> Array.sum

// ---- a lane -------------------------------------------------------------------

/// Registers a product passes before it is used: what lets the multiply
/// keep the clock.
let productStages = 2

/// A fixed-point product from the whole of it, held at the largest or
/// smallest number when it does not fit: the cores' multiply.
let private saturated (whole: Expr) : Expr =
    let top = 2 * cellWidth - 1
    let kept = boardFractionBits + cellWidth - 1
    let above = slice top kept whole
    let spare = top - kept + 1
    let fits = eq above (lit 0UL spare) ||| eq above (lit ((1UL <<< spare) - 1UL) spare)
    let held = mux (slice top top whole) (lit (1UL <<< (cellWidth - 1)) cellWidth) (lit ((1UL <<< (cellWidth - 1)) - 1UL) cellWidth)
    mux fits (slice kept boardFractionBits whole) held

/// A row of `picture` worked out by a ring lane: `(who to answer, the row's
/// cy)` in, `(who to answer, which cell of the row, its bits)` out for every
/// cell, in order. A point goes round as its `x`, `y`, `cx` and count; the
/// three products are cut from the sums by `productStages` registers, so
/// three points are at work in a lane at once.
/// A row to work out: its imaginary part, the place in the picture of its
/// first cell, and the thread its cells are for.
let private rowJob = pins3 ("cy", cell) ("first", cell) ("storer", cell)

let ringLane (watch: Ring.Watch -> unit) (picture: Picture) : Fu.Fu<Expr * Expr * Expr, (Expr * Expr * Expr) * Expr * Expr> =
    let count = unsignedInt (bitsToHold (picture.limit + 1))
    let wide = unsignedInt (2 * cellWidth)
    let zero (format: NumberFormat) = lit 0UL format.totalWidth
    let whole (a: Expr) (b: Expr) : Expr = asUInt (mul (asSInt a) (asSInt b))

    Ring.laneWatched
        watch
        $"mandelbrot_ring_%d{picture.columns}_%d{picture.limit}"
        cellWidth
        { job = rowJob
          walk = pins1 ("cx", cell)
          element = pins4 ("x", cell) ("y", cell) ("cx", cell) ("n", count)
          elements = picture.columns
          resultBits = 1
          begins = fun _ -> lit (uint64 (uint32 picture.left)) cellWidth
          advances = fun cx -> cx + lit (uint64 (uint32 picture.step)) cellWidth
          starts = fun _ cx -> zero cell, zero cell, cx, zero count
          lap =
            Ring.stage (fun _ (x, y, cx, n) -> whole x x, whole y y, whole x y, cx, n)
            |> Ring.cut productStages (pins5 ("xx_whole", wide) ("yy_whole", wide) ("xy_whole", wide) ("cx", cell) ("n", count))
            |> Ring.finish (fun here (xx, yy, xy, cx, n) ->
                let cy, _, _ = here.job
                let kept (what: string) (product: Expr) : Expr =
                    let value = wire $"{here.name}_{what}" cellWidth
                    saturated product ==> value
                    value

                let xx, yy, xy = kept "xx" xx, kept "yy" yy, kept "xy" xy
                let escaped = bnot (lt (xx + yy) (lit (4UL <<< boardFractionBits) cellWidth))
                let more = n + 1UL

                { next = xx - yy + cx, cat (slice (cellWidth - 2) 0 xy) (lit 0UL 1) + cy, cx, more
                  finished = escaped ||| eq more (uint64 picture.limit)
                  result = bnot escaped }) }

// ---- the farm, a node among the messages -------------------------------------

/// What a measured farm counts each cycle: how many of its lanes were
/// each of the four things a lane can be, whether a beat of a message
/// leaving it was held, and whether one was sent.
let farmWatched = [ "lanes_working"; "lanes_no_row"; "lanes_blocked"; "lanes_row_end"; "farm_held"; "farm_sent" ]

/// What a measured design counts of its cores each cycle: how many had a
/// beat arriving and did not take it, and how many took one.
let coreWatched = [ "cores_refusing"; "cores_taking" ]

let watched = farmWatched @ coreWatched

type RingFarmPorts =
    { node: MessageNodePorts
      /// A measured farm's counts for the cycle, in the order of `farmWatched`.
      watch: Expr list }

/// `lanes` ring lanes as a node: `[its address; the row's cy; the place of
/// its first cell; who stores]` in, and for every cell of the row `[who
/// stores; its place; its bits]` back. A measured farm also says what its
/// lanes did each cycle.
let ringFarm (nodeBits: int) (picture: Picture) (lanes: int) (measured: bool) : TypedModule<RingFarmPorts> =
    let countBits = bitsToHold (lanes + 1)

    defModule
        $"MandelbrotRingFarm%d{lanes}"
        (fun p ->
            { node = messageNodePorts p cellWidth nodeBits
              watch = [ if measured then for what in farmWatched -> p.outPort what countBits ] })
        (fun io ->
            let seen = ResizeArray<Ring.Watch>()
            let lane = ringLane (if measured then seen.Add else ignore) picture
            let placed = pins3 ("storer", cell) ("place", cell) ("bits", cell)

            let leaving =
                messageServe
                    io.node
                    lane.operands
                    placed
                    (Fu.farm Fu.Farm.AsDone [] lane "lane" lanes
                     >> streamMapTo placed (fun ((_, first, storer), which, bits) -> storer, first + which, bits))

            if measured then
                let among (what: string) (pick: Ring.Watch -> Expr) =
                    reduceTreeRegistered $"watch_{what}" countBits (+) [ for watch in seen -> pad countBits (pick watch) ]

                let counts =
                    [ among "working" (fun watch -> watch.working)
                      among "no_row" (fun watch -> watch.noJob)
                      among "blocked" (fun watch -> watch.blocked)
                      among "row_end" (fun watch -> watch.jobEnd)
                      pad countBits (leaving.valid &&& bnot leaving.ready)
                      pad countBits (leaving.valid &&& leaving.ready) ]

                for count, port in List.zip counts io.watch do
                    count ==> port)

// ---- the program ---------------------------------------------------------------

/// What the example is built with: the picture, the lanes that work it
/// out, and the cores the program runs on, each with a thread that asks
/// for rows and one that stores them.
type Shape =
    { picture: Picture
      lanes: int
      cores: int
      /// Threads that store on each core, each with one that asks.
      storers: int
      /// Whether the design counts what its lanes do with their cycles.
      measured: bool }

/// The Benchmarks Game's picture on the board: every lane the KV260's
/// multipliers hold at twelve a lane.
let boardShape = { picture = gamePicture; lanes = 104; cores = boardCores; storers = 1; measured = false }

/// A picture the simulator can finish.
let smallShape =
    { picture =
        { columns = 64
          rows = 48
          step = 192 <<< 16
          left = -8192 <<< 16
          top = -4608 <<< 16
          limit = 50 }
      lanes = 4
      cores = 2
      storers = 1
      measured = false }

type MandelbrotPorts =
    { answer: StreamOutputPorts<Expr list>
      /// Where a thread is started to have it placed.
      workers: Input
      /// The farm of lanes.
      lanes: Input
      /// The picture, a cell at an index.
      picture: ForthWindow }

let private kindOf (shape: Shape) =
    forthKind
        "ForthMandelbrot"
        cellWidth
        { data = 63; returns = 63; mailbox = 7; message = 4; outgoing = 128; incoming = 256 }
        (fun k ->
            { answer = k.streamOut "answer" [ "value", cell ]
              workers = k.destination "workers"
              lanes = k.destination "lanes"
              picture = k.window "picture" (cellsOf shape.picture) cell WriteOnly })

/// The program: a thread a row asks a lane for the row and stores each
/// cell as it comes; the first thread keeps `window` of them at work.
let sourceOf (shape: Shape) =
    let picture = shape.picture
    let pairs = shape.cores * shape.storers

    if picture.rows % pairs <> 0 then
        failwith $"%d{picture.rows} rows are not a whole number for each of %d{pairs} threads that ask"

    String.concat
        "\n"
        [ $"%d{picture.step} constant step"
          $"%d{picture.top} constant top"
          $"%d{cellsARow picture} constant row-cells"
          $"%d{int64 picture.step * int64 pairs} constant asked-step"
          $"%d{cellsARow picture * pairs} constant asked-cells"
          ": asker ( cy first storer -- )"
          "  >r"
          $"  %d{picture.rows / pairs} begin >r"
          "    with over over r> r@ swap >r lanes send"
          "    swap asked-step + swap asked-cells +"
          "  r> 1 - dup 0= until drop"
          "  2drop r> drop ;"
          ": storer ( cy first -- )"
          "  with over over self this-core spawn asker 2drop"
          "  begin receive ( place bits ) swap picture! again ;"
          ": picture"
          "  top 0"
          $"  %d{pairs} begin >r with over over workers spawn storer swap step + swap row-cells + r> 1 - dup 0= until drop"
          "  2drop 1 answer out ;"
          ": main ;" ]

// ---- the design ----------------------------------------------------------------

/// What the host sets and reads, and the picture in its memory.
type MandelbrotIo =
    { start: Expr
      cycles: Expr -> unit
      cyclesHigh: Expr -> unit
      /// The program has answered and every cell it stored is in memory.
      finished: Expr -> unit
      /// Cells of the picture that have reached memory.
      stored: Expr -> unit
      fault: Expr -> unit
      undelivered: Expr -> unit
      /// A measured design's counts, each as its low and high halves.
      watch: ((Expr -> unit) * (Expr -> unit)) list
      picture: BoardTop.Region<Expr> }

let private pictureRecord = pins1 ("bits", cell)

/// The cores, the placing unit and the farm on a grid, the picture a
/// region. `start` starts the program's first thread; the count runs until
/// it has answered and the last cell has landed.
let designOf (shape: Shape) : BoardTop.Design =
    let build = boardBuild
    let kind = kindOf shape
    let program = compileWith kind.kind (sourceOf shape) [ "picture" ]
    let entry = program.words |> List.find (fst >> (=) "picture") |> snd
    let cells = cellsOf shape.picture

    BoardTop.design
        "ForthMandelbrot"
        (fun n ->
            { start = n.pulseIn "start"
              cycles = n.valueOut ("cycles", unsignedInt 32)
              cyclesHigh = n.valueOut ("cycles_high", unsignedInt 32)
              finished = n.valueOut ("finished", unsignedInt 1)
              stored = n.valueOut ("stored", unsignedInt 32)
              fault = n.valueOut ("fault", unsignedInt 1)
              undelivered = n.valueOut ("undelivered", unsignedInt 1)
              watch =
                [ if shape.measured then
                      for what in watched -> n.valueOut (what, unsignedInt 32), n.valueOut ($"{what}_high", unsignedInt 32) ]
              picture = n.region ("picture", pictureRecord, cells, Writes, SharedWithHost) })
        (fun io ->
            let farm = ringFarm build.nodeBits shape.picture shape.lanes shape.measured |> instanceNamed "farm"

            let cluster =
                Cluster.cluster build kind program shape.cores (fun ports -> ports.answer) [ farm.node.messages ] io.start (lit (uint64 entry) cellWidth)

            let all = cluster.cores

            for core in all do
                cluster.workers ==> core.ports.workers
                farm.node.address ==> core.ports.lanes

            // The picture: every core's stores, one after another into the
            // region.
            let index = layout1 ("index", indexWidthOf cells)
            let tag = layout1 ("tag", 1)

            let landed =
                [ for at, core in List.indexed all ->
                      match core.ports.picture.write with
                      | Some stores -> streamOfOutputPorts stores |> connectAs Connection.Forward
                      | None -> failwith "the kind writes its picture" ]
                |> streamMergeTree
                |> streamMapTo (layoutJoin3 index pictureRecord tag) (fun (at, bits) -> at, bits, lit 1UL 1)
                |> io.picture.write tag

            lit 1UL 1 ==> landed.ready
            let stored = reg "picture_stored" 32

            let running = regBit "picture_running"
            let answered = regBit "program_answered"
            let finished = regBit "picture_finished"
            let cycles = reg "picture_cycles" 64

            ifElse
                [ io.start, (fun () -> 0UL ==> stored)
                  landed.valid, (fun () -> (stored + 1UL) ==> stored) ]

            ifElse
                [ io.start,
                  (fun () ->
                      1UL ==> running
                      0UL ==> answered
                      0UL ==> finished
                      0UL ==> cycles)
                  running &&& answered &&& eq stored (uint64 cells),
                  (fun () ->
                      0UL ==> running
                      1UL ==> finished)
                  running,
                  (fun () ->
                      (cycles + 1UL) ==> cycles
                      If cluster.answering (fun () -> 1UL ==> answered)) ]

            if shape.measured then
                let coreBits = bitsToHold (shape.cores + 1)

                let among (what: string) (pick: StreamInputPorts<Expr list> -> Expr) =
                    reduceTreeRegistered $"watch_{what}" coreBits (+) [ for core in all -> pad coreBits (pick core.messages.arriving) ]

                let counts =
                    farm.watch
                    @ [ among "cores_refusing" (fun arriving -> arriving.valid &&& bnot arriving.ready)
                        among "cores_taking" (fun arriving -> arriving.valid &&& arriving.ready) ]

                for what, (count, (low, high)) in List.zip watched (List.zip counts io.watch) do
                    let total = reg $"{what}_total" 64

                    ifElse
                        [ io.start, (fun () -> 0UL ==> total)
                          running, (fun () -> (total + pad 64 count) ==> total) ]

                    low (slice 31 0 total)
                    high (slice 63 32 total)

            io.cycles (slice 31 0 cycles)
            io.cyclesHigh (slice 63 32 cycles)
            io.finished finished
            io.stored stored
            io.fault cluster.fault
            io.undelivered cluster.undelivered)

/// Bytes of the host's memory the example asks the board to set aside:
/// room for the Benchmarks Game's picture at a cell a beat.
let arenaBytes = 256 <<< 20

/// The board the example is built for: the KV260 with that much of the
/// host's memory.
let board =
    { kv260 with hostMemory = kv260.hostMemory |> Option.map (fun memory -> { memory with arenaBytes = arenaBytes }) }

let topOf (shape: Shape) : BoardTop.BoardTop = BoardTop.boardTop board viaHostMemory (designOf shape)

// ---- in the simulator ----------------------------------------------------------

/// What a run in the simulator found.
type SimRun =
    { cycles: uint64
      /// Cells of the picture that differ from software's.
      wrong: int
      cells: int
      /// Points of the picture that never left.
      inside: int
      /// Cycles the lanes would take with every multiplier at work every
      /// cycle and nothing else to wait for.
      atBest: int64
      fault: bool
      undelivered: bool
      /// A measured design's counts, by name.
      watch: (string * uint64) list }

/// The example in the simulator, the host's memory behind it: the picture
/// worked out, then read from that memory and held against software's.
let runInSimulator (shape: Shape) (limit: int) : SimRun =
    let host = BoardTop.simHost (topOf shape)
    let cells = cellsOf shape.picture
    host.write "start" 1UL

    let rec wait (left: int) =
        if host.sim.Peek "picture_finished" = 0UL then
            if left = 0 then
                let stored = host.sim.Peek "picture_stored"
                failwith $"the picture was not finished after %d{limit} cycles; %d{stored} of %d{cells} cells stored"

            host.cycle ()
            wait (left - 1)

    wait limit
    let expected = pictureCells shape.picture
    let stored (at: int) = System.BitConverter.ToUInt32(host.memory, host.recordAt "PICTURE" at)

    { cycles = (host.read "cycles_high" <<< 32) ||| host.read "cycles"
      wrong = Seq.sum (seq { for at in 0 .. cells - 1 -> if stored at = expected[at] then 0 else 1 })
      cells = cells
      inside = expected |> Array.sumBy (fun bits -> System.Numerics.BitOperations.PopCount bits)
      atBest = lapsOf shape.picture / int64 shape.lanes
      fault = host.read "fault" <> 0UL
      undelivered = host.read "undelivered" <> 0UL
      watch =
        [ if shape.measured then
              for what in watched -> what, (host.read $"{what}_high" <<< 32) ||| host.read what ] }

/// The example's own claim: the picture in the host's memory is software's,
/// cell for cell, with rows of two cells and of four.
let checks: (string * (unit -> string option)) list =
    [ for columns in [ 64; 128 ] ->
          $"the Mandelbrot example stores software's picture, %d{columns} columns",
          fun () ->
              let shape = { smallShape with picture = { smallShape.picture with columns = columns } }
              let run = runInSimulator shape 400_000

              if run.wrong <> 0 then Some $"%d{run.wrong} of %d{run.cells} cells differ"
              elif run.fault then Some "a thread faulted"
              elif run.undelivered then Some "a message went undelivered"
              else None ]
    @ [ "a measured Mandelbrot accounts for every lane's every cycle, and stores the same picture",
        fun () ->
            let run = runInSimulator { smallShape with measured = true } 400_000
            let plain = runInSimulator smallShape 400_000
            let lanes = run.watch |> List.filter (fun (what, _) -> what.StartsWith "lanes_") |> List.sumBy snd
            let whole = uint64 smallShape.lanes * (run.cycles + 1UL)

            if run.wrong <> 0 then Some $"%d{run.wrong} of %d{run.cells} cells differ"
            elif run.cycles <> plain.cycles then Some $"%d{run.cycles} cycles measured and %d{plain.cycles} plain"
            elif lanes <> whole then Some $"%d{lanes} lane-cycles counted of %d{whole}"
            else None ]
