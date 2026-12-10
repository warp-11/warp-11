/// **Messages between the units of a design.**
///
/// A message is a run of beats on a stream, each beat one cell and a mark on
/// the last. Its first cell is its destination, whose top bits are the
/// number of the node it is for; what the bits under them mean is that
/// node's business. A node is anything with a `MessagePorts`: it is told its
/// own number, takes the messages that are for it, and offers the ones it
/// sends, each whole and back to back.
///
/// What connects the nodes is the parent's choice, and a node cannot tell.
/// `messageGrid` is routers in rows and columns, a message going along its
/// row and then its column. A router keeps no queue: a hop is one registered
/// stage, a message holds its way from its first beat to its last, and a
/// node that is not ready holds the message where it is. So nothing is lost
/// and a message's cells arrive together and in order.
[<AutoOpen>]
module Warp11.Messages

open Warp11

/// One beat of a message: a cell, and whether it is the message's last.
let messageLayout (cellWidth: int) : Layout<Expr list> =
    layoutOfList [ "cell", unsignedInt cellWidth; "last", unsignedInt 1 ]

/// A node's side of the messages: those arriving for it, those it sends, and
/// its own number, which whatever connects the nodes tells it.
type MessagePorts =
    { arriving: StreamInputPorts<Expr list>
      leaving: StreamOutputPorts<Expr list>
      node: Input
      cellWidth: int
      /// Bits at the top of a destination that say the node.
      nodeBits: int }

/// Declare a node's message ports: `{name}_arriving`, `{name}_leaving` and
/// `{name}_node`.
let messagePorts (p: Ports) (name: string) (cellWidth: int) (nodeBits: int) : MessagePorts =
    if nodeBits < 1 || nodeBits >= cellWidth then
        failwith $"messagePorts '{name}': a node number of %d{nodeBits} bits does not leave room in a cell of %d{cellWidth}"

    { arriving = streamInputPortsAs p $"{name}_arriving" (messageLayout cellWidth)
      leaving = streamOutputPortsAs p $"{name}_leaving" (messageLayout cellWidth)
      node = p.inPort $"{name}_node" nodeBits
      cellWidth = cellWidth
      nodeBits = nodeBits }

/// A node's address as a destination: its number at the top of a cell, and
/// `under` in the bits below.
let messageAddress (cellWidth: int) (node: Expr) (under: Expr) : Expr =
    let spare = cellWidth - width node - width under

    if spare < 0 then
        failwith $"messageAddress: %d{width node} bits of node and %d{width under} under it do not fit a cell of %d{cellWidth}"

    if spare = 0 then cat node under else cat node (cat (lit 0UL spare) under)

/// Each message of `input` to one of `count` streams: the one `choose` names
/// from the message's first cell, held to its last.
let messageRoute (name: string) (count: int) (choose: Expr -> Expr) (input: Stream<Expr list>) : Stream<Expr list> list =
    let indexBits = bitsToHold count
    let cell, last = input.payload[0], input.payload[1]
    let inside = regBit $"{name}_inside"
    let held = reg $"{name}_held" indexBits
    let chosen = wire $"{name}_chosen" indexBits
    choose cell ==> chosen
    let route = wire $"{name}_route" indexBits
    mux inside held chosen ==> route
    let readies = [ for index in 0 .. count - 1 -> wireBit $"{name}_ready_%d{index}" ]
    let ready = wireBit $"{name}_ready"
    selectIndexed route readies ==> ready
    ready ==> input.ready

    If (input.valid &&& ready) (fun () ->
        bnot last ==> inside
        route ==> held)

    [ for index in 0 .. count - 1 ->
          registerStreamReady readies[index]

          { input with
              valid = input.valid &&& eq route (uint64 index)
              ready = readies[index] } ]

/// Whole messages from several streams onto one, a message at a time, each
/// stream taking its turn.
let messageMerge (name: string) (inputs: Stream<Expr list> list) : Stream<Expr list> =
    match inputs with
    | [] -> failwith $"messageMerge '{name}' has nothing to merge"
    | [ only ] -> only
    | first :: _ ->
        let indexBits = bitsToHold inputs.Length
        let busy = regBit $"{name}_busy"
        let owner = reg $"{name}_owner" indexBits
        let turn = reg $"{name}_turn" indexBits
        let valids = [ for input in inputs -> input.valid ]
        let offered, next = roundRobinPick valids turn indexBits
        let grant = wire $"{name}_grant" indexBits
        mux busy owner next ==> grant
        let valid = wireBit $"{name}_valid"
        mux busy (selectIndexed grant valids) offered ==> valid
        let outReady = wireBit $"{name}_ready"
        registerStreamReady outReady
        let cell = wire $"{name}_cell" (width first.payload[0])
        selectIndexed grant [ for input in inputs -> input.payload[0] ] ==> cell
        let last = wireBit $"{name}_last"
        selectIndexed grant [ for input in inputs -> input.payload[1] ] ==> last

        for index, input in List.indexed inputs do
            (outReady &&& eq grant (uint64 index)) ==> input.ready

        If (valid &&& outReady) (fun () ->
            bnot last ==> busy
            grant ==> owner
            If last (fun () -> (grant + 1UL) ==> turn))

        { payload = [ cell; last ]
          valid = valid
          ready = outReady
          layout = first.layout }

/// What a way of connecting nodes hands back.
type MessageNetwork =
    { /// A message was for a node that is not there, and was dropped. Stays
      /// up.
      undelivered: Expr }

/// `nodes` connected by routers in a grid `columns` wide, `perRouter` nodes
/// to a router. A node's number is its place in the list. A message goes
/// along its row to its column, then along the column.
let messageGrid (name: string) (columns: int) (perRouter: int) (nodes: MessagePorts list) : MessageNetwork =
    let isPowerOfTwo (n: int) = n >= 1 && (n &&& (n - 1)) = 0

    if List.isEmpty nodes then
        failwith $"messageGrid '{name}' has no nodes"

    if not (isPowerOfTwo columns) || not (isPowerOfTwo perRouter) then
        failwith $"messageGrid '{name}': %d{columns} columns and %d{perRouter} nodes to a router; each is a power of two, so a node's number divides into its row, its column and its place at the router"

    let cellWidth = nodes.Head.cellWidth
    let nodeBits = nodes.Head.nodeBits

    for index, node in List.indexed nodes do
        if node.cellWidth <> cellWidth || node.nodeBits <> nodeBits then
            failwith
                $"messageGrid '{name}': node %d{index} has cells of %d{node.cellWidth} bits and node numbers of %d{node.nodeBits}; node 0 has %d{cellWidth} and %d{nodeBits}"

    let routers = (nodes.Length + perRouter - 1) / perRouter
    let rows = (routers + columns - 1) / columns
    let placeBits = ceilLog2 perRouter
    let columnBits = ceilLog2 columns
    let rowBits = ceilLog2 rows

    if placeBits + columnBits + rowBits > nodeBits then
        failwith
            $"messageGrid '{name}': %d{nodes.Length} nodes in %d{rows} rows of %d{columns}, %d{perRouter} to a router, need node numbers of %d{placeBits + columnBits + rowBits} bits; the nodes have %d{nodeBits}"

    for index, node in List.indexed nodes do
        lit (uint64 index) nodeBits ==> node.node

    let nodesAt (row: int) (column: int) =
        let firstNode = (row * columns + column) * perRouter
        [ for place in 0 .. perRouter - 1 do
              if firstNode + place < nodes.Length then
                  yield place, nodes[firstNode + place] ]

    let neighbours (row: int) (column: int) =
        [ if column > 0 then yield "west", (row, column - 1)
          if column < columns - 1 then yield "east", (row, column + 1)
          if row > 0 then yield "north", (row - 1, column)
          if row < rows - 1 then yield "south", (row + 1, column) ]

    let opposite (side: string) =
        match side with
        | "west" -> "east"
        | "east" -> "west"
        | "north" -> "south"
        | _ -> "north"

    let links = System.Collections.Generic.Dictionary<(int * int) * string, Stream<Expr list>>()
    let dropped = ResizeArray<Expr>()

    let outputsOf (row: int) (column: int) =
        [ yield "nowhere"
          for place, _ in nodesAt row column do
              yield $"node_%d{place}"
          for side, _ in neighbours row column do
              yield side ]

    // Every router's inputs exist before any router is built: its own
    // nodes' messages, and a wire a neighbour will drive.
    let arrivals =
        [ for row in 0 .. rows - 1 do
              for column in 0 .. columns - 1 do
                  let router = $"{name}_%d{row}_%d{column}"

                  let fromNodes =
                      [ for place, node in nodesAt row column ->
                            $"node_%d{place}", streamOfOutputPorts node.leaving ]

                  let fromNeighbours =
                      [ for side, _ in neighbours row column ->
                            let cell = wire $"{router}_from_{side}_cell" cellWidth
                            let last = wireBit $"{router}_from_{side}_last"
                            let valid = wireBit $"{router}_from_{side}_valid"
                            let ready = wireBit $"{router}_from_{side}_ready"
                            registerStreamReady ready

                            let arriving: Stream<Expr list> =
                                { payload = [ cell; last ]
                                  valid = valid
                                  ready = ready
                                  layout = messageLayout cellWidth }

                            links[((row, column), side)] <- arriving
                            side, arriving ]

                  (row, column), fromNodes @ fromNeighbours ]

    for (row, column), inputs in arrivals do
        let router = $"{name}_%d{row}_%d{column}"
        let outputs = outputsOf row column
        let indexBits = bitsToHold outputs.Length
        let indexOf (output: string) = lit (uint64 (List.findIndex ((=) output) outputs)) indexBits

        let choose (input: string) (cell: Expr) : Expr =
            let number = wire $"{router}_{input}_number" nodeBits
            slice (cellWidth - 1) (cellWidth - nodeBits) cell ==> number
            let part (low: int) (bits: int) (mine: int) =
                if bits = 0 then
                    None
                else
                    let value = wire $"{router}_{input}_part_%d{low}" bits
                    slice (low + bits - 1) low number ==> value
                    Some(value, uint64 mine)

            let place = part 0 placeBits 0
            let toColumn = part placeBits columnBits column
            let toRow = part (placeBits + columnBits) rowBits row
            let there = wireBit $"{router}_{input}_there"

            (if nodes.Length = (1 <<< nodeBits) then
                 lit 1UL 1
             else
                 lt number (lit (uint64 nodes.Length) nodeBits))
            ==> there

            let local =
                match place with
                | None when List.isEmpty (nodesAt row column) -> indexOf "nowhere"
                | None -> indexOf "node_0"
                | Some(value, _) ->
                    nodesAt row column
                    |> List.fold (fun chosen (at, _) -> mux (eq value (uint64 at)) (indexOf $"node_%d{at}") chosen) (indexOf "nowhere")

            let along (target: (Expr * uint64) option) (less: string) (more: string) (otherwise: Expr) =
                match target with
                | None -> otherwise
                | Some(value, mine) ->
                    let has (side: string) = List.contains side outputs
                    let toLess = if has less then indexOf less else indexOf "nowhere"
                    let toMore = if has more then indexOf more else indexOf "nowhere"
                    // Nothing is less than a router in the first row or
                    // column, and a comparison that is always false is
                    // one a linter rightly refuses.
                    let onward = if mine = 0UL then toMore else mux (lt value (lit mine (width value))) toLess toMore
                    mux (eq value mine) otherwise onward

            mux there (along toColumn "west" "east" (along toRow "north" "south" local)) (indexOf "nowhere")

        let routed =
            [ for input, stream in inputs ->
                  stream
                  |> connectAs Connection.Both
                  |> messageRoute $"{router}_{input}" outputs.Length (choose input) ]

        for index, output in List.indexed outputs do
            let offered = [ for streams in routed -> streams[index] ]

            match output with
            | "nowhere" ->
                for stream in offered do
                    lit 1UL 1 ==> stream.ready
                    dropped.Add stream.valid
            | output when output.StartsWith "node_" ->
                let place = int (output.Substring 5)
                let node = nodesAt row column |> List.find (fst >> (=) place) |> snd
                messageMerge $"{router}_to_{output}" offered |> streamToInputPorts node.arriving
            | side ->
                let target = neighbours row column |> List.find (fst >> (=) side) |> snd
                let arriving = links[(target, opposite side)]
                let merged = messageMerge $"{router}_to_{side}" offered
                merged.payload[0] ==> arriving.payload[0]
                merged.payload[1] ==> arriving.payload[1]
                merged.valid ==> arriving.valid
                arriving.ready ==> merged.ready

    let undelivered = regBit $"{name}_undelivered"
    If (List.reduce (|||) (List.ofSeq dropped)) (fun () -> 1UL ==> undelivered)
    { undelivered = undelivered }

/// Two nodes wired straight to each other, numbered zero and one: what a
/// network of two needs, with no router.
let messagePair (first: MessagePorts) (second: MessagePorts) =
    lit 0UL first.nodeBits ==> first.node
    lit 1UL second.nodeBits ==> second.node
    streamOfOutputPorts first.leaving |> streamToInputPorts second.arriving
    streamOfOutputPorts second.leaving |> streamToInputPorts first.arriving

/// The registers of `messageBridge`: what a host program writes to send a
/// message a cell at a time, and reads to take one.
type MessageBridgeRegs =
    { /// The cell to send next.
      sendCell: RegEntry
      /// Send `sendCell`, with more of the message to come.
      send: RegEntry
      /// Send `sendCell` as the message's last.
      sendLast: RegEntry
      /// The cell waiting has been read; let the next come.
      take: RegEntry
      /// The last cell sent has gone and another may be sent.
      sendReady: RegEntry
      /// A cell of an arriving message is waiting.
      arrived: RegEntry
      /// The waiting cell is its message's last.
      arrivedLast: RegEntry
      /// The waiting cell.
      arrivedCell: RegEntry }

let messageBridgeRegs, messageBridgeMap =
    buildRegMap (fun r ->
        let sendCell = r.RwReg("send_cell", 32, 0UL)
        let send, sendLast, take = r.Word(fun w -> w.Pulse "send", w.Pulse "send_last", w.Pulse "take")
        let sendReady, arrived, arrivedLast = r.Word(fun w -> w.Field("send_ready", 1), w.Field("arrived", 1), w.Field("arrived_last", 1))
        let arrivedCell = r.RoField("arrived_cell", 32)

        { sendCell = sendCell
          send = send
          sendLast = sendLast
          take = take
          sendReady = sendReady
          arrived = arrived
          arrivedLast = arrivedLast
          arrivedCell = arrivedCell })

/// What a host sets to send and take messages a cell at a time.
type MessageBridgeControls =
    { /// The cell to send next.
      sendCell: Expr
      /// A cycle of this sends `sendCell`, with more of the message to come.
      send: Expr
      /// A cycle of this sends `sendCell` as the message's last.
      sendLast: Expr
      /// A cycle of this lets the next arriving cell come.
      take: Expr }

/// What a host reads back from `messageBridgeOver`.
type MessageBridgeStatus =
    { /// The last cell sent has gone and another may be sent.
      sendReady: Expr
      /// A cell of an arriving message is waiting.
      arrived: Expr
      /// The waiting cell is its message's last.
      arrivedLast: Expr
      /// The waiting cell.
      arrivedCell: Expr }

/// A host's end of a network of messages over whatever carries `controls`
/// to the design and the status back: registers, or a board's values and
/// pulses. Takes the messages for the host and hands back the ones it
/// sends, with what the host reads.
let messageBridgeOver (controls: MessageBridgeControls) (cellWidth: int) (forHost: Stream<Expr list>) : Stream<Expr list> * MessageBridgeStatus =
    let sending = regBit "bridge_sending"
    let sendingLast = regBit "bridge_sending_last"
    let begins = wireBit "bridge_begins"
    (controls.send ||| controls.sendLast) ==> begins
    let outCell = wire "bridge_cell" cellWidth
    slice (cellWidth - 1) 0 controls.sendCell ==> outCell
    let outLast = wire "bridge_last" 1
    sendingLast ==> outLast
    let outReady = wireBit "bridge_ready"
    registerStreamReady outReady

    ifElse
        [ begins,
          (fun () ->
              1UL ==> sending
              controls.sendLast ==> sendingLast)
          sending &&& outReady, (fun () -> 0UL ==> sending) ]

    controls.take ==> forHost.ready

    { payload = [ outCell; outLast ]
      valid = sending
      ready = outReady
      layout = messageLayout cellWidth },
    { sendReady = bnot sending
      arrived = forHost.valid
      arrivedLast = forHost.payload[1]
      arrivedCell = forHost.payload[0] }

/// `messageBridgeOver` as registers: a program on the host sends and takes
/// messages through `entries` of `regs`, a cell a register access.
let messageBridge (regs: SlaveRegs) (entries: MessageBridgeRegs) (cellWidth: int) (forHost: Stream<Expr list>) : Stream<Expr list> =
    if cellWidth > 32 then
        failwith $"messageBridge: a cell of %d{cellWidth} bits does not fit a register"

    let toDesign, status =
        messageBridgeOver
            { sendCell = regs.value entries.sendCell
              send = regs.pulse entries.send
              sendLast = regs.pulse entries.sendLast
              take = regs.pulse entries.take }
            cellWidth
            forHost

    regs.drive entries.sendReady status.sendReady
    regs.drive entries.arrived status.arrived
    regs.drive entries.arrivedLast status.arrivedLast
    regs.drive entries.arrivedCell (pad 32 status.arrivedCell)
    toDesign
