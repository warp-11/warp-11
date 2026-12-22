/// The ants model's scent in hardware (`notes/ANTS_IN_LANES.md`): a lane
/// that spreads and fades the scent of a world kept on the chip, a tick at
/// a time, every patch as `Ants.spread` has it.
///
/// The world is one memory of rows, each row `across` patches a word. A
/// sweep reads the rows in order, a word a cycle, and keeps the two rows
/// above the one it reads in line buffers, so each row is read from the
/// world once a tick. A row's new scent is written back in its place while
/// the row below it is read: nothing reads it again this tick, so one
/// memory serves without a second copy of the world.
module Warp11.Forth.AntsLanes

open Warp11
open Warp11.Forth.Layer

/// A world's scent and how the lane goes through it.
type ScentSpec =
    { side: int
      /// Patches a word: what the lane reads and writes in a cycle. A power
      /// of two.
      across: int
      /// Per cent of a patch's scent that goes to its eight neighbours.
      diffusion: int
      /// Per cent of a patch's scent that fades.
      evaporation: int
      /// Where the world is: block RAM, or UltraRAM for a large one.
      storage: MemoryStorage }

type ScentIo =
    { /// A tick's spreading, begun.
      start: Expr
      /// A tick is being spread; the world is not to be filled or probed.
      busy: Expr
      /// A word of the world written, by its place: a row's words in
      /// order, then the next row's.
      fillValid: Expr
      fillAddress: Expr
      fillData: Expr
      /// A word of the world read: the word at the place given the cycle
      /// before.
      probeAddress: Expr
      probeData: Expr }

let private cellWidth = 32
let private fractionBits = 16

/// A row's line buffer: a word of the row an address. Shallow and wide,
/// so in LUT memory unless the rows are long.
let private lineStorage (words: int) = if words + 1 <= 64 then InLutMemory else InBlock

/// Words in a row: the side in words of `across`, the last padded with
/// patches that are not in the world and stay at zero.
let wordsInRow (spec: ScentSpec) = (spec.side + spec.across - 1) / spec.across

let addressWidth (spec: ScentSpec) = bitsToHold (spec.side * wordsInRow spec)

/// The cells of a word, the first in the low bits.
let private cellsOf (across: int) (name: string) (word: Expr) =
    let named = wire name (across * cellWidth)
    word ==> named
    [ for i in 0 .. across - 1 -> asSInt (slice (cellWidth * i + cellWidth - 1) (cellWidth * i) named) ]

let private wordOf (cells: Expr list) = catAll (List.rev [ for cell in cells -> asUInt cell ])

/// A cell times a number with `fractionBits` after the point, the
/// product's fraction cut off: the model's `times`.
let private times (name: string) (constant: int) (cell: Expr) =
    let operand = wire $"{name}_operand" (SInt cellWidth)
    cell ==> operand
    // A sign bit above the bits that hold the constant, and wide enough
    // that the product reaches the bits kept.
    let factorWidth = max (bitsToHold (constant + 1) + 1) (fractionBits + 1)
    let factor = wire $"{name}_factor" (SInt factorWidth)
    asSInt (lit (uint64 constant) factorWidth) ==> factor
    let product = wire $"{name}_product" (SInt (cellWidth + factorWidth))
    mul operand factor ==> product
    asSInt (slice (cellWidth + fractionBits - 1) fractionBits product)

/// A pass of the scent's spreading over a world in a memory: the address
/// it reads (`sweeping` says when), the word read a cycle later, and the
/// words it writes back.
type SpreadPass =
    { sweeping: Expr
      readAt: Expr
      busy: Expr
      writes: Expr
      writeAt: Expr
      written: Expr }

let private checkSpec (spec: ScentSpec) =
    if spec.across < 1 || (1 <<< ceilLog2 spec.across) <> spec.across then
        failwith $"scent: %d{spec.across} patches a word; a power of two"

    if spec.side < 2 then
        failwith $"scent: a world of side %d{spec.side}; two at least"

/// A word of a row as it comes to the spreading: the rows in order, each
/// word in order and then a beat of nothing, and a row of nothing after
/// the last. `lineAt` is the word the next beat will be, a cycle ahead,
/// for the line buffers.
type SpreadBeat =
    { valid: Expr
      row: Expr
      word: Expr
      below: Expr
      lineAt: Expr }

/// What the spreading's stages write back.
type SpreadStages =
    { busy: Expr
      writes: Expr
      writeAt: Expr
      written: Expr }

/// The spreading as stages, in the module that calls it, from the words of
/// the rows as they come: begun by `begins`.
let private spreadStages (spec: ScentSpec) (begins: Expr) (beat: SpreadBeat) : SpreadStages =
    let side = spec.side
    let across = spec.across
    let words = wordsInRow spec
    let wordWidth = across * cellWidth
    let addressBits = addressWidth spec
    let rowBits = bitsToHold (side + 1)
    let wordBits = bitsToHold (words + 1)
    let share = (1 <<< fractionBits) * spec.diffusion / 800
    let kept = (1 <<< fractionBits) * (100 - spec.evaporation) / 100
    let cellsOf = cellsOf across
    let lines = lineStorage words
    let above = memoryOf lines "scent_above" wordBits wordWidth
    let twoAbove = memoryOf lines "scent_two_above" wordBits wordWidth
    let aboveRead = readOf lines above "above_read" wordWidth beat.lineAt
    let twoAboveRead = readOf lines twoAbove "two_above_read" wordWidth beat.lineAt
    let valid1 = beat.valid
    let row1 = beat.row
    let word1 = beat.word
    let worldRead = beat.below

    // ---- the three rows at a word: the row read, and the two above
    // it from the line buffers ----
    let inRow = wireBit "rows_in_row"
    lt word1 (lit (uint64 words) wordBits) ==> inRow
    let zeroWord = lit 0UL wordWidth
    let below = wire "rows_below" wordWidth
    mux (inRow &&& lt row1 (lit (uint64 side) rowBits)) worldRead zeroWord ==> below
    let middle = wire "rows_middle" wordWidth
    mux (inRow &&& bnot (eq row1 0UL)) aboveRead zeroWord ==> middle
    let top = wire "rows_top" wordWidth
    mux (inRow &&& lt (lit 1UL rowBits) row1) twoAboveRead zeroWord ==> top
    memWrite above word1 below (valid1 &&& inRow)
    memWrite twoAbove word1 aboveRead (valid1 &&& inRow)

    // ---- each cell's share for its neighbours, worked out once ----
    let valid2 = regBit "shares_valid"
    let row2 = reg "shares_row" rowBits
    let word2 = reg "shares_word" wordBits
    valid1 ==> valid2
    row1 ==> row2
    word1 ==> word2
    let rawMiddle2 = reg "shares_raw_middle" wordWidth
    middle ==> rawMiddle2

    let sharesOf (name: string) (rowWord: Expr) =
        let given = reg $"shares_{name}" wordWidth
        let cells = cellsOf $"shares_{name}_cells" rowWord
        wordOf [ for i, cell in List.indexed cells -> times $"share_{name}_%d{i}" share cell ] ==> given
        given

    let topShares = sharesOf "top" top
    let middleShares = sharesOf "middle" middle
    let belowShares = sharesOf "below" below

    // ---- the window: this word and the one before it, and the last
    // cell of the one before that; the word before is the one whose
    // new scent is worked out ----
    let valid3 = regBit "window_valid"
    let row3 = reg "window_row" rowBits
    let word3 = reg "window_word" wordBits
    valid2 ==> valid3
    row2 ==> row3
    word2 ==> word3

    let shifted (name: string) (incoming: Expr) =
        let current = reg $"window_{name}" wordWidth
        let before = reg $"window_{name}_before" wordWidth
        let left = reg $"window_{name}_left" cellWidth

        If valid2 (fun () ->
            incoming ==> current
            current ==> before
            slice (wordWidth - 1) (wordWidth - cellWidth) before ==> left)

        current, before, left

    let topNow, topBefore, topLeft = shifted "top" topShares
    let middleNow, middleBefore, middleLeft = shifted "middle" middleShares
    let belowNow, belowBefore, belowLeft = shifted "below" belowShares
    let rawNow, rawBefore, _ = shifted "raw" rawMiddle2

    // The word worked out is the one before, of the row above the one
    // read: none at a row's first beat or in the first row.
    let outputs = wireBit "window_outputs"
    (valid3 &&& bnot (eq word3 0UL) &&& bnot (eq row3 0UL)) ==> outputs
    let outRow = wire "window_out_row" rowBits
    (row3 - 1UL) ==> outRow
    let outWord = wire "window_out_word" wordBits
    (word3 - 1UL) ==> outWord
    let firstWord = eq outWord 0UL
    let lastWord = eq outWord (uint64 (words - 1))
    let rowsThere = wireBit "window_rows_there"
    (bnot (eq outRow 0UL) &&& bnot (eq outRow (uint64 (side - 1)))) ==> rowsThere
    let lastColumn = (side - 1) - (words - 1) * across

    let neighbourhood (name: string) (now: Expr) (before: Expr) (left: Expr) =
        let cells = cellsOf $"window_{name}_cells" before
        let leftCell = wire $"window_{name}_left_cell" (SInt cellWidth)
        asSInt left ==> leftCell
        let next = cellsOf $"window_{name}_next" now
        [ yield leftCell; yield! cells; yield next.Head ]

    let tops = neighbourhood "top" topNow topBefore topLeft
    let middles = neighbourhood "middle" middleNow middleBefore middleLeft
    let belows = neighbourhood "below" belowNow belowBefore belowLeft
    let raws = cellsOf "window_raw_cells" rawBefore

    let sums =
        [ for i in 0 .. across - 1 ->
              let at = i + 1
              let arriving = wire $"arriving_%d{i}" (SInt cellWidth)
              (tops[at - 1] + tops[at] + tops[at + 1] + middles[at - 1] + middles[at + 1] + belows[at - 1] + belows[at] + belows[at + 1]) ==> arriving
              // The neighbours a patch has: 8 inside, 5 on an edge,
              // 3 in a corner.
              let columnsThere =
                  (if i = 0 then bnot firstWord else lit 1UL 1) &&& (if i = lastColumn then bnot lastWord else lit 1UL 1)

              let given = wire $"given_%d{i}" (SInt cellWidth)
              middles[at] ==> given
              let times3 = wire $"given_times3_%d{i}" (SInt cellWidth)
              (given + given + given) ==> times3
              let times5 = wire $"given_times5_%d{i}" (SInt cellWidth)
              (times3 + given + given) ==> times5
              let times8 = wire $"given_times8_%d{i}" (SInt cellWidth)
              (times5 + times3) ==> times8
              let lost = mux (rowsThere &&& columnsThere) times8 (mux (rowsThere ||| columnsThere) times5 times3)
              let sum = wire $"sum_%d{i}" (SInt cellWidth)
              (raws[i] - lost + arriving) ==> sum
              sum ]

    // ---- what is left after fading, and written back ----
    let valid4 = regBit "fade_valid"
    outputs ==> valid4
    let lastWord4 = regBit "fade_last_word"
    lastWord ==> lastWord4
    let summed = reg "fade_sums" wordWidth
    wordOf sums ==> summed
    let faded = cellsOf "fade_cells" summed

    let finals =
        [ for i, cell in List.indexed faded ->
              let final = times $"fade_%d{i}" kept cell
              // Past the world's last column: not a patch, kept at zero.
              if i > lastColumn then mux lastWord4 (asSInt (lit 0UL cellWidth)) final else final ]

    let valid5 = regBit "write_valid"
    valid4 ==> valid5
    let written = reg "write_word" wordWidth
    wordOf finals ==> written
    let writeAt = reg "write_address" addressBits

    ifElse
        [ begins, (fun () -> 0UL ==> writeAt)
          valid5, (fun () -> (writeAt + 1UL) ==> writeAt) ]

    { busy = valid1 ||| valid2 ||| valid3 ||| valid4 ||| valid5
      writes = valid5
      writeAt = writeAt
      written = written }

/// The spreading as a sweep of its own over the world `worldRead` reads:
/// begun by `begins`.
let private spreadPass (spec: ScentSpec) (begins: Expr) (worldRead: Expr) : SpreadPass =
    let side = spec.side
    let words = wordsInRow spec
    let addressBits = addressWidth spec
    let rowBits = bitsToHold (side + 1)
    let wordBits = bitsToHold (words + 1)

    // ---- the sweep: rows and their words in order, with a beat of
    // nothing after each row and a row of nothing after the last, so
    // the last word and the last row have what lies past them ----
    let sweeping = regBit "sweeping"
    let row = reg "sweep_row" rowBits
    let word = reg "sweep_word" wordBits
    let address = reg "sweep_address" addressBits
    let real = wireBit "sweep_real"
    (lt row (lit (uint64 side) rowBits) &&& lt word (lit (uint64 words) wordBits)) ==> real
    let rowEnds = eq word (uint64 words)
    let sweepEnds = rowEnds &&& eq row (uint64 side)

    ifElse
        [ begins,
          (fun () ->
              1UL ==> sweeping
              0UL ==> row
              0UL ==> word
              0UL ==> address)
          sweeping,
          (fun () ->
              If real (fun () -> (address + 1UL) ==> address)

              ifElse
                  [ sweepEnds, (fun () -> 0UL ==> sweeping)
                    rowEnds,
                    (fun () ->
                        0UL ==> word
                        (row + 1UL) ==> row)
                    otherwise, (fun () -> (word + 1UL) ==> word) ]) ]

    let valid1 = regBit "rows_valid"
    let row1 = reg "rows_row" rowBits
    let word1 = reg "rows_word" wordBits
    sweeping ==> valid1
    row ==> row1
    word ==> word1
    let bufferAt = wire "buffer_at" wordBits
    word ==> bufferAt

    let stages =
        spreadStages spec begins { valid = valid1; row = row1; word = word1; below = worldRead; lineAt = bufferAt }

    { sweeping = sweeping
      readAt = address
      busy = sweeping ||| stages.busy
      writes = stages.writes
      writeAt = stages.writeAt
      written = stages.written }

let scentSweep (spec: ScentSpec) : TypedModule<ScentIo> =
    checkSpec spec
    let addressBits = addressWidth spec
    let wordWidth = spec.across * cellWidth

    defModule
        $"ScentSweep%d{spec.side}x%d{spec.across}"
        (fun p ->
            { start = p.inPort "start" 1
              busy = p.outPort "busy" 1
              fillValid = p.inPort "fill_valid" 1
              fillAddress = p.inPort "fill_address" addressBits
              fillData = p.inPort "fill_data" wordWidth
              probeAddress = p.inPort "probe_address" addressBits
              probeData = p.outPort "probe_data" wordWidth })
        (fun io ->
            let world = memoryOf spec.storage "scent_world" addressBits wordWidth
            let readAt = wire "world_read_at" addressBits
            let worldRead = readOf spec.storage world "world_read" wordWidth readAt
            worldRead ==> io.probeData
            let begins = wireBit "begins"
            (io.start &&& bnot io.busy) ==> begins
            let pass = spreadPass spec begins worldRead
            mux pass.sweeping pass.readAt io.probeAddress ==> readAt
            memWrite world pass.writeAt pass.written pass.writes
            memWrite world io.fillAddress io.fillData (io.fillValid &&& bnot io.busy)
            pass.busy ==> io.busy)

// ---- an ant's turn ---------------------------------------------------------

/// An ant as the lanes keep it: where it is (with `fractionBits` after the
/// point), its heading in degrees, whether it carries food, its generator.
type AntPins =
    { x: Expr
      y: Expr
      heading: Expr
      carrying: Expr
      generator: Expr
      /// Which ant, carried through so whoever runs the lane knows whose
      /// turn comes out.
      number: Expr }

let private headingWidth = 9
let private placeWidth = 16

type TurnIo =
    { /// An ant to take its turn.
      antValid: Expr
      ant: AntPins
      /// A cycle later: the ant, the patch it is on, and the three ahead of
      /// it, straight, 45 degrees right and 45 left, each with whether it
      /// is in the world. Whoever runs the lane looks them up.
      lookValid: Expr
      looking: AntPins
      /// Whether the ant looking will drop scent where it stands: known as
      /// it looks, so whoever runs the lane can add it before the next ant
      /// smells.
      lookDrops: Expr
      columns: Expr list
      rows: Expr list
      inWorld: Expr list
      /// What was looked up, in that cycle: whether the ant takes a piece of
      /// the food on its patch, the scent on its patch, and the scent on
      /// the three ahead.
      takes: Expr
      scentHere: Expr
      smells: Expr list
      /// Some cycles later: the ant after its turn, whether it drops scent
      /// on the patch it stood on, whether it took food there, and whether
      /// it put food in the nest.
      doneValid: Expr
      after: AntPins
      drops: Expr
      took: Expr
      stores: Expr }

let private antPins (p: Ports) (prefix: string) (input: bool) (numberWidth: int) =
    let port name width = if input then p.inPort $"{prefix}_{name}" width else p.outPort $"{prefix}_{name}" width

    { x = port "x" cellWidth
      y = port "y" cellWidth
      heading = port "heading" headingWidth
      carrying = port "carrying" 1
      generator = port "generator" cellWidth
      number = port "number" numberWidth }

/// One ant's turn as `Ants.antsTurn` has it, an ant a cycle: the patches it
/// looks at, then, with what is on them, where it goes.
let turnLane (side: int) (numberWidth: int) : TypedModule<TurnIo> =
    defModule
        $"TurnLane%d{side}x%d{numberWidth}"
        (fun p ->
            { antValid = p.inPort "ant_valid" 1
              ant = antPins p "ant" true numberWidth
              lookValid = p.outPort "look_valid" 1
              looking = antPins p "looking" false numberWidth
              lookDrops = p.outPort "look_drops" 1
              columns = [ for name in [ "straight"; "right"; "left" ] -> p.outPort $"look_{name}_column" placeWidth ]
              rows = [ for name in [ "straight"; "right"; "left" ] -> p.outPort $"look_{name}_row" placeWidth ]
              inWorld = [ for name in [ "straight"; "right"; "left" ] -> p.outPort $"look_{name}_in" 1 ]
              takes = p.inPort "takes" 1
              scentHere = p.inPort "scent_here" cellWidth
              smells = [ for name in [ "straight"; "right"; "left" ] -> p.inPort $"smell_{name}" cellWidth ]
              doneValid = p.outPort "done_valid" 1
              after = antPins p "done" false numberWidth
              drops = p.outPort "drops" 1
              took = p.outPort "took" 1
              stores = p.outPort "stores" 1 })
        (fun io ->
            let sineWidth = fractionBits + 2
            let sines = distributedRom "sines" sineWidth [| for sine in Ants.sines -> uint64 sine &&& ((1UL <<< sineWidth) - 1UL) |]

            /// A heading turned by a number of degrees, from 0 to 359.
            let turned (name: string) (heading: Expr) (by: Expr) (byWidth: int) =
                let width = max (headingWidth + 1) (byWidth + 1) + 1
                let byWide = wire $"{name}_by_wide" (SInt width)
                pad width by ==> byWide
                let sum = wire $"{name}_sum" (SInt width)
                (asSInt (pad width heading) + byWide) ==> sum
                let result = wire name headingWidth
                let full = asSInt (lit 360UL width)
                let wrapped = wire $"{name}_wrapped" (SInt width)
                mux (lt sum (asSInt (lit 0UL width))) (sum + full) (mux (lt sum full) sum (sum - full)) ==> wrapped
                slice (headingWidth - 1) 0 wrapped ==> result
                result

            let turnedBy (name: string) (heading: Expr) (degrees: int) =
                let by = wire $"{name}_by" (SInt 10)
                asSInt (lit (uint64 (degrees &&& 0x3FF)) 10) ==> by
                turned name heading by 10

            /// The patch a step ahead at a heading, and whether it is in the
            /// world.
            let ahead (name: string) (ant: AntPins) (heading: Expr) =
                let across = wire $"{name}_across" (SInt sineWidth)
                asSInt (memRead sines heading) ==> across
                let upAt = turnedBy $"{name}_up_at" heading 90
                let up = wire $"{name}_up" (SInt sineWidth)
                asSInt (memRead sines upAt) ==> up
                let x = wire $"{name}_x" (SInt cellWidth)
                (asSInt ant.x + pad cellWidth across) ==> x
                let y = wire $"{name}_y" (SInt cellWidth)
                (asSInt ant.y + pad cellWidth up) ==> y
                let column = wire $"{name}_column" (SInt placeWidth)
                asSInt (slice (fractionBits + placeWidth - 1) fractionBits x) ==> column
                let row = wire $"{name}_row" (SInt placeWidth)
                asSInt (slice (fractionBits + placeWidth - 1) fractionBits y) ==> row
                let limit = asSInt (lit (uint64 side) placeWidth)
                let zero = asSInt (lit 0UL placeWidth)
                let inside = wireBit $"{name}_in"
                (bnot (lt column zero) &&& lt column limit &&& bnot (lt row zero) &&& lt row limit) ==> inside
                column, row, inside, across, up

            let registered (name: string) (valid: Expr) (ant: AntPins) =
                let keep (field: string) (value: Expr) (width: int) =
                    let held = reg $"stage_{name}_{field}" width
                    value ==> held
                    held

                let heldValid = regBit $"stage_{name}_valid"
                valid ==> heldValid

                heldValid,
                { x = keep "x" ant.x cellWidth
                  y = keep "y" ant.y cellWidth
                  heading = keep "heading" ant.heading headingWidth
                  carrying = keep "carrying" ant.carrying 1
                  generator = keep "generator" ant.generator cellWidth
                  number = keep "number" ant.number numberWidth }

            // ---- where it looks ----
            let looks =
                [ for name, degrees in [ "straight", 0; "right", 45; "left", -45 ] ->
                      ahead $"seen_{name}" io.ant (turnedBy $"seen_{name}_heading" io.ant.heading degrees) ]

            let lookValid, looking = registered "looked" io.antValid io.ant

            for i, (column, row, inside, _, _) in List.indexed looks do
                let columnOut, rowOut, insideOut = io.columns[i], io.rows[i], io.inWorld[i]
                let heldColumn = reg $"looked_column_%d{i}" placeWidth
                column ==> heldColumn
                heldColumn ==> columnOut
                let heldRow = reg $"looked_row_%d{i}" placeWidth
                row ==> heldRow
                heldRow ==> rowOut
                let heldIn = regBit $"looked_in_%d{i}"
                inside ==> heldIn
                heldIn ==> insideOut

            lookValid ==> io.lookValid
            looking.x ==> io.looking.x
            looking.y ==> io.looking.y
            looking.heading ==> io.looking.heading
            looking.carrying ==> io.looking.carrying
            looking.generator ==> io.looking.generator
            looking.number ==> io.looking.number

            // ---- the draws for the wiggle, begun with the look: they do not
            // depend on what the ant finds ----
            let stride = uint64 Minority.stride

            let staged (name: string) (width: int) (value: Expr) =
                let held = reg name width
                value ==> held
                held

            let named (name: string) (width: int) (value: Expr) =
                let held = wire name width
                value ==> held
                held

            let byConstant (name: string) (value: Expr) (constant: uint64) =
                let factor = named $"{name}_factor" cellWidth (lit constant cellWidth)
                let product = wire $"{name}_product" (2 * cellWidth)
                mul value factor ==> product
                named name cellWidth (slice (cellWidth - 1) 0 product)

            let first = named "draw_first" cellWidth (io.ant.generator + stride)
            let second = named "draw_second" cellWidth (first + stride)
            let mixed (name: string) (word: Expr) = named name cellWidth (word ^^^ shr 16 word)
            let drawA = [ staged "draw_a_right" cellWidth (mixed "draw_mix_right" first); staged "draw_a_left" cellWidth (mixed "draw_mix_left" second) ]
            let secondHeld = staged "draw_second_held" cellWidth second
            let drawB = [ for side, a in List.zip [ "right"; "left" ] drawA -> staged $"draw_b_{side}" cellWidth (byConstant $"draw_times_b_{side}" a 0x7FEB352DUL) ]
            let secondHeld2 = staged "draw_second_held2" cellWidth secondHeld

            let drawD =
                [ for side, b in List.zip [ "right"; "left" ] drawB ->
                      let c = named $"draw_c_{side}" cellWidth (b ^^^ shr 15 b)
                      staged $"draw_d_{side}" cellWidth (byConstant $"draw_times_d_{side}" c 0x846CA68BUL) ]

            let wiggles =
                [ for side, d in List.zip [ "right"; "left" ] drawD ->
                      let e = named $"draw_e_{side}" cellWidth (d ^^^ shr 16 d)
                      let forty = named $"draw_forty_{side}" 6 (lit 40UL 6)
                      let scaled = wire $"draw_scaled_{side}" (cellWidth + 6)
                      mul e forty ==> scaled
                      slice (cellWidth + 5) cellWidth scaled ]

            // ---- what it found, held a cycle, with how far each patch is
            // from the nest ----
            let middle = side / 2

            let fromNest (name: string) (column: Expr) (row: Expr) =
                let signedColumn = wire $"{name}_column_signed" (SInt placeWidth)
                asSInt column ==> signedColumn
                let signedRow = wire $"{name}_row_signed" (SInt placeWidth)
                asSInt row ==> signedRow
                let along = wire $"{name}_along" (SInt (placeWidth + 1))
                (pad (placeWidth + 1) signedColumn - asSInt (lit (uint64 middle) (placeWidth + 1))) ==> along
                let down = wire $"{name}_down" (SInt (placeWidth + 1))
                (pad (placeWidth + 1) signedRow - asSInt (lit (uint64 middle) (placeWidth + 1))) ==> down
                let alongSquared = wire $"{name}_along_squared" (SInt (2 * placeWidth + 2))
                mul along along ==> alongSquared
                let downSquared = wire $"{name}_down_squared" (SInt (2 * placeWidth + 2))
                mul down down ==> downSquared
                let sum = wire $"{name}_distance_now" (SInt (2 * placeWidth + 3))
                (pad (2 * placeWidth + 3) alongSquared + pad (2 * placeWidth + 3) downSquared) ==> sum
                let distance = reg $"{name}_distance" (2 * placeWidth + 3)
                asUInt sum ==> distance
                sum, asSInt distance

            let foundValid, found = registered "found" lookValid looking
            let hereColumn = wire "here_column" (SInt placeWidth)
            asSInt (slice (fractionBits + placeWidth - 1) fractionBits looking.x) ==> hereColumn
            let hereRow = wire "here_row" (SInt placeWidth)
            asSInt (slice (fractionBits + placeWidth - 1) fractionBits looking.y) ==> hereRow
            let _, hereDistance = fromNest "here" hereColumn hereRow
            // Whether it drops is worked out as the ant goes in, so it is a
            // register's as the ant looks.
            let enteringColumn = wire "entering_column" (SInt placeWidth)
            asSInt (slice (fractionBits + placeWidth - 1) fractionBits io.ant.x) ==> enteringColumn
            let enteringRow = wire "entering_row" (SInt placeWidth)
            asSInt (slice (fractionBits + placeWidth - 1) fractionBits io.ant.y) ==> enteringRow
            let enteringDistance, _ = fromNest "entering" enteringColumn enteringRow
            let dropsAhead = regBit "looked_drops"
            (io.ant.carrying &&& bnot (lt enteringDistance (asSInt (lit 25UL (2 * placeWidth + 3))))) ==> dropsAhead
            dropsAhead ==> io.lookDrops
            let distances = [ for name, column, row in List.zip3 [ "straight"; "right"; "left" ] io.columns io.rows -> snd (fromNest $"nest_{name}" column row) ]
            let aheadInside = [ for i, inside in List.indexed io.inWorld -> staged $"found_in_%d{i}" 1 inside ]
            let smellsHeld = [ for i, smell in List.indexed io.smells -> staged $"found_smell_%d{i}" cellWidth smell ]
            let scentHeld = staged "found_scent_here" cellWidth io.scentHere
            let takesHeld = staged "found_takes" 1 io.takes

            // ---- which way, from what it found ----
            let atNest = wireBit "at_nest"
            lt hereDistance (asSInt (lit 25UL (2 * placeWidth + 3))) ==> atNest

            /// Turned 45 degrees to the side better than straight on, the
            /// left where neither side is better than the other.
            let uphill (name: string) (better: int -> int -> Expr) =
                let rightBetter = wireBit $"{name}_right_better"
                better 1 0 ==> rightBetter
                let leftBetter = wireBit $"{name}_left_better"
                better 2 0 ==> leftBetter
                let rightOverLeft = wireBit $"{name}_right_over_left"
                better 1 2 ==> rightOverLeft
                let turnedRight = turnedBy $"{name}_right" found.heading 45
                let turnedLeft = turnedBy $"{name}_left" found.heading -45
                mux (rightBetter ||| leftBetter) (mux rightOverLeft turnedRight turnedLeft) found.heading

            // Off the edge is further than anywhere, and smells of nothing.
            let closer (a: int) (b: int) = aheadInside[a] &&& (bnot aheadInside[b] ||| lt distances[a] distances[b])

            let smelt =
                [ for i, smell in List.indexed smellsHeld ->
                      let named = wire $"smelt_%d{i}" (SInt cellWidth)
                      mux aheadInside[i] (asSInt smell) (asSInt (lit 0UL cellWidth)) ==> named
                      named ]

            let more (a: int) (b: int) = lt smelt[b] smelt[a]
            let scentHere = wire "scent_here_signed" (SInt cellWidth)
            asSInt scentHeld ==> scentHere
            let following = wireBit "following"

            (bnot (lt scentHere (asSInt (lit (uint64 Ants.faintest) cellWidth))) &&& lt scentHere (asSInt (lit (uint64 Ants.strongest) cellWidth)))
            ==> following

            let turnedBack = turnedBy "turned_back" found.heading 180
            let towardNest = uphill "toward_nest" closer
            let towardScent = uphill "toward_scent" more
            let chosen = wire "chosen_heading" headingWidth

            mux found.carrying (mux atNest turnedBack towardNest) (mux takesHeld turnedBack (mux following towardScent found.heading))
            ==> chosen

            let carries = wireBit "carries"
            mux found.carrying (bnot atNest) takesHeld ==> carries

            // ---- registered: the choice; the draws are done ----
            let chosenValid, chose = registered "chose" foundValid { found with heading = chosen; carrying = carries; generator = secondHeld2 }
            let heldDrops = staged "chose_drops" 1 (found.carrying &&& bnot atNest)
            let heldTook = staged "chose_took" 1 (takesHeld &&& bnot found.carrying)
            let heldStores = staged "chose_stores" 1 (found.carrying &&& bnot carries)
            let heldRight = named "chose_right" 6 wiggles[0]
            let heldLeft = named "chose_left" 6 wiggles[1]

            let rightSigned = wire "wiggle_right_signed" (SInt 7)
            asSInt (pad 7 heldRight) ==> rightSigned
            let wiggledRight = turned "wiggled_right" chose.heading rightSigned 7
            let leftNegative = wire "wiggle_left_negative" (SInt 7)
            (asSInt (lit 0UL 7) - asSInt (pad 7 heldLeft)) ==> leftNegative
            let wiggled = turned "wiggled" wiggledRight leftNegative 7

            // ---- registered: the wiggle; then the way it can go ----
            let wiggledValid, wiggling = registered "wiggled" chosenValid { chose with heading = wiggled }
            let wiggledDrops = staged "wiggled_drops" 1 heldDrops
            let wiggledTook = staged "wiggled_took" 1 heldTook
            let wiggledStores = staged "wiggled_stores" 1 heldStores
            let _, _, wiggledInside, _, _ = ahead "wiggled_ahead" wiggling wiggling.heading
            let faced = wire "facing_heading" headingWidth
            mux wiggledInside wiggling.heading (turnedBy "faced_back" wiggling.heading 180) ==> faced

            // ---- registered: the way it faces; then the step ----
            let facedValid, facing = registered "faced" wiggledValid { wiggling with heading = faced }
            let facedDrops = staged "faced_drops" 1 wiggledDrops
            let facedTook = staged "faced_took" 1 wiggledTook
            let facedStores = staged "faced_stores" 1 wiggledStores
            let _, _, stepInside, stepAcross, stepUp = ahead "step" facing facing.heading
            let movedX = wire "moved_x" cellWidth
            mux stepInside (asUInt (asSInt facing.x + pad cellWidth stepAcross)) facing.x ==> movedX
            let movedY = wire "moved_y" cellWidth
            mux stepInside (asUInt (asSInt facing.y + pad cellWidth stepUp)) facing.y ==> movedY

            let doneValid, finished = registered "done" facedValid { facing with x = movedX; y = movedY }
            doneValid ==> io.doneValid
            finished.x ==> io.after.x
            finished.y ==> io.after.y
            finished.heading ==> io.after.heading
            finished.carrying ==> io.after.carrying
            finished.generator ==> io.after.generator
            finished.number ==> io.after.number
            staged "done_drops" 1 facedDrops ==> io.drops
            staged "done_took" 1 facedTook ==> io.took
            staged "done_stores" 1 facedStores ==> io.stores)

// ---- a tick: the ants' turns, then the scent spread ------------------------

/// The ants model's world on the chip: the scent and the food of every
/// patch, the ants, and the lists that say which ants stand on which word
/// of a row.
type AntsSpec =
    { scent: ScentSpec
      ants: int
      /// Bits a patch's food is kept in.
      foodBits: int }

type AntsWorldIo =
    { /// A tick, begun.
      start: Expr
      busy: Expr
      /// Ticks done, as the model counts them: ants leave the nest one a
      /// tick, the first in the second.
      ticks: Expr
      /// Pieces of food brought to the nest.
      stored: Expr
      /// The ticks done, set: a world started part way, or brought back.
      ticksFillValid: Expr
      ticksFill: Expr
      /// Every ant out of the nest put on the list of the word it stands
      /// on: after ants are written in, before a tick.
      relist: Expr
      /// Every patch's scent and food zero, every list empty, the counts
      /// zero: a world to fill, as UltraRAM starts holding anything.
      clear: Expr
      /// A word of the world's scent and food written, by its place.
      fillValid: Expr
      fillAddress: Expr
      fillScent: Expr
      fillFood: Expr
      /// A word of the world read: the word at the place given the cycle
      /// before.
      probeAddress: Expr
      probeScent: Expr
      probeFood: Expr
      /// An ant written, by its number.
      antFillValid: Expr
      antFill: AntPins
      /// An ant read, by its number: the ant at the number given the cycle
      /// before.
      antProbeNumber: Expr
      antProbe: AntPins
      /// The number of each ant as it takes its turn, in the order it does.
      turnedValid: Expr
      turnedNumber: Expr
      /// Sums over the world as the last tick wrote it, for a host to hold
      /// to a model without reading every patch: the scent's cells, each
      /// word's sum times its place (only the low 32 bits of both), and the
      /// food.
      scentSum: Expr
      scentSumHigh: Expr
      scentMix: Expr
      foodSum: Expr }

let antRecordWidth = 2 * cellWidth + headingWidth + 1 + cellWidth

let antsWorld (spec: AntsSpec) : TypedModule<AntsWorldIo> =
    let scent = spec.scent
    checkSpec scent
    let side = scent.side
    let across = scent.across
    let acrossBits = ceilLog2 across
    let words = wordsInRow scent
    let wordWidth = across * cellWidth
    let foodWidth = across * spec.foodBits
    let addressBits = addressWidth scent
    let rowBits = bitsToHold (side + 3)
    let wordBits = bitsToHold (words + 1)
    let bucketRowBits = bitsToHold side
    let bucketWordBits = bitsToHold words
    let bucketBits = bucketRowBits + bucketWordBits
    // An ant's number and one more: a list's link to it, none being 0.
    let antBits = bitsToHold (spec.ants + 1)
    let cellsOf = cellsOf across

    defModule
        $"AntsWorld%d{side}x%d{across}"
        (fun p ->
            { start = p.inPort "start" 1
              busy = p.outPort "busy" 1
              ticks = p.outPort "ticks" cellWidth
              stored = p.outPort "stored" cellWidth
              ticksFillValid = p.inPort "ticks_fill_valid" 1
              ticksFill = p.inPort "ticks_fill" cellWidth
              relist = p.inPort "relist" 1
              clear = p.inPort "clear" 1
              fillValid = p.inPort "fill_valid" 1
              fillAddress = p.inPort "fill_address" addressBits
              fillScent = p.inPort "fill_scent" wordWidth
              fillFood = p.inPort "fill_food" foodWidth
              probeAddress = p.inPort "probe_address" addressBits
              probeScent = p.outPort "probe_scent" wordWidth
              probeFood = p.outPort "probe_food" foodWidth
              antFillValid = p.inPort "ant_fill_valid" 1
              antFill = antPins p "ant_fill" true antBits
              antProbeNumber = p.inPort "ant_probe_at" antBits
              antProbe = antPins p "ant_probe" false antBits
              turnedValid = p.outPort "turned_valid" 1
              turnedNumber = p.outPort "turned_number" antBits
              scentSum = p.outPort "scent_sum" cellWidth
              scentSumHigh = p.outPort "scent_sum_high" cellWidth
              scentMix = p.outPort "scent_mix" cellWidth
              foodSum = p.outPort "food_sum" cellWidth })
        (fun io ->
            let named (name: string) (width: int) (value: Expr) =
                let held = wire name width
                value ==> held
                held

            let world = memoryOf scent.storage "scent_world" addressBits wordWidth
            let food = memoryOf InBlock "food_world" addressBits foodWidth
            let ants = memoryOf InBlock "ant_records" antBits antRecordWidth
            let links = memoryOf InBlock "ant_links" antBits antBits
            let listsA = memoryOf InBlock "lists_a" bucketBits antBits
            let listsB = memoryOf InBlock "lists_b" bucketBits antBits
            let lines = lineStorage words
            let rowAbove = memoryOf lines "ants_row_above" wordBits wordWidth
            let rowAt = memoryOf lines "ants_row_at" wordBits wordWidth

            let recordOf (ant: AntPins) = catAll [ ant.generator; ant.carrying; ant.heading; ant.y; ant.x ]

            let antOf (name: string) (record: Expr) (number: Expr) =
                let held = named name antRecordWidth record

                { x = slice (cellWidth - 1) 0 held
                  y = slice (2 * cellWidth - 1) cellWidth held
                  heading = slice (2 * cellWidth + headingWidth - 1) (2 * cellWidth) held
                  carrying = slice (2 * cellWidth + headingWidth) (2 * cellWidth + headingWidth) held
                  generator = slice (antRecordWidth - 1) (antRecordWidth - cellWidth) held
                  number = number }

            /// The list an ant at a place belongs on: its row and the word
            /// of the row its column is in.
            let listOf (name: string) (ant: AntPins) =
                let x = named $"{name}_x" cellWidth ant.x
                let y = named $"{name}_y" cellWidth ant.y
                let column = named $"{name}_column" placeWidth (slice (fractionBits + placeWidth - 1) fractionBits x)
                let row = named $"{name}_row" placeWidth (slice (fractionBits + placeWidth - 1) fractionBits y)
                named $"{name}_list" bucketBits (cat (slice (bucketRowBits - 1) 0 row) (slice (bucketWordBits + acrossBits - 1) acrossBits column))

            // ---- the tick's steps ----
            let ticks = reg "tick_count" cellWidth
            let stored = reg "stored_count" cellWidth
            ticks ==> io.ticks
            stored ==> io.stored
            If (io.clear &&& bnot io.busy) (fun () -> 0UL ==> stored)
            // Which list memory holds this tick's lists: the other is built
            // for the next.
            let parity = regBit "lists_parity"
            let inserting = reg "inserting" 3
            let antsPassing = regBit "ants_passing"
            let draining = regBit "ants_draining"
            let begins = wireBit "tick_begins"
            (io.start &&& bnot io.busy) ==> begins
            let clearing = regBit "clearing"
            let clearAtWord = reg "clear_at" (max addressBits bucketBits)
            let clearLast = uint64 (max (side * words) (1 <<< bucketBits) - 1)

            ifElse
                [ io.clear &&& bnot io.busy,
                  (fun () ->
                      1UL ==> clearing
                      0UL ==> clearAtWord)
                  clearing,
                  (fun () ->
                      (clearAtWord + 1UL) ==> clearAtWord
                      If (eq clearAtWord clearLast) (fun () -> 0UL ==> clearing)) ]

            let clearsWorld = wireBit "clears_world"
            (clearing &&& lt clearAtWord (lit (uint64 (side * words)) (max addressBits bucketBits))) ==> clearsWorld
            let clearsLists = wireBit "clears_lists"
            (clearing &&& lt clearAtWord (lit (uint64 (1 <<< bucketBits)) (max addressBits bucketBits))) ==> clearsLists
            let clearWorldAt = named "clear_world_at" addressBits (slice (addressBits - 1) 0 clearAtWord)
            let clearListAt = named "clear_list_at" bucketBits (slice (bucketBits - 1) 0 clearAtWord)
            let ticksBefore = named "ticks_before" cellWidth (ticks - 1UL)
            let leavingNow = named "leaving_now" antBits (slice (antBits - 1) 0 ticksBefore)
            // The ants being put on lists: one leaving the nest as a tick
            // begins, or every ant out when the host asks.
            let leaving = reg "insert_number" antBits
            let insertEnd = reg "insert_end" antBits
            let insertThenPass = regBit "insert_then_pass"
            let relists = wireBit "relists"
            (io.relist &&& bnot io.busy) ==> relists
            // Out, as the model counts: the ants below the tick count, less
            // the one that leaves as the next tick begins.
            let relistEnd = named "relist_end" antBits (mux (lt ticks (lit (uint64 spec.ants + 1UL) cellWidth)) (mux (eq ticks 0UL) (lit 0UL antBits) leavingNow) (lit (uint64 spec.ants) antBits))
            // An ant leaves the nest at the start of every tick but the
            // first, until all have.
            let oneLeaves = wireBit "one_leaves"
            (bnot (eq ticks 0UL) &&& lt ticks (lit (uint64 spec.ants + 1UL) cellWidth)) ==> oneLeaves

            // ---- the ants' pass: a sweep with a window held while a word's
            // ants take their turns ----
            let turn = turnLane side antBits |> instanceNamed "turn"
            let want = reg "pass_row" rowBits
            let wantWord = reg "pass_word" wordBits
            let wantAddress = reg "pass_address" addressBits
            let foodAddress = reg "pass_food_address" addressBits
            let fresh = regBit "pass_fresh"
            // The ant whose record and link are being read: its number and
            // one more, none being 0.
            let pending = reg "walk_pending" antBits
            let inFlight = reg "turns_in_flight" antBits
            // An ant read is held a cycle before it goes into the turn lane:
            // the record memory is a chain of block RAMs.
            let enters = regBit "walk_enters"
            let walking = wireBit "walking"
            (bnot (eq pending 0UL) ||| enters ||| turn.lookValid) ==> walking
            let advances = wireBit "pass_advances"
            (antsPassing &&& bnot fresh &&& bnot walking) ==> advances
            let lastBeat = wireBit "pass_last_beat"
            (eq want (uint64 (side + 2)) &&& eq wantWord (uint64 words)) ==> lastBeat
            let rowEnds = eq wantWord (uint64 words)
            let inWorldRow (row: Expr) = lt row (lit (uint64 side) rowBits)
            let realWord = lt wantWord (lit (uint64 words) wordBits)
            let wantReal = wireBit "pass_want_real"
            (inWorldRow want &&& realWord) ==> wantReal
            let foodReal = wireBit "pass_food_real"
            (bnot (eq want 0UL) &&& inWorldRow (want - 1UL) &&& realWord) ==> foodReal
            let nextWantWord = wire "pass_next_word" wordBits
            mux rowEnds (lit 0UL wordBits) (wantWord + 1UL) ==> nextWantWord
            let nextWant = wire "pass_next_row" rowBits
            mux rowEnds (want + 1UL) want ==> nextWant
            let nextAddress = wire "pass_next_address" addressBits
            mux wantReal (wantAddress + 1UL) wantAddress ==> nextAddress
            let nextFoodAddress = wire "pass_next_food_address" addressBits
            mux foodReal (foodAddress + 1UL) foodAddress ==> nextFoodAddress

            // What is presented to the memories: the beat after the one
            // wanted as the window takes it, else the one wanted.
            let presentRow = wire "present_row" rowBits
            mux advances nextWant want ==> presentRow
            let presentWord = wire "present_word" wordBits
            mux advances nextWantWord wantWord ==> presentWord
            let presentAddress = wire "present_address" addressBits
            mux advances nextAddress wantAddress ==> presentAddress
            let presentFood = wire "present_food_address" addressBits
            mux advances nextFoodAddress foodAddress ==> presentFood
            // The list of the middle row's word in the beat presented: read
            // now, it is in a register before that word is the window's.
            let presentList = wire "present_list" bucketBits
            let presentRowAbove = named "present_row_above" rowBits (presentRow - 1UL)
            cat (slice (bucketRowBits - 1) 0 presentRowAbove) (slice (bucketWordBits - 1) 0 presentWord) ==> presentList
            let presentListReal = wireBit "present_list_real"
            (bnot (eq presentRow 0UL) &&& inWorldRow (presentRow - 1UL) &&& bnot (eq presentWord 0UL) &&& lt presentWord (lit (uint64 (words + 1)) wordBits)) ==> presentListReal

            ifElse
                [ begins,
                  (fun () ->
                      0UL ==> want
                      0UL ==> wantWord
                      0UL ==> wantAddress
                      0UL ==> foodAddress)
                  advances,
                  (fun () ->
                      nextWant ==> want
                      nextWantWord ==> wantWord
                      nextAddress ==> wantAddress
                      nextFoodAddress ==> foodAddress) ]

            let worldReadAt = wire "world_read_at" addressBits
            let worldRead = readOf scent.storage world "world_read" wordWidth worldReadAt
            worldRead ==> io.probeScent
            let foodReadAt = wire "food_read_at" addressBits
            let foodRead = readOf InBlock food "food_read" foodWidth foodReadAt
            foodRead ==> io.probeFood
            mux antsPassing presentAddress io.probeAddress ==> worldReadAt
            mux antsPassing presentFood io.probeAddress ==> foodReadAt
            let rowsAt = wire "rows_at" wordBits
            presentWord ==> rowsAt
            let aboveRead = readOf lines rowAbove "row_above_read" wordWidth rowsAt
            let atRead = readOf lines rowAt "row_at_read" wordWidth rowsAt

            // Each list memory is read at one place a cycle: this tick's at
            // the walk's or the insertion's, the next tick's at a turned
            // ant's.
            let currentAt = wire "list_current_at" bucketBits
            let nextListAt = wire "next_list_at" bucketBits
            let listsAAt = wire "lists_a_at" bucketBits
            mux parity nextListAt currentAt ==> listsAAt
            let listsBAt = wire "lists_b_at" bucketBits
            mux parity currentAt nextListAt ==> listsBAt
            let listsARead = readOf InBlock listsA "lists_a_read" antBits listsAAt
            let listsBRead = readOf InBlock listsB "lists_b_read" antBits listsBAt

            // ---- the window: three rows, a word of each with the cell
            // before it and the cell after; the middle row's cells and food
            // are where the ants' drops and takes go ----
            let zeroWord = lit 0UL wordWidth
            let below = named "ants_window_new_below" wordWidth (mux wantReal worldRead zeroWord)
            let middleNew = named "ants_window_new_middle" wordWidth (mux foodReal atRead zeroWord)

            let aboveNew =
                named "ants_window_new_above" wordWidth (mux (foodReal &&& bnot (eq want 1UL)) aboveRead zeroWord)

            let foodNew = named "ants_window_new_food" foodWidth (mux foodReal foodRead (lit 0UL foodWidth))
            memWrite rowAt wantWord below (advances &&& realWord)

            let rowWindow (name: string) (incoming: Expr) =
                let current = reg $"ants_window_{name}" wordWidth
                let next = reg $"ants_window_{name}_next" wordWidth
                let left = reg $"ants_window_{name}_left" cellWidth

                If advances (fun () ->
                    slice (wordWidth - 1) (wordWidth - cellWidth) current ==> left
                    next ==> current
                    incoming ==> next)

                current, next, left

            let aboveNow, aboveNext, aboveLeft = rowWindow "above" aboveNew
            let belowNow, belowNext, belowLeft = rowWindow "below" below
            // The middle row a cell a register, so an ant's drop goes to
            // one cell.
            let middleCells = [ for i in 0 .. across - 1 -> reg $"ants_window_middle_%d{i}" cellWidth ]
            let middleNextWord = reg "ants_window_middle_next" wordWidth
            let middleLeft = reg "ants_window_middle_left" cellWidth
            let foodCells = [ for i in 0 .. across - 1 -> reg $"ants_window_food_%d{i}" spec.foodBits ]
            let foodNextWord = reg "ants_window_food_next" foodWidth
            let middleWord = named "ants_window_middle_word" wordWidth (wordOf middleCells)
            let foodWord = named "ants_window_food_word" foodWidth (catAll (List.rev foodCells))
            // Where the word the window holds is, and whether it is a word
            // of the world.
            let heldAddress = reg "ants_window_address" addressBits
            let heldNextAddress = reg "ants_window_next_address" addressBits
            let heldReal = regBit "ants_window_real"
            let heldNextReal = regBit "ants_window_next_real"
            let heldWord = reg "ants_window_word" wordBits
            let heldNextWord = reg "ants_window_next_word_place" wordBits
            let heldRow = reg "ants_window_row" rowBits
            let heldNextRow = reg "ants_window_next_row" rowBits

            // The word leaving the window goes to the food, to the line of
            // the row above, and on to be spread: the scent spread a row
            // behind the ants, in the same pass.
            let writesBack = wireBit "ants_window_writes_back"
            (advances &&& heldReal) ==> writesBack
            memWrite rowAbove heldWord middleWord writesBack
            let spreadRowBits = bitsToHold (side + 1)
            let spreadLineAt = named "spread_line_at" wordBits (mux advances heldNextWord heldWord)

            let stages =
                spreadStages
                    scent
                    begins
                    { valid = named "spread_valid" 1 (advances &&& lt heldRow (lit (uint64 (side + 1)) rowBits))
                      row = named "spread_row" spreadRowBits (slice (spreadRowBits - 1) 0 heldRow)
                      word = heldWord
                      below = middleWord
                      lineAt = spreadLineAt }

            let nextCells = cellsOf "ants_window_middle_next_cells" middleNextWord

            // Nothing the window held at the last tick's end is a word of this
            // one's.
            If begins (fun () ->
                0UL ==> heldReal
                0UL ==> heldNextReal
                uint64 (side + 2) ==> heldRow
                uint64 (side + 2) ==> heldNextRow)

            If advances (fun () ->
                slice (cellWidth - 1) 0 middleCells[across - 1] ==> middleLeft

                for cell, incoming in List.zip middleCells nextCells do
                    asUInt incoming ==> cell

                middleNew ==> middleNextWord

                for i, cell in List.indexed foodCells do
                    slice (spec.foodBits * i + spec.foodBits - 1) (spec.foodBits * i) foodNextWord ==> cell

                foodNew ==> foodNextWord
                heldNextAddress ==> heldAddress
                foodAddress ==> heldNextAddress
                heldNextReal ==> heldReal
                foodReal ==> heldNextReal
                heldNextWord ==> heldWord
                wantWord ==> heldNextWord
                heldNextRow ==> heldRow
                (want - 1UL) ==> heldNextRow)

            // ---- the walk: a word's ants, one a cycle ----
            let listsHere = wire "lists_current_read" antBits
            mux parity listsBRead listsARead ==> listsHere
            // The head of the list of the word in the window's next slot, and
            // where that list is: taken as the word comes in.
            let listHead = reg "list_head_next" antBits
            let listNext = reg "list_next" bucketBits
            let wantList = named "want_list" bucketBits (cat (slice (bucketRowBits - 1) 0 (named "want_row_above" rowBits (want - 1UL))) (slice (bucketWordBits - 1) 0 wantWord))

            let headComing = named "list_head_coming" antBits (mux foodReal listsHere (lit 0UL antBits))

            ifElse
                [ begins, (fun () -> 0UL ==> listHead)
                  advances,
                  (fun () ->
                      headComing ==> listHead
                      wantList ==> listNext) ]
            let antReadAt = wire "ant_read_at" antBits
            let antRecord = readOf InBlock ants "ant_read" antRecordWidth antReadAt
            let linkRead = readOf InBlock links "link_read" antBits antReadAt
            // A word's first ant was read the cycle before its word came in,
            // so it goes into the turn lane as the window takes the word.
            // Read ahead only from a head already in a register: after a
            // cycle the window did not move. After one it did, the word's
            // first ant is read as it comes in, and goes in a cycle later.
            let readAhead = regBit "walk_read_ahead"
            let firstFeeds = wireBit "walk_first_feeds"
            (advances &&& readAhead &&& bnot (eq listHead 0UL)) ==> firstFeeds
            let firstReads = wireBit "walk_first_reads"
            (advances &&& bnot readAhead &&& bnot (eq listHead 0UL)) ==> firstReads
            let feeds = wireBit "walk_feeds"
            (antsPassing &&& (bnot (eq pending 0UL) ||| firstFeeds)) ==> feeds
            let nextPending = wire "walk_next_pending" antBits
            mux feeds linkRead (mux firstReads listHead pending) ==> nextPending
            If (antsPassing ||| begins) (fun () -> mux begins (lit 0UL antBits) nextPending ==> pending)
            let fedNumber = named "walk_fed_number" antBits (mux (eq pending 0UL) listHead pending - 1UL)
            let fed = antOf "walk_ant" antRecord fedNumber
            feeds ==> enters
            let held (name: string) (width: int) (value: Expr) = let kept = reg $"walk_held_{name}" width in value ==> kept; kept
            enters ==> turn.antValid
            held "x" cellWidth fed.x ==> turn.ant.x
            held "y" cellWidth fed.y ==> turn.ant.y
            held "heading" headingWidth fed.heading ==> turn.ant.heading
            held "carrying" 1 fed.carrying ==> turn.ant.carrying
            held "generator" cellWidth fed.generator ==> turn.ant.generator
            held "number" antBits fed.number ==> turn.ant.number
            feeds ==> io.turnedValid
            fed.number ==> io.turnedNumber

            // ---- the ant looking: its patches, from the window ----
            let looking = turn.looking
            let heldWordWide = named "look_word_wide" placeWidth (pad placeWidth heldWord)
            let heldRowWide = named "look_row_wide" placeWidth (pad placeWidth heldRow)
            let wordStart =
                named "look_word_start" placeWidth (if acrossBits = 0 then heldWordWide else cat (slice (placeWidth - acrossBits - 1) 0 heldWordWide) (lit 0UL acrossBits))
            let extended (name: string) (left: Expr) (cells: Expr list) (next: Expr) =
                let nextCells = cellsOf $"look_{name}_next_cells" next
                [ yield asUInt left; yield! [ for cell in cells -> asUInt cell ]; yield asUInt nextCells.Head ]

            let rows =
                [ extended "above" aboveLeft [ for cell in cellsOf "look_above_cells" aboveNow -> cell ] aboveNext
                  extended "middle" middleLeft [ for cell in middleCells -> cell ] middleNextWord
                  extended "below" belowLeft [ for cell in cellsOf "look_below_cells" belowNow -> cell ] belowNext ]

            let placeIn (name: string) (column: Expr) (row: Expr) =
                let along = named $"{name}_along" placeWidth (column - wordStart + 1UL)
                let rowOffset = named $"{name}_row_offset" placeWidth (row - heldRowWide + 1UL)
                let down = named $"{name}_down" 2 (slice 1 0 rowOffset)
                along, down

            let smellAt (name: string) (column: Expr) (row: Expr) =
                let along, down = placeIn name column row
                let inRow = [ for k, cells in List.indexed rows -> named $"{name}_row_%d{k}" cellWidth (selectIndexed (slice (bitsToHold (across + 2) - 1) 0 along) cells) ]
                named $"{name}_smell" cellWidth (selectIndexed down inRow)

            let hereColumn = named "look_here_column" placeWidth (slice (fractionBits + placeWidth - 1) fractionBits looking.x)
            let hereIndex = named "look_here_index" (max 1 acrossBits) (if acrossBits = 0 then lit 0UL 1 else slice (acrossBits - 1) 0 hereColumn)
            let scentHere = named "look_scent_here" cellWidth (selectIndexed hereIndex [ for cell in middleCells -> cell ])
            let foodHere = named "look_food_here" spec.foodBits (selectIndexed hereIndex foodCells)
            let takes = wireBit "look_takes"
            (bnot looking.carrying &&& bnot (eq foodHere 0UL)) ==> takes
            takes ==> turn.takes
            scentHere ==> turn.scentHere

            for i, name in List.indexed [ "straight"; "right"; "left" ] do
                smellAt $"look_{name}" turn.columns[i] turn.rows[i] ==> turn.smells[i]

            // An ant's drop and take go to the window's cell as it looks.
            for i, cell in List.indexed middleCells do
                If (turn.lookValid &&& turn.lookDrops &&& eq hereIndex (uint64 i)) (fun () -> (cell + uint64 Ants.dropped) ==> cell)

            for i, cell in List.indexed foodCells do
                If (turn.lookValid &&& takes &&& eq hereIndex (uint64 i)) (fun () -> (cell - 1UL) ==> cell)

            // ---- an ant turned: its record, and the next tick's list of the
            // word it now stands on ----
            let after = turn.after
            memWrite ants after.number (recordOf after) turn.doneValid
            If turn.doneValid (fun () -> (stored + pad cellWidth turn.stores) ==> stored)
            let nextList = listOf "turned" after
            nextList ==> nextListAt
            let linking = regBit "link_valid"
            turn.doneValid ==> linking
            let linkingNumber = reg "link_number" antBits
            after.number ==> linkingNumber
            let linkingList = reg "link_list" bucketBits
            nextList ==> linkingList
            let lastLinked = regBit "link_last_valid"
            let lastList = reg "link_last_list" bucketBits
            let lastHead = reg "link_last_head" antBits
            let nextHead = wire "link_next_head" antBits
            mux parity listsARead listsBRead ==> nextHead
            // The list read a cycle ago does not yet hold the ant linked a
            // cycle ago: that one is taken from here.
            let oldHead = named "link_old_head" antBits (mux (lastLinked &&& eq lastList linkingList) lastHead nextHead)
            linking ==> lastLinked
            linkingList ==> lastList
            (linkingNumber + 1UL) ==> lastHead

            // ---- the list memories: this tick's emptied as they are walked,
            // the next tick's built ----
            let clears = wireBit "list_clears"
            (advances &&& heldNextReal) ==> clears
            let clearAt = listNext
            let insertList = reg "insert_list" bucketBits
            let insertHead = wire "insert_head" antBits
            listsHere ==> insertHead
            let inserts = wireBit "inserts"
            eq inserting 4UL ==> inserts

            for memory, isCurrent in [ listsA, bnot parity; listsB, parity ] do
                memWrite memory clearListAt (lit 0UL antBits) clearsLists
                memWrite memory clearAt (lit 0UL antBits) (clears &&& isCurrent)
                memWrite memory insertList (leaving + 1UL) (inserts &&& isCurrent)
                memWrite memory linkingList (linkingNumber + 1UL) (linking &&& bnot isCurrent)

            let insertingList = listOf "inserting" (antOf "inserting_ant" antRecord leaving)
            mux (eq inserting 3UL) insertList presentList ==> currentAt
            ignore presentListReal
            memWrite links linkingNumber oldHead linking
            memWrite links leaving insertHead inserts

            // ---- the order of a tick ----
            let moreToInsert = wireBit "more_to_insert"
            lt (leaving + 1UL) insertEnd ==> moreToInsert

            ifElse
                [ begins,
                  (fun () ->
                      mux oneLeaves (lit 1UL 3) (lit 0UL 3) ==> inserting
                      leavingNow ==> leaving
                      (leavingNow + 1UL) ==> insertEnd
                      1UL ==> insertThenPass)
                  relists,
                  (fun () ->
                      mux (eq relistEnd 0UL) (lit 0UL 3) (lit 1UL 3) ==> inserting
                      0UL ==> leaving
                      relistEnd ==> insertEnd
                      0UL ==> insertThenPass)
                  eq inserting 1UL, (fun () -> 2UL ==> inserting)
                  eq inserting 2UL,
                  (fun () ->
                      3UL ==> inserting
                      insertingList ==> insertList)
                  eq inserting 3UL, (fun () -> 4UL ==> inserting)
                  eq inserting 4UL,
                  (fun () ->
                      mux moreToInsert (lit 1UL 3) (lit 0UL 3) ==> inserting
                      If moreToInsert (fun () -> (leaving + 1UL) ==> leaving)) ]

            let passBegins = wireBit "pass_begins"
            ((begins &&& bnot oneLeaves) ||| (inserts &&& bnot moreToInsert &&& insertThenPass)) ==> passBegins

            ifElse
                [ passBegins,
                  (fun () ->
                      1UL ==> antsPassing
                      1UL ==> fresh)
                  antsPassing,
                  (fun () ->
                      0UL ==> fresh
                      If (advances &&& lastBeat) (fun () ->
                          0UL ==> antsPassing
                          1UL ==> draining)) ]

            If (bnot begins) (fun () -> (inFlight + pad antBits enters - pad antBits turn.doneValid) ==> inFlight)
            let tickEnds = wireBit "tick_ends"
            (draining &&& eq inFlight 0UL &&& bnot turn.doneValid &&& bnot linking &&& bnot stages.busy) ==> tickEnds

            ifElse
                [ tickEnds,
                  (fun () ->
                      0UL ==> draining
                      (ticks + 1UL) ==> ticks
                      bnot parity ==> parity)
                  io.ticksFillValid &&& bnot io.busy, (fun () -> io.ticksFill ==> ticks)
                  io.clear &&& bnot io.busy,
                  (fun () ->
                      0UL ==> ticks
                      0UL ==> parity) ]

            // ---- the ant memory read: the walk's, the insertion's, the
            // host's ----
            // Otherwise idle in the pass, the read is of the first ant of the
            // word in the window's next slot.
            (antsPassing &&& bnot advances &&& bnot feeds) ==> readAhead
            mux (eq inserting 1UL) leaving (mux feeds (linkRead - 1UL) (mux antsPassing (listHead - 1UL) io.antProbeNumber)) ==> antReadAt
            let probed = antOf "probe_ant" antRecord io.antProbeNumber
            probed.x ==> io.antProbe.x
            probed.y ==> io.antProbe.y
            probed.heading ==> io.antProbe.heading
            probed.carrying ==> io.antProbe.carrying
            probed.generator ==> io.antProbe.generator
            io.antProbeNumber ==> io.antProbe.number

            // ---- writes from the passes and the host ----
            memWrite food heldAddress foodWord writesBack
            memWrite world stages.writeAt stages.written stages.writes
            memWrite world clearWorldAt (lit 0UL wordWidth) clearsWorld

            // ---- the sums, a stage behind the writes ----
            let summing = regBit "sum_valid"
            stages.writes ==> summing
            let summedAt = reg "sum_at" addressBits
            stages.writeAt ==> summedAt
            let wordSum = reg "sum_word" (cellWidth + 6)
            let written = named "sum_written" wordWidth stages.written
            List.fold (fun (total: Expr) (i: int) -> total + pad (cellWidth + 6) (named $"sum_cell_%d{i}" cellWidth (slice (cellWidth * i + cellWidth - 1) (cellWidth * i) written))) (lit 0UL (cellWidth + 6)) [ 0 .. across - 1 ]
            ==> wordSum
            let scentTotal = reg "scent_total" (2 * cellWidth)
            let scentMixed = reg "scent_mixed" cellWidth
            let foodTotal = reg "food_total" cellWidth
            let wordSumLow = named "sum_word_low" cellWidth (slice (cellWidth - 1) 0 wordSum)
            let place = named "sum_place" cellWidth (pad cellWidth summedAt ||| lit 1UL cellWidth)
            let mixed = wire "sum_mixed" (2 * cellWidth)
            mul wordSumLow place ==> mixed
            let foodWritten = named "sum_food_word" foodWidth foodWord
            let foodSumOfWord = named "sum_food" cellWidth (List.fold (fun (total: Expr) (i: int) -> total + pad cellWidth (named $"sum_food_cell_%d{i}" spec.foodBits (slice (spec.foodBits * i + spec.foodBits - 1) (spec.foodBits * i) foodWritten))) (lit 0UL cellWidth) [ 0 .. across - 1 ])

            ifElse
                [ begins,
                  (fun () ->
                      0UL ==> scentTotal
                      0UL ==> scentMixed
                      0UL ==> foodTotal)
                  otherwise,
                  (fun () ->
                      If summing (fun () ->
                          (scentTotal + pad (2 * cellWidth) wordSum) ==> scentTotal
                          (scentMixed + slice (cellWidth - 1) 0 mixed) ==> scentMixed)

                      If writesBack (fun () -> (foodTotal + foodSumOfWord) ==> foodTotal)) ]

            slice (cellWidth - 1) 0 scentTotal ==> io.scentSum
            slice (2 * cellWidth - 1) cellWidth scentTotal ==> io.scentSumHigh
            scentMixed ==> io.scentMix
            foodTotal ==> io.foodSum
            memWrite food clearWorldAt (lit 0UL foodWidth) clearsWorld
            memWrite world io.fillAddress io.fillScent (io.fillValid &&& bnot io.busy)
            memWrite food io.fillAddress io.fillFood (io.fillValid &&& bnot io.busy)
            memWrite ants io.antFill.number (recordOf io.antFill) (io.antFillValid &&& bnot io.busy)
            (bnot (eq inserting 0UL) ||| antsPassing ||| draining ||| clearing) ==> io.busy)
