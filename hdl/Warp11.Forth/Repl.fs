/// The host's side of the debug port: messages through the bridge's
/// registers, and a session that compiles what is typed, appends it to a
/// running core's code and runs it on one thread kept for the purpose.
module Warp11.Forth.Repl

open Warp11
open Warp11.Forth.Instructions
open Warp11.Forth.Ports
open Warp11.Forth.Compiler
open Warp11.Forth.Layer

/// The debug port's commands, as the cell that names each.
module Command =
    let writeCode = 1UL
    let start = 2UL
    let resume = 3UL
    let read = 4UL

/// What a core says, unasked, when a thread runs a break.
let brokeCode = 0xBUL

/// Messages to and from a design through `messageBridgeMap`.
type MessageLink(client: AxiLiteClient, regs: MessageBridgeRegs) =

    let bit (entry: RegEntry) =
        match entry.kind with
        | PulseBit at
        | RoField(at, _) -> 1UL <<< at
        | _ -> failwith $"'{entry.name}' is not one bit"

    let up (entry: RegEntry) = client.read32 entry.offset &&& bit entry <> 0UL

    let rec await (what: string) (entry: RegEntry) (tries: int) =
        if not (up entry) then
            if tries = 0 then failwith $"the design never {what}"
            await what entry (tries - 1)

    /// A message, or the start of one, is waiting to be taken.
    member _.Arrived: bool = up regs.arrived

    /// Send one message, its destination first.
    member _.Send(cells: uint64 list) =
        for at, cell in List.indexed cells do
            await "took the last cell sent" regs.sendReady 10000
            client.write32 regs.sendCell.offset cell
            let pulse = if at = cells.Length - 1 then regs.sendLast else regs.send
            client.write32 pulse.offset (bit pulse)

    /// Take one message, waiting for each of its cells.
    member _.Receive() : uint64 list =
        let rec cells (taken: uint64 list) =
            await "sent the message waited for" regs.arrived 100000
            let cell =
                match regs.arrivedCell.kind with
                | RoField(at, bits) -> (client.read32 regs.arrivedCell.offset >>> at) &&& ((1UL <<< bits) - 1UL)
                | _ -> failwith $"'{regs.arrivedCell.name}' is not a field the design drives"

            let last = up regs.arrivedLast
            client.write32 regs.take.offset (bit regs.take)
            if last then List.rev (cell :: taken) else cells (cell :: taken)

        cells []

/// A thread's break as the core reports it: the thread's name and where.
type BreakSeen = { name: uint64; pc: int }

/// The debug port's messages for one host among several cores: answers to
/// what was asked, and the breaks cores report unasked, kept apart.
type DebugLink(link: MessageLink) =
    let breaks = ResizeArray<BreakSeen>()

    let isBreak (cells: uint64 list) =
        match cells with
        | [ _; code; _; _ ] -> code = brokeCode
        | _ -> false

    let asBreak (cells: uint64 list) = { name = cells[2]; pc = int cells[3] }

    /// The cores, each as its debug address and the host's, whose freeze
    /// setting is on.
    member val Freezing = ResizeArray<uint64 * uint64>()

    member _.Send(cells: uint64 list) = link.Send cells

    /// The answer to the last command, setting aside breaks reported first.
    member _.Answer() : uint64 list =
        let rec next () =
            match link.Receive() with
            | cells when isBreak cells ->
                breaks.Add(asBreak cells)
                next ()
            | cells -> cells

        next ()

    /// A break is waiting to be taken.
    member _.Arrived: bool = breaks.Count > 0 || link.Arrived

    /// The next break `wanted` accepts, waiting for it; others are kept.
    member _.Break(wanted: BreakSeen -> bool) : BreakSeen =
        match breaks |> Seq.tryFindIndex wanted with
        | Some index ->
            let found = breaks[index]
            breaks.RemoveAt index
            found
        | None ->
            let rec next () =
                match link.Receive() with
                | cells when isBreak cells && wanted (asBreak cells) -> asBreak cells
                | cells when isBreak cells ->
                    breaks.Add(asBreak cells)
                    next ()
                | other -> failwith $"the core said %A{other} where a break was waited for"

            next ()

/// A thread as a read finds it.
type ThreadSeen =
    { pc: int
      top: uint64
      dataPointer: int
      /// The data stack cell at the index asked for.
      dataCell: uint64
      returnPointer: int
      /// The return stack cell at the index asked for.
      returnCell: uint64
      /// Parked, waiting on something outside the core or at a break.
      waiting: bool
      /// The slot holds a thread.
      alive: bool }

/// One session at a core: `source` is what the core was built running,
/// `core` and `host` their addresses among the debug ports, and `node` the
/// core's number among the messages, which its threads' names carry.
type Session(link: DebugLink, kind: ForthKind, build: ForthBuild, source: string, core: uint64, host: uint64, node: int) =
    let names = build.names kind.cellWidth
    let lineWord = "repl-line"
    let startWord = "repl-start"
    let mutable text = source
    let mutable kept: string list = []
    let mutable program = compileWith kind source []
    let held = ResizeArray<uint64>(program.instructions |> Array.map (encode >> uint64))
    let originals = System.Collections.Generic.Dictionary<int, uint64>()
    let mutable thread: int option = None

    let breakWord =
        let index = externalOperations kind |> List.findIndex ((=) Break)
        uint64 (encode (External(externalInstruction index Break)))

    let command (cells: uint64 list) = link.Send(core :: host :: cells)

    let writeWord (address: int) (word: uint64) =
        command [ Command.writeCode; uint64 address; word ]

        if address < held.Count then held[address] <- word else held.Add word

    let lay (compiled: ForthProgram) =
        if compiled.instructions.Length > build.codeWords then
            raise (ForthError $"the code is %d{compiled.instructions.Length} instructions and the core holds %d{build.codeWords}")

        for address, instruction in Array.indexed compiled.instructions do
            let word = uint64 (encode instruction)

            if address >= held.Count || (held[address] <> word && not (originals.ContainsKey address)) then
                writeWord address word

        program <- compiled

    /// Lay `word` and whatever it calls for good, after what is there.
    let keep (newText: string) (word: string option) =
        let wanted = kept @ Option.toList word
        let first = compileWith kind newText wanted
        lay first
        text <- newText
        kept <- wanted

    let addressOf (word: string) =
        match program.words |> List.tryFind (fst >> (=) word) with
        | Some(_, address) -> address
        | None -> raise (ForthError $"'{word}' is not in the core's code")

    let read (slot: int) (index: int) : ThreadSeen =
        command [ Command.read; uint64 slot; uint64 index ]

        match link.Answer() with
        | [ _; pc; top; pointer; cell; returnPointer; returnCell; state ] ->
            { pc = int pc
              top = top
              dataPointer = int pointer
              dataCell = cell
              returnPointer = int returnPointer
              returnCell = returnCell
              waiting = state &&& 1UL <> 0UL
              alive = state &&& 2UL <> 0UL }
        | other -> failwith $"the core answered a read with %A{other}"

    let slotOf (seen: BreakSeen) = (nameOfCell names seen.name).slot
    let mine (seen: BreakSeen) = (nameOfCell names seen.name).node = node

    let nextBreak () =
        let seen = link.Break mine
        slotOf seen, seen.pc

    /// A new thread, stopped at a break of the session's own, and its slot:
    /// a start says nothing back, so the thread says where it is itself.
    /// No core's freeze setting is left on meanwhile.
    let startStopped () : int =
        if not (List.contains startWord kept) then
            keep (text + $"\n: {startWord} break ;") (Some startWord)

        let stub = addressOf startWord
        let freezing = List.ofSeq link.Freezing
        for other, from in freezing do link.Send [ other; from; 9UL; 0UL ]
        command [ Command.start; uint64 stub ]
        let slot = slotOf (link.Break(fun seen -> mine seen && seen.pc = stub))
        for other, from in freezing do link.Send [ other; from; 9UL; 1UL ]
        slot

    let stackOf (slot: int) : uint64 list =
        match read slot 0 with
        | seen when seen.dataPointer = 0 -> []
        | seen -> [ for index in 2 .. seen.dataPointer -> (read slot index).dataCell ] @ [ seen.top ]

    /// Instructions in the core's code now.
    member _.CodeSize: int = program.instructions.Length

    /// Where a word starts in the core's code.
    member _.Address(word: string) : int = addressOf word

    /// A thread, with the cells of its two stacks at `index`.
    member _.Read(slot: int, index: int) : ThreadSeen = read slot index

    /// Where a word starts, laid in the core's code first when it is in
    /// the source and nothing has reached it yet.
    member _.Lay(word: string) : int =
        if not (program.words |> List.exists (fst >> (=) word)) then keep text (Some word)
        addressOf word

    /// An address as the word it is in and how far.
    member _.Where(address: int) : string =
        match program.words |> List.filter (fun (_, start) -> start <= address) |> List.sortBy snd |> List.tryLast with
        | Some(word, start) when start = address -> word
        | Some(word, start) -> $"{word}+%d{address - start}"
        | None -> string address

    /// Threads the core can hold.
    member _.Slots: int = build.slots

    /// The thread typed lines run on, once there is one.
    member _.LineThread: int option = thread

    /// Whether `address` holds a break set here.
    member _.BreakAt(address: int) : bool = originals.ContainsKey address

    /// The slot of the thread a break names, when it is this core's.
    member _.Owns(seen: BreakSeen) : int option = if mine seen then Some(slotOf seen) else None

    /// A thread's data stack, the top last.
    member _.DataStack(slot: int) : uint64 list = stackOf slot

    /// A thread's return stack, the top last.
    member _.ReturnStack(slot: int) : uint64 list =
        [ for index in 1 .. (read slot 0).returnPointer -> (read slot index).returnCell ]

    /// Lay `word` in the core's code and start a thread there. Returns its
    /// slot.
    member _.Start(word: string) : int =
        if not (List.contains word kept) then keep text (Some word)
        let slot = startStopped ()
        command [ Command.resume; uint64 slot; uint64 (addressOf word) ]
        slot

    /// Keep a thread from running, from its next turn.
    member _.Stop(slot: int) = command [ 5UL; uint64 slot ]

    /// Let a stopped thread run.
    member _.Resume(slot: int) = command [ 6UL; uint64 slot ]

    /// Let a stopped thread run one instruction.
    member _.Step(slot: int) = command [ 7UL; uint64 slot ]

    /// Stop whichever thread next reaches `address`.
    member _.SetBreak(address: int) =
        if not (originals.ContainsKey address) then
            originals[address] <- held[address]
            writeWord address breakWord

    /// Take the break at `address` away.
    member _.ClearBreak(address: int) =
        match originals.TryGetValue address with
        | true, original ->
            originals.Remove address |> ignore
            writeWord address original
        | _ -> ()

    /// Wait for a thread to run a break: its slot and where.
    member _.AwaitBreak() : int * int = nextBreak ()

    /// Let a thread stopped at a break go on: at one set here, running
    /// the instruction the break stands in for; at a `break` of the
    /// program's own, from the instruction after it.
    member _.Continue(slot: int) =
        let at = (read slot 0).pc

        match originals.TryGetValue at with
        | true, original -> command [ 8UL; uint64 slot; original ]
        | _ when held[at] = breakWord -> command [ Command.resume; uint64 slot; uint64 (at + 1) ]
        | _ -> command [ 8UL; uint64 slot; held[at] ]

    /// Whether a break anywhere stops every thread of this core.
    member _.Freeze(on: bool) =
        link.Freezing.Remove((core, host)) |> ignore
        if on then link.Freezing.Add((core, host))
        command [ 9UL; (if on then 1UL else 0UL) ]

    /// Let a frozen core run.
    member _.Unfreeze() = command [ 10UL ]

    /// The session thread's stack, the top last.
    member _.Stack() : uint64 list =
        match thread with
        | None -> []
        | Some slot -> stackOf slot

    /// Compile and run one line. A line that begins with `:` is a
    /// definition and is kept; any other runs on the session's thread,
    /// whose stack is kept from line to line, and its code is overwritten
    /// by the next. Returns that stack. A line whose thread reaches a break
    /// set here is an error that says where; continuing the thread lets
    /// the line finish.
    member this.Line(line: string) : uint64 list =
        let words = line.Split([| ' '; '\t' |], System.StringSplitOptions.RemoveEmptyEntries)

        if words.Length >= 2 && words[0] = ":" then
            keep (text + "\n" + line) (Some(words[1].ToLowerInvariant()))
            this.Stack()
        else
            let slot = thread |> Option.defaultWith startStopped
            thread <- Some slot
            let withLine = text + $"\n: {lineWord} {line} break ;"
            let first = compileWith kind withLine (kept @ [ lineWord ])
            let after = first.words |> List.map fst |> List.skipWhile ((<>) lineWord) |> List.tail
            kept <- kept @ after
            lay (if after.IsEmpty then first else compileWith kind withLine (kept @ [ lineWord ]))
            command [ Command.resume; uint64 slot; uint64 (addressOf lineWord) ]
            let seen = link.Break(fun seen -> mine seen && slotOf seen = slot)
            let stoppedAt = if originals.ContainsKey seen.pc then Some seen.pc else None

            match stoppedAt with
            | Some pc -> raise (ForthError $"the line's thread, %d{slot}, stopped at the break at {this.Where pc}")
            | None -> this.Stack()

/// The debugger's commands as typed: a line that begins with `/`. Nothing
/// here is compiled or costs a core an instruction. With several cores one
/// is current, and typed lines and commands are for it.
type Console(link: DebugLink, sessions: Session list) =
    let mutable current = 0
    let mutable last: (int * int) option = None
    let several = sessions.Length > 1
    let thread (core: int) (slot: int) = if several then $"core %d{core} thread %d{slot}" else $"thread %d{slot}"

    let told (seen: BreakSeen) : string =
        match sessions |> List.indexed |> List.tryPick (fun (core, session) -> session.Owns seen |> Option.map (fun slot -> core, session, slot)) with
        | Some(core, session, slot) ->
            last <- Some(core, slot)

            if session.LineThread = Some slot && not (session.BreakAt seen.pc) then
                $"{thread core slot}: the typed line finished"
            else
                $"{thread core slot} stopped at {session.Where seen.pc}"
        | None -> $"a thread of no core here, named %d{seen.name}, stopped at %d{seen.pc}"

    let number (what: string) (text: string) : int =
        match System.Int32.TryParse text with
        | true, value when value >= 0 -> value
        | _ -> raise (ForthError $"'{text}' is not a {what}")

    let place (session: Session) (words: string list) : int =
        match words with
        | [ word ] -> session.Lay(word.ToLowerInvariant())
        | [ word; offset ] -> session.Lay(word.ToLowerInvariant()) + number "count of instructions" offset
        | _ -> raise (ForthError "a place is a word, or a word and a count of instructions into it")

    let cells (stack: uint64 list) = if stack.IsEmpty then "empty" else stack |> List.map string |> String.concat " "

    let placed (session: Session) (slot: int) (found: ThreadSeen) =
        let state = if found.waiting then ", waiting" else ""

        if session.LineThread = Some slot && found.waiting && not (session.BreakAt found.pc) then
            $"{thread current slot}, waiting for a typed line"
        else
            $"{thread current slot} at {session.Where found.pc}{state}"

    let seen (session: Session) (slot: int) : string list =
        if slot >= session.Slots then
            raise (ForthError $"the core holds %d{session.Slots} threads, in slots from 0")

        match session.Read(slot, 0) with
        | found when found.alive ->
            [ placed session slot found
              $"  data stack: {cells (session.DataStack slot)}"
              $"  return stack: {cells (session.ReturnStack slot)}" ]
        | _ -> [ $"{thread current slot} is not there: the slot is empty" ]

    /// The session typed lines go to.
    member _.Session: Session = sessions[current]

    /// Breaks reported since the last command, each as a line.
    member _.Events() : string list =
        [ while link.Arrived do
              yield told (link.Break(fun _ -> true)) ]

    /// Run one command. Returns what to print.
    member _.Run(line: string) : string list =
        let slotOf = number "thread's slot"
        let session = sessions[current]

        match line.Split([| ' '; '\t' |], System.StringSplitOptions.RemoveEmptyEntries) |> List.ofArray with
        | [ "/core"; core ] ->
            match number "core" core with
            | core when core < sessions.Length ->
                current <- core
                []
            | _ -> raise (ForthError $"there are %d{sessions.Length} cores, numbered from 0")
        | [ "/start"; word ] -> [ thread current (session.Start(word.ToLowerInvariant())) ]
        | [ "/stop"; slot ] ->
            session.Stop(slotOf slot)
            []
        | [ "/resume"; slot ] ->
            session.Resume(slotOf slot)
            []
        | "/step" :: slot :: count when count.Length <= 1 ->
            for _ in 1 .. (count |> List.tryHead |> Option.map (number "count of instructions") |> Option.defaultValue 1) do
                session.Step(slotOf slot)

            seen session (slotOf slot)
        | [ "/read"; slot ] -> seen session (slotOf slot)
        | "/break" :: where ->
            let address = place session where
            session.SetBreak address
            [ $"break at {session.Where address}" ]
        | "/clear" :: where ->
            session.ClearBreak(place session where)
            []
        | [ "/threads" ] ->
            match [ for slot in 0 .. session.Slots - 1 -> slot, session.Read(slot, 0) ] |> List.filter (fun (_, found) -> found.alive) with
            | [] -> [ "no threads" ]
            | alive -> [ for slot, found in alive -> placed session slot found ]
        | [ "/wait" ] ->
            let until = System.DateTime.UtcNow.AddSeconds 5.0

            let rec poll () =
                if link.Arrived then [ told (link.Break(fun _ -> true)) ]
                elif System.DateTime.UtcNow > until then [ "no thread reached a break in five seconds" ]
                else poll ()

            poll ()
        | [ "/continue" ] ->
            match last with
            | Some(core, slot) ->
                sessions[core].Continue slot
                []
            | None -> raise (ForthError "no thread has stopped at a break yet; say which slot")
        | [ "/continue"; slot ] ->
            session.Continue(slotOf slot)
            []
        | [ "/freeze"; "on" ] ->
            for each in sessions do each.Freeze true
            []
        | [ "/freeze"; "off" ] ->
            for each in sessions do each.Freeze false
            []
        | [ "/release" ] ->
            for each in sessions do each.Unfreeze()
            []
        | _ ->
            [ "commands: /core n, /threads, /start word, /stop n, /resume n, /step n [count], /read n, /break word [count],"
              "  /clear word [count], /wait, /continue [n], /freeze on|off, /release" ]
