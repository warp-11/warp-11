/// What stands on a core's ports while the twin alone runs a program:
/// streams that stall, units that take as long as they like, memory.
module Warp11.Forth.Bench

open Warp11
open Warp11.Forth.Instructions
open Warp11.Forth.Ports
open Warp11.Forth.Twin

/// How the outside behaves.
type Manner =
    /// Always ready, always answering in the cycle it is asked.
    | Prompt
    /// Stalling at random, from this seed.
    | Stalling of seed: int

/// A unit behind a socket: its result, as the port's own bits.
type Served = uint64 list -> uint64

type private Pending = { result: uint64; wait: int }

type Bench(kind: ForthKind, manner: Manner, feeds: (string * uint64 list list) list, served: (string * Served) list) =
    let random =
        match manner with
        | Stalling seed -> Some(System.Random seed)
        | Prompt -> None

    let chance () = random |> Option.forall (fun r -> r.Next 3 <> 0)
    let delay () = random |> Option.map (fun r -> r.Next 4) |> Option.defaultValue 0

    let queues = System.Collections.Generic.Dictionary<string, uint64 list list>()
    let offered = System.Collections.Generic.Dictionary<string, bool>()
    let ready = System.Collections.Generic.Dictionary<string, bool>()
    let prompt = System.Collections.Generic.Dictionary<string, bool>()
    let pending = System.Collections.Generic.Dictionary<string, Pending>()
    let collected = System.Collections.Generic.Dictionary<string, ResizeArray<uint64 list>>()
    let memories = System.Collections.Generic.Dictionary<string, uint64[]>()

    do
        for port in kind.ports do
            match port with
            | StreamIn(name, _) -> queues[name] <- feeds |> List.tryFind (fst >> (=) name) |> Option.map snd |> Option.defaultValue []
            | StreamOut(name, _)
            | Runs(name, _, _, _) -> collected[name] <- ResizeArray()
            | Window(name, words, _, _)
            | OwnWindow(name, words, _, _) -> memories[name] <- Array.zeroCreate words
            | OwnCells(words, _) -> memories[ownCells] <- Array.zeroCreate words
            | Destination _ -> ()
            | Socket _ -> ()

    let serve (port: string) (operands: uint64 list) =
        match memories.TryGetValue port with
        | true, memory -> memory[int operands.Head % memory.Length]
        | _ ->
            match served |> List.tryFind (fst >> (=) port) with
            | Some(_, unit) -> unit operands
            | None -> failwith $"the bench has nothing behind socket '{port}'"

    /// Roll this cycle's readiness. Before anything is asked.
    member _.Prepare() =
        for port in kind.ports do
            let name = portName port

            match port with
            | StreamIn _ -> offered[name] <- (offered.TryGetValue name |> snd || chance ()) && not queues[name].IsEmpty
            | _ ->
                ready[name] <- chance ()
                prompt[name] <- chance ()

    /// A stream in this cycle: whether a beat is offered, and its fields.
    member _.Offered(port: string) : bool * uint64 list =
        if offered[port] then true, queues[port].Head else false, []

    /// Whether a stream out, a socket's request or a window's write is
    /// accepted this cycle.
    member _.Ready(port: string) = ready[port]

    /// What the outside does about what the core drives.
    member _.Answer(drive: Drive) : Answer =
        match drive with
        | Quiet -> quietAnswer
        | Receiving -> failwith "a message needs a layer; the twin alone has nobody to send to"
        | Taking(port, _) ->
            { complete = offered[port]
              accepted = false
              result = 0UL; more = false }
        | Offering(port, _)
        | Writing(port, _, _) ->
            { complete = ready[port]
              accepted = false
              result = 0UL; more = false }
        | Asking(port, operands, requesting) ->
            let accepted = requesting && ready[port]

            match pending.TryGetValue port with
            | true, waiting when waiting.wait = 0 ->
                { complete = true
                  accepted = false
                  result = waiting.result; more = false }
            | true, _ ->
                { complete = false
                  accepted = false
                  result = 0UL; more = false }
            | _ when accepted && prompt[port] ->
                { complete = true
                  accepted = true
                  result = serve port operands; more = false }
            | _ ->
                { complete = false
                  accepted = accepted
                  result = 0UL; more = false }

    /// The field a `Taking` reads, once the answer says it is there.
    member _.Field(port: string, field: int) = queues[port].Head[field]

    /// End the cycle: what was taken leaves, what was offered arrives.
    member _.Commit(drive: Drive, answer: Answer) =
        for port in List.ofSeq pending.Keys do
            let waiting = pending[port]
            if waiting.wait > 0 then pending[port] <- { waiting with wait = waiting.wait - 1 }

        match drive with
        | Taking(port, true) when answer.complete ->
            queues[port] <- queues[port].Tail
            offered[port] <- false
        | Offering(port, fields) when answer.complete -> collected[port].Add fields
        | Writing(port, index, word) when answer.complete ->
            let memory = memories[port]
            memory[int index % memory.Length] <- word
        | Asking(port, operands, _) ->
            if answer.complete then
                pending.Remove port |> ignore
            elif answer.accepted then
                pending[port] <- { result = serve port operands; wait = delay () }
        | _ -> ()

    /// Every beat a stream out has delivered.
    member _.Delivered(port: string) : uint64 list list = List.ofSeq collected[port]

    /// Beats a stream in has yet to hand over.
    member _.Remaining(port: string) = queues[port].Length

    member _.Memory(window: string) : uint64[] = memories[window]

/// The field a `Taking` is about, from the instruction at `pc`.
let private takenField (twin: Twin) (state: TwinState) =
    match twin.program.instructions[state.pc] with
    | External e ->
        match twin.operations[e.index] with
        | TakeField(_, field, _) -> field
        | _ -> 0
    | _ -> 0

let private answerFor (twin: Twin) (bench: Bench) (state: TwinState) (drive: Drive) =
    let answer = bench.Answer drive

    match drive with
    | Taking(port, _) when answer.complete -> { answer with result = bench.Field(port, takenField twin state); more = false }
    | _ -> answer

/// How a run ended.
type Run = { cycles: int }

/// Run the twin alone until `finished`, or `limit` cycles.
let runTwin (twin: Twin) (bench: Bench) (limit: int) (finished: Bench -> bool) : Run =
    let rec go (state: TwinState) (cycle: int) =
        if finished bench || cycle >= limit then
            { cycles = cycle }
        else
            bench.Prepare()
            let drive = Twin.drive twin state
            let answer = answerFor twin bench state drive
            bench.Commit(drive, answer)
            go (step twin state answer) (cycle + 1)

    go (start twin) 0
