/// A core with the debug port on a board, its host the REPL: the bridge's
/// controls are the board's values and pulses, so the host reaches them
/// however the board says and the register map comes from the build.
module Warp11.Forth.OnBoard

open Warp11
open Warp11.Messages
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer

/// What the design asks of its host.
type ReplIo =
    { controls: MessageBridgeControls
      sendReady: Expr -> unit
      arrived: Expr -> unit
      arrivedLast: Expr -> unit
      arrivedCell: Expr -> unit
      fault: Expr -> unit }

let private cellWidth = 16

/// The names the host's end is reached by.
let private names = {| sendCell = "send_cell"; send = "send"; sendLast = "send_last"; take = "take"; sendReady = "send_ready"; arrived = "arrived"; arrivedLast = "arrived_last"; arrivedCell = "arrived_cell" |}

/// The core's kind: no ports of its own.
let replKind (depths: StackDepths) = forthKind "ForthOnBoard" cellWidth depths (fun _ -> ())

/// What the core is built running; everything else is typed.
let replSource = ": main ;"

/// A core of `build` and `depths` behind the host's bridge, wired straight
/// to it: the host is node zero among the debug ports and the core node one.
let replDesign (build: ForthBuild) (depths: StackDepths) : BoardTop.Design =
    let kind = replKind depths
    let program = compile kind.kind replSource

    BoardTop.design
        "ForthRepl"
        (fun n ->
            { controls =
                { sendCell = n.valueIn (names.sendCell, unsignedInt cellWidth)
                  send = n.pulseIn names.send
                  sendLast = n.pulseIn names.sendLast
                  take = n.pulseIn names.take }
              sendReady = n.valueOut (names.sendReady, unsignedInt 1)
              arrived = n.valueOut (names.arrived, unsignedInt 1)
              arrivedLast = n.valueOut (names.arrivedLast, unsignedInt 1)
              arrivedCell = n.valueOut (names.arrivedCell, unsignedInt cellWidth)
              fault = n.valueOut ("fault", unsignedInt 1) })
        (fun io ->
            let core = forthCore build kind program |> instanceNamed "core"
            io.fault core.fault
            lit 0UL build.nodeBits ==> core.messages.node
            let arriving = core.messages.arriving.layout.pack core.messages.arriving.payload
            lit 0UL 1 ==> core.messages.arriving.valid
            lit 0UL cellWidth ==> arriving[0]
            lit 0UL 1 ==> arriving[1]
            lit 1UL 1 ==> (streamOfOutputPorts core.messages.leaving).ready

            match core.breaking, core.freeze with
            | Some breaking, Some freeze -> breaking ==> freeze
            | _ -> ()

            match core.debug with
            | Some debug ->
                lit 1UL build.nodeBits ==> debug.node
                let toCore, status = streamOfOutputPorts debug.leaving |> messageBridgeOver io.controls cellWidth
                toCore |> streamToInputPorts debug.arriving
                io.sendReady status.sendReady
                io.arrived status.arrived
                io.arrivedLast status.arrivedLast
                io.arrivedCell status.arrivedCell
            | None -> failwith "replDesign: the build has no debug port")

/// The bridge's registers as a board top laid them.
let bridgeRegs (top: BoardTop.BoardTop) : MessageBridgeRegs =
    let entry (name: string) =
        match top.registers |> List.tryFind (fst >> (=) name) with
        | Some(_, entry) -> entry
        | None -> failwith $"'{top.name}' has no register called '{name}'"

    { sendCell = entry names.sendCell
      send = entry names.send
      sendLast = entry names.sendLast
      take = entry names.take
      sendReady = entry names.sendReady
      arrived = entry names.arrived
      arrivedLast = entry names.arrivedLast
      arrivedCell = entry names.arrivedCell }

/// The session and console at a `replDesign` reached through `client`.
let replConsole (client: AxiLiteClient) (top: BoardTop.BoardTop) (build: ForthBuild) (depths: StackDepths) : Repl.Console =
    let link = Repl.DebugLink(Repl.MessageLink(client, bridgeRegs top))
    let address (node: int) = uint64 node <<< (cellWidth - build.nodeBits)
    let session = Repl.Session(link, (replKind depths).kind, build, replSource, address 1, address 0, 0)
    Repl.Console(link, [ session ])

/// The REPL design as built for one board: the board, and the sizes the
/// application states for it.
type ReplOn =
    { board: Board
      build: ForthBuild
      depths: StackDepths }

let private replDepths = { data = 15; returns = 15; mailbox = 7; message = 4; outgoing = 128; incoming = 2 }

/// The boards the REPL design is built for, by the name typed.
let replBoards: (string * ReplOn) list =
    [ "icebreaker",
      { board = iceBreakerAt 12_000_000
        build = { ForthBuild.allBlock 16 with debug = true; codeWords = 256 }
        depths = replDepths }
      "kv260",
      { board = kv260
        build = { ForthBuild.allBlock 64 with debug = true; codeWords = 1024 }
        depths = replDepths } ]

let replOn (name: string) : ReplOn =
    match replBoards |> List.tryFind (fst >> (=) name) with
    | Some(_, on) -> on
    | None ->
        let known = replBoards |> List.map fst |> String.concat ", "
        failwith $"the REPL design is not built for '{name}'; it is for {known}"

/// The design on its board, the bridge behind the board's registers.
let replTop (on: ReplOn) : BoardTop.BoardTop = BoardTop.boardTop on.board viaRegisters (replDesign on.build on.depths)

/// The console at a board's design reached through `client`.
let replConsoleOn (client: AxiLiteClient) (on: ReplOn) : Repl.Console = replConsole client (replTop on) on.build on.depths
