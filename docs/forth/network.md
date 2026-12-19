# The message network

Everything that talks in a Forth design talks by messages: cores, the placing unit, the lanes, the host. This page says what a message is on the wires, how the grid of routers carries it, how a ring carries it for a quarter of the grid's area, how a group of leaves shares one place on the grid, and what all of that costs.

Source: `hdl/Warp11/Messages.fs` (the library), `hdl/Warp11.Forth/OnCores.fs` (a model's choice of grid or ring), `hdl/Warp11.Forth/Cluster.fs` (which nodes are on the grid), `hdl/Warp11.Forth/Mandelbrot.fs` (the lane groups). Toys and checks: `hdl/Warp11.Designs`, "node answers messages" and "leaves share one node".

The grid runs on the KV260 in the Mandelbrot example and in the Minority Game on sixteen cores. Leaf groups run on the KV260 in the Mandelbrot example. The host's bridge runs on the iCEBreaker and the KV260, in front of a core's debug port.

## A message on the wires

A message is a run of beats on a ready/valid stream. A beat is one cell and one mark, `messageLayout`: the field `cell`, which is 32 bits in the board build, and the field `last`, which is 1 bit and is up on the message's final beat. The first cell of a message is its destination. The cells after it are the message's content. A message has no length field and no sender field: its end is the `last` mark, and a sender that wants an answer puts its own name among the cells.

The top `nodeBits` bits of a destination are the number of the node the message is for. The network reads only those bits. What the bits beneath them mean is the business of the node that takes the message. `messageAddress cellWidth node under` builds a destination: the node's number at the top of a cell and `under` in the bits below.

```bits
title: A destination that names a thread on a core (32-bit cell, the board build's table of 64 threads)
31:27 | node | The core's number among the nodes. The only field the grid reads.
26:11 | - |
10 | creator | Up when the message is for the core's thread creator and no thread: the message starts a thread.
9:4 | number | The thread's number in the core's thread table.
3:0 | generation | How often that number has been used again. A message for an earlier thread with the number does not match and is dropped.
```

```bits
title: A destination that names a lane or a group of lanes (board build: 26 lanes a group)
31:27 | node | The group's number among the nodes. The only field the grid reads.
26:22 | leaf | Zero: whichever lane of the group is ready for a row. 1 to 26: that lane. Lanes count from one.
21:0 | - |
```

The leaf field is `bitsToHold (26 + 1)` = 5 bits wide, because it holds zero and the numbers 1 to 26. A lane's own node number is therefore 10 bits: the group's 5 and its own 5 beneath.

## A node's side: `MessagePorts`

A node is anything that declares `messagePorts p name cellWidth nodeBits`. It gets three things.

| Port | Direction | What it is |
| --- | --- | --- |
| `{name}_arriving` | stream in | Beats of the messages that are for this node, each message whole and back to back. |
| `{name}_leaving` | stream out | Beats of the messages this node sends. The node offers each message whole, first cell to last. |
| `{name}_node` | input, `nodeBits` wide | The node's own number. Whatever connects the nodes drives it, so a node never states its own number. |

A node cannot tell what connects it to the others. The parent chooses: `messageGrid`, `messageLeaves` under a grid, or `messagePair` for two nodes.

## The grid: `messageGrid`

`messageGrid name columns perRouter nodes` connects a list of nodes by routers in rows and columns, `perRouter` nodes to a router. A node's number is its place in the list. `columns` and `perRouter` are each a power of two, so a node's number divides into its place at the router (the low bits), its column, and its row (the high bits). Every node has cells of the same width and node numbers of the same width, and the node numbers must be wide enough for the rows the list needs. A router is named `{name}_{row}_{column}`.

The function hands back one bit, `undelivered`: a message was for a node that is not there and was dropped. It stays up.

## The nodes of the Mandelbrot board design

`Cluster.cluster` builds the list `starter :: placing.messages :: others @ cores` and hands it to `messageGrid "grid" 4 1`. In `Mandelbrot.designOf` the `others` are the farm's groups, four of them in `boardShape`.

| Number | Node | What it does with messages |
| ---: | --- | --- |
| 0 | The starter (`ForthStarter`) | Sends the two beats that start the program's first thread. Takes and discards anything sent to it. |
| 1 | The placing unit (`ForthPlacer16`) | Takes a message that starts a thread and passes it to the least loaded core. Takes the cores' reports. |
| 2 to 5 | Lane groups 0 to 3 (`messageLeaves`, 26 lanes each) | Take rows to work out. Send a result message for every cell of a row. |
| 6 to 21 | Cores 0 to 15 | Take messages for their threads and their thread creators. Send whatever their threads send. |

That is 22 nodes. The grid is four columns wide with one node to a router, so node *n* sits at column *n* mod 4 and row *n* div 4, and there are six rows. `messageGrid` builds a router at every position of every row, so the last row has two routers with no node of their own, at columns 2 and 3. They still carry messages that pass through. Node numbers of 5 bits divide as 2 bits of column (low) and 3 bits of row (high); the place-at-the-router part is 0 bits wide with one node to a router.

![The grid of the Mandelbrot board design: six rows of four routers, with the node at each](../images/forth-network-1.svg)

*The grid as `Cluster.cluster` and `Mandelbrot.designOf` build it for `boardShape`: 22 nodes, one to a router, four columns. Core *k* is wired to lane group *k* mod 4: a storing thread on it names that group when it says it is ready, and the asking thread on core 0 sends the row there.*

A grid may have more than one node at a router. The Minority Game on sixteen cores, when a hardware unit works out a trader's turn, puts each core and its unit at one router (`messageGrid "grid" columns 2`).

## How a router decides

A router's `choose` reads the node number at the top of a message's first cell and splits it into its row, its column and its place at the router. It decides in this order.

1. If the number is not below the count of nodes, the message goes to the output called `nowhere`.
2. If the column part is not this router's column, the message goes `west` when the column is less and `east` when it is more.
3. Otherwise, if the row part is not this router's row, the message goes `north` when the row is less and `south` when it is more.
4. Otherwise the message is for a node at this router, and goes to `node_{place}`.

So a message first travels east or west along the row it started in until it is in its destination's column, and then north or south along that column. It turns once at most. Two messages for the same node always share the last part of their way, down that node's column. A side that does not exist at the edge of the grid is replaced by `nowhere`.

## Inside one router

A router has an input for each of its own nodes and for each neighbour, and an output for each of its own nodes, for each neighbour, and `nowhere`. A router in the middle of the board grid has five inputs and six outputs.

![Inside a router: each input is buffered and routed, each output merges whole messages](../images/forth-network-2.svg)

*One router. Each input is registered and routed on its own; each output takes whole messages from whichever inputs want it, in turn.*

| Part | Where | What it does | What it holds |
| --- | --- | --- | --- |
| `connectAs Connection.Both` | every input | Cuts both directions of the handshake with registers: the beat going forward and the ready going back. This is the registered stage a hop. | Two beats of 33 bits, in registers. |
| `messageRoute` | every input | Runs `choose` on a message's first cell and offers the message to that one output. Keeps the choice from the first beat to the last. | Registers `{input}_inside` (1 bit) and `{input}_held` (the output's index). |
| `messageMerge` | every output to a node or a neighbour | Takes one input's message from its first beat to its last, then the next input's. The inputs take turns: `roundRobinPick` from `{output}_turn`, which moves past an input when its message ends. | Registers `{output}_busy`, `{output}_owner`, `{output}_turn`. |
| `nowhere` | one a router | Always ready. A beat offered to it is dropped and sets `grid_undelivered`, which stays up. | One register bit for the whole grid. |

A router has no queue and no memory. Its only storage is the two beats of each input's stage.

## A message crossing two routers

```seq
actors: s=Sending node | a=Router A | b=Router B | d=Destination node | o=Another input of router B
s -> a : beat 1: destination
note a : input stage registers the beat. messageRoute reads the node number and picks the output towards B.
a -> b : beat 1, a cycle later
s -> a : beat 2
note b : messageRoute at B picks the output node_0. Its messageMerge is free and gives the output to this input: busy, owner.
b -> d : beat 1
o -> b : first beat of a second message for the same node
note b : the second message's input holds its beat. The output belongs to the first message until its last beat.
a -> b : beat 2
s -> a : beat 3, last
b -> d : beat 2
a -> b : beat 3, last
note a : inside is cleared: the next message on this input is routed afresh.
b -> d : beat 3, last
note b : busy is cleared and the turn moves on.
b -> d : the second message's first beat
```

*A message of three beats from a node at router A to a node at router B. Each router's input stage adds a registered step, so a beat moves one router a cycle while nothing holds it. A second message that wants the same output waits, whole, until the first message's last beat has gone.*

## What follows from this design

- **Nothing is lost and nothing is reordered within a message.** A message's cells arrive together and in order, because an output belongs to one message from its first beat to its last. A node is handed whole messages and puts nothing together.
- **There are no queues.** A message that cannot move stays in the input stages of the routers along its way.
- **A message holds every output it has reached for its whole length.** A long message, or one whose sender is slow to offer its later beats, keeps other messages off those outputs meanwhile.
- **A destination that is not ready holds the message in the routers behind it.** Any other message whose way shares one of those outputs waits too, even when its own destination is free. This is head-of-line blocking.
- **A sender chooses its destination knowing nothing about who is busy.** The network delivers to the node named and does not steer by load. A program with a great deal of work shares it out itself, as the Mandelbrot program does: a storing thread says when it is ready, and a row is asked for only then.

A node that can be full for a long time should have a queue of its own in front of it, so that what waits for it does not wait in the grid. The Mandelbrot farm has one at each lane group ([the farm](lanes.md#the-farm)). The one measurement of the effect is of an earlier build of that example, which had eight lane groups and no such queue (simulator, 2026-12-11): requests for a group whose lanes were all busy waited in the grid and held back requests for another group in the same column, and the lanes stood with no row 25.2% of the time.

## A ring in place of the grid: `messageRing`

The same nodes can be connected in a ring. A node's number is its place in the list as it is on the grid, so a design chooses either and no node or program can tell (`OnCores.Network`: `Grid` or `Ring`).

```flow
From the node before :: one registered stage -> For this node? :: decided on the message's first cell and held to its last -> Its queue :: what is going past waits here, in memory -> Merge :: the queue's messages and the node's own, a message at a time -> To the node after :: one registered stage
```

- **What is going past a node waits in a queue** (`waiting` beats): LUT memory up to 64 beats, block RAM above. So a message waits in memory and not on the links.
- **What is for a node** goes to it, through a second queue where the build asks for one (`taking`). With that queue a node that is slow to take does not hold up what is going past.
- **A node's own messages** join between two of the queue's, whole.
- **A node begins a message of its own only while the next node's queue has room** for it, for one message that may pass first, and for a beat more. Without that rule a ring whose queues were all full could not move. `longest` states the longest message, and a queue holds two of them and three beats at least.
- **A message for a node that is not there** is dropped where it would have joined, and `undelivered` goes up.

What it costs beside the grid, the network alone with nodes that are nothing but their ports, 32-bit cells, synthesised out of context for the KV260 on 2026-12-18:

| Network | 16 nodes | 32 nodes |
| --- | --- | --- |
| The grid, four columns | 6,234 LUTs, 4,957 flip-flops | 10,555 LUTs, 6,289 flip-flops |
| A ring, queues of 512 beats in block RAM | 1,578 LUTs, 2,289 flip-flops, 8 block RAM tiles | 3,317 LUTs, 4,577 flip-flops, 16 tiles |
| A ring, queues of 64 beats in LUT memory | 1,580 LUTs, 1,009 flip-flops | 3,188 LUTs, 2,017 flip-flops |

What it does to a model, in the simulator on the same day, sixteen cores:

| Model | Cycles a tick on the grid | On a ring |
| --- | ---: | ---: |
| Ants, 125 ants on 71 by 71 patches | 76,700 | 76,747 |
| The Minority Game, 501 traders, an actor a core | 6,344 | 6,496 |
| The same with a unit beside each core for the turns | 3,618 | 5,848 |

- **A message has further to go:** round the ring one way, half of it on the mean, where the grid is about three routers.
- **An answer from the node before goes all the way round.** A unit beside each core is the case: the core's message is one node on, and the unit's answer is thirty-one. That design wants its units reached some other way.
- **With every node sending as fast as it can,** six nodes on a ring carry 1.5 beats a cycle where the grid carries 2.9. With each node taking in one cycle of three, the ring with a queue for taking carries 1.5 and the grid 1.0, since on the grid a node that is not ready holds up others.

The ring has run in the simulator only. The toy is `messageRingToy` in `hdl/Warp11.Designs`.

## Leaves: several units sharing one place

`messageLeaves name leaves` makes a list of nodes look like one node to whatever connects the nodes. It hands back a `MessagePorts` for the group and a bit, `undelivered`. A leaf's number is the group's number with the leaf's own beneath it, counted from one, so each leaf is told `cat node (index + 1)` as its `node`, and a leaf's node numbers are that much longer than the group's.

![A leaf group: one registered stage and a pick going down, a stage a leaf and one merge going up](../images/forth-network-3.svg)

*A leaf group. All its leaves share one way down and one way up. With more than eight leaves the merge going up is in two steps.*

### Going down

A beat from the router passes one registered stage (`connectAs Connection.Forward`). The field `{name}_named` is the leaf bits of the message's first cell. The way a message goes, `{name}_route`, is decided at its first beat and kept in `{name}_held` while `{name}_inside` is up.

| Leaf bits of the first cell | Where the message goes |
| --- | --- |
| A leaf's number, 1 to the count | That leaf. The message waits at the stage until the leaf is ready. |
| Zero | The leaf in the register `{name}_free`: the lowest numbered leaf that was ready the cycle before (`priorityPick`), leaving out the leaf a message is going to. When none was ready the message waits at the stage, and so does everything behind it. |
| A number above the count | Dropped, a beat a cycle, and `{name}_undelivered` is set and stays up. |

**The free leaf is found a cycle ahead.** The search over every leaf's `ready` ends in a register, so one leaf's readiness does not reach another leaf's beat in the same cycle; searched in the cycle it is used, that chain is the slowest path of a 104-lane farm. The leaf a message is going to (`{name}_taken_{index}`: the route points at it while a message is inside or a beat is offered) is left out of the search. It is still ready, for the rest of its own message, and if it were not left out the next message would be sent to the leaf just given work and wait behind all of it. A leaf that becomes ready is seen one cycle later.

The pick for zero is by priority, lowest first, and not in turn. It reads only `ready`. For that to mean "free", a leaf must not look ready when it is busy: `messageCells` begins a message only while what takes its beats is ready for one.

### Going up

Each leaf's `leaving` stream passes a registered stage of its own. With eight leaves or fewer the stages meet in one `messageMerge`, `{name}_up`, which gives the way up to one leaf's message at a time, the leaves taking turns. With more, the turns are taken in two steps: the leaves in eights, each eight onto one stream through a merge `{name}_up_{part}` and a registered stage, and those streams onto the group's through `{name}_up`. A group of 26 lanes is four such parts. A choice among 26 in one cycle is too long a path for a 4 ns clock.

### What sharing costs

- A message for one leaf waits behind a message for another, in both directions.
- A message from a leaf to its sibling goes up to the router and comes back down.
- "Whichever leaf is ready" does not keep one sender's messages in order across leaves.

## A unit as a node

Four library functions put a stream unit among the messages.

| Function | What it does | What it holds |
| --- | --- | --- |
| `messageCells name cellWidth fields arriving` | Turns messages of a fixed number of cells into a stream with a beat a message. The address beat is taken and discarded, each cell but the last is kept in a register, and the stream is valid while the last cell is offered. A message that ends early is dropped. The first beat of a message is taken only while the stream's taker is ready. | Registers `{name}_at`, and a cell for every field but the last. |
| `cellsMessage name cellWidth beats` | Turns a stream's beats into messages. A beat's first field is the destination and the rest are the cells. A beat is taken whole into registers and then sent a cell a cycle, so the unit that offered it is free the next cycle. | Registers `{name}_holding`, `{name}_at`, and a cell for every field. |
| `messageServe io operands results work` | `messageCells`, then `work`, then `cellsMessage`, on a node's ports. It also drives the node's `address`: its number with zero beneath. Every operand and result must be a cell wide. | The two above. |
| `messageNode name cellWidth nodeBits unit work` | `messageServe` over a unit's own operands and results, as a module. | The same. |

A lane is the worked example: see [the lane as a node](lanes.md#the-lane-as-a-message-node).

## Two nodes with no router

`messagePair first second` numbers two nodes zero and one and wires each one's `leaving` straight to the other's `arriving`. A core's debug port behind the host's bridge is wired the same way (`OnBoard.debugBehind`): the host is node zero among the debug ports and the core is node one.

## The host's end

`messageBridge` is a node a host program drives through registers, a cell a register access. `messageBridgeOver` is the same thing over a board's values and pulses.

| Register | Access | What it is |
| --- | --- | --- |
| `send_cell` | written | The cell to send next. |
| `send`, `send_last` | pulses | Send `send_cell`, with more of the message to come, or as its last. |
| `send_ready` | read | The last cell sent has gone and another may be sent. |
| `arrived`, `arrived_last`, `arrived_cell` | read | A cell of an arriving message is waiting, whether it is the last, and the cell. |
| `take` | pulse | The waiting cell has been read; let the next come. |

The Mandelbrot design has no bridge. Its host starts the program with a pulse and reads counters; see [host and debug port](debug.md).

## What routing costs

### The grid in a routed build

Measured on a placed and routed build of the Mandelbrot example for the KV260 of 2026-12-11, with LUTs counted by the name of the signal each drives. In that build the farm was one node, so the grid had 19 nodes; the routers are the same as they are now. The grid took 10,000 LUTs.

| Part of the grid | LUTs | Share |
| --- | ---: | ---: |
| Output multiplexers: choosing which input's beat an output carries | 4,056 | 41% |
| Input buffers: the `Both` stage | 2,645 | 26% |
| Deciding: `choose` and the merges' turns | 2,255 | 23% |
| Handshake | 958 | 10% |
| The grid | 10,000 |  |

That grid had 81 router inputs, 123 LUTs each. Only 19 of them belonged to a node: the rest were the links between routers. It came to about 526 LUTs a node. The grid of 22 nodes above has 98 router inputs; its LUTs have not been counted apart from the rest of the design.

### Router shapes, synthesised alone

Routing alone, with stub nodes that are wires, synthesised out of context at a 6 ns clock and not placed (2026-12-11).

| Shape | LUTs a node | Flip-flops a node |
| --- | ---: | ---: |
| Grid, 16 nodes, one to a router | 500 | 310 |
| Grid, 64 nodes, one to a router | 655 | 352 |
| Grid, 64 nodes, four to a router | 313 | 139 |
| Grid, 64 nodes, eight to a router | 360 | 108 |
| Grid, 64 nodes, sixteen to a router | 456 | 96 |

One node to a router is the dearest shape, because every node then pays for a whole router's links to its neighbours.

### A leaf group

A leaf costs far less than a grid node and gives up its own path to every other node in return. The one measurement of a leaf group alone is of a sketch made before `messageLeaves` was written (the same synthesis, 2026-12-11): 15 to 16 LUTs and 36 to 45 flip-flops a leaf, with a `Forward` stage a leaf and one merge. `messageLeaves` has in addition the register for the free leaf and, above eight leaves, the second step of the merge. The farm of 104 lanes in four groups, synthesised whole, is on [lanes and the farm](lanes.md#area).
