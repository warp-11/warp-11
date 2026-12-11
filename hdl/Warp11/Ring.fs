/// A ring lane: a calculation repeated on each element of a job until the
/// element is finished, with the calculation's own registers as the places
/// elements wait. The arithmetic is cut by registers and joined end to
/// start, so as many elements as there are registers go round at once, each
/// a lap a pass, and what is between the registers works every cycle.
///
/// What a lane is for is written as a `Lane`: what an element is, how one
/// starts, and a lap as stages with the registers that cut them. Every
/// register of the arithmetic is one a `cut` asked for. The lane brings the
/// rest: taking a job, issuing its elements, putting the next element where
/// a finished one was in the same cycle, and gathering results into cells
/// that leave in order.
module Warp11.Ring

open Warp11

/// Where a stage is written: the lane's name, for what it declares, and
/// the job the lane is working on, held still while the job lasts.
type Here<'job> = { name: string; job: 'job }

/// What a lap makes of an element: the element as it goes round again,
/// whether it is finished instead, and its result if it is.
type Outcome<'element> =
    { next: 'element
      finished: Expr
      result: Expr }

/// The stages of a lap so far, from an element at the head of the ring.
type Path<'job, 'element, 'reached> =
    private
        { registers: int
          reach: Here<'job> -> 'element -> 'reached }

/// A whole lap.
type Lap<'job, 'element> =
    private
        { cuts: int
          run: Here<'job> -> 'element -> Outcome<'element> }

/// The first stage of a lap: combinational, from the element at the head.
let stage (work: Here<'job> -> 'element -> 'reached) : Path<'job, 'element, 'reached> = { registers = 0; reach = work }

/// `registers` registers on everything that has been reached, each named
/// for its pin and how far along it is.
let cut (registers: int) (pins: Layout<'reached>) (path: Path<'job, 'element, 'reached>) : Path<'job, 'element, 'reached> =
    if registers < 1 then
        failwith $"a cut is at least one register, not %d{registers}"

    { registers = path.registers + registers
      reach =
        fun here element ->
            let reached = pins.pack (path.reach here element)

            if reached.Length <> pins.fields.Length then
                failwith $"a cut of %d{pins.fields.Length} pins was given %d{reached.Length} values"

            pins.unpack
                [ for (field, format), value in List.zip pins.fields reached ->
                      (value, [ 1..registers ])
                      ||> List.fold (fun last at ->
                          let next = reg $"{here.name}_{field}_%d{at}" format.totalWidth
                          last ==> next
                          next) ] }

/// A further stage: combinational, from what the path has reached.
let also (work: Here<'job> -> 'reached -> 'further) (path: Path<'job, 'element, 'reached>) : Path<'job, 'element, 'further> =
    { registers = path.registers
      reach = fun here element -> work here (path.reach here element) }

/// The last stage: what the lap makes of the element.
let finish (work: Here<'job> -> 'reached -> Outcome<'element>) (path: Path<'job, 'element, 'reached>) : Lap<'job, 'element> =
    { cuts = path.registers
      run = fun here element -> work here (path.reach here element) }

/// What a lane works out.
type Lane<'job, 'walk, 'element> =
    { /// What a job says. It comes back beside each cell of its results.
      job: Layout<'job>
      /// What steps along from one element of a job to the next.
      walk: Layout<'walk>
      /// What goes round for an element.
      element: Layout<'element>
      /// Elements in a job.
      elements: int
      /// Bits in an element's result; a cell holds as many results as fit.
      resultBits: int
      /// The walk at a job's first element, from the job as it arrives.
      begins: 'job -> 'walk
      /// The walk at the next element.
      advances: 'walk -> 'walk
      /// An element as it is issued.
      starts: 'job -> 'walk -> 'element
      lap: Lap<'job, 'element> }

/// Elements a lane has in flight: a register at the head and one a cut.
let slots (lane: Lane<'job, 'walk, 'element>) : int = lane.lap.cuts + 1

/// Cells of results a job makes.
let cellsAJob (cellWidth: int) (lane: Lane<'job, 'walk, 'element>) : int = lane.elements / (cellWidth / lane.resultBits)

/// What a lane does with a cycle. One place for an element passes the head
/// of the ring each cycle, and exactly one of these is up for it.
type Watch =
    { /// The place holds an element.
      working: Expr
      /// The place is empty: the lane has no job.
      noJob: Expr
      /// The place is empty: the job has elements left, and both cells
      /// gathering are waiting to leave.
      blocked: Expr
      /// The place is empty: the job's last elements are finishing.
      jobEnd: Expr }

/// A lane as a unit: a job in, and for every cell of the job's results
/// `(the job, which cell, the cell)` out, the cells in order. The first
/// element's result is lowest in a cell.
///
/// Elements finish in any order, so a cell gathers its results until all
/// are in; two cells gather at once, so the ring stays full while the last
/// elements of a cell finish.
///
/// `watch` is handed what each copy of the lane does with a cycle, where
/// the copy is placed.
let laneWatched (watch: Watch -> unit) (name: string) (cellWidth: int) (lane: Lane<'job, 'walk, 'element>) : Fu.Fu<'job, 'job * Expr * Expr> =
    let cell = unsignedInt cellWidth
    let aCell = cellWidth / lane.resultBits

    if lane.resultBits < 1 || aCell < 2 || aCell &&& (aCell - 1) <> 0 || aCell * lane.resultBits <> cellWidth then
        failwith
            $"ring lane '{name}': results of %d{lane.resultBits} bits do not fill a cell of %d{cellWidth} a power of two of them at a time, two or more"

    if lane.elements < aCell || lane.elements % aCell <> 0 then
        failwith $"ring lane '{name}': %d{lane.elements} elements a job is not a whole number of cells of %d{aCell}"

    let perJob = lane.elements / aCell
    let unissuedBits = bitsToHold (lane.elements + 1)
    let columnBits = bitsToHold aCell
    let placeBits = columnBits + 1
    let jobFields = lane.job.fields.Length

    for field, _ in lane.job.fields do
        if field = "which" || field = "bits" then
            failwith $"ring lane '{name}': a job's '{field}' would be taken for the lane's own"

    let results: Layout<'job * Expr * Expr> =
        { fields = lane.job.fields @ [ "which", cell; "bits", cell ]
          pack = fun (job, which, bits) -> lane.job.pack job @ [ which; bits ]
          unpack =
            fun nets ->
                match List.splitAt jobFields nets with
                | job, [ which; bits ] -> lane.job.unpack job, which, bits
                | _ -> failwith $"ring lane '{name}': results of %d{nets.Length} nets" }

    { name = name
      operands = lane.job
      results = results
      controls = []
      copies = 1
      answers = perJob
      law =
        Fu.Sequential(fun name _ jobs ->
            let held (prefix: string) (layout: Layout<'held>) =
                [ for field, format in layout.fields -> reg $"{name}_{prefix}{field}" format.totalWidth ]

            let load (registers: Expr list) (layout: Layout<'held>) (values: 'held) =
                for register, value in List.zip registers (layout.pack values) do
                    value ==> register

            let busy = regBit $"{name}_busy"
            let job = held "" lane.job
            let walk = held "next_" lane.walk
            let unissued = reg $"{name}_unissued" unissuedBits
            let issueAt = reg $"{name}_issue_at" placeBits
            let gathering = reg $"{name}_gathering" 2
            let which = reg $"{name}_which" cellWidth
            let sendSide = regBit $"{name}_send_side"

            let takes = wireBit $"{name}_takes"
            bnot busy ==> jobs.ready
            (jobs.valid &&& bnot busy) ==> takes

            let live = regBit $"{name}_live"
            let element = held "" lane.element
            let place = reg $"{name}_place" placeBits

            let here = { name = name; job = lane.job.unpack job }
            let outcome = lane.lap.run here (lane.element.unpack element)
            let wasLive = delayChain $"{name}_live" 1 lane.lap.cuts live
            let wasPlace = delayChain $"{name}_place" placeBits lane.lap.cuts place

            let finished = wireBit $"{name}_finished"
            (wasLive &&& outcome.finished) ==> finished

            let issues = wireBit $"{name}_issues"
            (busy &&& bnot (eq unissued 0UL) &&& bnot (eq gathering 2UL) &&& (bnot wasLive ||| finished)) ==> issues
            let cellIssued = wireBit $"{name}_cell_issued"
            (issues &&& eq (slice (columnBits - 1) 0 issueAt) (uint64 (aCell - 1))) ==> cellIssued

            ifElse
                [ issues,
                  (fun () ->
                      1UL ==> live
                      load element lane.element (lane.starts here.job (lane.walk.unpack walk))
                      issueAt ==> place)
                  wasLive &&& bnot finished,
                  (fun () ->
                      1UL ==> live
                      load element lane.element outcome.next
                      wasPlace ==> place)
                  otherwise, (fun () -> 0UL ==> live) ]

            ifElse
                [ takes,
                  (fun () ->
                      load walk lane.walk (lane.begins jobs.payload)
                      lit (uint64 lane.elements) unissuedBits ==> unissued
                      0UL ==> issueAt)
                  issues,
                  (fun () ->
                      load walk lane.walk (lane.advances (lane.walk.unpack walk))
                      (unissued - 1UL) ==> unissued
                      (issueAt + 1UL) ==> issueAt) ]

            let working = issues ||| (wasLive &&& bnot finished)

            watch
                { working = working
                  noJob = bnot busy
                  blocked = busy &&& bnot working &&& bnot (eq unissued 0UL)
                  jobEnd = busy &&& bnot working &&& eq unissued 0UL }

            let sides =
                [ for side in 0..1 -> reg $"{name}_bits_%d{side}" cellWidth, reg $"{name}_in_%d{side}" (bitsToHold (aCell + 1)) ]

            let full = wireBit $"{name}_full"
            let sending = wire $"{name}_sending" cellWidth
            mux sendSide (eq (snd sides[1]) (uint64 aCell)) (eq (snd sides[0]) (uint64 aCell)) ==> full
            mux sendSide (fst sides[1]) (fst sides[0]) ==> sending
            let outReady = wireBit $"{name}_out_ready"
            registerStreamReady outReady
            let sends = wireBit $"{name}_sends"
            (busy &&& full &&& outReady) ==> sends

            let column = slice (columnBits - 1) 0 wasPlace
            let side = slice columnBits columnBits wasPlace

            let setting =
                [ for at in aCell - 1 .. -1 .. 0 ->
                      if lane.resultBits = 1 then
                          eq column (uint64 at) &&& outcome.result
                      else
                          mux (eq column (uint64 at)) outcome.result (lit 0UL lane.resultBits) ]
                |> List.reduce cat

            for at, (bits, count) in List.indexed sides do
                ifElse
                    [ sends &&& eq sendSide (uint64 at),
                      (fun () ->
                          0UL ==> bits
                          0UL ==> count)
                      finished &&& eq side (uint64 at),
                      (fun () ->
                          (bits ||| setting) ==> bits
                          (count + 1UL) ==> count) ]

            ifElse
                [ takes, (fun () -> 0UL ==> gathering)
                  cellIssued &&& bnot sends, (fun () -> (gathering + 1UL) ==> gathering)
                  sends &&& bnot cellIssued, (fun () -> (gathering - 1UL) ==> gathering) ]

            ifElse
                [ takes,
                  (fun () ->
                      1UL ==> busy
                      load job lane.job jobs.payload
                      0UL ==> which
                      0UL ==> sendSide)
                  sends,
                  (fun () ->
                      bnot sendSide ==> sendSide
                      (which + 1UL) ==> which
                      If (eq which (uint64 (perJob - 1))) (fun () -> 0UL ==> busy)) ]

            { payload = (here.job, which, sending)
              valid = busy &&& full
              ready = outReady
              layout = results }) }

/// A lane as a unit, nothing watching it.
let lane (name: string) (cellWidth: int) (lane: Lane<'job, 'walk, 'element>) : Fu.Fu<'job, 'job * Expr * Expr> =
    laneWatched ignore name cellWidth lane
