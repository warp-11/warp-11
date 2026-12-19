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
/// `messageRing` is the nodes in a ring, each with a queue for what is going
/// past it: far smaller, and further for a message to go.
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

/// Messages of `fields` cells after their address, as a stream: a beat a
/// message, its cells the beat's fields. A message that ends early is
/// dropped. A message is begun only while what takes the beats is ready
/// for one, so what is busy does not look free to whoever is choosing
/// where to send.
let messageCells (name: string) (cellWidth: int) (fields: string list) (arriving: Stream<Expr list>) : Stream<Expr list> =
    let count = fields.Length
    let at = reg $"{name}_at" (bitsToHold (count + 1))
    let held = [ for field in List.take (count - 1) fields -> reg $"{name}_{field}" cellWidth ]
    let ready = wireBit $"{name}_ready"
    registerStreamReady ready
    let whole = wireBit $"{name}_whole"
    eq at (uint64 count) ==> whole
    let takes = wireBit $"{name}_takes"
    let open' = wireBit $"{name}_open"
    mux (whole ||| eq at 0UL) ready (lit 1UL 1) ==> open'
    open' ==> arriving.ready
    (arriving.valid &&& open') ==> takes

    If takes (fun () ->
        ifElse
            [ arriving.payload[1], (fun () -> 0UL ==> at)
              bnot whole, (fun () -> (at + 1UL) ==> at) ]

        for k, cell in List.indexed held do
            If (eq at (uint64 (k + 1))) (fun () -> arriving.payload[0] ==> cell))

    { payload = [ for cell in held -> cell :> Expr ] @ [ arriving.payload[0] ]
      valid = arriving.valid &&& whole
      ready = ready
      layout = layoutOfList [ for field in fields -> field, unsignedInt cellWidth ] }

/// A stream's beats as messages: a beat's first field is where it goes
/// and the rest are its cells. A beat is taken whole and then sent, so
/// what offers it is free to offer another the next cycle.
let cellsMessage (name: string) (cellWidth: int) (beats: Stream<Expr list>) : Stream<Expr list> =
    let last = beats.payload.Length - 1
    let held = [ for at in 0..last -> reg $"{name}_cell_%d{at}" cellWidth ]
    let holding = regBit $"{name}_holding"
    let at = reg $"{name}_at" (bitsToHold (last + 1))
    let ready = wireBit $"{name}_ready"
    registerStreamReady ready
    let ends = wireBit $"{name}_ends"
    eq at (uint64 last) ==> ends
    bnot holding ==> beats.ready

    ifElse
        [ beats.valid &&& bnot holding,
          (fun () ->
              1UL ==> holding
              0UL ==> at

              for cell, value in List.zip held beats.payload do
                  value ==> cell)
          holding &&& ready &&& ends, (fun () -> 0UL ==> holding)
          holding &&& ready, (fun () -> (at + 1UL) ==> at) ]

    { payload = [ selectIndexed at [ for cell in held -> cell :> Expr ]; ends :> Expr ]
      valid = holding
      ready = ready
      layout = messageLayout cellWidth }

/// A unit among the messages: the node's message ports, and its address as
/// a destination, for whoever sends to it.
type MessageNodePorts =
    { messages: MessagePorts
      address: Output }

/// Declare a node's ports: `messages_*` and `address`.
let messageNodePorts (p: Ports) (cellWidth: int) (nodeBits: int) : MessageNodePorts =
    { messages = messagePorts p "messages" cellWidth nodeBits
      address = p.outPort "address" cellWidth }

/// Work serving a node's ports. A message's cells after its address are
/// the `operands` in order, and a beat of `results` is a message: the
/// first is where it goes and the rest are its cells. `work` is a unit as
/// it is placed, one copy or a farm of them, with whatever puts its
/// results in that order. Every operand and result is a cell wide. What
/// it hands back is the messages leaving, for whoever wants to watch them.
let messageServe (io: MessageNodePorts) (operands: Layout<'a>) (results: Layout<'r>) (work: Stream<'a> -> Stream<'r>) : Stream<Expr list> =
    let cellWidth = io.messages.cellWidth

    for what, fields in [ "operand", operands.fields; "result", results.fields ] do
        if fields.IsEmpty then
            failwith $"messageServe: a node with no {what}"

        for field, format in fields do
            if format.totalWidth <> cellWidth then
                failwith $"messageServe: {what} '{field}' is %d{format.totalWidth} bits, and a cell is %d{cellWidth}"

    messageAddress cellWidth io.messages.node (lit 0UL (cellWidth - io.messages.nodeBits)) ==> io.address

    let leaving =
        streamSource io.messages.arriving
        |> messageCells "arriving" cellWidth (List.map fst operands.fields)
        |> streamMapTo operands operands.unpack
        |> work
        |> streamMapTo (layoutOfList results.fields) results.pack
        |> cellsMessage "leaving" cellWidth

    leaving |> streamSink io.messages.leaving
    leaving

/// A unit as a node: `messageServe` over the unit's own operands and
/// results, in a module of its own.
let messageNode (name: string) (cellWidth: int) (nodeBits: int) (unit: Fu.Fu<'a, 'r>) (work: Stream<'a> -> Stream<'r>) : TypedModule<MessageNodePorts> =
    defModule name (fun p -> messageNodePorts p cellWidth nodeBits) (fun io -> messageServe io unit.operands unit.results work |> ignore)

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

/// How a ring of nodes is built.
type MessageRingBuild =
    { /// Beats that may wait at a node on their way past it, a power of two.
      /// Over 64 they wait in block RAM; up to 64, in LUT memory.
      waiting: int
      /// Beats that may wait at a node for the node to take them, so that a
      /// node slow to take does not hold up what is going past it. Zero for
      /// none: the node's own readiness is then the ring's.
      taking: int
      /// Beats of the longest message any node sends, its destination
      /// counted. A longer one is carried, and may leave the ring with no
      /// room to move in.
      longest: int }

/// Beats a node's message may find on their way to the next node's queue
/// when it is let onto the ring.
let private ringMargin = 2

/// A message of `own` is begun only while `room` is up, and once offered
/// is not taken back.
let private messageBegin (name: string) (room: Expr) (own: Stream<Expr list>) : Stream<Expr list> =
    let committed = regBit $"{name}_committed"
    let allowed = wireBit $"{name}_allowed"
    (committed ||| room) ==> allowed
    let ready = wireBit $"{name}_ready"
    registerStreamReady ready
    (ready &&& allowed) ==> own.ready

    ifElse
        [ own.valid &&& allowed &&& ready, (fun () -> bnot own.payload[1] ==> committed)
          own.valid &&& allowed, (fun () -> 1UL ==> committed) ]

    { own with
        valid = own.valid &&& allowed
        ready = ready }

/// `nodes` connected in a ring, each passing to the next. A node's number is
/// its place in the list, as on a grid, so a design may have either and no
/// node or program can tell.
///
/// A node takes the messages that are for it and puts the rest in a queue,
/// which is what goes on to the next node; its own messages join the ring
/// between two of the queue's, whole. So a message waits in a queue's
/// memory and not on a link, and a link is one registered stage.
///
/// A ring whose queues are all full cannot move. A node therefore begins a
/// message of its own only while the next node's queue has room for it,
/// for one message that may be passing first, and for a beat more: some
/// queue then always has room for a beat, and while one has, a beat moves.
let messageRing (name: string) (build: MessageRingBuild) (nodes: MessagePorts list) : MessageNetwork =
    if List.isEmpty nodes then
        failwith $"messageRing '{name}' has no nodes"

    let cellWidth = nodes.Head.cellWidth
    let nodeBits = nodes.Head.nodeBits

    for index, node in List.indexed nodes do
        if node.cellWidth <> cellWidth || node.nodeBits <> nodeBits then
            failwith
                $"messageRing '{name}': node %d{index} has cells of %d{node.cellWidth} bits and node numbers of %d{node.nodeBits}; node 0 has %d{cellWidth} and %d{nodeBits}"

    if nodes.Length > (1 <<< nodeBits) then
        failwith $"messageRing '{name}': %d{nodes.Length} nodes, and node numbers of %d{nodeBits} bits"

    let needed = 2 * build.longest + ringMargin + 1

    if build.longest < 1 || build.waiting < needed then
        failwith
            $"messageRing '{name}': a queue of %d{build.waiting} beats, and messages of %d{build.longest}; a queue holds %d{needed} at least, two messages and %d{ringMargin + 1} beats"

    for index, node in List.indexed nodes do
        lit (uint64 index) nodeBits ==> node.node

    let count = nodes.Length
    let two = bitsToHold 2
    // A queue holds a few beats more than its depth, in the stage its head
    // is read through.
    let heldBits = bitsToHold (2 * build.waiting)

    // What reaches each node from the one before it, and whether its queue
    // has room for a message begun behind it: both exist before any node
    // is built.
    let links =
        [ for index in 0 .. count - 1 ->
              let cell = wire $"{name}_%d{index}_from_ring_cell" cellWidth
              let last = wireBit $"{name}_%d{index}_from_ring_last"
              let valid = wireBit $"{name}_%d{index}_from_ring_valid"
              let ready = wireBit $"{name}_%d{index}_from_ring_ready"
              registerStreamReady ready

              let arriving: Stream<Expr list> =
                  { payload = [ cell; last ]
                    valid = valid
                    ready = ready
                    layout = messageLayout cellWidth }

              arriving ]

    let rooms = [ for index in 0 .. count - 1 -> wireBit $"{name}_%d{index}_room" ]
    let dropped = ResizeArray<Expr>()

    for index, node in List.indexed nodes do
        let prefix = $"{name}_%d{index}"

        let numberOf (input: string) (cell: Expr) =
            let number = wire $"{prefix}_{input}_number" nodeBits
            slice (cellWidth - 1) (cellWidth - nodeBits) cell ==> number
            number

        // Off the ring: this node's, or on to the next.
        let routed =
            links[index]
            |> messageRoute $"{prefix}_in" 2 (fun cell -> mux (eq (numberOf "in" cell) (uint64 index)) (lit 0UL two) (lit 1UL two))

        let mine, passing = routed[0], routed[1]

        (if build.taking > 0 then streamFifo $"{prefix}_taking" build.taking mine else mine)
        |> streamToInputPorts node.arriving

        let waiting = streamFifo $"{prefix}_waiting" build.waiting passing
        let held = reg $"{prefix}_held" heldBits
        let enters = wireBit $"{prefix}_enters"
        (passing.valid &&& passing.ready) ==> enters
        let leaves = wireBit $"{prefix}_leaves"
        (waiting.valid &&& waiting.ready) ==> leaves

        ifElse
            [ enters &&& bnot leaves, (fun () -> (held + 1UL) ==> held)
              leaves &&& bnot enters, (fun () -> (held - 1UL) ==> held) ]

        lt held (lit (uint64 (build.waiting - needed + 1)) heldBits) ==> rooms[index]

        // Onto the ring: a message for a node that is not there goes
        // nowhere, and is shown.
        let own =
            if count = (1 <<< nodeBits) then
                streamOfOutputPorts node.leaving
            else
                let sorted =
                    streamOfOutputPorts node.leaving
                    |> messageRoute $"{prefix}_own" 2 (fun cell ->
                        mux (lt (numberOf "own" cell) (lit (uint64 count) nodeBits)) (lit 1UL two) (lit 0UL two))

                lit 1UL 1 ==> sorted[0].ready
                dropped.Add sorted[0].valid
                sorted[1]

        let onward =
            messageMerge $"{prefix}_out" [ waiting; messageBegin $"{prefix}_begin" rooms[(index + 1) % count] own ]
            |> connectAs Connection.Forward

        let next = links[(index + 1) % count]
        onward.payload[0] ==> next.payload[0]
        onward.payload[1] ==> next.payload[1]
        onward.valid ==> next.valid
        next.ready ==> onward.ready

    let undelivered = regBit $"{name}_undelivered"

    match List.ofSeq dropped with
    | [] -> ()
    | any -> If (List.reduce (|||) any) (fun () -> 1UL ==> undelivered)

    { undelivered = undelivered }

/// What `messageLeaves` hands back.
type MessageLeaves =
    { /// The group, as one node for whatever connects the nodes.
      messages: MessagePorts
      /// A message named a leaf that is not there, and was dropped. Stays
      /// up.
      undelivered: Expr }

/// `leaves` as one node. A leaf's number is the group's with its own
/// beneath, counted from one, so a leaf's node numbers are that much longer
/// than the group's. A message for the group itself, zero beneath its
/// number, goes to a leaf that was ready for one the cycle before; a message that names
/// a leaf goes to that leaf. Every message a leaf sends goes out through
/// the group, a message at a time, each leaf taking its turn.
///
/// One way down and one way up, so the leaves cost little and share both:
/// what is for one leaf waits behind what is for another.
let messageLeaves (name: string) (leaves: MessagePorts list) : MessageLeaves =
    if List.isEmpty leaves then
        failwith $"messageLeaves '{name}' has no leaves"

    let count = leaves.Length
    let leafBits = bitsToHold (count + 1)
    let cellWidth = leaves.Head.cellWidth
    let nodeBits = leaves.Head.nodeBits - leafBits

    if nodeBits < 1 then
        failwith
            $"messageLeaves '{name}': %d{count} leaves take %d{leafBits} bits of a leaf's node number, and its %d{leaves.Head.nodeBits} leave none for the group"

    for index, leaf in List.indexed leaves do
        if leaf.cellWidth <> cellWidth || leaf.nodeBits <> leaves.Head.nodeBits then
            failwith
                $"messageLeaves '{name}': leaf %d{index} has cells of %d{leaf.cellWidth} bits and node numbers of %d{leaf.nodeBits}; leaf 0 has %d{cellWidth} and %d{leaves.Head.nodeBits}"

    let beat = messageLayout cellWidth
    let node = wire $"{name}_node" nodeBits

    for index, leaf in List.indexed leaves do
        cat node (lit (uint64 (index + 1)) leafBits) ==> leaf.node

    // Going down: one registered stage, then the leaf the message is for.
    let arrivingCell = wire $"{name}_arriving_cell" cellWidth
    let arrivingLast = wireBit $"{name}_arriving_last"
    let arrivingValid = wireBit $"{name}_arriving_valid"
    let arrivingReady = wireBit $"{name}_arriving_ready"
    registerStreamReady arrivingReady

    let down =
        ({ payload = [ arrivingCell :> Expr; arrivingLast :> Expr ]
           valid = arrivingValid
           ready = arrivingReady
           layout = beat }: Stream<Expr list>)
        |> connectAs Connection.Forward

    let cell, last = down.payload[0], down.payload[1]
    let named = wire $"{name}_named" leafBits
    slice (cellWidth - nodeBits - 1) (cellWidth - nodeBits - leafBits) cell ==> named
    // The leaf that is free is found a cycle ahead and held in a register,
    // so that one leaf's readiness does not reach another leaf's beat in
    // the same cycle. The leaf a message is going to is left out of the
    // search: it is still ready, for the rest of that message.
    let free = reg $"{name}_free" leafBits
    let inside = regBit $"{name}_inside"
    let held = reg $"{name}_held" leafBits
    let route = wire $"{name}_route" leafBits
    mux inside held (mux (eq named 0UL) free named) ==> route

    let anyFree, firstFree =
        priorityPick
            [ for index, leaf in List.indexed leaves ->
                  let taken = wireBit $"{name}_taken_%d{index}"
                  (eq route (uint64 (index + 1)) &&& (inside ||| down.valid)) ==> taken
                  leaf.arriving.ready &&& bnot taken ]
            [ [ for index in 1..count -> lit (uint64 index) leafBits ] ]

    mux anyFree firstFree[0] (lit 0UL leafBits) ==> free
    let takes = wireBit $"{name}_takes"

    selectIndexed
        route
        [ for number in 0 .. (1 <<< leafBits) - 1 ->
              if number = 0 then lit 0UL 1
              elif number <= count then leaves[number - 1].arriving.ready
              else lit 1UL 1 ]
    ==> takes

    takes ==> down.ready

    If (down.valid &&& takes) (fun () ->
        bnot last ==> inside
        route ==> held)

    for index, leaf in List.indexed leaves do
        for target, value in List.zip (leaf.arriving.layout.pack leaf.arriving.payload) [ cell; last ] do
            value ==> target

        (down.valid &&& eq route (uint64 (index + 1))) ==> leaf.arriving.valid

    let undelivered = regBit $"{name}_undelivered"

    if count < (1 <<< leafBits) - 1 then
        If (down.valid &&& bnot (lt route (lit (uint64 (count + 1)) leafBits))) (fun () -> 1UL ==> undelivered)

    // Going up: every leaf's messages through a registered stage, onto one.
    let leavingCell = wire $"{name}_leaving_cell" cellWidth
    let leavingLast = wireBit $"{name}_leaving_last"
    let leavingValid = wireBit $"{name}_leaving_valid"
    let leavingReady = wireBit $"{name}_leaving_ready"

    // Many leaves take their turns in two steps, a registered stage
    // between: a few leaves onto one, then those onto the group's.
    let apiece = 8

    let rec onto (label: string) (streams: Stream<Expr list> list) : Stream<Expr list> =
        if streams.Length <= apiece then
            messageMerge label streams
        else
            streams
            |> List.chunkBySize apiece
            |> List.mapi (fun part some -> messageMerge $"{label}_%d{part}" some |> connectAs Connection.Forward)
            |> onto label

    let up =
        [ for leaf in leaves -> streamOfOutputPorts leaf.leaving |> connectAs Connection.Forward ]
        |> onto $"{name}_up"

    up.payload[0] ==> leavingCell
    up.payload[1] ==> leavingLast
    up.valid ==> leavingValid
    leavingReady ==> up.ready

    { messages =
        { arriving =
            { payload = [ arrivingCell :> Expr; arrivingLast :> Expr ]
              valid = arrivingValid
              ready = arrivingReady
              layout = beat }
          leaving =
            { targets = [ leavingCell :> Expr; leavingLast :> Expr ]
              valid = leavingValid
              ready = leavingReady
              layout = beat }
          node = node
          cellWidth = cellWidth
          nodeBits = nodeBits }
      undelivered = undelivered }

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
