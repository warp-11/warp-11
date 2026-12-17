// The Minority Game with a group of traders an actor: how many operations
// a trader's turn is when one sequence of Forth is issued to several lanes
// in step, each lane on a trader of its own. Nothing here is hardware. The
// compiler is the cores' own; each lane is the software twin, so every
// score and choice is held to the game in F#; and the cycles are counted
// by the rules under "what an instruction costs". Build Warp11.Forth first.
//   dotnet fsi minority-group.fsx <traders> <cores> <rounds>
#r "../bin/Debug/net10.0/Warp11.dll"
#r "../bin/Debug/net10.0/Warp11.Forth.dll"
open Warp11
open Warp11.Forth
open Warp11.Forth.Instructions
open Warp11.Forth.Ports
open Warp11.Forth.Twin
open Warp11.Forth.Layer
open Warp11.Forth.Compiler
open Warp11.Forth.Minority

let traders = int fsi.CommandLineArgs[1]
let cores = int fsi.CommandLineArgs[2]
let rounds = int fsi.CommandLineArgs[3]

// ---- the two programs ------------------------------------------------------

/// The trader as it is, its turn's last line (the message with its choice)
/// left out: the group's actor adds the choices up instead.
let asItIs = traderSource.Replace("  with choice own@ boss own@ send ;\n\n: tell-score", " ;\n\n: tell-score")
if asItIs = traderSource then failwith "the trader's last line is not where it was"

/// The same rule written for a group. What every trader is told is worked
/// out once, by the actor, and handed to `turn`; the five strategies are
/// written out; and `chosen` is a strategy's bit, so that what it says is
/// an `and`.
let forAGroup =
    let each = [ 0 .. strategies - 1 ]
    let scores = each |> List.map (fun k -> $"own score{k}") |> String.concat "  "
    let credits = each |> List.map (fun k -> $"  score{k} own@ over 1 and + dup score{k} own!  %d{1 <<< k} weigh  2/") |> String.concat "\n"

    $"""
$%x{stride} constant stride

own table                    \ where its strategies start in `says`
own score                    \ rounds this trader was in the minority
own choice                   \ what it last chose
own chosen                   \ the strategy it is using, as a bit
own seed                     \ its random generator
{scores}
own best                     \ scratch: the highest strategy score seen
own ties                     \ scratch: how many strategies share it

: first-of ( n -- flag )  seed own@ stride + dup seed own!  scramble swap scale 0= ;

: weigh ( score strategy -- )
  over best own@ < if 2drop else
  over best own@ = if
    nip  ties own@ 1 + dup ties own!  first-of if chosen own! else drop then
  else chosen own! best own! 1 ties own! then then ;

\ Where the round played and the next are in a trader's strategies, and
\ the side that won.
: turn ( played next won -- )
  dup choice own@ =  score own@ swap -  score own!
  1 -  rot table own@ + says@  xor        \ a bit a strategy that was right
  -1 best own!
{credits}
  drop
  table own@ + says@  chosen own@ and 0= 1 +  choice own! ;
"""

// ---- lanes in step ---------------------------------------------------------

/// What a run of `turn` over some traders came to.
type Count = { issued: int; waits: int; randomWaits: int; laneSteps: int; mix: Map<string, int> }
let nothing = { issued = 0; waits = 0; randomWaits = 0; laneSteps = 0; mix = Map.empty }
let add a b =
    { issued = a.issued + b.issued; waits = a.waits + b.waits; randomWaits = a.randomWaits + b.randomWaits; laneSteps = a.laneSteps + b.laneSteps
      mix = (a.mix, b.mix) ||> Map.fold (fun all name n -> Map.add name (n + (Map.tryFind name all |> Option.defaultValue 0)) all) }

/// Each state run to its end, all of them in step: of the lanes not done,
/// those deepest in calls and then earliest in the code have the next
/// instruction, so lanes that part at an `if` meet again after it.
///
/// What an instruction costs: a cycle to issue, and the lanes wait
///   1 for a named cell that does not follow in order, or a place on the
///     stack (as the core does: its memory answers a cycle late);
///   1 for a window read (block memory, a bank a lane);
///   2 for `scramble` and 1 for `scale`, each lane with units of its own.
let inStep (twin: Twin) (answer: Drive -> Answer) (start: TwinState[]) : TwinState[] * Count =
    let states = Array.copy start
    let mutable count = nothing
    let mutable last = -2

    while states |> Array.exists (fun state -> not state.ended) do
        let live = states |> Array.indexed |> Array.filter (fun (_, state) -> not state.ended)
        let _, lead = live |> Array.minBy (fun (_, state) -> -state.returnPointer, state.pc)
        let taking = live |> Array.filter (fun (_, state) -> state.pc = lead.pc && state.returnPointer = lead.returnPointer)

        let name, wait, random =
            match twin.program.instructions[lead.pc] with
            | Own { writes = false; place = None } -> "cell", 1, 0
            | Own { writes = false } -> "cell", (if lead.pc = last + 1 then 0 else 1), 0
            | Own _ -> "cell", 0, 0
            | External e ->
                match drive twin lead with
                | Asking("scramble", _, _) -> "random", 2, taking.Length - 1
                | Asking("scale", _, _) -> "random", 1, taking.Length - 1
                | Asking(port, _, _) -> port, 1, 0
                | other -> failwith $"%A{other} in a turn"
            | Literal _ -> "literal", 0, 0
            | Jump _ | Branch _ | Call _ -> "jump, branch, call", 0, 0
            | Compute { operation = KeepTop | TakeNext | TakeReturn } -> "stack move", 0, 0
            | Compute _ -> "arithmetic", 0, 0

        for at, state in taking do
            states[at] <- step twin state (answer (drive twin state))

        last <- lead.pc
        count <- add count { issued = 1; waits = wait; randomWaits = random; laneSteps = taking.Length; mix = Map.ofList [ name, 1 ] }

    states, count

// ---- the game played ------------------------------------------------------

type Ports = { says: ForthWindow; scramble: SocketPorts<Expr list, Expr list>; scale: SocketPorts<Expr list, Expr list> }

let kindOf (name: string) (words: int) (bits: int) =
    (forthKind name 32 { data = 47; returns = 15; mailbox = 8; message = 8; outgoing = 128; incoming = 2 } (fun k ->
        { says = k.window "says" words (unsignedInt bits) ReadOnly
          scramble = k.socket "scramble" [ "word", unsignedInt 32 ] ("scrambled", unsignedInt 32)
          scale = k.socket "scale" [ "word", unsignedInt 32; "below", unsignedInt 32 ] ("draw", unsignedInt 32) })).kind

type Version =
    { title: string
      source: string
      words: int
      bits: int
      fill: uint64[] -> Trader[] -> unit
      table: int -> uint64
      chosen: int -> uint64
      told: int -> int -> uint64 list }

let today =
    { title = "today's trader, unchanged"
      source = asItIs; words = traders * tableWords; bits = 1; fill = fillSays
      table = fun index -> uint64 (index * tableWords)
      chosen = uint64
      told = fun history won -> [ uint64 history; uint64 won ] }

let rewritten =
    { title = "rewritten for a group"
      source = forAGroup; words = traders * histories; bits = strategies
      fill = fun says all ->
        for index, trader in Array.indexed all do
            for past in 0 .. histories - 1 do
                says[index * histories + past] <- List.sum [ for k in 0 .. strategies - 1 -> uint64 trader.says[k, past] <<< k ]
      table = fun index -> uint64 (index * histories)
      chosen = fun k -> 1UL <<< k
      told = fun history won -> [ uint64 history; uint64 (historyAfter history won); uint64 won ] }

let market = marketOf traders 1

/// `rounds` of the game with `lanes` lanes a core, held to the F# game;
/// the count of each core in each round.
let play (version: Version) (lanes: int) : Count[][] =
    let kind = kindOf "Group" version.words version.bits
    let program = compileWith kind (traderRoom traders + version.source + ": main ( -- ) ;") [ "turn" ]
    let twin = twinOf kind program
    let says = Array.zeroCreate version.words
    version.fill says market.traders
    let turnAt = program.words |> List.find (fst >> (=) "turn") |> snd
    let place name = program.owned |> List.find (fst >> (=) name) |> snd
    let scorePlaces = if version.bits = 1 then [ for k in 0 .. strategies - 1 -> place "scores" + k ] else [ for k in 0 .. strategies - 1 -> place $"score{k}" ]

    let answer drive =
        match drive with
        | Asking("says", operands, _) -> { quietAnswer with accepted = true; result = says[int operands.Head] }
        | Asking(port, operands, _) -> { quietAnswer with accepted = true; result = (served |> List.find (fst >> (=) port) |> snd) operands }
        | _ -> quietAnswer

    let mutable blocks =
        [| for index, trader in Array.indexed market.traders ->
               let block = Array.zeroCreate 16
               for name, value in [ "table", version.table index; "choice", uint64 trader.choice; "chosen", version.chosen trader.chosen; "seed", uint64 trader.generator ] do
                   block[place name] <- value
               block |]

    let mutable game = market

    [| for number in 1..rounds ->
           let won = minorityOf game.traders
           let told = version.told game.history won

           let counts =
               [| for core in 0 .. cores - 1 ->
                      [| core .. cores .. traders - 1 |]
                      |> Array.chunkBySize lanes
                      |> Array.map (fun held ->
                          let states, count = inStep twin answer [| for index in held -> { startAt twin turnAt told with own = Some blocks[index] } |]
                          Array.iter2 (fun index (state: TwinState) -> blocks[index] <- state.own.Value) held states
                          count)
                      |> Array.reduce add |]

           game <- round game

           for index, wanted in Array.indexed game.traders do
               let cell at = blocks[index][at]
               let same =
                   cell (place "score") = uint64 wanted.score && cell (place "choice") = uint64 wanted.choice
                   && cell (place "chosen") = version.chosen wanted.chosen && cell (place "seed") = uint64 wanted.generator
                   && (scorePlaces |> List.map (cell >> int)) = List.ofArray wanted.scores
               if not same then failwith $"{version.title}, %d{lanes} lanes, round %d{number}: trader %d{index} is not the game's: %A{blocks[index]} for %A{wanted}"

           counts |]

printfn "%d traders on %d cores, %d rounds; every trader's scores, strategy, choice and generator the F# game's each round" traders cores rounds

for version in [ today; rewritten ] do
    printfn "\n%s" version.title
    printfn "%5s %12s %12s %12s %14s %12s %18s" "lanes" "issued" "waiting" "cycles" "busiest core" "lanes busy" "one random unit"

    for lanes in [ 1; 2; 4; 8; 16; 32 ] do
        let counts = play version lanes
        let all = counts |> Array.collect id |> Array.reduce add
        let turns = float (traders * rounds)
        let cyclesOf count = count.issued + count.waits
        let busiest = counts |> Array.averageBy (fun cores -> cores |> Array.map cyclesOf |> Array.max |> float)
        printfn "%5d %12.1f %12.1f %12.1f %14.0f %11.0f%% %18.1f" lanes (float all.issued / turns) (float all.waits / turns) (float (cyclesOf all) / turns) busiest (100.0 * float all.laneSteps / float (all.issued * lanes)) (float (cyclesOf all + all.randomWaits) / turns)

        if lanes = 1 then
            printfn "        a turn: %s" (all.mix |> Map.toList |> List.sortByDescending snd |> List.map (fun (name, n) -> $"%.1f{float n / turns} {name}") |> String.concat ", ")
            let early = counts[2..7] |> Array.collect id |> Array.reduce add
            printfn "        rounds 3 to 8: %.1f cycles a trader" (float (cyclesOf early) / float (traders * 6))
