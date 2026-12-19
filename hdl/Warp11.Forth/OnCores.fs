/// A model on several Forth cores, whatever the model: the cores on a grid
/// for the program's messages, their debug ports on a second with the
/// host's bridge, and the first core's variables where the host reaches
/// them. What a core has beside it is the model's.
module Warp11.Forth.OnCores

open Warp11
open Warp11.Messages
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer

/// A node that is nothing but its ports: the host's end of the debug
/// ports' own grid.
let private hostTap (cellWidth: int) (nodeBits: int) =
    defModule
        "ForthHostTap"
        (fun p ->
            (messagePorts p "network" cellWidth nodeBits,
             streamInputPortsAs p "send" (messageLayout cellWidth),
             streamOutputPortsAs p "receive" (messageLayout cellWidth)))
        (fun (network, send, receive) ->
            streamSource send |> streamSink network.leaving
            streamSource network.arriving |> streamSink receive)

type private CoresIo =
    { debug: OnBoard.ReplIo
      variables: OnBoard.VariablesIo
      undelivered: Expr -> unit }

/// Columns of a grid of so many cores.
let columnsFor (cores: int) : int = max 1 (min 4 cores)

/// What connects a model's nodes. No node and no program can tell which.
type Network =
    /// Routers in rows and columns.
    | Grid
    /// A ring, each node with a queue for what is going past it.
    | Ring of MessageRingBuild

/// Beats of the longest message a core sends: sixteen cells and where they
/// go.
let longestMessage = Warp11.Forth.Ports.messageCellsMost + 1

/// Beats a ring's node holds of what is going past it, for messages of
/// `longest` beats: two of them and a little over, in a power of two, and
/// 64 at least. Up to 64 the queue is LUT memory; past it, block RAM.
let waitingFor (longest: int) : int =
    let rec fit (size: int) = if size >= 2 * longest + 11 then size else fit (2 * size)
    fit 64

/// A ring for cores: a queue a node for what is going past, and a core
/// takes its own messages as fast as it is able.
let ringOfCores = Ring { waiting = waitingFor longestMessage; taking = 0; longest = longestMessage }

/// `network` for cores whose longest message has `cells` cells: a ring's
/// queues are held to the longest message that passes.
let forMessagesOf (cells: int) (network: Network) : Network =
    match network with
    | Grid -> Grid
    | Ring build ->
        let longest = max build.longest (cells + 1)
        Ring { build with longest = longest; waiting = max build.waiting (waitingFor longest) }

/// `nodes` connected as `network` says, `perRouter` of them to a router
/// where it is a grid of `cores` cores.
let networkOf (network: Network) (name: string) (cores: int) (perRouter: int) (nodes: MessagePorts list) : MessageNetwork =
    match network with
    | Grid -> messageGrid name (columnsFor cores) perRouter nodes
    | Ring build -> messageRing name build nodes

/// `cores` of them running `source`. `connect` puts the cores' messages on
/// a grid, with whatever other nodes the model has; `serve` is handed all
/// the cores, what serves a core's window of variables, and each core in
/// turn. Nothing runs until the host starts a word.
let designOf
    (network: Network)
    (name: string)
    (cores: int)
    (build: ForthBuild)
    (kind: ForthKind<'ports>)
    (variableWords: int)
    (source: string)
    (connect: ForthCore<'ports> list -> MessageNetwork)
    (serve: ForthCore<'ports> list -> (ForthWindow -> unit) -> int -> ForthCore<'ports> -> unit)
    : BoardTop.Design =
    let program = compileWith kind.kind source (Repl.definedIn source)
    let cellWidth = kind.kind.cellWidth

    BoardTop.design
        name
        (fun n ->
            { debug = OnBoard.debugNeeds n cellWidth
              variables = OnBoard.variablesNeeds n cellWidth variableWords
              undelivered = n.valueOut ("undelivered", unsignedInt 1) })
        (fun io ->
            let all = [ for core in 0 .. cores - 1 -> forthCore build kind program |> instanceNamed $"core_%d{core}" ]
            let grid = connect all

            // The debug ports and the host's bridge, the host node zero.
            let tap, tapSend, tapReceive = hostTap cellWidth build.nodeBits |> instanceNamed "tap"
            let toTap, status = streamOfOutputPorts tapReceive |> messageBridgeOver io.debug.controls cellWidth
            toTap |> streamToInputPorts tapSend
            // The debug ports' messages are few, so on a ring they wait in
            // LUT memory.
            let debugging =
                match network with
                | Grid -> Grid
                | Ring build -> Ring { build with waiting = 64 }

            networkOf debugging "debug" cores 1 (tap :: (all |> List.choose (fun core -> core.debug))) |> ignore
            io.debug.sendReady status.sendReady
            io.debug.arrived status.arrived
            io.debug.arrivedLast status.arrivedLast
            io.debug.arrivedCell status.arrivedCell

            match all |> List.choose (fun core -> core.breaking) with
            | [] -> ()
            | breaks ->
                let breaking = wireBit "any_breaking"
                List.reduce (|||) breaks ==> breaking
                for core in all do core.freeze |> Option.iter (fun freeze -> breaking ==> freeze)

            for at, core in List.indexed all do
                let serveData (window: ForthWindow) =
                    if at = 0 then
                        OnBoard.variablesBehind io.variables program cellWidth variableWords window
                    else
                        let data = distributedMem $"data_words_%d{at}" (indexWidthOf variableWords) cellWidth
                        serveWindow window (lutReadWindow data) (memWriteWindow data)

                serve all serveData at core

            io.debug.fault (all |> List.map (fun core -> core.fault) |> List.reduce (|||))
            io.undelivered (all |> List.fold (fun any core -> any ||| core.undelivered) grid.undelivered))

/// Any core as somewhere to start a thread, in core `at`'s window of them:
/// its address, chosen by its number.
let serveCores (at: int) (all: ForthCore<'ports> list) (window: ForthWindow) =
    let addresses = [ for core in all -> core.address ]
    let cellWidth = width addresses.Head

    serveReadWindow
        window
        { words = all.Length
          wordWidth = cellWidth
          read =
            fun requests ->
                requests
                |> streamMapTo (layout1 ("word", cellWidth)) (fun index ->
                    let wanted = wire $"cores_asked_%d{at}" (indexWidthOf all.Length)
                    index ==> wanted
                    selectIndexed wanted addresses) }

/// The console at such a design reached through `client`: a session a
/// core, the first core's first, which is the observer's.
let consoleOf (client: AxiLiteClient) (top: BoardTop.BoardTop) (cores: int) (build: ForthBuild) (kind: Warp11.Forth.Ports.ForthKind) (source: string) : Repl.Console =
    let link = Repl.DebugLink(Repl.MessageLink(client, OnBoard.bridgeRegs top))
    let address (node: int) = uint64 node <<< (kind.cellWidth - build.nodeBits)
    let laid = Repl.definedIn source

    Repl.Console(link, [ for core in 0 .. cores - 1 -> Repl.Session(link, kind, build, source, laid, address (core + 1), address 0, core) ])
