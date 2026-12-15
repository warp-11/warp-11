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

/// What any design with a debug port asks of its host for it, under the
/// names `bridgeRegs` finds them by; `fault` is the design's own.
let debugNeeds (n: BoardTop.Needs) (cellWidth: int) : ReplIo =
    { controls =
        { sendCell = n.valueIn (names.sendCell, unsignedInt cellWidth)
          send = n.pulseIn names.send
          sendLast = n.pulseIn names.sendLast
          take = n.pulseIn names.take }
      sendReady = n.valueOut (names.sendReady, unsignedInt 1)
      arrived = n.valueOut (names.arrived, unsignedInt 1)
      arrivedLast = n.valueOut (names.arrivedLast, unsignedInt 1)
      arrivedCell = n.valueOut (names.arrivedCell, unsignedInt cellWidth)
      fault = n.valueOut ("fault", unsignedInt 1) }

/// A core's debug port behind the host's bridge, wired straight to it:
/// the host is node zero among the debug ports and the core node one, and
/// a break of the core's freezes it where its freeze setting is on.
let debugBehind (io: ReplIo) (build: ForthBuild) (cellWidth: int) (core: ForthCore<'ports>) =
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
    | None -> failwith "a debug port behind the host's bridge: the build has no debug port"

/// What a design asks of its host so that the host can read and set the
/// program's variables while the core runs.
type VariablesIo =
    { /// Which word of the variables the host means.
      at: Expr
      /// The word the host writes there, when it pulses `write`.
      word: Expr
      write: Expr
      /// The word that is there now.
      read: Expr -> unit }

let private variableNames = {| at = "variable_at"; word = "variable_word"; write = "variable_write"; read = "variable_read" |}

let variablesNeeds (n: BoardTop.Needs) (cellWidth: int) (words: int) : VariablesIo =
    { at = n.valueIn (variableNames.at, unsignedInt (indexWidthOf words))
      word = n.valueIn (variableNames.word, unsignedInt cellWidth)
      write = n.pulseIn variableNames.write
      read = n.valueOut (variableNames.read, unsignedInt cellWidth) }

/// A program's variables in a memory the core reaches as its `data`
/// window and the host reaches by registers. Each starts as the program
/// says. A write of the host's goes first, and the core's waits a cycle.
let variablesBehind (io: VariablesIo) (program: ForthProgram) (cellWidth: int) (words: int) (window: ForthWindow) =
    let starts = Array.zeroCreate (1 <<< indexWidthOf words)

    for _, index, start in program.variables do
        starts[index] <- start

    let memory = preloadedDistributedMem "variable_words" (indexWidthOf words) cellWidth starts
    window.read |> Option.iter (fun socket -> serveSocket socket (lutReadWindow memory).read)

    match window.write with
    | Some ports ->
        let beats = streamOfOutputPorts ports
        let index, word = beats.payload
        bnot io.write ==> beats.ready
        memWrite memory (mux io.write io.at index) (mux io.write io.word word) (io.write ||| beats.valid)
    | None -> memWrite memory io.at io.word io.write

    io.read (memRead memory io.at)

/// The host's end of `variablesBehind`, through `client`: a word read,
/// and a word set.
let variablesReach (client: AxiLiteClient) (top: BoardTop.BoardTop) : (int -> uint64) * (int -> uint64 -> unit) =
    let entry (name: string) =
        match top.registers |> List.tryFind (fst >> (=) name) with
        | Some(_, entry) -> entry
        | None -> failwith $"'{top.name}' has no register called '{name}'"

    let at, word, write, read = entry variableNames.at, entry variableNames.word, entry variableNames.write, entry variableNames.read

    let pulse =
        match write.kind with
        | PulseBit bit -> 1UL <<< bit
        | _ -> failwith $"'{write.name}' is not a pulse"

    let get (index: int) =
        client.write32 at.offset (uint64 index)

        match read.kind with
        | RoField(low, bits) -> (client.read32 read.offset >>> low) &&& ((1UL <<< bits) - 1UL)
        | _ -> failwith $"'{read.name}' is not a field the design drives"

    let set (index: int) (value: uint64) =
        client.write32 at.offset (uint64 index)
        client.write32 word.offset value
        client.write32 write.offset pulse

    get, set

/// A core of `build` and `depths` running `source`, behind the host's
/// bridge and wired straight to it: the host is node zero among the debug
/// ports and the core node one.
let replDesignOf (source: string) (build: ForthBuild) (depths: StackDepths) : BoardTop.Design =
    let kind = replKind depths
    let program = compile kind.kind source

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

/// The same core built running nothing: everything else is typed.
let replDesign (build: ForthBuild) (depths: StackDepths) : BoardTop.Design = replDesignOf replSource build depths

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

/// The session and console at a design whose one core has its debug port
/// behind the host's bridge (`debugBehind`), reached through `client`:
/// a core of `kind` and `build`, built running `source`.
let debugConsoleLaid (client: AxiLiteClient) (top: BoardTop.BoardTop) (kind: ForthKind) (build: ForthBuild) (source: string) (laid: string list) : Repl.Console =
    let link = Repl.DebugLink(Repl.MessageLink(client, bridgeRegs top))
    let address (node: int) = uint64 node <<< (kind.cellWidth - build.nodeBits)
    let session = Repl.Session(link, kind, build, source, laid, address 1, address 0, 0)
    Repl.Console(link, [ session ])

/// As `debugConsoleLaid`, for a core built with what `main` reaches and
/// no more.
let debugConsole (client: AxiLiteClient) (top: BoardTop.BoardTop) (kind: ForthKind) (build: ForthBuild) (source: string) : Repl.Console =
    debugConsoleLaid client top kind build source []

/// The session and console at a `replDesign` reached through `client`.
let replConsole (client: AxiLiteClient) (top: BoardTop.BoardTop) (build: ForthBuild) (depths: StackDepths) : Repl.Console =
    debugConsole client top (replKind depths).kind build replSource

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
