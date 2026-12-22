/// A core's memory as block RAM gives it, and the bench the benchmark
/// programs are measured on: the DSL's own of
/// `hdl/Warp11.Forth/reference/riscv/core_memory.v` and `bench_hazard3.v`,
/// so that a CPU of the port runs a program in the Sim, and in Verilator
/// from what the emitter writes, on the memory upstream's was measured on.
/// Not a translation of anything of upstream's: the names are this repo's.
module Warp11.Hazard3.Bench

open Warp11

type MemoryIo =
    { fetch_take: Expr
      fetch_index: Expr
      fetch_word: Expr
      data_take: Expr
      data_write: Expr
      data_index: Expr
      data_lanes: Expr
      data_written: Expr
      data_word: Expr }

let private wordWidth = 32
let private laneCount = 4
let private laneWidth = wordWidth / laneCount

/// Two ports, each taking an address at a clock edge and having the word
/// there after it. Instructions are read on one. Data is read and written
/// on the other, and the bus brings a write's data a cycle after its
/// address, when the port may already be wanted for the next read's
/// address. A write whose data arrives while the port is not reading goes
/// straight into the memory; one whose data arrives under a read is kept and
/// goes in when the port is next not reading, which is before another can
/// need keeping; and a read of the word that is kept, or is arriving, takes
/// its lanes from there.
///
/// `image` is what the memory starts as, a word an element from address
/// zero, and the rest zero. A memory with another image is another module,
/// and wants another `name`.
let coreMemory (name: string) (words: int) (image: uint64[]) =
    let indexBits = bitsToHold words

    defClocked
        name
        (fun p ->
            { fetch_take = p.inPort "fetch_take" 1
              fetch_index = p.inPort "fetch_index" indexBits
              fetch_word = p.outPort "fetch_word" wordWidth
              data_take = p.inPort "data_take" 1
              data_write = p.inPort "data_write" 1
              data_index = p.inPort "data_index" indexBits
              data_lanes = p.inPort "data_lanes" laneCount
              data_written = p.inPort "data_written" wordWidth
              data_word = p.outPort "data_word" wordWidth })
        (fun (io: MemoryIo) ->
            let memory = preloadedBlockMem "memory" indexBits wordWidth image

            // The word at an address that was not taken is no one's to read,
            // so the port reads on every clock.
            (memReadPort memory io.fetch_index).data ==> io.fetch_word

            let arriving = regBit "arriving"
            let arriving_index = regNoReset "arriving_index" indexBits
            let arriving_lanes = regNoReset "arriving_lanes" laneCount
            let kept = regBit "kept"
            let kept_index = regNoReset "kept_index" indexBits
            let kept_lanes = regNoReset "kept_lanes" laneCount
            let kept_data = regNoReset "kept_data" wordWidth
            let over_lanes = regNoReset "over_lanes" laneCount
            let over_data = regNoReset "over_data" wordWidth

            let reading = named "reading" (io.data_take &&& bnot io.data_write)
            let storing = named "storing" ((arriving ||| kept) &&& bnot reading)
            let store_index = mux arriving arriving_index kept_index
            let store_lanes = mux arriving arriving_lanes kept_lanes
            let store_data = mux arriving io.data_written kept_data
            let port_index = named "port_index" (mux reading io.data_index store_index)

            let read_word = named "read_word" (memReadPort memory port_index).data
            memWriteMasked memory port_index store_data storing store_lanes

            io.data_take &&& io.data_write ==> arriving

            If (io.data_take &&& io.data_write) (fun () ->
                io.data_index ==> arriving_index
                io.data_lanes ==> arriving_lanes)

            ifElse
                [ arriving &&& reading,
                  (fun () ->
                      1UL ==> kept
                      arriving_index ==> kept_index
                      arriving_lanes ==> kept_lanes
                      io.data_written ==> kept_data)
                  storing, (fun () -> 0UL ==> kept) ]

            If reading (fun () ->
                selectFirst
                    (lit 0UL laneCount)
                    [ arriving &&& eq arriving_index io.data_index, arriving_lanes
                      kept &&& eq kept_index io.data_index, kept_lanes ]
                ==> over_lanes

                mux arriving io.data_written kept_data ==> over_data)

            catAll
                [ for lane in laneCount - 1 .. -1 .. 0 ->
                      let high, low = laneWidth * lane + laneWidth - 1, laneWidth * lane
                      mux (slice lane lane over_lanes) (slice high low over_data) (slice high low read_word) ]
            ==> io.data_word)

/// The lanes of a word that an access of a byte, of two and of four reaches,
/// from the bus's size and the low bits of its address.
let lanesOf (size: Expr) (within: Expr) =
    selectFirst
        (lit 0b1111UL laneCount)
        [ eq size 0UL, selectIndexed within [ for lane in 0..3 -> lit (0b0001UL <<< lane) laneCount ]
          eq size 1UL, selectIndexed within [ for lane in 0..3 -> lit ((0b0011UL <<< lane) &&& 0b1111UL) laneCount ] ]

/// What a CPU on a bus that never waits, with no interrupts and no debugger,
/// is given on the pins those would use.
let alone (config: Config) (cpu: Cpu2Port.Io) =
    let high = lit 1UL 1
    let low = lit 0UL 1
    cpu.pwrup_req ==> cpu.pwrup_ack
    low ==> cpu.unblock_in
    high ==> cpu.i_hready
    low ==> cpu.i_hresp
    high ==> cpu.d_hready
    low ==> cpu.d_hresp
    high ==> cpu.d_hexokay
    high ==> cpu.fence_rdy
    low ==> cpu.dbg_req_halt
    low ==> cpu.dbg_req_halt_on_reset
    low ==> cpu.dbg_req_resume
    lit 0UL W_DATA ==> cpu.dbg_data0_rdata
    lit 0UL W_DATA ==> cpu.dbg_instr_data
    low ==> cpu.dbg_instr_data_vld
    lit 0UL W_ADDR ==> cpu.dbg_sbus_addr
    low ==> cpu.dbg_sbus_write
    lit 0UL 2 ==> cpu.dbg_sbus_size
    low ==> cpu.dbg_sbus_vld
    lit 0UL W_DATA ==> cpu.dbg_sbus_wdata
    lit 0UL W_DATA ==> cpu.mhartid_val
    lit 0UL 4 ==> cpu.eco_version
    lit 0UL config.NUM_IRQS ==> cpu.irq
    low ==> cpu.soft_irq
    low ==> cpu.timer_irq

type BenchIo = { finished: Expr; answer: Expr }

/// The two-port CPU on a `coreMemory` of so many words. A write at
/// 0x80000000 is the program's answer, and `finished` is high from then
/// on. Nothing else is at the CPU's pins: no interrupts, no debugger, and a
/// bus that never waits.
let bench (config: Config) (words: int) (image: uint64[]) =
    let indexBits = bitsToHold words

    defClocked
        "hazard3_bench"
        (fun p ->
            { finished = p.outPort "finished" 1
              answer = p.outPort "answer" wordWidth })
        (fun (io: BenchIo) ->
            let cpu = (Cpu2Port.hazard3_cpu_2port config).NewNamed "cpu"
            let memory = (coreMemory "core_memory" words image).NewNamed "memory"
            let data_address = named "data_address" cpu.d_haddr
            let fetch_address = named "fetch_address" cpu.i_haddr
            let data_size = named "data_size" cpu.d_hsize
            let data_transfer = named "data_transfer" cpu.d_htrans
            let fetch_transfer = named "fetch_transfer" cpu.i_htrans
            let at_answer = slice (W_ADDR - 1) (W_ADDR - 1) data_address
            let within = slice 1 0 data_address

            let lanes = lanesOf data_size within

            slice 1 1 fetch_transfer ==> memory.fetch_take
            slice (indexBits + 1) 2 fetch_address ==> memory.fetch_index
            memory.fetch_word ==> cpu.i_hrdata
            slice 1 1 data_transfer &&& bnot at_answer ==> memory.data_take
            cpu.d_hwrite ==> memory.data_write
            slice (indexBits + 1) 2 data_address ==> memory.data_index
            lanes ==> memory.data_lanes
            cpu.d_hwdata ==> memory.data_written
            memory.data_word ==> cpu.d_hrdata

            let answering = regBit "answering"
            let finished = regBit "finished_r"
            let answer = regNoReset "answer_r" wordWidth
            slice 1 1 data_transfer &&& cpu.d_hwrite &&& at_answer &&& bnot (slice 2 2 data_address) ==> answering

            If answering (fun () ->
                1UL ==> finished
                cpu.d_hwdata ==> answer)

            finished ==> io.finished
            answer ==> io.answer

            alone config cpu)

/// A program with nothing to it, for where there is no compiler: ten to one
/// added up, and the sum (55) written as the answer.
let sumProgram: uint64[] =
    [| 0x00000513UL // li   a0, 0
       0x00a00593UL // li   a1, 10
       0x00b50533UL // 1: add  a0, a0, a1
       0xfff58593UL // addi a1, a1, -1
       0xfe059ce3UL // bnez a1, 1b
       0x800002b7UL // lui  t0, 0x80000
       0x00a2a023UL // sw   a0, 0(t0)
       0x0000006fUL |] // 2: j 2b

/// A program's image as `run.sh` and `tests.sh` write one: a word a line,
/// in hexadecimal.
let readImage (path: string) : uint64[] =
    System.IO.File.ReadAllLines path
    |> Array.filter (fun line -> line.Trim() <> "")
    |> Array.map (fun line -> System.Convert.ToUInt64(line.Trim(), 16))

/// What a program did on the bench.
type Ran =
    { cycles: int64
      answer: uint64
      seconds: float }

/// The program run in the Sim until it answers: the cycles from reset to
/// the answer, counted as `reference/riscv/main.cpp` counts them.
let run (config: Config) (words: int) (image: uint64[]) (limit: int64) : Ran option =
    let sim = Sim((bench config words image).def)
    sim.Reset()
    let finished = sim.Handle "finished"
    let clock = System.Diagnostics.Stopwatch.StartNew()
    let mutable cycles = 0L

    while sim.PeekAt finished = 0UL && cycles < limit do
        sim.Tick()
        cycles <- cycles + 1L

    if sim.PeekAt finished = 0UL then
        None
    else
        Some
            { cycles = cycles
              answer = sim.Peek "answer"
              seconds = clock.Elapsed.TotalSeconds }
