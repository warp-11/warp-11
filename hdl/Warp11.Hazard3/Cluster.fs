/// Several CPUs with their multipliers, each on a memory of its own, for a
/// network of ports beside them: the DSL's own of
/// `hdl/Warp11.Forth/reference/riscv/hazard3_cores.v`, with the port's CPU
/// where that has upstream's. Not a translation of anything of upstream's:
/// the names are this repo's, and the ports are the ones
/// `reference/riscv/board.fsx` gives the module that stands for the cores.
module Warp11.Hazard3.Cluster

open Warp11
open Warp11.Hazard3.Bench
open Warp11.Hazard3.Restart

let private wordWidth = 32
let private selectBits = 2

type NodeIo =
    { setting: Expr
      from_port: Expr
      select: Expr
      write: Expr
      read: Expr
      written: Expr
      finished: Expr
      result: Expr }

/// One CPU and its memory. The memory is from address zero, `setting` is
/// read at 0x20000000, the CPU's port on the network is at 0x40000000, and
/// a write at 0x80000000 is its answer.
let node (config: Config) (name: string) (words: int) (image: uint64[]) =
    let indexBits = bitsToHold words

    defClocked
        name
        (fun p ->
            { setting = p.inPort "setting" wordWidth
              from_port = p.inPort "from_port" wordWidth
              select = p.outPort "select" selectBits
              write = p.outPort "write" 1
              read = p.outPort "read" 1
              written = p.outPort "written" wordWidth
              finished = p.outPort "finished" 1
              result = p.outPort "result" wordWidth })
        (fun (io: NodeIo) ->
            let cpu = (Cpu2Port.hazard3_cpu_2port config).NewNamed "cpu"
            let memory = (coreMemory (name + "_memory") words image).NewNamed "memory"

            let data_address = named "data_address" cpu.d_haddr
            let fetch_address = named "fetch_address" cpu.i_haddr
            let data_transfer = named "data_transfer" (slice 1 1 cpu.d_htrans)
            let data_write = named "data_write" cpu.d_hwrite
            let data_written = named "data_written" cpu.d_hwdata
            let region_now = slice (W_ADDR - 1) (W_ADDR - 3) data_address
            let at_memory = eq region_now 0UL

            // Where the access now in its data phase was to.
            let region = regNoReset "region" 3
            let word = regNoReset "word" selectBits
            let writing = regBit "writing"
            let reading = regBit "reading"
            let finished = regBit "finished_r"
            let result = regNoReset "result_r" wordWidth

            let at_setting = eq region 1UL
            let at_port = eq region 2UL
            let at_answer = slice 2 2 region

            data_transfer &&& data_write ==> writing
            data_transfer &&& bnot data_write ==> reading

            If data_transfer (fun () ->
                region_now ==> region
                slice 3 2 data_address ==> word)

            If (writing &&& at_answer &&& bnot (slice 0 0 word)) (fun () ->
                1UL ==> finished
                data_written ==> result)

            word ==> io.select
            writing &&& at_port ==> io.write
            reading &&& at_port ==> io.read
            data_written ==> io.written
            finished ==> io.finished
            result ==> io.result

            slice 1 1 cpu.i_htrans ==> memory.fetch_take
            slice (indexBits + 1) 2 fetch_address ==> memory.fetch_index
            memory.fetch_word ==> cpu.i_hrdata
            data_transfer &&& at_memory ==> memory.data_take
            data_write ==> memory.data_write
            slice (indexBits + 1) 2 data_address ==> memory.data_index
            lanesOf cpu.d_hsize (slice 1 0 data_address) ==> memory.data_lanes
            data_written ==> memory.data_written
            selectFirst memory.data_word [ at_port, io.from_port; at_setting, io.setting ] ==> cpu.d_hrdata

            alone config cpu)

type ClusterIo =
    { run: Expr
      setting: Expr
      from_port: Expr
      select: Expr
      write: Expr
      read: Expr
      written: Expr
      answered: Expr
      answer: Expr }

/// A node an image, each held at its reset state while `run` is low
/// (`restartable`), their sides of the ports side by side with node 0 in the
/// low bits. `answered` is high once any node has answered, and `answer`
/// is node 0's.
let cluster (config: Config) (words: int) (images: uint64[] list) =
    let cores = List.length images

    defModule
        "Hazard3Cluster"
        (fun p ->
            { run = p.inPort "run" 1
              setting = p.inPort "setting" wordWidth
              from_port = p.inPort "from_port" (wordWidth * cores)
              select = p.outPort "select" (selectBits * cores)
              write = p.outPort "write" cores
              read = p.outPort "read" cores
              written = p.outPort "written" (wordWidth * cores)
              answered = p.outPort "answered" 1
              answer = p.outPort "answer" wordWidth })
        (fun (io: ClusterIo) ->
            let nodes =
                [ for core, image in List.indexed images ->
                      let one, restart =
                          restartable (node config $"hazard3_node_%02d{core}" words image)
                          |> instanceNamed $"node_%02d{core}"

                      bnot io.run ==> restart
                      io.setting ==> one.setting
                      slice (wordWidth * core + wordWidth - 1) (wordWidth * core) io.from_port ==> one.from_port
                      one ]

            // Side by side, the first in the low bits.
            let together (pick: NodeIo -> Expr) = nodes |> List.map pick |> List.reduce (fun low high -> cat high low)

            together (fun one -> one.select) ==> io.select
            together (fun one -> one.write) ==> io.write
            together (fun one -> one.read) ==> io.read
            together (fun one -> one.written) ==> io.written
            anyBitSet (together (fun one -> one.finished)) ==> io.answered
            nodes.Head.result ==> io.answer)
