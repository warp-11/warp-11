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
                    mux (eq value mine) otherwise (mux (lt value (lit mine (width value))) toLess toMore)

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
