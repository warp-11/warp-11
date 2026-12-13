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

/// Cells the picture's region takes in one write.
let cellsAWrite = 4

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

/// Where a lap of a lane is cut by registers, which is what lets it keep
/// a clock: `products` registers a product passes before it is used, and
/// `kept` whether the products, held to the numbers that fit, are
/// registered before they are summed.
type LaneDepth = { products: int; kept: bool }

/// The lap the board's lanes are built with.
let boardDepth = { products = 2; kept = false }

/// The clock domain the lanes are in when they have a clock of their own.
let lanesDomain = clockDomain "lanes"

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
/// three products are cut from the sums by the registers `depth` states,
/// and a point is at work in a lane for each cut and one more.
/// A row to work out: its imaginary part, the place in the picture of its
/// first cell, and the thread its cells are for.
let private rowJob = pins3 ("cy", cell) ("first", cell) ("storer", cell)

let ringLane (watch: Ring.Watch -> unit) (depth: LaneDepth) (picture: Picture) : Fu.Fu<Expr * Expr * Expr, (Expr * Expr * Expr) * Expr * Expr> =
    let count = unsignedInt (bitsToHold (picture.limit + 1))
    let wide = unsignedInt (2 * cellWidth)
    let zero (format: NumberFormat) = lit 0UL format.totalWidth
    let whole (a: Expr) (b: Expr) : Expr = asUInt (mul (asSInt a) (asSInt b))

    let held (here: Ring.Here<Expr * Expr * Expr>) (xx: Expr, yy: Expr, xy: Expr, cx: Expr, n: Expr) =
        let kept (what: string) (product: Expr) : Expr =
            let value = wire $"{here.name}_{what}" cellWidth
            saturated product ==> value
            value

        kept "xx" xx, kept "yy" yy, kept "xy" xy, cx, n

    let summed (here: Ring.Here<Expr * Expr * Expr>) (xx: Expr, yy: Expr, xy: Expr, cx: Expr, n: Expr) : Ring.Outcome<Expr * Expr * Expr * Expr> =
        let cy, _, _ = here.job
        let escaped = bnot (lt (xx + yy) (lit (4UL <<< boardFractionBits) cellWidth))
        let more = n + 1UL

        { next = xx - yy + cx, cat (slice (cellWidth - 2) 0 xy) (lit 0UL 1) + cy, cx, more
          finished = escaped ||| eq more (uint64 picture.limit)
          result = bnot escaped }

    let products =
        Ring.stage (fun _ (x, y, cx, n) -> whole x x, whole y y, whole x y, cx, n)
        |> Ring.cut depth.products (pins5 ("xx_whole", wide) ("yy_whole", wide) ("xy_whole", wide) ("cx", cell) ("n", count))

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
            if depth.kept then
                products
                |> Ring.also held
                |> Ring.cut 1 (pins5 ("xx_kept", cell) ("yy_kept", cell) ("xy_kept", cell) ("cx_kept", cell) ("n_kept", count))
                |> Ring.finish summed
            else
                products |> Ring.finish (fun here reached -> summed here (held here reached)) }

// ---- the farm, a node among the messages -------------------------------------

/// What a measured farm counts each cycle: how many of its lanes were
/// each of the four things a lane can be, whether a beat of a message
/// leaving it was held, and whether one was sent.
let farmWatched = [ "lanes_working"; "lanes_no_row"; "lanes_blocked"; "lanes_row_end"; "farm_held"; "farm_sent" ]

/// What a measured design counts of its cores each cycle: how many had a
/// beat arriving and did not take it, and how many took one.
let coreWatched = [ "cores_refusing"; "cores_taking" ]

/// What a measured design counts of its stores each cycle: how many cores
/// had a store the writer had not taken, whether the one stream to the
/// picture's region was held, and whether it moved a cell.
let storeWatched = [ "stores_waiting"; "writer_held"; "writer_taking" ]

let watched = farmWatched @ coreWatched @ storeWatched

/// The lanes' cells of a result: who stores, where, and the bits.
let private placed = pins3 ("storer", cell) ("place", cell) ("bits", cell)

type LaneNodePorts =
    { node: MessageNodePorts
      /// A measured lane's four things, one of them up each cycle: working,
      /// no row, blocked, at a row's end.
      watch: Expr list }

/// One ring lane as a node: `[its address; the row's cy; the place of its
/// first cell; who stores]` in, and for every cell of the row `[who
/// stores; its place; its bits]` back.
let laneNode (nodeBits: int) (depth: LaneDepth) (picture: Picture) (measured: bool) : TypedModule<LaneNodePorts> =
    defModule
        "MandelbrotLaneNode"
        (fun p ->
            { node = messageNodePorts p cellWidth nodeBits
              watch = [ if measured then for what in [ "working"; "no_row"; "blocked"; "row_end" ] -> p.outPort what 1 ] })
        (fun io ->
            let seen = ResizeArray<Ring.Watch>()
            let lane = ringLane (if measured then seen.Add else ignore) depth picture

            messageServe
                io.node
                lane.operands
                placed
                (Fu.stage [] lane "lane"
                 >> streamMapTo placed (fun ((_, first, storer), which, bits) -> storer, first + which, bits))
            |> ignore

            if measured then
                let watch = Seq.exactlyOne seen

                for value, port in List.zip [ watch.working; watch.noJob; watch.blocked; watch.jobEnd ] io.watch do
                    value ==> port)

type RingFarmPorts =
    { /// The groups of lanes, each a node.
      groups: MessagePorts list
      /// Each group's address: a row sent there goes to whichever of its
      /// lanes is free.
      addresses: Output list
      /// A message named a lane that is not there.
      undelivered: Output
      /// A measured farm's counts for the cycle, in the order of `farmWatched`.
      watch: Expr list
      /// A measured farm on a clock of its own keeps the totals itself, in
      /// its own cycles: it counts while this is up and starts again from
      /// nothing when it rises.
      counting: Input option
      totals: Output list }

/// `lanes` ring lanes in `groups` equal groups, each lane a node and each
/// group the leaves of one node. `waiting` is the most rows that are asked
/// of one group while every lane of it has a row: they wait in a queue at
/// the group, where a row waiting in the network would hold up whatever
/// came behind it. A measured farm also says what its lanes did each cycle.
let private ringFarmIn (own: bool) (nodeBits: int) (depth: LaneDepth) (picture: Picture) (lanes: int) (groups: int) (waiting: int) (measured: bool) : TypedModule<RingFarmPorts> =
    if groups < 1 || lanes % groups <> 0 then
        failwith $"%d{lanes} lanes are not a whole number for each of %d{groups} groups"

    let each = lanes / groups
    let countBits = bitsToHold (lanes + 1)
    let lane = laneNode (nodeBits + bitsToHold (each + 1)) depth picture measured

    (if own then defModuleIn lanesDomain else defModule)
        (if own then $"MandelbrotRingFarm%d{lanes}In%d{groups}Waiting%d{waiting}Own" else $"MandelbrotRingFarm%d{lanes}In%d{groups}Waiting%d{waiting}")
        (fun p ->
            { groups = [ for group in 0 .. groups - 1 -> messagePorts p $"group_%d{group}" cellWidth nodeBits ]
              addresses = [ for group in 0 .. groups - 1 -> p.outPort $"address_%d{group}" cellWidth ]
              undelivered = p.outPort "undelivered" 1
              watch = [ if measured then for what in farmWatched -> p.outPort what countBits ]
              counting = None
              totals = [] })
        (fun io ->
            let built =
                [ for group, (ports, address) in List.indexed (List.zip io.groups io.addresses) ->
                      let nodes = [ for at in 0 .. each - 1 -> lane |> instanceNamed $"lane_%d{group}_%d{at}" ]
                      let leaves = messageLeaves $"leaves_%d{group}" [ for node in nodes -> node.node.messages ]
                      let asked = streamSource ports.arriving
                      let beats = waiting * (1 + rowJob.fields.Length)

                      (if waiting = 0 then asked else asked |> streamFifo $"waiting_%d{group}" (max 2 (1 <<< ceilLog2 beats)))
                      |> streamToInputPorts leaves.messages.arriving
                      let leaving = streamOfOutputPorts leaves.messages.leaving

                      // On a clock of its own the farm keeps that clock by
                      // registering what leaves a group both ways, between
                      // the leaves' turns and the queue to the other clock.
                      (if own then leaving |> connectAs Connection.Backward |> connectAs Connection.Forward else leaving)
                      |> streamSink ports.leaving

                      ports.node ==> leaves.messages.node
                      messageAddress cellWidth ports.node (lit 0UL (cellWidth - nodeBits)) ==> address
                      nodes, leaves.undelivered, leaving ]

            (built |> List.map (fun (_, undelivered, _) -> undelivered) |> List.reduce (|||)) ==> io.undelivered

            if measured then
                let nodes = built |> List.collect (fun (nodes, _, _) -> nodes)
                let leaving = built |> List.map (fun (_, _, leaving) -> leaving)

                let among (what: string) (bits: Expr list) =
                    reduceTreeRegistered $"watch_{what}" countBits (+) [ for bit in bits -> pad countBits bit ]

                let counts =
                    [ for at, what in List.indexed [ "working"; "no_row"; "blocked"; "row_end" ] -> among what [ for node in nodes -> node.watch[at] ] ]
                    @ [ among "held" [ for stream in leaving -> stream.valid &&& bnot stream.ready ]
                        among "sent" [ for stream in leaving -> stream.valid &&& stream.ready ] ]

                for count, port in List.zip counts io.watch do
                    count ==> port)

/// The farm on the cores' clock.
let ringFarm (nodeBits: int) (depth: LaneDepth) (picture: Picture) (lanes: int) (groups: int) (waiting: int) (measured: bool) : TypedModule<RingFarmPorts> =
    ringFarmIn false nodeBits depth picture lanes groups waiting measured

/// The farm pinned on the lanes' own clock, as `ringFarmAcross` holds it.
let ringFarmOwn (nodeBits: int) (depth: LaneDepth) (picture: Picture) (lanes: int) (groups: int) (waiting: int) (measured: bool) : TypedModule<RingFarmPorts> =
    ringFarmIn true nodeBits depth picture lanes groups waiting measured

/// Beats a queue between the two clocks holds, each way, for each group.
let crossingBeats = 16

/// The farm on a clock of its own, `lanesDomain`, as the same node among
/// the messages: each group's messages cross to it and back through a
/// queue between the two clocks, and a measured farm's totals are kept on
/// its own clock and read across once they have stopped changing.
let ringFarmAcross (nodeBits: int) (depth: LaneDepth) (picture: Picture) (lanes: int) (groups: int) (waiting: int) (measured: bool) : TypedModule<RingFarmPorts> =
    let own = ringFarmIn true nodeBits depth picture lanes groups waiting measured

    defModule
        $"MandelbrotRingFarm%d{lanes}In%d{groups}Waiting%d{waiting}Across"
        (fun p ->
            { groups = [ for group in 0 .. groups - 1 -> messagePorts p $"group_%d{group}" cellWidth nodeBits ]
              addresses = [ for group in 0 .. groups - 1 -> p.outPort $"address_%d{group}" cellWidth ]
              undelivered = p.outPort "undelivered" 1
              watch = []
              counting = (if measured then Some(p.inPort "counting" 1) else None)
              totals = [ if measured then for what in farmWatched -> p.outPort $"{what}_total" 64 ] })
        (fun io ->
            let farm = own |> instanceNamed "own"

            for group, (ports, (address, within)) in List.indexed (List.zip io.groups (List.zip io.addresses farm.groups)) do
                streamSource ports.arriving
                |> asyncFifo lanesDomain $"asked_%d{group}" crossingBeats
                |> streamToInputPorts within.arriving

                withDomain lanesDomain (fun () ->
                    streamOfOutputPorts within.leaving
                    |> asyncFifo defaultDomain $"answered_%d{group}" crossingBeats
                    |> streamSink ports.leaving)

                synchronizeGray lanesDomain ports.node ==> within.node
                messageAddress cellWidth ports.node (lit 0UL (cellWidth - nodeBits)) ==> address

            synchronize defaultDomain farm.undelivered ==> io.undelivered

            match io.counting with
            | Some counting ->
                let kept = ResizeArray<Expr>()

                withDomain lanesDomain (fun () ->
                    let on = synchronize lanesDomain counting
                    let was = regBit "counting_was"
                    on ==> was

                    for what, count in List.zip farmWatched farm.watch do
                        let total = reg $"{what}_own_total" 64

                        ifElse
                            [ on &&& bnot was, (fun () -> 0UL ==> total)
                              on, (fun () -> (total + pad 64 count) ==> total) ]

                        kept.Add total)

                for total, port in List.zip (List.ofSeq kept) io.totals do
                    synchronizeGray defaultDomain total ==> port
            | None -> ())

// ---- the program ---------------------------------------------------------------

/// What the example is built with: the picture, the lanes that work it
/// out, and the cores the program runs on, each with a thread that asks
/// for rows and one that stores them.
type Shape =
    { picture: Picture
      lanes: int
      /// Groups the lanes are in, each one node among the messages. A
      /// core's rows go to the group of its own number, counted round.
      groups: int
      cores: int
      /// Where a lane's lap is cut.
      depth: LaneDepth
      /// The lanes' own clock in hertz, when they do not share the cores'.
      lanesClock: int option
      /// Threads that store, for each core; each stores one row at a time.
      storers: int
      /// The most cells of messages one thread may hold, and the most
      /// messages a core holds that are not yet in a mailbox.
      mailbox: int
      incoming: int
      /// Whether the design counts what its lanes do with their cycles.
      measured: bool }

/// The Benchmarks Game's picture on the board: every lane the KV260's
/// multipliers hold at twelve a lane.
let boardShape = { picture = gamePicture; lanes = 104; groups = 4; cores = boardCores; depth = boardDepth; lanesClock = None; storers = 7; mailbox = 7; incoming = 2; measured = false }

/// A picture the simulator can finish.
let smallShape =
    { picture =
        { columns = 128
          rows = 48
          step = 192 <<< 16
          left = -8192 <<< 16
          top = -4608 <<< 16
          limit = 50 }
      lanes = 4
      groups = 2
      cores = 2
      depth = boardDepth
      lanesClock = None
      storers = 2
      mailbox = 7
      incoming = 2
      measured = false }

type MandelbrotPorts =
    { answer: StreamOutputPorts<Expr list>
      /// Where a thread is started to have it placed.
      workers: Input
      /// The farm of lanes.
      lanes: Input
      /// The picture: runs of cells, each at the place of its first.
      picture: StreamOutputPorts<Expr list> }

let private kindOf (shape: Shape) =
    forthKind
        "ForthMandelbrot"
        cellWidth
        { data = 63; returns = 63; mailbox = shape.mailbox; message = 4; outgoing = 128; incoming = shape.incoming }
        (fun k ->
            { answer = k.streamOut "answer" [ "value", cell ]
              workers = k.destination "workers"
              lanes = k.destination "lanes"
              picture = k.runs "picture" (cellsOf shape.picture) cell cellsAWrite })

/// The program: the first thread asks the lanes for every row, and a
/// storer stores one row at a time. A storer says it is ready with its
/// name and its core's group of lanes; the first thread answers each ready
/// by asking that group for the next row in that storer's name, and the
/// storer stores the row's cells as they come, four to a write. So there
/// are as many rows at work or waiting for a lane as there are storers.
/// The first thread takes one ready for each storer it starts: a thread
/// that is sent messages and does not receive them fills its mailbox, and
/// its core then takes nothing more, the threads being started on it
/// among them.
let sourceOf (shape: Shape) =
    let picture = shape.picture
    let storers = shape.cores * shape.storers

    if cellsARow picture % cellsAWrite <> 0 then
        failwith $"a row of %d{cellsARow picture} cells is not a whole number of writes of %d{cellsAWrite}"

    if storers >= picture.rows then
        failwith $"%d{storers} storers and %d{picture.rows} rows: each storer is asked a row as it starts, and there are rows after"

    String.concat
        "\n"
        [ $"%d{picture.step} constant step"
          $"%d{picture.top} constant top"
          $"%d{cellsARow picture} constant row-cells"
          ": storer ( asker -- )"
          "  >r begin"
          "    with self lanes r@ send"
          $"    %d{cellsARow picture / cellsAWrite} begin"
          "      with receive ( place bits )"
          "        receive ( place bits ) nip receive ( place bits ) nip receive ( place bits ) nip"
          "      picture store"
          "    1 - dup 0= until drop"
          "  again ;"
          ": ask ( cy first -- cy first )"
          "  receive ( storer group ) >r >r with over over r> r> send"
          "  swap step + swap row-cells + ;"
          ": picture"
          "  top 0"
          $"  %d{storers} begin >r with self workers spawn storer ask r> 1 - dup 0= until drop"
          $"  %d{picture.rows - storers} begin >r ask r> 1 - dup 0= until drop"
          "  2drop 1 answer out"
          "  begin receive ( storer group ) 2drop again ;"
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
      picture: BoardTop.Region<Expr * Expr * Expr * Expr> }

let private pictureRecord = pins4 ("bits0", cell) ("bits1", cell) ("bits2", cell) ("bits3", cell)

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
              picture = n.region ("picture", pictureRecord, cells / cellsAWrite, Writes, SharedWithHost) })
        (fun io ->
            if shape.groups > shape.cores then
                failwith $"%d{shape.groups} groups of lanes and %d{shape.cores} cores: a group no core sends to does nothing"

            // A core sends to one group, so a group is asked for as many
            // rows at once as the storers on its cores.
            let coresAGroup = (shape.cores + shape.groups - 1) / shape.groups
            let waiting = max 0 (coresAGroup * shape.storers - shape.lanes / shape.groups)
            let farm =
                (if shape.lanesClock.IsSome then ringFarmAcross else ringFarm) build.nodeBits shape.depth shape.picture shape.lanes shape.groups waiting shape.measured
                |> instanceNamed "farm"

            let cluster =
                Cluster.cluster build kind program shape.cores (fun ports -> ports.answer) farm.groups io.start (lit (uint64 entry) cellWidth)

            let all = cluster.cores

            for at, core in List.indexed all do
                cluster.workers ==> core.ports.workers
                farm.addresses[at % shape.groups] ==> core.ports.lanes

            // The picture: every core's stores, one after another into the
            // region.
            let records = cells / cellsAWrite
            let index = layout1 ("index", indexWidthOf records)
            let tag = layout1 ("tag", 1)

            let stores = [ for core in all -> streamOfOutputPorts core.ports.picture ]

            let merged = stores |> List.map (connectAs Connection.Forward) |> streamMergeTree

            let landed =
                merged
                |> streamMapTo (layoutJoin3 index pictureRecord tag) (fun fields ->
                    match fields with
                    | [ place; _; first; second; third; fourth ] ->
                        let at = wire "picture_place" (width place)
                        place ==> at
                        slice (indexWidthOf records + 1) 2 at, (first, second, third, fourth), lit 1UL 1
                    | _ -> failwith "a store is a place, a count and four cells")
                |> io.picture.write tag

            lit 1UL 1 ==> landed.ready
            let stored = reg "picture_stored" 32

            let running = regBit "picture_running"
            let answered = regBit "program_answered"
            let finished = regBit "picture_finished"
            let cycles = reg "picture_cycles" 64

            ifElse
                [ io.start, (fun () -> 0UL ==> stored)
                  landed.valid, (fun () -> (stored + uint64 cellsAWrite) ==> stored) ]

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

                farm.counting |> Option.iter (fun counting -> running ==> counting)

                let counts =
                    farm.watch
                    @ [ among "cores_refusing" (fun arriving -> arriving.valid &&& bnot arriving.ready)
                        among "cores_taking" (fun arriving -> arriving.valid &&& arriving.ready)
                        reduceTreeRegistered "watch_stores_waiting" coreBits (+) [ for store in stores -> pad coreBits (store.valid &&& bnot store.ready) ]
                        pad coreBits (merged.valid &&& bnot merged.ready)
                        pad coreBits (merged.valid &&& merged.ready) ]

                let counted =
                    [ for what, count in List.zip (List.skip farm.totals.Length watched) counts ->
                          let total = reg $"{what}_total" 64

                          ifElse
                              [ io.start, (fun () -> 0UL ==> total)
                                running, (fun () -> (total + pad 64 count) ==> total) ]

                          total ]

                for what, (total, (low, high)) in List.zip watched (List.zip (farm.totals @ counted) io.watch) do
                    let whole = wire $"{what}_whole" 64
                    total ==> whole
                    low (slice 31 0 whole)
                    high (slice 63 32 whole)

            io.cycles (slice 31 0 cycles)
            io.cyclesHigh (slice 63 32 cycles)
            io.finished finished
            io.stored stored
            io.fault cluster.fault
            io.undelivered (cluster.undelivered ||| farm.undelivered))

/// Bytes of the host's memory the example asks the board to set aside:
/// room for the Benchmarks Game's picture at a cell a beat.
let arenaBytes = 256 <<< 20

/// The board the example is built for: the KV260 with that much of the
/// host's memory.
let board =
    { kv260 with hostMemory = kv260.hostMemory |> Option.map (fun memory -> { memory with arenaBytes = arenaBytes }) }

let topOf (shape: Shape) : BoardTop.BoardTop =
    let board =
        match shape.lanesClock with
        | Some hertz -> board |> withDomainClock lanesDomain.domainName hertz
        | None -> board

    BoardTop.boardTop board viaHostMemory (designOf shape)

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
/// Cycles between the counts a measured run in the simulator prints as it
/// goes, each as so many a cycle; none when zero.
let mutable sliceCycles = 0

let runInSimulator (shape: Shape) (limit: int) : SimRun =
    // A clock's period in picoseconds, made even: the simulator steps both
    // halves of each clock whole.
    let period (hertz: int) = 2 * int (System.Math.Round(0.5e12 / float hertz))

    let host =
        match shape.lanesClock with
        | Some hertz -> BoardTop.simHostClocked [ "default", period board.fabricHz; lanesDomain.domainName, period hertz ] (topOf shape)
        | None -> BoardTop.simHost (topOf shape)
    let cells = cellsOf shape.picture
    host.write "start" 1UL
    let mutable last = [ for _ in watched -> 0UL ]

    let rec wait (left: int) =
        if host.sim.Peek "picture_finished" = 0UL then
            if left = 0 then
                let stored = host.sim.Peek "picture_stored"
                failwith $"the picture was not finished after %d{limit} cycles; %d{stored} of %d{cells} cells stored"

            host.cycle ()

            if shape.measured && sliceCycles > 0 && (limit - left + 1) % sliceCycles = 0 then
                let now =
                    [ for what in watched ->
                          match host.sim.TryWidth $"{what}_total" with
                          | Some _ -> host.sim.Peek $"{what}_total"
                          | None -> host.sim.Peek $"{what}_whole" ]
                let shown = List.zip3 watched now last |> List.map (fun (what, now, before) -> $"{what} %.3f{float (now - before) / float sliceCycles}") |> String.concat ", "
                let alive = [ for core in 0 .. shape.cores - 1 -> host.sim.Peek $"placing_alive_%d{core}" ]
                let threads = alive |> List.map string |> String.concat " "
                printfn $"to %d{limit - left + 1}: {shown}; threads alive on each core {threads}"
                last <- now

            wait (left - 1)

    wait limit
    let expected = pictureCells shape.picture
    let stored (at: int) = System.BitConverter.ToUInt32(host.memory, host.recordAt "PICTURE" (at / cellsAWrite) + 4 * (at % cellsAWrite))

    { cycles = (host.read "cycles_high" <<< 32) ||| host.read "cycles"
      wrong = Seq.sum (seq { for at in 0 .. cells - 1 -> if stored at = expected[at] then 0 else 1 })
      cells = cells
      inside = expected |> Array.sumBy (fun bits -> System.Numerics.BitOperations.PopCount bits)
      atBest =
        (let lanesHertz = defaultArg shape.lanesClock board.fabricHz
         lapsOf shape.picture * int64 board.fabricHz / (int64 shape.lanes * int64 lanesHertz))
      fault = host.read "fault" <> 0UL
      undelivered = host.read "undelivered" <> 0UL
      watch =
        [ if shape.measured then
              for what in watched -> what, (host.read $"{what}_high" <<< 32) ||| host.read what ] }

/// The example's own claim: the picture in the host's memory is software's,
/// cell for cell, with rows of four cells and of eight.
let checks: (string * (unit -> string option)) list =
    [ for columns in [ 128; 256 ] ->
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
