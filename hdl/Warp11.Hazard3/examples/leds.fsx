// A Hazard3 with a program in its memory and one register the program
// writes: the smallest design with the CPU in it. The program counts, and
// writes each count to the register at 0x40000000, whose low eight bits are
// the design's `leds`. docs/hazard3/in-a-design.md walks through it.
//
// Build Warp11.Hazard3 first (`dotnet build ..`), then:
//   dotnet fsi leds.fsx            the design in the Sim, the register every forty cycles
//   dotnet fsi leds.fsx leds.v     the design as Verilog
#r "../bin/Debug/net10.0/Warp11.dll"
#r "../bin/Debug/net10.0/Warp11.Hazard3.dll"

open Warp11
open Warp11.Hazard3

type LedsIo = { leds: Expr }

let config = benchRv32i
let words = 1024

let program: uint64[] =
    [| 0x00000513UL // li   a0, 0
       0x400002b7UL // lui  t0, 0x40000
       0x00150513UL // 1: addi a0, a0, 1
       0x00a2a023UL // sw   a0, 0(t0)
       0xff9ff06fUL |] // j 1b

let countingLeds =
    defClocked
        "counting_leds"
        (fun p -> { leds = p.outPort "leds" 8 })
        (fun (io: LedsIo) ->
            let cpu = (Cpu2Port.hazard3_cpu_2port config).NewNamed "cpu"
            let memory = (Bench.coreMemory "leds_memory" words program).NewNamed "memory"
            let indexBits = bitsToHold words

            let fetch_address = named "fetch_address" cpu.i_haddr
            let data_address = named "data_address" cpu.d_haddr
            let data_transfer = named "data_transfer" (slice 1 1 cpu.d_htrans)
            let data_write = named "data_write" cpu.d_hwrite
            let data_written = named "data_written" cpu.d_hwdata
            let at_leds = named "at_leds" (slice 30 30 data_address)

            // Instructions come from the memory's first port.
            slice 1 1 cpu.i_htrans ==> memory.fetch_take
            slice (indexBits + 1) 2 fetch_address ==> memory.fetch_index
            memory.fetch_word ==> cpu.i_hrdata

            // Loads and stores go to its second, all but those at the register.
            data_transfer &&& bnot at_leds ==> memory.data_take
            data_write ==> memory.data_write
            slice (indexBits + 1) 2 data_address ==> memory.data_index
            Bench.lanesOf cpu.d_hsize (slice 1 0 data_address) ==> memory.data_lanes
            data_written ==> memory.data_written
            memory.data_word ==> cpu.d_hrdata

            // The bus brings a write's data the cycle after its address.
            let writing_leds = regBit "writing_leds"
            let leds = reg "leds_r" 8
            data_transfer &&& data_write &&& at_leds ==> writing_leds
            If writing_leds (fun () -> slice 7 0 data_written ==> leds)
            leds ==> io.leds

            Bench.alone config cpu)

match fsi.CommandLineArgs with
| [| _; out |] -> System.IO.File.WriteAllText(out, Verilog.emitDesign countingLeds.def + "\n")
| _ ->
    let sim = Sim(countingLeds.def)
    sim.Reset()

    for _ in 1..5 do
        for _ in 1..40 do
            sim.Tick()

        let leds = sim.Peek "leds"
        printfn $"leds = %d{leds}"
