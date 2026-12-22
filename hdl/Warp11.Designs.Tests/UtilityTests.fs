module Warp11.Designs.Tests.UtilityTests

open Expecto
open Warp11
open Warp11.Designs

let private lfsrTests =
    testList
        "LFSR"
        [ testCase "advertised small LFSRs have maximal periods" <| fun _ ->
              for width in lfsrTaps.Keys |> Seq.filter (fun width -> width <= 16) do
                  let seed = 1UL
                  let mutable state = seed
                  let mutable steps = 0UL
                  let limit = 1UL <<< width

                  while steps < limit && (steps = 0UL || state <> seed) do
                      state <- lfsrNext width state
                      steps <- steps + 1UL

                  Expect.notEqual state 0UL $"The {width}-bit LFSR should never enter the zero trap"
                  Expect.equal steps (limit - 1UL) $"The {width}-bit LFSR should visit every nonzero state"

          testCase "hardware LFSR holds and follows software sequence" <| fun _ ->
              let sim = Sim lfsrSource.def
              let mutable expected = 1UL
              sim.Poke("step", 0UL)
              sim.Tick()
              Expect.equal (sim.Peek "state") 1UL "A disabled LFSR should hold its seed"
              sim.Poke("step", 1UL)

              for cycle in 1..600 do
                  sim.Tick()
                  expected <- lfsrNext 9 expected
                  Expect.equal (sim.Peek "state") expected $"Hardware and software should agree at cycle {cycle}" ]

let private selectionTests =
    testList
        "One-hot selection"
        [ testCase "oneHotLowest grants only the lowest requester" <| fun _ ->
              let sim = Sim oneHotScan.def

              for pattern in 0..15 do
                  for index in 0..3 do
                      sim.Poke($"request{index}", uint64 ((pattern >>> index) &&& 1))

                  sim.Tick()
                  let lowest = [ 0..3 ] |> List.tryFind (fun index -> (pattern >>> index) &&& 1 = 1)

                  for index in 0..3 do
                      Expect.equal
                          (sim.Peek $"grant{index}")
                          (if Some index = lowest then 1UL else 0UL)
                          $"Pattern {pattern} should grant only its lowest set bit"

          testCase "mux1H selects the granted value and defaults to zero" <| fun _ ->
              let sim = Sim mux1HSelect.def
              for index in 0..3 do sim.Poke($"value{index}", uint64 (0x10 * (index + 1)))

              for winner in 0..3 do
                  for index in 0..3 do sim.Poke($"request{index}", if index >= winner then 1UL else 0UL)
                  sim.Tick()
                  Expect.equal (sim.Peek "winner") (uint64 (0x10 * (winner + 1))) $"Requester {winner} should win"

              for index in 0..3 do sim.Poke($"request{index}", 0UL)
              sim.Tick()
              Expect.equal (sim.Peek "winner") 0UL "No selected input should produce zero" ]

let private edgeAndFlowTests =
    testList
        "Edges and flows"
        [ testCase "edge detector reports enabled and pending changes" <| fun _ ->
              let sim = Sim edgeDetector.def

              let cycle enable signal expected =
                  sim.Poke("enable", enable)
                  sim.Poke("signal", signal)
                  Expect.equal (sim.Peek "rising", sim.Peek "falling", sim.Peek "changed") expected $"Unexpected edge for enable={enable}, signal={signal}"
                  sim.Tick()

              cycle 1UL 0UL (0UL, 0UL, 0UL)
              cycle 1UL 1UL (1UL, 0UL, 1UL)
              cycle 1UL 1UL (0UL, 0UL, 0UL)
              cycle 1UL 0UL (0UL, 1UL, 1UL)
              cycle 0UL 1UL (1UL, 0UL, 1UL)
              cycle 0UL 1UL (1UL, 0UL, 1UL)
              cycle 1UL 1UL (1UL, 0UL, 1UL)
              cycle 1UL 1UL (0UL, 0UL, 0UL)

          testCase "flow sampler counts exactly the dropped beats" <| fun _ ->
              let sim = Sim flowSampler.def
              let cycle sample ready =
                  sim.Poke("sample", sample)
                  sim.Poke("out_ready", ready)
                  sim.Tick()

              cycle 1UL 0UL
              let initial = sim.Peek "dropped"
              for _ in 1..10 do cycle 1UL 0UL
              let refused = sim.Peek "dropped"
              Expect.equal refused (initial + 10UL) "Each refused valid beat should be counted"

              for _ in 1..10 do cycle 1UL 1UL
              let taken = sim.Peek "dropped"
              Expect.equal taken refused "Accepted beats should not increment the drop count"
              Expect.equal (sim.Peek "out_valid") 1UL "Accepted flow should remain valid"

              cycle 0UL 0UL
              cycle 0UL 0UL
              Expect.equal (sim.Peek "dropped") (taken + 1UL) "The registered final beat should drain once"
              cycle 0UL 0UL
              Expect.equal (sim.Peek "dropped") (taken + 1UL) "Idle cycles should not be counted"
              Expect.equal (sim.Peek "out_valid") 0UL "The flow should become idle after draining" ]

let private counterTests =
    testCase "fixed and runtime counters wrap at their documented bounds" <| fun _ ->
        let sim = Sim dividers.def
        let period = 6

        let cycle enable last =
            sim.Poke("enable", enable)
            sim.Poke("last", last)
            let observed = sim.Peek "count", sim.Peek "wrap", sim.Peek "window_count", sim.Peek "window_wrap"
            sim.Tick()
            observed

        let observed = [ for _ in 1 .. period * 3 -> cycle 1UL 3UL ]
        for index, (count, wrap, windowCount, windowWrap) in List.indexed observed do
            Expect.equal count (uint64 (index % period)) $"Fixed counter value at cycle {index}"
            Expect.equal wrap (if index % period = period - 1 then 1UL else 0UL) $"Fixed counter wrap at cycle {index}"
            Expect.equal windowCount (uint64 (index % 4)) $"Runtime counter value at cycle {index}"
            Expect.equal windowWrap (if index % 4 = 3 then 1UL else 0UL) $"Runtime counter wrap at cycle {index}"

        Expect.equal (observed |> List.sumBy (fun (_, wrap, _, _) -> int wrap)) 3 "Three periods should produce three wraps"
        let held = cycle 0UL 3UL
        Expect.equal (cycle 0UL 3UL) held "Disabled counters should hold"
        let _, wrap, _, _ = held
        Expect.equal wrap 0UL "Disabled counters should not assert wrap"

        let flipping = Sim dividers.def
        flipping.Poke("enable", 1UL)
        flipping.Poke("last", 3UL)
        let before = flipping.Peek "divided"
        for _ in 1..period do flipping.Tick()
        let after = flipping.Peek "divided"
        for _ in 1..period do flipping.Tick()
        Expect.notEqual after before "The divider should flip once per period"
        Expect.equal (flipping.Peek "divided") before "Two periods should return to the original phase"

let private bitShapeTests =
    testCase "bit-shape operations match their definitions exhaustively" <| fun _ ->
        let sim = Sim bitShapes.def
        let bits width value = [ for index in 0 .. width - 1 -> (value >>> index) % 2UL ]

        for a in 0UL..15UL do
            for b in 0UL..15UL do
                sim.Poke("a", a)
                sim.Poke("b", b)
                sim.Poke("flag", a % 2UL)
                sim.Poke("index", a % 4UL)
                sim.Tick()
                Expect.equal (sim.Peek "joined") ((a <<< 4) + b) $"catAll should concatenate {a} and {b}"
                Expect.equal (sim.Peek "mask") (if a % 2UL = 1UL then 15UL else 0UL) "replicate should fill every bit"
                Expect.equal (sim.Peek "flipped") (bits 4 a |> List.mapi (fun index bit -> bit <<< (3 - index)) |> List.sum) "reverseBits should reverse position"
                Expect.equal (sim.Peek "ones") (bits 4 a |> List.sum) "popCount should count set bits"

                for index in 0..3 do
                    Expect.equal (sim.Peek $"hot{index}") (if uint64 index = a % 4UL then 1UL else 0UL) "uintToOneHot should select one position"

                Expect.equal (sim.Peek "recovered") (a % 4UL) "one-hot round trip should recover the index"

let private divide (sim: Sim) a b =
    sim.Poke("dividend", a)
    sim.Poke("divisor", b)
    sim.Poke("in_valid", 1UL)
    sim.Poke("out_ready", 1UL)
    while sim.Peek "in_ready" <> 1UL do sim.Tick()
    sim.Tick()
    sim.Poke("in_valid", 0UL)
    let mutable refused = true
    while sim.Peek "out_valid" <> 1UL do
        if sim.Peek "in_ready" = 1UL then refused <- false
        sim.Tick()
    let result = sim.Peek "quotient", sim.Peek "remainder", refused
    sim.Tick()
    result

let private dividerTests =
    testList
        "Stream divider"
        [ testCase "divider computes quotient and remainder while refusing new work" <| fun _ ->
              let sim = Sim streamDivider.def
              for dividend in 0UL..255UL do
                  for divisor in [ 1UL; 2UL; 3UL; 7UL; 16UL; 100UL; 255UL ] do
                      let quotient, remainder, refused = divide sim dividend divisor
                      Expect.equal quotient (dividend / divisor) $"Wrong quotient for {dividend}/{divisor}"
                      Expect.equal remainder (dividend % divisor) $"Wrong remainder for {dividend}/{divisor}"
                      Expect.isTrue refused $"Divider should refuse new work while dividing {dividend}/{divisor}"

          testCase "divider holds a completed result under backpressure" <| fun _ ->
              let sim = Sim streamDivider.def
              sim.Poke("dividend", 100UL)
              sim.Poke("divisor", 7UL)
              sim.Poke("in_valid", 1UL)
              sim.Poke("out_ready", 0UL)
              while sim.Peek "in_ready" <> 1UL do sim.Tick()
              sim.Tick()
              sim.Poke("in_valid", 0UL)
              while sim.Peek "out_valid" <> 1UL do sim.Tick()

              for cycle in 1..20 do
                  sim.Tick()
                  Expect.equal (sim.Peek "out_valid") 1UL $"Result should remain valid at held cycle {cycle}"
                  Expect.equal (sim.Peek "quotient") 14UL $"Result should remain unchanged at held cycle {cycle}"

          testCase "division by zero returns an all-ones quotient" <| fun _ ->
              let quotient, _, _ = divide (Sim streamDivider.def) 42UL 0UL
              Expect.equal quotient 255UL "Eight-bit division by zero should saturate to all ones" ]

let private valueTests =
    testList
        "Value operations"
        [ testCase "saturate and shifts match software semantics" <| fun _ ->
              let sim = Sim satOps.def
              let clampSigned value =
                  let signed = if value >= 128UL then int64 value - 256L else int64 value
                  uint64 (max -8L (min 7L signed)) &&& 0xFUL

              for a, b in Seq.allPairs [ 0UL; 7UL; 8UL; 15UL; 16UL; 127UL; 128UL; 200UL; 255UL ] [ 0UL; 1UL; 100UL; 255UL ] do
                  sim.Poke("a", a)
                  sim.Poke("b", b)
                  sim.Tick()
                  Expect.equal (sim.Peek "narrow_u") (min a 15UL) $"Unsigned saturation for {a}"
                  Expect.equal (sim.Peek "narrow_s") (clampSigned a) $"Signed saturation for {a}"
                  Expect.equal (sim.Peek "sum_u") (min (a + b) 255UL) $"Saturating sum for {a}+{b}"
                  Expect.equal (sim.Peek "shifted") (a * 16UL) $"Left shift for {a}"
                  Expect.equal (sim.Peek "high") (a / 8UL) $"Right slice for {a}"

          testCase "transporter preserves ragged fields" <| fun _ ->
              let sim = Sim transporterRoundTrip.def
              for a, b, c, d in [ 0UL, 0UL, 0UL, 0UL; 31UL, 0xFFFFFFFFUL, 127UL, 0xFFFFFFFFUL; 21UL, 0xDEADBEEFUL, 85UL, 0xCAFEF00DUL ] do
                  sim.Poke("a", a)
                  sim.Poke("b", b)
                  sim.Poke("c", c)
                  sim.Poke("d", d)
                  sim.Tick()
                  Expect.equal (sim.Peek "outA") a "Field A should round-trip"
                  Expect.equal (sim.Peek "outB") b "Field B should round-trip"
                  Expect.equal (sim.Peek "outC") c "Field C should round-trip"
                  Expect.equal (sim.Peek "outD") d "Field D should round-trip" ]

/// Messages of one to four cells from every node of a message toy to
/// nodes drawn at random, one in twelve to a node that is not there. Each
/// carries its sender and a count, so what arrives can be told apart.
let private messagesThrough (toy: ModuleDef) (seed: int) (stalls: bool) =
    let random = System.Random seed
    let sim = Sim(toy, checkAsserts = true)
    sim.Reset()
    let shift = messageCellWidth - messageNodeBits

    let sent =
        [ for source in 0 .. messageNodes - 1 ->
              [ for count in 0..39 ->
                    let target = if random.Next 12 = 0 then messageNodes + random.Next 4 else random.Next messageNodes
                    let cells = [ for _ in 1 .. random.Next 4 -> uint64 (random.Next 65536) ]
                    [ (uint64 target <<< shift) ||| uint64 (source * 256 + count) ] @ cells ] ]

    let waiting = sent |> List.map (List.collect (fun message -> [ for at, cell in List.indexed message -> cell, at = message.Length - 1 ])) |> Array.ofList
    let offered = Array.create messageNodes false
    let partial = Array.create messageNodes ([]: uint64 list)
    let arrived = Array.create messageNodes ([]: uint64 list list)
    let mutable cycles = 0
    let owed = sent |> List.concat |> List.filter (fun message -> int (message.Head >>> shift) < messageNodes) |> List.length

    while (arrived |> Array.sumBy List.length) < owed && cycles < 200000 do
        let ready = [| for _ in 0 .. messageNodes - 1 -> not stalls || random.Next 3 <> 0 |]

        for node in 0 .. messageNodes - 1 do
            let offers = not waiting[node].IsEmpty && (offered[node] || not stalls || random.Next 3 <> 0)
            offered[node] <- offers
            sim.Poke($"send_%d{node}_valid", (if offers then 1UL else 0UL))

            if offers then
                let cell, last = waiting[node].Head
                sim.Poke($"send_%d{node}_cell", cell)
                sim.Poke($"send_%d{node}_last", (if last then 1UL else 0UL))

            sim.Poke($"receive_%d{node}_ready", (if ready[node] then 1UL else 0UL))

        for node in 0 .. messageNodes - 1 do
            if offered[node] && sim.Peek $"send_%d{node}_ready" = 1UL then
                waiting[node] <- waiting[node].Tail
                offered[node] <- false

            if ready[node] && sim.Peek $"receive_%d{node}_valid" = 1UL then
                partial[node] <- partial[node] @ [ sim.Peek $"receive_%d{node}_cell" ]

                if sim.Peek $"receive_%d{node}_last" = 1UL then
                    arrived[node] <- arrived[node] @ [ partial[node] ]
                    partial[node] <- []

        sim.Tick()
        cycles <- cycles + 1

    for _ in 1..200 do
        sim.Tick()

    sent, List.ofArray arrived, sim.Peek "undelivered" = 1UL, [ for node in 0 .. messageNodes - 1 -> int (sim.Peek $"number_%d{node}") ], sim.ViolationCount

/// Every node of a message toy sending as fast as it is let, most of its
/// messages the longest there are, to nodes drawn at random, each node
/// taking in one cycle of `takeOneIn`. Returns how many arrived, how many
/// were sent, whether each node got exactly its own, and the cycles; it
/// gives up when nothing has arrived for a long while.
let private messagesFlatOut (toy: ModuleDef) (seed: int) (takeOneIn: int) =
    let random = System.Random seed
    let sim = Sim(toy, checkAsserts = true)
    sim.Reset()
    let shift = messageCellWidth - messageNodeBits
    let each = 200

    let sent =
        [ for source in 0 .. messageNodes - 1 ->
              [ for count in 0 .. each - 1 ->
                    let cells = if random.Next 4 = 0 then random.Next messageLongest else messageLongest - 1
                    [ (uint64 (random.Next messageNodes) <<< shift) ||| uint64 (source * 256 + count) ] @ [ for _ in 1..cells -> uint64 (random.Next 65536) ] ] ]

    let waiting = sent |> List.map (List.collect (fun message -> [ for at, cell in List.indexed message -> cell, at = message.Length - 1 ])) |> Array.ofList
    let partial = Array.create messageNodes ([]: uint64 list)
    let arrived = Array.create messageNodes ([]: uint64 list list)
    let owed = messageNodes * each
    let mutable cycles, got, idle = 0, 0, 0

    while got < owed && idle < 5000 do
        let ready = [| for _ in 0 .. messageNodes - 1 -> random.Next takeOneIn = 0 |]

        for node in 0 .. messageNodes - 1 do
            sim.Poke($"send_%d{node}_valid", (if waiting[node].IsEmpty then 0UL else 1UL))

            if not waiting[node].IsEmpty then
                sim.Poke($"send_%d{node}_cell", fst waiting[node].Head)
                sim.Poke($"send_%d{node}_last", (if snd waiting[node].Head then 1UL else 0UL))

            sim.Poke($"receive_%d{node}_ready", (if ready[node] then 1UL else 0UL))

        idle <- idle + 1

        for node in 0 .. messageNodes - 1 do
            if not waiting[node].IsEmpty && sim.Peek $"send_%d{node}_ready" = 1UL then
                waiting[node] <- waiting[node].Tail

            if ready[node] && sim.Peek $"receive_%d{node}_valid" = 1UL then
                partial[node] <- partial[node] @ [ sim.Peek $"receive_%d{node}_cell" ]

                if sim.Peek $"receive_%d{node}_last" = 1UL then
                    arrived[node] <- partial[node] :: arrived[node]
                    partial[node] <- []
                    got <- got + 1
                    idle <- 0

        sim.Tick()
        cycles <- cycles + 1

    let right =
        [ for node in 0 .. messageNodes - 1 -> List.sort arrived[node] = (sent |> List.concat |> List.filter (fun message -> int (message.Head >>> shift) = node) |> List.sort) ]
        |> List.forall id

    got, owed, right, sim.ViolationCount

let private messageTests =
    let shift = messageCellWidth - messageNodeBits

    testList
        "Messages between nodes"
        [ for network, toy in [ "a grid", messageGridToy.def; "a ring", messageRingToy.def; "a ring that is often full", messageRingTightToy.def ] ->
              testCase $"on {network} every message arrives whole at the node it names, in its sender's order, and nowhere else" <| fun _ ->
                  for seed, stalls in [ 1, false; 2, true; 3, true ] do
                      let sent, arrived, undelivered, numbers, violations = messagesThrough toy seed stalls
                      Expect.equal violations 0 "The design's own claims should hold"
                      Expect.sequenceEqual numbers [ 0 .. messageNodes - 1 ] "Each node should be told its place in the list"

                      for node in 0 .. messageNodes - 1 do
                          let meant = sent |> List.concat |> List.filter (fun message -> int (message.Head >>> shift) = node)
                          Expect.sequenceEqual (List.sort arrived[node]) (List.sort meant) $"Node %d{node} should get the messages for it, each whole (seed %d{seed})"

                          for source in 0 .. messageNodes - 1 do
                              let from (messages: uint64 list list) = messages |> List.filter (fun message -> int ((message.Head >>> 8) &&& 0xFUL) = source)
                              Expect.sequenceEqual (from arrived[node]) (from meant) $"Node %d{node} should get node %d{source}'s messages in the order sent (seed %d{seed})"

                      Expect.isTrue undelivered "A message to a node that is not there should be dropped and shown"

          for network, toy in [ "a grid", messageGridToy.def; "a ring", messageRingToy.def; "a ring that is often full", messageRingTightToy.def ] ->
              testCase $"on {network} with every node sending as fast as it is let, nothing stops and nothing is lost" <| fun _ ->
                  for seed in 1..3 do
                      for takeOneIn in [ 1; 3; 8 ] do
                          let got, owed, right, violations = messagesFlatOut toy seed takeOneIn
                          Expect.equal got owed $"Every message should arrive (seed %d{seed}, a node taking one cycle in %d{takeOneIn})"
                          Expect.isTrue right "Each node should get exactly the messages for it, each whole"
                          Expect.equal violations 0 "The design's own claims should hold" ]

let private wrappingTests =
    let mask = (1UL <<< wrappingWidth) - 1UL
    let top = 1UL <<< (wrappingWidth - 1)
    let edges = [ 0UL; 1UL; 2UL; top - 1UL; top; top + 1UL; mask - 1UL; mask ]
    let random = System.Random 20261206
    let drawn = [ for _ in 1..400 -> uint64 (random.NextInt64(0L, int64 mask + 1L)), uint64 (random.NextInt64(0L, int64 mask + 1L)) ]
    let pairs = [ for a in edges do for b in edges -> a, b ] @ drawn

    let through (reading: string) (stallEvery: int) =
        let format = if reading = "signed" then signedInt wrappingWidth else unsignedInt wrappingWidth
        let sim = Sim multiplyWrapping.def

        pairs
        |> Seq.map (fun (a, b) -> [ a; b ])
        |> streamThroughWith
            sim
            (streamPins $"{reading}_in" (pins2 ("a", format) ("b", format)))
            (streamPins $"{reading}_out" (pins1 ("product", format)))
            stallEvery
            100
        |> Seq.map List.head
        |> List.ofSeq

    testList
        "Wrapping multiply"
        [ testCase "the product's low bits, the same read signed or unsigned" <| fun _ ->
              let expected = [ for a, b in pairs -> (a * b) &&& mask ]

              for stallEvery in [ 0; 3 ] do
                  let unsigned = through "unsigned" stallEvery
                  let signed = through "signed" stallEvery
                  Expect.sequenceEqual unsigned expected $"Unsigned operands should leave the low %d{wrappingWidth} bits of the product (stall every %d{stallEvery})"
                  Expect.sequenceEqual signed unsigned $"Signed operands should leave the bits unsigned ones do (stall every %d{stallEvery})" ]

/// What a pattern's text says of a value, read a character at a time, with
/// nothing of `bitPattern` in it.
let private describes (text: string) (value: int) =
    let places = text.Replace("_", "")

    places
    |> Seq.indexed
    |> Seq.forall (fun (index, place) ->
        let bit = (value >>> (places.Length - 1 - index)) &&& 1
        place = '?' || (place = '1') = (bit = 1))

let private patternTests =
    testList
        "Bit patterns"
        [ testCase "every pattern of four places takes exactly the values its text describes" <| fun _ ->
              let texts =
                  [ for a in "01?" do
                        for b in "01?" do
                            for c in "01?" do
                                for d in "01?" -> System.String [| a; b; c; d |] ]

              let every =
                  defModule
                      "EveryPattern"
                      (fun p -> (p.inPort "word" 4, [ for index in 0 .. texts.Length - 1 -> p.outPort $"taken{index}" 1 ]))
                      (fun (word, taken) ->
                          for text, port in List.zip texts taken do
                              matches (bitPattern text) word ==> port)

              let sim = Sim every.def

              for value in 0..15 do
                  sim.Poke("word", uint64 value)
                  sim.Tick()

                  for index, text in List.indexed texts do
                      Expect.equal
                          (sim.Peek $"taken{index}")
                          (if describes text value then 1UL else 0UL)
                          $"Pattern {text} against %d{value}"

          testCase "overlapping patterns in a ladder: the first that takes the word wins" <| fun _ ->
              let sim = Sim patternDecode.def

              for word in 0..255 do
                  sim.Poke("word", uint64 word)
                  sim.Tick()

                  let kind =
                      patternDecodeKinds
                      |> List.tryFind (fun (text, _) -> describes text word)
                      |> Option.map snd
                      |> Option.defaultValue 0UL

                  Expect.equal (sim.Peek "kind") kind $"The kind of word %d{word}"

                  Expect.equal
                      (sim.Peek "alone")
                      (if describes patternDecodeAlone word then 1UL else 0UL)
                      $"The pattern alone against word %d{word}"

          testCase "a pattern of the wrong width, or with a place that is not a bit, is refused" <| fun _ ->
              Expect.throws (fun () -> bitPattern "10x1" |> ignore) "A place that is not 0, 1 or ? should be refused"
              Expect.throws (fun () -> bitPattern "__" |> ignore) "A pattern with no places should be refused"

              Expect.throws
                  (fun () ->
                      defModule "Narrow" (fun p -> (p.inPort "word" 4, p.outPort "taken" 1)) (fun (word, taken) ->
                          matches (bitPattern "1?0") word ==> taken)
                      |> ignore)
                  "A three-place pattern against four bits should be refused" ]

let tests =
    testList
        "Utility primitives"
        [ lfsrTests
          selectionTests
          patternTests
          edgeAndFlowTests
          counterTests
          bitShapeTests
          dividerTests
          valueTests
          wrappingTests
          messageTests ]
