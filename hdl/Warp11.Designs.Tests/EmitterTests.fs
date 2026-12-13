module Warp11.Designs.Tests.EmitterTests

open System.Text.RegularExpressions
open Expecto
open Warp11
open Warp11.Designs

let private laneMasked (design: ModuleDef) =
    design.stmts
    |> List.exists (function
        | MemWrite (_, _, _, _, Some _) -> true
        | _ -> false)

let private exportableDesigns () =
    Registry.designs
    |> List.map (fun entry -> entry.build ())
    |> List.filter (fun design ->
        not (laneMasked design)
        // Multi-domain designs export (the differential's third leg proves
        // it) but do not import back: the reader is single-clock until
        // something needs otherwise, so they sit outside the round-trip by
        // name, like the lane-masked vector mems.
        && List.isEmpty design.foreignDomains
        && allModules design
           |> List.forall (fun child ->
               child.decls
               |> List.forall (function
                   | Memory (_, _, _, Some _, _) -> false
                   | _ -> true)))

let private withoutRamStyle verilog =
    Regex.Replace(verilog, """\(\* ram_style = "[a-z]*" \*\) """, "")

let private firrtlHeader =
    """FIRRTL version 4.0.0
circuit T :
  public module T :
    input clock : Clock
    input reset : UInt<1>
    input a : UInt<8>
    input b : UInt<8>
    output o : UInt<8>
"""

let private expectUnsupported body expected =
    Expect.throwsC
        (fun () -> FirrtlImport.importFirrtl (firrtlHeader + body) |> ignore)
        (fun ex ->
            Expect.isTrue
                (ex :? FirrtlImport.Unsupported)
                $"The FIRRTL reader should reject {expected} as unsupported"
            Expect.stringContains ex.Message expected $"The rejection should identify {expected}")

let private bare name =
    { name = name
      decls = []
      stmts = []
      instances = []
      domain = defaultDomain
      foreignDomains = []
      declDomains = []
      crossings = []
      portDomains = []
      streamReadies = []
      probes = []
      stateMachines = [] }

let private collisionParent instanceName =
    let grandchild =
        { bare "CollideGrandChild" with
            decls = [ Input ("i", UInt 8); Output ("o", UInt 8); Wire ("sig", UInt 8) ]
            stmts =
                [ Assign ("sig", Add (Ref ("i", UInt 8), Lit (1UL, UInt 8)))
                  Assign ("o", Ref ("sig", UInt 8)) ] }

    { bare "CollideParent" with
        decls =
            [ Input ("i", UInt 8)
              Output ("o", UInt 8)
              Wire ("gc_sig", UInt 8)
              Wire ($"{instanceName}_i", UInt 8)
              Wire ($"{instanceName}_o", UInt 8) ]
        stmts =
            [ Assign ("gc_sig", Add (Ref ("i", UInt 8), Lit (100UL, UInt 8)))
              Assign ($"{instanceName}_i", Ref ("i", UInt 8))
              Assign ("o", Add (Ref ($"{instanceName}_o", UInt 8), Ref ("gc_sig", UInt 8))) ]
        instances =
            [ { instName = instanceName
                child = grandchild
                domain = defaultDomain.domainName } ] }

let private structuralLines (verilog: string) =
    verilog.Split '\n'
    |> Array.filter (fun line -> not (line.StartsWith "module " || line.Contains "assign escape"))
    |> Array.toList

let private fixedLayerTest =
    testCase "Fixed arithmetic layer emits the raw design structure" <| fun _ ->
        Expect.equal
            (emitDesign escapeStepFixed.def |> structuralLines)
            (emitDesign escapeStep.def |> structuralLines)
            "The Fixed layer should compile away except for its signed escape comparison"

let private multiplierMemoizationTest =
    testCase "mulOf memoizes multipliers by width" <| fun _ ->
        Expect.isTrue (System.Object.ReferenceEquals(mulOf 8, mulOf 8)) "Repeated requests should return the same multiplier module"

let private flattenCollisionTest =
    testCase "flatten rejects colliding hierarchical names" <| fun _ ->
        Expect.throwsC
            (fun () -> flatten (collisionParent "gc") |> ignore)
            (fun ex ->
                Expect.stringContains ex.Message "gc_sig" "The collision should identify the flattened name"
                Expect.stringContains ex.Message "collides" "The collision should be explicit")

        let sim = Sim (collisionParent "child")
        sim.Poke("i", 5UL)
        sim.Tick()
        Expect.equal (sim.Peek "o") 111UL "Renaming the instance should preserve both independent signals"

let private supportedFirrtlTest =
    testCase "FIRRTL reader accepts its supported formerly-high constructs" <| fun _ ->
        let unresetRegister =
            """FIRRTL version 4.0.0
circuit T :
  public module T :
    input clock : Clock
    input reset : UInt<1>
    input a : UInt<8>
    output o : UInt<8>
    reg r : UInt<8>, clock
    connect r, a
    connect o, r
"""

        let registerDesign = FirrtlImport.importFirrtl unresetRegister
        Expect.contains registerDesign.decls (Reg ("r", UInt 8, None)) "An unreset register should retain no reset value"

        let dynamicShift =
            """FIRRTL version 4.0.0
circuit T :
  public module T :
    input a : UInt<8>
    input n : UInt<3>
    output o : UInt<15>
    connect o, dshl(a, n)
"""

        let reduction =
            """FIRRTL version 4.0.0
circuit T :
  public module T :
    input a : UInt<8>
    output o : UInt<1>
    connect o, orr(a)
"""

        let variableDivision =
            """FIRRTL version 4.0.0
circuit T :
  public module T :
    input a : UInt<8>
    input b : UInt<8>
    output o : UInt<8>
    connect o, div(a, b)
"""

        [ dynamicShift; reduction; variableDivision ]
        |> List.iter (fun text -> FirrtlImport.importFirrtl text |> emitDesign |> ignore)

// --- Clock domains (notes/CLOCK_DOMAINS.md increment 2) -------------------

let private audio = clockDomain "audio"

let private twoDomainToy () =
    defModule
        "TwoDomainToy"
        (fun p -> p.inPort "step" 8, p.outPort "count" 8, p.outPort "acount" 8)
        (fun (step, count, acount) ->
            let c = declareReg "c" (UInt 8) 0UL
            c + lit 1UL 8 ==> c
            c ==> count

            withDomain audio (fun () ->
                let a = declareReg "a" (UInt 8) 0UL
                a + step ==> a
                a ==> acount))

let private withDomainTest =
    testCase "withDomain emits a hand-written two-clock module" <| fun _ ->
        let expected =
            String.concat
                "\n"
                [ "module TwoDomainToy (input clk, input rst, input audio_clk, input audio_rst, input [7:0] step, output [7:0] count, output [7:0] acount);"
                  "    reg [7:0] c;"
                  "    reg [7:0] a;"
                  "    assign count = c;"
                  "    assign acount = a;"
                  "    always @(posedge clk) begin"
                  "        if (rst) begin"
                  "            c <= 8'd0;"
                  "        end else begin"
                  "            c <= (c + 8'd1);"
                  "        end"
                  "    end"
                  "    always @(posedge audio_clk) begin"
                  "        if (audio_rst) begin"
                  "            a <= 8'd0;"
                  "        end else begin"
                  "            a <= (a + step);"
                  "        end"
                  "    end"
                  "endmodule" ]

        Expect.equal (emitDesign (twoDomainToy ()).def) expected "The audio register should live in its own always block"

let private pinnedModuleTest =
    testCase "a module declared in a domain keeps its clock wherever instantiated" <| fun _ ->
        let audioTick =
            defModuleIn audio "AudioTick" (fun p -> p.outPort "tick" 8) (fun tick ->
                let t = declareReg "t" (UInt 8) 0UL
                t + lit 1UL 8 ==> t
                t ==> tick)

        let parent =
            defModule "PinnedParent" (fun p -> p.outPort "o" 8) (fun o ->
                let tick = instanceNamed "atick" audioTick
                tick ==> o)

        let verilog = emitDesign parent.def
        Expect.stringContains verilog "module AudioTick (input audio_clk, input audio_rst," "The pinned module's own pair should be its domain's spelling"

        Expect.stringContains
            verilog
            "AudioTick atick (.audio_clk(audio_clk), .audio_rst(audio_rst)"
            "The parent should wire the pinned instance from its conjured audio pair"

let private ambientInstanceTest =
    testCase "the ambient domain clocks an instance created inside withDomain" <| fun _ ->
        let plainTick =
            defModule "PlainTick" (fun p -> p.outPort "tick" 8) (fun tick ->
                let t = declareReg "t" (UInt 8) 0UL
                t + lit 1UL 8 ==> t
                t ==> tick)

        let parent =
            defModule "AmbientParent" (fun p -> p.outPort "o" 8) (fun o ->
                withDomain audio (fun () ->
                    let tick = instanceNamed "atick" plainTick
                    tick ==> o))

        Expect.stringContains
            (emitDesign parent.def)
            "PlainTick atick (.clk(audio_clk), .rst(audio_rst)"
            "A default-domain child created inside the block should be clocked by it — same as inline logic"

let private domainRefusalsTest =
    testCase "the periodless Sim refuses by name; the FIRRTL export carries the second clock" <| fun _ ->
        Expect.throwsC
            (fun () -> Sim((twoDomainToy ()).def) |> ignore)
            (fun ex -> Expect.stringContains ex.Message "give the Sim its period" "A multi-domain Sim needs every foreign domain's period")

        let fir = Firrtl.emitFirrtl (twoDomainToy ()).def
        Expect.stringContains fir "input audio_clk : Clock" "The FIRRTL export should carry the second clock as a Clock port"

        Expect.stringContains
            fir
            "regreset a : UInt<8>, audio_clk, audio_rst"
            "An audio register should be clocked and reset by the audio pair"

        Expect.throwsC
            (fun () -> clockDomain "default" |> ignore)
            (fun ex -> Expect.stringContains ex.Message "already in" "The default domain is not declarable")

let private crossingRefusedTest =
    testCase "an unsynchronised crossing is an elaboration error naming the register and the signal" <| fun _ ->
        Expect.throwsC
            (fun () ->
                defModule "BadCross" (fun p -> p.outPort "o" 1) (fun o ->
                    let flag = declareReg "flag" (UInt 1) 0UL
                    Not flag ==> flag

                    withDomain audio (fun () ->
                        let t = declareReg "t" (UInt 1) 0UL
                        t ^^^ flag ==> t
                        t ==> o))
                |> ignore)
            (fun ex ->
                Expect.stringContains ex.Message "register 't'" "The error should name the sampling register"
                Expect.stringContains ex.Message "'flag'" "The error should name the crossing signal"
                Expect.stringContains ex.Message "synchronize" "The error should point at the CDC entry")

let private synchronizeTest =
    testCase "synchronize is the accepted crossing, and emits the two flops in the target domain" <| fun _ ->
        let good =
            defModule "GoodCross" (fun p -> p.outPort "o" 1) (fun o ->
                let flag = declareReg "flag" (UInt 1) 0UL
                Not flag ==> flag

                withDomain audio (fun () ->
                    let t = declareReg "t" (UInt 1) 0UL
                    t ^^^ synchronize audio flag ==> t
                    t ==> o))

        let verilog = emitDesign good.def
        Expect.stringContains verilog "sync_meta_1 <= flag;" "The first flop should sample the foreign signal"
        Expect.stringContains verilog "sync_out_1 <= sync_meta_1;" "The second flop should sample the first"

        let audioBlock = verilog.Substring(verilog.IndexOf "always @(posedge audio_clk)")
        Expect.stringContains audioBlock "sync_meta_1 <= flag;" "Both flops should live in the audio always block"

let private crossingFeedTest =
    testCase "feeding a pinned instance's input from another domain is refused at the wiring" <| fun _ ->
        let audioSink =
            defModuleIn audio "AudioSink" (fun p -> p.inPort "d" 1, p.outPort "q" 1) (fun (d, q) ->
                let r = declareReg "r" (UInt 1) 0UL
                d ==> r
                r ==> q)

        Expect.throwsC
            (fun () ->
                defModule "BadFeed" (fun p -> p.outPort "o" 1) (fun o ->
                    let flag = declareReg "flag" (UInt 1) 0UL
                    Not flag ==> flag
                    let d, q = instanceNamed "sink" audioSink
                    flag ==> d
                    q ==> o)
                |> ignore)
            (fun ex ->
                Expect.stringContains ex.Message "instance 'sink' input 'd'" "The error should name the instance and port"
                Expect.stringContains ex.Message "'flag'" "The error should name the wrongly-clocked driver")

let private synchronizeWidthTest =
    testCase "synchronize refuses a multi-bit signal" <| fun _ ->
        Expect.throwsC
            (fun () ->
                defModule "WideCross" (fun p -> p.outPort "o" 8) (fun o ->
                    let c = declareReg "c" (UInt 8) 0UL
                    c + lit 1UL 8 ==> c

                    withDomain audio (fun () ->
                        let t = declareReg "t" (UInt 8) 0UL
                        synchronize audio c ==> t
                        t ==> o))
                |> ignore)
            (fun ex -> Expect.stringContains ex.Message "Gray counter" "The refusal should point at the multi-bit entries")

let private schedulerTest =
    testCase "the Sim runs each domain's edges at its period behind the same Tick" <| fun _ ->
        let toy =
            defModule "SchedToy" (fun p -> p.outPort "count" 8, p.outPort "acount" 8) (fun (count, acount) ->
                let c = declareReg "c" (UInt 8) 0UL
                c + lit 1UL 8 ==> c
                c ==> count

                withDomain audio (fun () ->
                    let a = declareReg "a" (UInt 8) 0UL
                    a + lit 1UL 8 ==> a
                    a ==> acount))

        // Default period 10, audio 4: after two Ticks t=20 — default edges at
        // 10 and 20, audio edges at 4, 8, 12, 16, 20.
        let sim = Sim(toy.def, domainPeriods = [ "audio", 4 ])
        sim.CaptureWaves [ "c"; "a" ]
        sim.Tick()
        sim.Tick()
        Expect.equal sim.TimeUnits 20L "Two Ticks are two default periods"
        Expect.equal (sim.Peek "count") 2UL "The default counter should see two edges"
        Expect.equal (sim.Peek "acount") 5UL "The audio counter should see five edges"

        sim.AdvanceTo 26L
        Expect.equal (sim.Peek "acount") 6UL "AdvanceTo should run the audio edge at 24"

        let vcd = Vcd.renderTimed "SchedToy" sim.Waves
        Expect.stringContains vcd "audio_clk" "The VCD should carry the audio clock"
        Expect.stringContains vcd "#4\n" "The audio clock should rise at its own period"
        Expect.stringContains vcd "#15\n" "The default clock should fall at half its period"

let private regNoResetDelayTest =
    testCase "a no-reset register still costs a cycle in the Sim" <| fun _ ->
        // `isReg` classified by reset value until 2026-09-25, compiling a
        // regNoReset as a combinational assign: zero-cycle propagation in the
        // Sim where the emitted Verilog has a real flop.
        let probe =
            defModule "NoResetProbe" (fun p -> p.inPort "i" 8, p.outPort "o" 8) (fun (i, o) ->
                let r = declareRegNoReset "r" (UInt 8)
                i ==> r
                r ==> o)

        let sim = Sim probe.def
        sim.Poke("i", 7UL)
        Expect.equal (sim.Peek "o") 0UL "The value should not appear before the edge"
        sim.Tick()
        Expect.equal (sim.Peek "o") 7UL "The value should appear after the edge"

let private flatBackstopTest =
    testCase "the Sim's flat crossing check catches what a pass-through child hides" <| fun _ ->
        let pass =
            defModule "PassThrough" (fun p -> p.inPort "i" 1, p.outPort "o" 1) (fun (i, o) ->
                withDomain audio (fun () ->
                    let unused = declareReg "unused" (UInt 1) 0UL
                    unused ==> unused)

                i ==> o)

        // Per-module, the pass-through output records no domain, so the parent
        // elaborates clean; the flattened design has full visibility.
        let hidden =
            defModule "HiddenCross" (fun p -> p.outPort "o" 1) (fun o ->
                let flag = declareReg "flag" (UInt 1) 0UL
                Not flag ==> flag
                let pi, po = instanceNamed "pt" pass
                flag ==> pi

                withDomain audio (fun () ->
                    let t = declareReg "t" (UInt 1) 0UL
                    po ==> t
                    t ==> o))

        Expect.throwsC
            (fun () -> Sim(hidden.def, domainPeriods = [ "audio", 4 ]) |> ignore)
            (fun ex ->
                Expect.stringContains ex.Message "'pt_o'" "The backstop should name the flattened crossing signal")

let private audioDomainTopTest =
    testCase "a design that never names a clock gets the audio domain from the board alone" <| fun _ ->
        let gain =
            BoardTop.design "AudioDomainProbe" (fun n ->
                let input = n.streamIn ("in", pins2 ("left", signedInt 24) ("right", signedInt 24))
                let out = n.streamOut ("out", pins2 ("left", signedInt 24) ("right", signedInt 24))
                input, out)
                (fun (input, out) -> input.stream |> out)

        let osc = { pin = "F12"; standard = Some "LVCMOS33"; activeLow = false }
        let plain = kv260At 100_000_000
        let board = plain |> withAudioClock 12_288_000 osc

        Expect.equal (BoardTop.boardRate plain BoardTop.nominalRate) 48828.125 "The fabric-derived rate stays what it was"
        Expect.equal (BoardTop.boardRate board BoardTop.nominalRate) 48_000.0 "The oscillator makes the rate exact"

        let t = BoardTop.boardTop board viaPins gain
        let verilog = emitDesignFor t.target t.top

        Expect.stringContains verilog "input audio_clk, input audio_rst" "The top should conjure the audio pair"
        Expect.stringContains verilog "always @(posedge audio_clk)" "The link should run in the audio domain"
        Expect.stringContains verilog "i2s_in_cross" "The input stream should cross through an asyncFifo"
        Expect.stringContains verilog "i2s_out_cross" "The output stream should cross through an asyncFifo"

        // The oscillator is the converters' master clock — 256×Fs by wire —
        // so the top's boundary carries no fabric MCLK and the freed pin
        // takes the oscillator in. The I2sMaster child keeps its own mclk
        // port; it is simply unread.
        let topHeader =
            let fromTop = verilog.Substring(verilog.IndexOf $"module {t.top.name} ")
            fromTop.Substring(0, fromTop.IndexOf ");")

        Expect.isFalse (topHeader.Contains "mclk") "An audio-clocked top's boundary should carry no fabric MCLK"

        Expect.isFalse
            (board.connectors |> List.exists (fun c -> c.pins |> List.exists (fun (p, _) -> p = "mclk")))
            "withAudioClock should retire the fabric MCLK pins from the connector"

        // The crossing check passed at elaboration — the FIFOs are the only
        // crossings — and the Sim runs the two clocks at their real ratio.
        let sim = Sim(t.top, domainPeriods = [ "audio", 82 ])
        for _ in 1 .. 20 do sim.Tick()
        Expect.equal sim.TimeUnits 200L "The multi-domain top should tick"

        // Same board, same design, no oscillator: byte-wise the old top.
        let plainTop = BoardTop.boardTop plain viaPins gain
        let plainVerilog = emitDesignFor plainTop.target plainTop.top
        Expect.isFalse (plainVerilog.Contains "audio_clk") "Without the oscillator nothing changes"

        // The board file carries the oscillator through JSON.
        match Mapping.parseBoard (Mapping.writeBoard board) with
        | Ok round -> Expect.equal round board "The board should round-trip through its JSON"
        | Error e -> failtest $"board JSON round-trip failed: {e}"

        // The open flow: the ECP5 wrapper drives the audio pair itself — the
        // oscillator straight in, and the two-flop reset synchroniser the top
        // owns — and the LPF times both clocks.
        let icepi =
            let plainIcepi = icepiAt 25_000_000

            { plainIcepi with
                connectors =
                    plainIcepi.connectors
                    @ [ { role = I2sSharedBus
                          pins = [ "bclk", { osc with pin = "A2" }; "ws", { osc with pin = "A3" }; "sd_in", { osc with pin = "A4" }; "sd_out", { osc with pin = "A5" } ] } ] }
            |> withAudioClock 12_288_000 { osc with pin = "A6" }

        let dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"warp11-icepi-audio-{System.Guid.NewGuid():N}")

        try
            Build.write dir (BoardTop.boardTop icepi viaPins gain) |> ignore
            let wrapper = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "audio_domain_probe_uart_top.v"))
            Expect.stringContains wrapper "input  wire audio_clk_in," "The wrapper should take the oscillator pin"
            Expect.stringContains wrapper "audio_rst_meta <= rst;" "The wrapper should own the audio reset synchroniser"
            Expect.stringContains wrapper ".audio_rst(audio_rst_sync)" "The design's audio reset should come from the synchroniser"

            let lpf = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "audio_domain_probe_uart_top.lpf"))
            Expect.stringContains lpf "FREQUENCY PORT \"audio_clk_in\" 12.288 MHZ;" "The LPF should time the audio clock"
        finally
            System.IO.Directory.Delete(dir, true)

        // The iCE40 wrapper stays honest about not carrying it.
        let iceBreaker = iceBreakerAt 24_000_000 |> withAudioClock 12_288_000 { osc with pin = "P1" }

        Expect.throwsC
            (fun () -> Build.write "/tmp/warp11-never-written" (BoardTop.boardTop iceBreaker viaPins gain) |> ignore)
            (fun ex -> Expect.stringContains ex.Message "iCE40 wrapper is not built" "The iCE40 flow should refuse the audio clock by name")

let private domainClockTopTest =
    testCase "a domain of a design is clocked from the processing system's next fabric clock" <| fun _ ->
        let lanes = clockDomain "lanes"

        let probe =
            BoardTop.design "TwoClockProbe"
                (fun n -> n.valueIn ("flag", unsignedInt 1), n.valueOut ("seen", unsignedInt 1))
                (fun (flag, seen) ->
                    let held = regBit "held"
                    flag ==> held
                    let toggled = ResizeArray<Expr>()

                    withDomain lanes (fun () ->
                        let toggle = regBit "lanes_toggle"
                        toggle ^^^ synchronize lanes held ==> toggle
                        toggled.Add toggle)

                    seen (synchronize defaultDomain toggled[0]))

        let plain = kv260At 100_000_000
        let board = plain |> withDomainClock "lanes" 249_997_498
        let dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"warp11-kv260-lanes-{System.Guid.NewGuid():N}")

        try
            Build.write dir (BoardTop.boardTop board viaHostMemory probe) |> ignore
            let read (file: string) = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, file))
            let design = read "two_clock_probe_axi_bd.tcl"
            Expect.stringContains design "CONFIG.PSU__FPGA_PL1_ENABLE {1}" "The second fabric clock should be switched on"
            Expect.stringContains design "CONFIG.PSU__CRL_APB__PL1_REF_CTRL__FREQMHZ {249.997498}" "At the rate the board states"
            Expect.stringContains design "[get_bd_pins TwoClockProbeAxi_0/lanes_clk]" "It should clock the domain's pin on the top"
            Expect.stringContains design "[get_bd_pins rst_lanes/peripheral_reset] [get_bd_pins TwoClockProbeAxi_0/lanes_rst]" "The domain's reset should come from a reset block on its own clock"
            Expect.stringContains design "[get_bd_pins rst_lanes/slowest_sync_clk]" "That reset block should run on the domain's clock"
            Expect.equal (read "two_clock_probe_axi_clocks.xdc") "set_clock_groups -asynchronous -group [get_clocks clk_pl_1]\n" "The two clocks should be declared unrelated"
            Expect.stringContains (read "build.tcl") "set_property used_in_synthesis false" "That constraint should be read for implementation only"
            let overlay = read "two_clock_probe_axi.dts"
            Expect.stringContains overlay "assigned-clocks = <&zynqmp_clk 71>, <&zynqmp_clk 72>;" "The overlay should pin both clocks"
            Expect.stringContains overlay "assigned-clock-rates = <100000000>, <249997498>;" "Each at its rate"
            Expect.stringContains (read "two_clock_probe_axi_layout.rs") "pub const LANES_HZ: u64 = 249997498;" "The seam should carry the domain's rate"
        finally
            System.IO.Directory.Delete(dir, true)

        // A board that offers the clock to a design that never names the
        // domain builds what it built without it.
        let single = BoardTop.design "OneClockProbe" (fun n -> n.valueIn ("flag", unsignedInt 1), n.valueOut ("seen", unsignedInt 1)) (fun (flag, seen) -> seen flag)
        let written (board: Board) =
            let dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"warp11-kv260-one-{System.Guid.NewGuid():N}")

            try
                Build.write dir (BoardTop.boardTop board viaHostMemory single) |> ignore
                [ for file in [ "one_clock_probe_axi_bd.tcl"; "one_clock_probe_axi.dts"; "one_clock_probe_axi_layout.rs" ] ->
                      System.IO.File.ReadAllText(System.IO.Path.Combine(dir, file)) ]
            finally
                System.IO.Directory.Delete(dir, true)

        Expect.equal (written board) (written plain) "A clock nobody's domain uses should change nothing"

        // No clock for the domain: refused by name, not built with the pins floating.
        Expect.throwsC
            (fun () -> Build.write "/tmp/warp11-never-written" (BoardTop.boardTop plain viaHostMemory probe) |> ignore)
            (fun ex -> Expect.stringContains ex.Message "uses clock domain 'lanes', which this board has no clock for" "The Vivado flow should refuse an undriven domain by name")

        Expect.throwsC
            (fun () -> checkBoard (icepiAt 25_000_000 |> withDomainClock "lanes" 100_000_000))
            (fun ex -> Expect.stringContains ex.Message "comes from a processing system" "A board clocked from a pin has no such clock to give")

        match Mapping.parseBoard (Mapping.writeBoard board) with
        | Ok round -> Expect.equal round board "The board should round-trip through its JSON"
        | Error e -> failtest $"board JSON round-trip failed: {e}"

let tests =
    testList
        "FIRRTL and emitter"
        [ testCase "FIRRTL export is closed over catalog designs" <| fun _ ->
              let designs = exportableDesigns ()
              Expect.isNonEmpty designs "The closure check should cover exportable catalog designs"

              for design in designs do
                  let text = Firrtl.emitFirrtl design
                  let lines = text.Split '\n' |> Array.map (fun line -> line.Trim())
                  let modules = allModules design |> List.distinctBy (fun child -> child.name)

                  let moduleLines =
                      lines
                      |> Array.filter (fun line -> line.StartsWith "module " || line.StartsWith "public module ")

                  Expect.equal moduleLines.Length modules.Length $"{design.name} should emit every module exactly once"
                  Expect.stringContains text $"circuit {design.name} :" $"{design.name} should name its top-level circuit"

                  for child in modules do
                      for declaration in child.decls do
                          match declaration with
                          | Input (name, signalType) ->
                              Expect.stringContains text $"input {name} : {Firrtl.typeText signalType}" $"{child.name}.{name} should retain its input type"
                          | Output (name, signalType) ->
                              Expect.stringContains text $"output {name} : {Firrtl.typeText signalType}" $"{child.name}.{name} should retain its output type"
                          | _ -> ()

                  let declared =
                      set
                          [ for child in modules do
                                for declaration in child.decls do
                                    match declOf declaration with
                                    | Some (name, _) -> yield name
                                    | None -> ()

                                for declaration in child.decls do
                                    match declaration with
                                    | Memory (name, _, _, _, _) -> yield name
                                    | _ -> () ]

                  for line in lines |> Array.filter (fun line -> line.StartsWith "connect ") do
                      let target = line.Substring("connect ".Length).Split(',').[0].Trim()
                      Expect.isTrue (target.Contains "." || declared.Contains target) $"{design.name} connect target {target} should be declared"
              ()

          testCase "FIRRTL export refuses initialized memories" <| fun _ ->
              let preloaded =
                  (defModule "FirrtlRomRefusal" (fun ports -> ports.inPort "addr" 2, ports.outPort "out" 8) (fun (address, output) ->
                      let lookup = distributedRom "lookup" 8 [| 1UL; 2UL; 3UL; 4UL |]
                      memRead lookup address ==> output)).def

              Expect.throwsC
                  (fun () -> Firrtl.emitFirrtl preloaded |> ignore)
                  (fun ex ->
                      Expect.isTrue (ex :? Firrtl.Unrepresentable) "Initialized memory should be unrepresentable in FIRRTL"
                      Expect.stringContains ex.Message "initial contents" "The refusal should identify the lost contents")

          testCase "FIRRTL catalog exports round-trip to identical Verilog" <| fun _ ->
              let designs = exportableDesigns ()
              Expect.isNonEmpty designs "The round-trip should cover exportable catalog designs"

              for design in designs do
                  let original = emitDesign design |> withoutRamStyle
                  let imported = Firrtl.emitFirrtl design |> FirrtlImport.importFirrtl |> emitDesign |> withoutRamStyle
                  Expect.equal imported original $"{design.name} should survive a FIRRTL round-trip"
              ()

          testCase "FIRRTL reader explicitly refuses unsupported constructs" <| fun _ ->
              [ "    when a :\n      connect o, a\n", "when"
                "    connect o, asClock(a)\n", "asClock"
                "    printf(clock, UInt<1>(1), \"hi\")\n    connect o, a\n", "printf"
                "    stop(clock, UInt<1>(1), 0)\n    connect o, a\n", "stop"
                "    attach(a, b)\n    connect o, a\n", "attach"
                "    wire w : { x : UInt<8> }\n    connect o, a\n", "bundle"
                "    frobnicate o, a\n", "unrecognised statement" ]
              |> List.iter (fun (body, expected) -> expectUnsupported body expected)
              ()

          supportedFirrtlTest
          flattenCollisionTest
          fixedLayerTest
          multiplierMemoizationTest
          withDomainTest
          pinnedModuleTest
          ambientInstanceTest
          domainRefusalsTest
          crossingRefusedTest
          synchronizeTest
          crossingFeedTest
          synchronizeWidthTest
          schedulerTest
          regNoResetDelayTest
          flatBackstopTest
          audioDomainTopTest
          domainClockTopTest ]
