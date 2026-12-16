/// Cores of one kind on a grid with a placing unit, and a way for the
/// parent to start the program's first thread. What else is among the
/// messages, what serves the cores' ports and when the work is finished
/// are the design's.
module Warp11.Forth.Cluster

open Warp11
open Warp11.Forth.Ports
open Warp11.Forth.Layer

/// A node for whoever starts a program: messages in from the parent, none
/// taken.
let starterNode (cellWidth: int) (nodeBits: int) =
    defModule
        "ForthStarter"
        (fun p -> (messagePorts p "network" cellWidth nodeBits, streamInputPortsAs p "send" (messageLayout cellWidth)))
        (fun (network, send) ->
            streamSource send |> streamSink network.leaving
            lit 1UL 1 ==> (streamSource network.arriving).ready)

type Cluster<'ports> =
    { cores: ForthCore<'ports> list
      /// Where a thread is started to have it placed on whichever core is
      /// least busy: what a design wires to a kind's destination.
      workers: Expr
      /// Each core's answers, always taken.
      answers: Stream<Expr list> list
      /// A core is answering this cycle.
      answering: Expr
      /// A thread overran a stack and was stopped. Stays up.
      fault: Expr
      /// A message was for a node or a thread that is not there. Stays up.
      undelivered: Expr }

/// `cores` cores of `kind` running `program`, a placing unit and `others`
/// on a grid. `start` starts a thread at `entry`, a cell, on the first
/// core. `answerOf` is where the kind's ports have a core's answers.
let cluster
    (build: ForthBuild)
    (kind: ForthKind<'ports>)
    (program: ForthProgram)
    (cores: int)
    (answerOf: 'ports -> StreamOutputPorts<Expr list>)
    (others: MessagePorts list)
    (start: Expr)
    (entry: Expr)
    : Cluster<'ports> =
    let cellWidth = kind.kind.cellWidth
    let all = [ for at in 0 .. cores - 1 -> forthCore build kind program |> instanceNamed $"core_%d{at}" ]
    let placing = Placer.placer cellWidth build.nodeBits cores build.threads |> instanceNamed "placing"
    let starter, send = starterNode cellWidth build.nodeBits |> instanceNamed "starter"

    for core, wired in List.zip all placing.cores do
        core.address ==> wired
        core.reports |> Option.iter (fun reports -> placing.reports ==> reports)

    let grid = messageGrid "grid" 4 1 (starter :: placing.messages :: others @ [ for core in all -> core.messages ])

    // The start: two beats to the first core's thread creator.
    let sending = reg "start_sending" 2
    let beats = wireBit "start_beats"
    bnot (eq sending 0UL) ==> beats
    let packed = send.layout.pack send.payload
    beats ==> send.valid
    mux (eq sending 1UL) all[0].address entry ==> packed[0]
    eq sending 2UL ==> packed[1]

    ifElse
        [ start, (fun () -> 1UL ==> sending)
          beats &&& send.ready, (fun () -> mux (eq sending 2UL) (lit 0UL 2) (lit 2UL 2) ==> sending) ]

    let answers = [ for core in all -> streamOfOutputPorts (answerOf core.ports) ]

    for answer in answers do
        lit 1UL 1 ==> answer.ready

    let answering = wireBit "program_answering"
    (answers |> List.map (fun answer -> answer.valid) |> List.reduce (|||)) ==> answering

    { cores = all
      workers = placing.address
      answers = answers
      answering = answering
      fault = all |> List.map (fun core -> core.fault) |> List.reduce (|||)
      undelivered = all |> List.fold (fun any core -> any ||| core.undelivered) grid.undelivered }
