/// The placing unit: a node that is sent the message that starts a thread
/// and passes it on to whichever of its cores holds the fewest threads.
/// It learns that from the cores' reports, so a thread started on a core
/// directly is counted too.
module Warp11.Forth.Placer

open Warp11

/// A placing unit's boundary.
type PlacerPorts =
    { messages: MessagePorts
      /// Each core's address: its thread creator, as the core offers it.
      cores: Input list
      /// Where to send the message that starts a thread: what a parent
      /// wires to a kind's destination.
      address: Expr
      /// Where its cores send their reports.
      reports: Expr
      /// The threads alive on each core, as the reports say.
      alive: Expr list }

/// A placing unit over `cores` cores of `slots` threads each.
let placer (cellWidth: int) (nodeBits: int) (cores: int) (slots: int) : TypedModule<PlacerPorts> =
    let countBits = bitsToHold (2 * slots + 1)
    let indexBits = bitsToHold cores

    defModule
        $"ForthPlacer%d{cores}"
        (fun p ->
            { messages = messagePorts p "messages" cellWidth nodeBits
              cores = [ for core in 0 .. cores - 1 -> p.inPort $"core_%d{core}" cellWidth ]
              address = p.outPort "address" cellWidth
              reports = p.outPort "reports" cellWidth
              alive = [ for core in 0 .. cores - 1 -> p.outPort $"alive_%d{core}" countBits ] })
        (fun io ->
            let under (value: uint64) = lit value (cellWidth - nodeBits)
            messageAddress cellWidth io.messages.node (under 0UL) ==> io.address
            messageAddress cellWidth io.messages.node (under 1UL) ==> io.reports

            let arriving = streamSource io.messages.arriving
            let cell = wire "arriving_cell" cellWidth
            arriving.payload[0] ==> cell
            let last = wireBit "arriving_last"
            arriving.payload[1] ==> last
            let inside = regBit "in_message"
            let reporting = regBit "reporting"
            let at = reg "at" 2
            let code = reg "code" 2
            let head = wireBit "head"
            (arriving.valid &&& bnot inside) ==> head
            let isReport = wireBit "is_report"
            mux inside reporting (slice 0 0 cell) ==> isReport

            let alive = [ for core in 0 .. cores - 1 -> reg $"alive_count_%d{core}" countBits ]
            let pending = [ for core in 0 .. cores - 1 -> reg $"pending_%d{core}" countBits ]

            for count, out in List.zip alive io.alive do
                count ==> out

            let loads =
                [ for core in 0 .. cores - 1 ->
                      let load = wire $"load_%d{core}" countBits
                      (alive[core] + pending[core]) ==> load
                      load ]

            let choice = wire "choice" indexBits

            loads
            |> List.indexed
            |> List.tail
            |> List.fold
                (fun (best: Expr, bestLoad: Expr) (core, load) ->
                    let better = lt load bestLoad
                    mux better (lit (uint64 core) indexBits) best, mux better load bestLoad)
                (lit 0UL indexBits, loads.Head)
            |> fst
            ==> choice

            let outReady = wireBit "leaving_ready"
            registerStreamReady outReady
            let outCell = wire "leaving_cell" cellWidth
            mux head (selectIndexed choice io.cores) cell ==> outCell
            let moves = wireBit "moves"
            mux isReport (lit 1UL 1) outReady ==> arriving.ready
            (arriving.valid &&& mux isReport (lit 1UL 1) outReady) ==> moves

            let leaving: Stream<Expr list> =
                { payload = [ outCell; last ]
                  valid = arriving.valid &&& bnot isReport
                  ready = outReady
                  layout = messageLayout cellWidth }

            leaving |> streamSink io.messages.leaving

            If moves (fun () ->
                bnot last ==> inside

                ifElse
                    [ head,
                      (fun () ->
                          slice 0 0 cell ==> reporting
                          1UL ==> at)
                      otherwise, (fun () -> (at + 1UL) ==> at) ]

                If (inside &&& reporting &&& eq at 1UL) (fun () -> slice 1 0 cell ==> code))

            let aboutNode = wire "about_node" nodeBits
            slice (cellWidth - 1) (cellWidth - nodeBits) cell ==> aboutNode
            let named = wireBit "named"
            (moves &&& inside &&& reporting &&& eq at 2UL) ==> named
            let forwards = wireBit "forwards"
            (moves &&& head &&& bnot isReport) ==> forwards

            for core in 0 .. cores - 1 do
                let node = wire $"core_node_%d{core}" nodeBits
                slice (cellWidth - 1) (cellWidth - nodeBits) io.cores[core] ==> node
                let about = wireBit $"about_%d{core}"
                (named &&& eq node aboutNode) ==> about

                ifElse
                    [ about &&& eq code 1UL,
                      (fun () ->
                          (alive[core] + 1UL) ==> alive[core]
                          If (bnot (eq pending[core] 0UL)) (fun () -> (pending[core] - 1UL) ==> pending[core]))
                      about &&& eq code 2UL, (fun () -> (alive[core] - 1UL) ==> alive[core])
                      forwards &&& eq choice (uint64 core), (fun () -> (pending[core] + 1UL) ==> pending[core]) ])
