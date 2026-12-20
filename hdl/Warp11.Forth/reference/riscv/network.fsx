// What joins several RISC-V cores for messages: a port a core, on the
// library's ring. A port is three registers on the core's bus and a queue:
//
//   word 0   written: a cell of the message being sent; read: this node's number
//   word 1   written: the message's last cell; read: bit 0 a cell is waiting,
//            bit 1 it is its message's last, bit 2 there is room to write one
//   word 2   read: the cell waiting, which is then gone
//
// A message is as the Forth cores have it: its first cell is where it goes,
// the node's number in the top eight bits. What is written waits in the
// port's queue until its last cell is, and goes onto the ring whole. The
// cores' buses come in side by side, core 0 in the low bits. Build Warp11
// first.
//   dotnet fsi network.fsx <cores> <RiscvNetwork.v>
#r "../../bin/Debug/net10.0/Warp11.dll"
open Warp11

let cellWidth = 32
let nodeBits = 8
let selectBits = 2
let sendQueue = 16
let ringBuild = { waiting = 64; taking = 16; longest = 3 }

type PortIo =
    { select: Expr
      write: Expr
      read: Expr
      written: Expr
      answer: Expr
      network: MessagePorts }

let port =
    defModule
        "RiscvMessagePort"
        (fun p ->
            { select = p.inPort "select" selectBits
              write = p.inPort "write" 1
              read = p.inPort "read" 1
              written = p.inPort "written" cellWidth
              answer = p.outPort "answer" cellWidth
              network = messagePorts p "network" cellWidth nodeBits })
        (fun (io: PortIo) ->
            let word (index: uint64) = eq io.select (lit index selectBits)
            let last = slice 0 0 io.select

            let room = wireBit "send_room"
            registerStreamReady room

            let entering =
                { payload = [ io.written; last ]
                  valid = io.write &&& bnot (slice 1 1 io.select)
                  ready = room
                  layout = messageLayout cellWidth }

            let queued = streamFifo "send_queue" sendQueue entering

            // Whole messages in the queue: one more as a last cell is
            // written, one fewer as a last cell leaves.
            let wholeBits = bitsToHold sendQueue
            let whole = reg "send_whole" wholeBits
            let some = wireBit "send_some"
            bnot (eq whole (lit 0UL wholeBits)) ==> some
            let leavingReady = wireBit "leaving_ready"
            registerStreamReady leavingReady
            (leavingReady &&& some) ==> queued.ready
            { queued with valid = queued.valid &&& some; ready = leavingReady } |> streamSink io.network.leaving

            let completed = wireBit "send_completed"
            (entering.valid &&& room &&& last) ==> completed
            let left = wireBit "send_left"
            (queued.valid &&& some &&& leavingReady &&& queued.payload[1]) ==> left

            ifElse
                [ completed &&& bnot left, (fun () -> (whole + 1UL) ==> whole)
                  left &&& bnot completed, (fun () -> (whole - 1UL) ==> whole) ]

            let arriving = streamSource io.network.arriving
            (io.read &&& word 2UL) ==> arriving.ready
            let status = cat room (cat arriving.payload[1] arriving.valid)

            mux (word 0UL) (pad cellWidth io.network.node) (mux (word 1UL) (pad cellWidth status) arriving.payload[0])
            ==> io.answer)

type NetworkIo =
    { selects: Expr
      writes: Expr
      reads: Expr
      writtens: Expr
      answers: Expr
      undelivered: Expr }

let network (cores: int) =
    defModule
        "RiscvNetwork"
        (fun p ->
            { selects = p.inPort "select" (selectBits * cores)
              writes = p.inPort "write" cores
              reads = p.inPort "read" cores
              writtens = p.inPort "written" (cellWidth * cores)
              answers = p.outPort "answer" (cellWidth * cores)
              undelivered = p.outPort "undelivered" 1 })
        (fun (io: NetworkIo) ->
            let ports = [ for core in 0 .. cores - 1 -> port |> instanceNamed $"port_%d{core}" ]

            for core, one in List.indexed ports do
                slice (selectBits * core + selectBits - 1) (selectBits * core) io.selects ==> one.select
                slice core core io.writes ==> one.write
                slice core core io.reads ==> one.read
                slice (cellWidth * core + cellWidth - 1) (cellWidth * core) io.writtens ==> one.written

            ports |> List.map (fun one -> one.answer) |> List.reduce (fun low high -> cat high low) ==> io.answers
            let ring = messageRing "ring" ringBuild [ for one in ports -> one.network ]
            ring.undelivered ==> io.undelivered)

// Run as the script it emits the network; loaded by another it only
// defines it.
if System.IO.Path.GetFileName fsi.CommandLineArgs[0] = "network.fsx" then
    let cores = int fsi.CommandLineArgs[1]
    System.IO.File.WriteAllText(fsi.CommandLineArgs[2], emitDesign (network cores).def + "\n")
