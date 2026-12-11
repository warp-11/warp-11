/// Messages under load, in the simulator. A source is a node that sends
/// messages in a stated pattern to the threads that tell it their names,
/// faster than any thread could, so a core, its mailboxes and the grid
/// can each be pressed on its own. A run says where the cycles went.
module Warp11.Forth.Traffic

open Warp11
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer
open Warp11.Forth.Benchmarks

let private cellWidth = boardCellWidth
let private cell = unsignedInt cellWidth

/// What a source sends: `each` messages of `cells` cells to each of
/// `targets` threads, taken in turn, `burst` messages back to back and
/// then `gap` cycles of nothing. No gap is as fast as they are taken.
type Pattern =
    { targets: int
      cells: int
      each: int
      burst: int
      gap: int }

type SourcePorts =
    { messages: MessagePorts
      address: Output
      /// Every message has been sent.
      finished: Output }

/// A source as a node. A message of one cell to it is a thread's name;
/// it starts when it has `pattern.targets` of them.
let source (name: string) (nodeBits: int) (pattern: Pattern) : TypedModule<SourcePorts> =
    let total = pattern.targets * pattern.each

    defModule
        name
        (fun p ->
            { messages = messagePorts p "messages" cellWidth nodeBits
              address = p.outPort "address" cellWidth
              finished = p.outPort "finished" 1 })
        (fun io ->
            messageAddress cellWidth io.messages.node (lit 0UL (cellWidth - nodeBits)) ==> io.address

            let names = [ for at in 0 .. pattern.targets - 1 -> reg $"target_%d{at}" cellWidth ]
            let known = reg "known" (bitsToHold (pattern.targets + 1))
            let told = streamSource io.messages.arriving |> messageCells "told" cellWidth [ "name" ]
            lit 1UL 1 ==> told.ready

            If told.valid (fun () ->
                (known + 1UL) ==> known

                for at, name in List.indexed names do
                    If (eq known (uint64 at)) (fun () -> told.payload[0] ==> name))

            let sent = reg "sent" (bitsToHold (total + 1))
            let target = reg "target" (bitsToHold pattern.targets)
            let beat = reg "beat" (bitsToHold (pattern.cells + 1))
            let inBurst = reg "in_burst" (bitsToHold pattern.burst)
            let gapLeft = reg "gap_left" (bitsToHold (pattern.gap + 1))
            let ready = wireBit "leaving_ready"
            registerStreamReady ready
            let offers = wireBit "offers"
            (eq known (uint64 pattern.targets) &&& bnot (eq sent (uint64 total)) &&& eq gapLeft 0UL) ==> offers
            let last = wireBit "leaving_last"
            eq beat (uint64 pattern.cells) ==> last
            let ends = wireBit "ends"
            (offers &&& ready &&& last) ==> ends
            let burstEnds = wireBit "burst_ends"
            (ends &&& eq inBurst (uint64 (pattern.burst - 1))) ==> burstEnds

            ifElse
                [ ends,
                  (fun () ->
                      0UL ==> beat
                      (sent + 1UL) ==> sent
                      mux (eq target (uint64 (pattern.targets - 1))) (lit 0UL (width target)) (target + 1UL) ==> target
                      mux burstEnds (lit 0UL (width inBurst)) (inBurst + 1UL) ==> inBurst)
                  offers &&& ready, (fun () -> (beat + 1UL) ==> beat) ]

            ifElse
                [ burstEnds, (fun () -> lit (uint64 pattern.gap) (width gapLeft) ==> gapLeft)
                  bnot (eq gapLeft 0UL), (fun () -> (gapLeft - 1UL) ==> gapLeft) ]

            let leaving: Stream<Expr list> =
                { payload = [ mux (eq beat 0UL) (selectIndexed target [ for name in names -> name :> Expr ]) (pad cellWidth sent); last :> Expr ]
                  valid = offers
                  ready = ready
                  layout = messageLayout cellWidth }

            leaving |> streamSink io.messages.leaving
            eq sent (uint64 total) ==> io.finished)

type TrafficPorts =
    { answer: StreamOutputPorts<Expr list>
      workers: Input
      /// The first source, and the second where there is one.
      source: Input
      second: Input
      /// The last core's thread creator.
      far: Input }

/// What a run is built from.
type Setup =
    { cores: int
      sources: Pattern list
      /// The program; `go` is where it starts.
      program: string
      /// Answers that end the run: a thread answers its number when it
      /// has received all it was to.
      answers: int
      depths: StackDepths
      build: ForthBuild }

type private TopPorts =
    { start: Input
      answerValid: Output list
      answerValue: Output list
      sourceFinished: Output list
      sourceOffers: Output list
      sourceTaken: Output list }

let private topOf (setup: Setup) =
    let kind =
        forthKind "ForthTraffic" cellWidth setup.depths (fun k ->
            { answer = k.streamOut "answer" [ "value", cell ]
              workers = k.destination "workers"
              source = k.destination "source"
              second = k.destination "second"
              far = k.destination "far" })

    let program = compileWith kind.kind (setup.program + "\n: main ;") [ "go" ]
    let entry = program.words |> List.find (fst >> (=) "go") |> snd

    defModule
        "ForthTrafficBench"
        (fun p ->
            { start = p.inPort "start" 1
              answerValid = [ for at in 0 .. setup.cores - 1 -> p.outPort $"answer_valid_%d{at}" 1 ]
              answerValue = [ for at in 0 .. setup.cores - 1 -> p.outPort $"answer_value_%d{at}" cellWidth ]
              sourceFinished = [ for at in 0 .. setup.sources.Length - 1 -> p.outPort $"source_finished_%d{at}" 1 ]
              sourceOffers = [ for at in 0 .. setup.sources.Length - 1 -> p.outPort $"source_offers_%d{at}" 1 ]
              sourceTaken = [ for at in 0 .. setup.sources.Length - 1 -> p.outPort $"source_taken_%d{at}" 1 ] })
        (fun io ->
            let sources =
                [ for at, pattern in List.indexed setup.sources ->
                      source $"TrafficSource%d{at}" setup.build.nodeBits pattern |> instanceNamed $"source_%d{at}" ]

            let cluster =
                Cluster.cluster setup.build kind program setup.cores (fun ports -> ports.answer) [ for source in sources -> source.messages ] io.start (lit (uint64 entry) cellWidth)

            for core in cluster.cores do
                cluster.workers ==> core.ports.workers
                sources.Head.address ==> core.ports.source
                (List.last sources).address ==> core.ports.second
                (List.last cluster.cores).address ==> core.ports.far

            for at, answer in List.indexed cluster.answers do
                answer.valid ==> io.answerValid[at]
                answer.payload[0] ==> io.answerValue[at]

            for at, source in List.indexed sources do
                source.finished ==> io.sourceFinished[at]
                source.messages.leaving.valid ==> io.sourceOffers[at]
                (source.messages.leaving.valid &&& source.messages.leaving.ready) ==> io.sourceTaken[at])

/// What a core did with the run's cycles.
type CoreTime =
    { /// Cycles its intake was at work on a message.
      intake: int
      /// Cycles its intake stood still for a thread at its limit or a
      /// pool with nothing left.
      stopped: int
      /// The most cells its pool held.
      held: int }

/// What a source did.
type SourceTime =
    { /// The cycle of its first beat and of its last.
      first: int
      last: int
      /// Cycles it had a beat nothing took.
      waited: int }

type Run =
    { cycles: int
      /// Each answer: the thread's number and the cycle it came.
      answers: (int * int) list
      cores: CoreTime list
      sources: SourceTime list }

/// `setup` in the simulator until its answers are in.
let run (setup: Setup) (limit: int) : Run =
    let sim = Sim((topOf setup).def, checkAsserts = true)
    sim.Reset()
    sim.Poke("start", 1UL)
    sim.Tick()
    sim.Poke("start", 0UL)

    let prefixes =
        [ for core in 0 .. setup.cores - 1 ->
              [ $"core_%d{core}."; $"core_%d{core}_" ] |> List.find (fun prefix -> (sim.TryWidth $"{prefix}mail_stalled").IsSome) ]

    let intake = Array.zeroCreate<int> setup.cores
    let stopped = Array.zeroCreate<int> setup.cores
    let held = Array.zeroCreate<int> setup.cores
    let first = Array.create setup.sources.Length -1
    let last = Array.zeroCreate<int> setup.sources.Length
    let waited = Array.zeroCreate<int> setup.sources.Length
    let answers = ResizeArray<int * int>()
    let mutable cycle = 0

    while answers.Count < setup.answers && cycle < limit do
        for core, prefix in List.indexed prefixes do
            if sim.Peek $"{prefix}mail_stalled" = 1UL then stopped[core] <- stopped[core] + 1
            elif sim.Peek $"{prefix}mail_filing" = 1UL then intake[core] <- intake[core] + 1

            held[core] <- max held[core] (int (sim.Peek $"{prefix}mail_pool_fresh") - int (sim.Peek $"{prefix}mail_pool_free_count"))

            if sim.Peek $"answer_valid_%d{core}" = 1UL then
                answers.Add(int (sim.Peek $"answer_value_%d{core}"), cycle)

        for source in 0 .. setup.sources.Length - 1 do
            if sim.Peek $"source_offers_%d{source}" = 1UL then
                if first[source] < 0 then first[source] <- cycle

                if sim.Peek $"source_taken_%d{source}" = 1UL then last[source] <- cycle else waited[source] <- waited[source] + 1

        sim.Tick()
        cycle <- cycle + 1

    if answers.Count < setup.answers then
        failwith $"%d{answers.Count} of %d{setup.answers} answers after %d{limit} cycles"

    if sim.ViolationCount > 0 then
        failwith $"the design's own claims failed: %A{sim.Violations}"

    { cycles = cycle
      answers = List.ofSeq answers
      cores = [ for core in 0 .. setup.cores - 1 -> { intake = intake[core]; stopped = stopped[core]; held = held[core] } ]
      sources = [ for source in 0 .. setup.sources.Length - 1 -> { first = first[source]; last = last[source]; waited = waited[source] } ] }

// ---- the benchmarks ------------------------------------------------------------

let private depths = { data = 15; returns = 15; mailbox = 7; message = 4; outgoing = 128; incoming = 2 }
let private build = boardBuild
let private steady (targets: int) (each: int) = { targets = targets; cells = 2; each = each; burst = 1; gap = 0 }

/// A thread that tells `where` its name, receives `count` messages of two
/// cells, spinning `spin` times after each, and answers its number.
let private taker (word: string) (where: string) (spin: int) =
    let spinning = if spin = 0 then "" else $" %d{spin} begin 1 - dup 0= until drop"
    $": {word} ( number count -- ) with self {where} send begin receive ( a b ) 2drop{spinning} 1 - dup 0= until drop answer out ;"

let private share (part: int) (whole: int) = 100.0 * float part / float (max 1 whole)

/// One source as fast as it is taken, to `threads` threads of one core.
let private flood (threads: int) (messages: int) : string list =
    let each = messages / threads

    let setup =
        { cores = 1
          sources = [ steady threads each ]
          program =
            String.concat
                "\n"
                [ taker "taker" "source" 0
                  ": go " + String.concat " " [ for number in 1..threads -> $"with %d{number} %d{each} this-core spawn taker" ] + " ;" ]
          answers = threads
          depths = depths
          build = build }

    let found = run setup 2_000_000
    let source = found.sources.Head
    let span = source.last - source.first + 1
    let core = found.cores.Head

    [ string threads
      $"%.1f{float span / float (threads * each)}"
      $"%.0f{share core.intake span}%%"
      $"%.0f{share core.stopped span}%%"
      $"%.0f{share source.waited span}%%" ]

/// Three quick threads fed by one source, beside a fourth fed by another
/// that spins `spin` times a message, a thread's limit `limit` cells.
let private neighbour (spin: int) (limit: int) : string list =
    let quick, slow = 300, 200

    let setup =
        { cores = 1
          sources = [ steady 1 slow; steady 3 quick ]
          program =
            String.concat
                "\n"
                [ taker "beside" "source" spin
                  taker "taker" "second" 0
                  $": go with 9 %d{slow} this-core spawn beside "
                  + String.concat " " [ for number in 1..3 -> $"with %d{number} %d{quick} this-core spawn taker" ]
                  + " ;" ]
          answers = 4
          depths = { depths with mailbox = limit }
          build = build }

    let found = run setup 4_000_000
    let source = found.sources[1]
    let done' = found.answers |> List.filter (fun (number, _) -> number <> 9) |> List.map snd |> List.max
    let span = done' - source.first + 1
    let core = found.cores.Head

    [ (if spin = 0 then "quick too" else $"spins %d{spin}")
      string limit
      $"%.1f{float span / float (3 * quick)}"
      $"%.0f{share core.stopped found.cycles}%%"
      string core.held ]

/// One thread that spins a little, sent bursts of sixteen with gaps that
/// leave it time to spare, a thread's limit `limit` cells and `incoming`
/// cells held ahead of the mailboxes.
let private bursts (limit: int) (incoming: int) : string list =
    let spin, burst, each = 4, 16, 640

    let one (pattern: Pattern) =
        run
            { cores = 1
              sources = [ pattern ]
              program = String.concat "\n" [ taker "taker" "source" spin; $": go with 1 %d{each} this-core spawn taker ;" ]
              answers = 1
              depths = { depths with mailbox = limit; incoming = incoming }
              build = build }
            4_000_000

    let flooded = one (steady 1 each)
    let aMessage = float (flooded.sources.Head.last - flooded.sources.Head.first + 1) / float each
    let gap = int (1.5 * aMessage * float burst)
    let found = one { targets = 1; cells = 2; each = each; burst = burst; gap = gap }
    let source = found.sources.Head
    let unheld = (each / burst) * (3 * burst + gap) - gap

    [ string limit
      string incoming
      $"%.1f{aMessage}"
      string gap
      string source.waited
      $"%.1f{share (source.last - source.first + 1 - unheld) unheld}%%"
      string found.cores.Head.held ]

/// Two sources whose messages share three links of the grid: the first
/// to a thread on the first core that spins `spin` times a message, the
/// second to a quick thread on the last core.
let private crossing (spin: int) (limit: int) : string list =
    let through, beside = 600, 200

    let setup =
        { cores = 5
          sources = [ steady 1 beside; steady 1 through ]
          program =
            String.concat
                "\n"
                [ taker "beside" "source" spin
                  taker "taker" "second" 0
                  $": go with 9 %d{beside} this-core spawn beside with 1 %d{through} far spawn taker ;" ]
          answers = 2
          depths = { depths with mailbox = limit }
          build = build }

    let found = run setup 4_000_000
    let source = found.sources[1]
    let done' = found.answers |> List.find (fun (number, _) -> number = 1) |> snd
    let span = done' - source.first + 1

    [ (if spin = 0 then "quick too" else $"spins %d{spin}")
      string limit
      $"%.1f{float span / float through}"
      $"%.0f{share source.waited span}%%"
      $"%.0f{share found.cores.Head.stopped found.cycles}%%" ]

let private table (title: string) (columns: string list) (rows: string list list) =
    let widths = [ for at in 0 .. columns.Length - 1 -> (columns :: rows) |> List.map (fun row -> row[at].Length) |> List.max ]
    let line (row: string list) = List.map2 (fun (text: string) (width: int) -> text.PadRight width) row widths |> String.concat "  "
    printfn ""
    printfn $"{title}"
    printfn $"  {line columns}"

    for row in rows do
        printfn $"  {line row}"

/// The benchmarks whose names hold `only`, each printed as a table.
let report (only: string) =
    let wanted (name: string) = name.Contains only

    if wanted "flood" then
        table
            "flood: one source to the threads of one core, as fast as they are taken"
            [ "threads"; "cycles a message"; "intake at work"; "intake stopped"; "source waiting" ]
            [ for threads in [ 1; 2; 4; 8; 16 ] -> flood threads 960 ]

    if wanted "neighbour" then
        table
            "neighbour: three quick threads, and a fourth on the same core with its own source"
            [ "the fourth"; "a thread's limit"; "cycles a message, the three"; "intake stopped"; "most cells held" ]
            [ yield neighbour 0 7
              for limit in [ 7; 62; 126 ] -> neighbour 50 limit ]

    if wanted "bursts" then
        table
            "bursts: sixteen messages at a time to one thread, with half as long again to take them"
            [ "a thread's limit"; "incoming"; "cycles a message, flooded"; "gap"; "cycles the source waited"; "over the time unheld"; "most cells held" ]
            [ for limit in [ 7; 30; 62 ] do
                  for incoming in [ 2; 64 ] -> bursts limit incoming ]

    if wanted "crossing" then
        table
            "crossing: a source to the last core, sharing three links with one to a thread on the first"
            [ "the thread on the first"; "a thread's limit"; "cycles a message, to the last"; "its source waiting"; "first core's intake stopped" ]
            [ yield crossing 0 7
              for limit in [ 7; 126 ] -> crossing 50 limit ]
