/// Forth text to a core kind's program, on the host: nothing here runs on a
/// core. The stack analysis sizes both stacks and holds a word to its
/// stack-effect comment where it has one.
module Warp11.Forth.Compiler

open Warp11
open Warp11.Forth.Instructions
open Warp11.Forth.Ports

/// A program the compiler refuses, with the line where it can say.
exception ForthError of string

let private refuse (line: int) (message: string) = raise (ForthError $"line %d{line}: {message}")

type private Token =
    { text: string
      line: int
      /// The text of a `( … )` comment, for the one place a comment counts.
      comment: bool }

/// Words and comments, in order. A `\` comment runs to the end of its line
/// and is dropped; a `( … )` comment is kept, since after a word's name it
/// is that word's stack effect.
let private tokenize (source: string) : Token list =
    [ for number, line in source.Split '\n' |> Array.indexed do
          let mutable position = 0
          let mutable ended = false

          while not ended do
              while position < line.Length && System.Char.IsWhiteSpace line[position] do
                  position <- position + 1

              if position >= line.Length then
                  ended <- true
              else
                  let start = position

                  while position < line.Length && not (System.Char.IsWhiteSpace line[position]) do
                      position <- position + 1

                  match line.Substring(start, position - start) with
                  | "\\" -> ended <- true
                  | "(" ->
                      let close = line.IndexOf(')', position)

                      if close < 0 then
                          refuse (number + 1) "a ( comment is not closed on its line"

                      yield
                          { text = line.Substring(position, close - position).Trim()
                            line = number + 1
                            comment = true }

                      position <- close + 1
                  | text ->
                      yield
                          { text = text.ToLowerInvariant()
                            line = number + 1
                            comment = false } ]

type private Definition =
    { name: string
      line: int
      /// Cells in and out, where the word says.
      declared: (int * int) option
      body: Token list }

type private Parsed =
    { definitions: Definition list
      variables: string list
      constants: (string * int64) list
      /// The cells declared with `own` or `field` by name, each with how
      /// many it is.
      owned: (string * int) list
      /// Where in `owned` each record after the first begins.
      records: int list
      /// Allocators by name, each with the cells of a block and how many
      /// blocks a core has.
      allocators: Allocator list
      /// The model's interface, in the order written, each with its line.
      widgets: (Widget * int) list }

let private parseNumber (text: string) : int64 option =
    let digits (radix: int) (body: string) =
        let negative = body.StartsWith "-"
        let body = if negative then body.Substring 1 else body

        if body = "" then
            None
        else
            try
                let value = System.Convert.ToInt64(body, radix)
                Some(if negative then -value else value)
            with _ ->
                None

    if text.StartsWith "$" then digits 16 (text.Substring 1)
    elif text.StartsWith "#" then digits 10 (text.Substring 1)
    elif text.StartsWith "%" then digits 2 (text.Substring 1)
    else digits 10 text

/// `a b -- c` as counts, or nothing for a comment that is not a stack effect.
let private stackEffect (comment: string) : (int * int) option =
    let words (side: string) = side.Split([| ' '; '\t' |], System.StringSplitOptions.RemoveEmptyEntries).Length

    match comment.IndexOf "--" with
    | -1 -> None
    | at -> Some(words (comment.Substring(0, at)), words (comment.Substring(at + 2)))

/// A definition's body without its comments, but for the one after a
/// `receive`: the names in it are the cells of the message, and the
/// compiler counts on them. A `receive` with none is taken as one cell.
let private receiveCounts (body: Token list) : Token list =
    let names (comment: string) = comment.Split([| ' '; '\t' |], System.StringSplitOptions.RemoveEmptyEntries).Length

    let rec go (tokens: Token list) =
        match tokens with
        | word :: comment :: rest when not word.comment && (word.text = "receive" || word.text = "receive-head") && comment.comment ->
            { word with text = $"{word.text} %d{max 1 (names comment.text)}" } :: go rest
        | word :: rest when word.comment -> go rest
        | word :: rest -> word :: go rest
        | [] -> []

    go body

let private parse (source: string) : Parsed =
    // Numbers outside a definition wait for the word they are for: one
    // for `constant` and `own`, four for `slider`.
    let rec top (tokens: Token list) (parsed: Parsed) (pending: (int64 * int) list) (forever: int option) =
        let settled (token: Token) =
            match pending with
            | (_, line) :: _ -> refuse line "a number outside a definition must be followed by `constant`, `own` or `slider`"
            | [] -> ignore token

            match forever with
            | Some line when token.text <> "button" -> refuse line "`forever` is followed by `button` and a word"
            | _ -> ()

        match tokens with
        | [] ->
            pending |> List.tryHead |> Option.iter (fun (_, line) -> refuse line "a number outside a definition must be followed by `constant`, `own` or `slider`")
            forever |> Option.iter (fun line -> refuse line "`forever` is followed by `button` and a word")
            parsed
        | token :: rest when token.comment -> top rest parsed pending forever
        | { text = ":" } as colon :: name :: rest ->
            settled colon

            let declared, rest =
                match rest with
                | comment :: after when comment.comment -> stackEffect comment.text, after
                | _ -> None, rest

            let body = rest |> List.takeWhile (fun token -> token.comment || token.text <> ";")

            if body.Length = rest.Length then
                refuse colon.line $"`: {name.text}` has no `;`"

            if body |> List.exists (fun token -> not token.comment && token.text = ":") then
                refuse colon.line $"`: {name.text}` has no `;` before the next definition"

            let definition =
                { name = name.text
                  line = colon.line
                  declared = declared
                  body = receiveCounts body }

            top (List.skip (body.Length + 1) rest) { parsed with definitions = parsed.definitions @ [ definition ] } [] None
        | { text = "variable" } as word :: name :: rest ->
            settled word
            top rest { parsed with variables = parsed.variables @ [ name.text ] } [] None
        | { text = "constant" } as word :: name :: rest ->
            match pending, forever with
            | [ value, _ ], None -> top rest { parsed with constants = parsed.constants @ [ name.text, value ] } [] None
            | _ -> refuse word.line "`constant` needs one number before it"
        | { text = "allocator" } as word :: name :: rest ->
            match pending, forever with
            | [ cells, _; blocks, _ ], None when cells >= 1L && blocks >= 1L ->
                if parsed.allocators.Length = allocatorsMost then
                    refuse word.line $"`allocator {name.text}` is one more than the %d{allocatorsMost} a program may declare"

                top rest { parsed with allocators = parsed.allocators @ [ { name = name.text; cells = int cells; blocks = int blocks } ] } [] None
            | _ -> refuse word.line $"`allocator {name.text}` needs two numbers before it, the cells of a block and how many blocks a core has: `24 64 allocator {name.text}`"
        | { text = "record" } as word :: name :: rest ->
            settled word
            top rest { parsed with records = parsed.records @ [ parsed.owned.Length ] } [] None
        | { text = "own" | "field" } as word :: name :: rest ->
            let cells =
                match pending, forever with
                | [ value, line ], None when value < 1L -> refuse line $"`own {name.text}` is %d{value} cells; a thread has one at least"
                | [ value, _ ], None -> int value
                | [], None -> 1
                | _ -> refuse word.line $"`own {name.text}` has one number before it, how many cells, or none"

            top rest { parsed with owned = parsed.owned @ [ name.text, cells ] } [] None
        | { text = "slider" } as word :: name :: rest ->
            match pending, forever with
            | [ least, _; most, _; step, _; value, _ ], None ->
                if step < 1L || least > most || value < least || value > most then
                    refuse word.line $"`slider {name.text}` goes from %d{least} to %d{most} by %d{step} and starts at %d{value}: the step is one at least, and the start is between the two"

                top
                    rest
                    { parsed with
                        variables = parsed.variables @ [ name.text ]
                        widgets = parsed.widgets @ [ Slider(name.text, least, most, step, value), word.line ] }
                    []
                    None
            | _ -> refuse word.line $"`slider {name.text}` has four numbers before it: the least, the most, the step and what it starts as"
        | { text = "monitor" } as word :: name :: rest ->
            settled word
            top rest { parsed with widgets = parsed.widgets @ [ Monitor name.text, word.line ] } [] None
        | { text = "plot" } as word :: name :: rest ->
            settled word
            top rest { parsed with widgets = parsed.widgets @ [ Plot name.text, word.line ] } [] None
        | { text = "forever" } as word :: rest ->
            settled word
            top rest parsed [] (Some word.line)
        | { text = "button" } as word :: name :: rest ->
            settled word
            top rest { parsed with widgets = parsed.widgets @ [ Button(name.text, forever.IsSome), word.line ] } [] None
        | { text = "handler" } as word :: _ ->
            refuse word.line "`handler` is no longer a word: an actor is a thread, which loops on `receive`"
        | token :: rest ->
            match forever with
            | Some line -> refuse line "`forever` is followed by `button` and a word"
            | None -> ()

            match parseNumber token.text with
            | Some value -> top rest parsed (pending @ [ value, token.line ]) None
            | None ->
                refuse token.line $"'{token.text}' outside a definition; a program is definitions, `variable`, `constant`, `own` and the words of a model's interface"

    top (tokenize source) { definitions = []; variables = []; constants = []; owned = []; records = []; allocators = []; widgets = [] } [] None

/// What using a word does to the stacks, as the caller sees it.
type private Effect =
    { /// Cells it needs under it.
      consumes: int
      /// Cells it leaves in their place.
      produces: int
      /// The most the data stack rises above where it was on entry.
      peak: int
      /// The most return stack cells in use inside it.
      returnPeak: int }

type private Emitted =
    | Fixed of Instruction
    | JumpTo of label: int
    | BranchTo of label: int
    | CallWord of name: string
    | JumpWord of name: string
    /// A word's address as a literal, for the run that starts a thread there.
    | AddressOf of name: string
    | Label of label: int

type private Depths = { data: int; returns: int }

type private Control =
    | IfOpen of falseLabel: int * falseDrop: bool * falseDepths: Depths * line: int
    | ElseOpen of endLabel: int * trueEnd: Depths option * line: int
    | BeginOpen of startLabel: int * entry: Depths * line: int
    | WhileOpen of startLabel: int * exitLabel: int * entry: Depths * exitDrop: bool * exitDepths: Depths * line: int
    | WithOpen of depth: int * line: int

type private Building =
    { emitted: Emitted list
      depth: int
      returnDepth: int
      alive: bool
      low: int
      peak: int
      returnPeak: int
      control: Control list
      labels: int
      exits: Depths list
      calls: string list }

type private Compiled =
    { emitted: Emitted list
      effect: Effect
      calls: string list }

let private computeWith operation writeNext writeReturn dataMove returnMove =
    Compute
        { compute operation with
            writeNext = writeNext
            writeReturn = writeReturn
            dataMove = dataMove
            returnMove = returnMove }

let private dupInstruction = computeWith KeepTop true false 1 0
let private dropInstruction = computeWith TakeNext false false -1 0
let private exitInstruction = Compute { compute KeepTop with returns = true; returnMove = -1 }

/// The words that are one instruction: the instruction, cells needed, cells
/// left, and how the return stack moves.
let private primitives: Map<string, Instruction * int * int * int> =
    let binary operation = computeWith operation false false -1 0, 2, 1, 0
    let unary operation = computeWith operation false false 0 0, 1, 1, 0

    Map.ofList
        [ "dup", (dupInstruction, 1, 2, 0)
          "drop", (dropInstruction, 1, 0, 0)
          "swap", (computeWith TakeNext true false 0 0, 2, 2, 0)
          "over", (computeWith TakeNext true false 1 0, 2, 3, 0)
          "nip", (computeWith KeepTop false false -1 0, 2, 1, 0)
          "+", binary Add
          "-", binary Subtract
          "and", binary And
          "or", binary Or
          "xor", binary Xor
          "=", binary Equal
          "<", binary LessSigned
          "u<", binary LessUnsigned
          "invert", unary Invert
          "0=", unary IsZero
          "2*", unary ShiftLeft
          "2/", unary ShiftRightSigned
          "u2/", unary ShiftRightUnsigned
          ">r", (computeWith TakeNext false true -1 1, 1, 0, 1)
          "r>", (computeWith TakeReturn true false 1 -1, 0, 1, -1)
          "r@", (computeWith TakeReturn true false 1 0, 0, 1, 0) ]

/// Standard words that are a socket when a core kind has one by this name.
let private socketWords = Map.ofList [ "*", "multiply"; "/", "divide"; "lshift", "shift_left"; "rshift", "shift_right" ]

/// Words written in the words above, compiled into a program only when it
/// uses them.
let private library =
    """
: rot ( a b c -- b c a ) >r swap r> swap ;
: -rot ( a b c -- c a b ) swap >r swap r> ;
: tuck ( a b -- b a b ) swap over ;
: 2dup ( a b -- a b a b ) over over ;
: 2drop ( a b -- ) drop drop ;
: negate ( n -- n ) invert 1 + ;
: 1+ ( n -- n ) 1 + ;
: 1- ( n -- n ) 1 - ;
: <> ( a b -- flag ) = invert ;
: > ( a b -- flag ) swap < ;
: u> ( a b -- flag ) swap u< ;
: 0< ( n -- flag ) 0 < ;
: 0<> ( n -- flag ) 0= invert ;
: min ( a b -- n ) 2dup < if drop else nip then ;
: max ( a b -- n ) 2dup < if nip else drop then ;
: abs ( n -- u ) dup 0< if negate then ;
: true ( -- flag ) -1 ;
: false ( -- flag ) 0 ;
"""

/// The instructions that leave `value` on the stack, and how far above its
/// resting place the stack rises while they run.
let private literal (cellWidth: int) (value: int64) : Instruction list * int =
    let mask = cellMask cellWidth
    let small = 1UL <<< literalWidth

    let rec build (cell: uint64) =
        if cell < small then
            [ Literal(int cell) ], 1
        elif (~~~cell &&& mask) < small then
            [ Literal(int (~~~cell &&& mask)); computeWith Invert false false 0 0 ], 1
        else
            let high, _ = build (cell >>> literalWidth)
            high @ [ Literal(int (cell &&& (small - 1UL))); computeWith ExtendLiteral false false -1 0 ], 2

    build (uint64 value &&& mask)

/// Fuse the pairs that are one construct: a port with its `in` or `out`,
/// and `?dup` with the test that settles which depth it left.
let private fuse (kind: ForthKind) (owned: string list) (allocators: string list) (body: Token list) : Token list =
    let rec go (tokens: Token list) =
        match tokens with
        | first :: second :: third :: rest when first.text = "?dup" && second.text = "0=" && third.text = "if" ->
            { first with text = "?dup 0= if" } :: go rest
        | first :: second :: rest when first.text = "?dup" && List.contains second.text [ "if"; "while"; "until" ] ->
            { first with text = $"?dup {second.text}" } :: go rest
        | first :: _ when first.text = "?dup" ->
            refuse
                first.line
                "`?dup` leaves one cell or two, so it must be followed by the test that says which: `?dup if`, `?dup while`, `?dup until` or `?dup 0= if`"
        | first :: second :: rest when first.text = "spawn" -> { first with text = $"{first.text} {second.text}" } :: go rest
        // An own cell named where it is read or written is one instruction
        // that carries its place.
        | first :: second :: rest when List.contains first.text owned && List.contains second.text [ "own@"; "own!"; "field@"; "field!" ] ->
            { first with text = $"{first.text} {second.text}" } :: go rest
        | first :: second :: rest when List.contains first.text allocators && (second.text = "own-block" || second.text = "allocate") ->
            { first with text = $"{first.text} {second.text}" } :: go rest
        | first :: second :: rest ->
            match findPort kind first.text, second.text with
            | Some(StreamIn _), "in" -> { first with text = $"{first.text} in" } :: go rest
            | Some(StreamOut _), "out" -> { first with text = $"{first.text} out" } :: go rest
            | Some(Runs _), "store" -> { first with text = $"{first.text} store" } :: go rest
            | Some(Runs _), _ -> refuse first.line $"'{first.text}' takes runs of words; write `with` the place, the words and then `{first.text} store`"
            | Some(StreamIn _), _ -> refuse first.line $"'{first.text}' is a stream in; write `{first.text} in`"
            | Some(StreamOut _), _ -> refuse first.line $"'{first.text}' is a stream out; write `{first.text} out`"
            | _ -> first :: go (second :: rest)
        | [ last ] ->
            match findPort kind last.text with
            | Some(StreamIn _)
            | Some(StreamOut _) -> refuse last.line $"'{last.text}' is a stream; it is followed by `in` or `out`"
            | Some(Runs _) -> refuse last.line $"'{last.text}' takes runs of words; it is followed by `store`"
            | _ -> [ last ]
        | [] -> []

    go body

/// The name a program's entry point has. It is laid at address zero; a
/// thread started there ends when it returns.
let entryWord = "main"

/// Compile `source` for `kind`, with `roots` laid after everything `main`
/// reaches, in order. A word keeps its address when more source and more
/// roots are added, which is what lets code be appended to a running core.
/// What the core with one slot needs the compiler to know.
type OneSlotTarget =
    { /// Threads the core holds: each has a block of the core's memory.
      threads: int
      /// Cells kept for the rings of every thread's mailbox together.
      rings: int }

/// Which core a program is compiled for. For the core with one slot,
/// `send`, `receive`, `spawn`, `allocate` and `free` are calls of
/// words of a kernel written in Forth and compiled with the program.
type CoreTarget =
    | Layered
    | OneSlot of OneSlotTarget

/// The words a program written for the core with one slot gets, as Forth.
/// A thread's own block is its own cells, then its mailbox: a head and a
/// tail that only ever count up, where its ring is, and the ring's size.
/// The blocks of threads come first in the core's memory, a thread's at
/// its number times the block's size; each allocator's area after them (a
/// free list's first block, how far into the area blocks have been taken,
/// and the blocks, each with a cell before it that says whose free list it
/// goes back to); then the kernel's own cells; then the rings.
///
/// A ring starts at 8 cells. A sender that finds it too full takes one
/// twice the size, or more, copies the waiting cells across and gives the
/// old one back; rings given back are kept on one list and taken again by
/// a ring of their size.
type private Kernel =
    { head: int
      tail: int
      ring: int
      size: int
      blockBits: int
      /// Where each allocator's area starts.
      areas: int list
      /// The first ring given back, and how many cells of the rings' area
      /// have been taken.
      freeRings: int
      ringsTaken: int
      /// Where a growing ring's new place and size are kept while it is
      /// copied: the kernel holds the core, so one place serves.
      growingAt: int
      growingSize: int
      ringsAt: int
      ringCells: int
      memoryCells: int }

let private kernelOf (target: OneSlotTarget) (ownCells: int) (allocators: Allocator list) : Kernel =
    let blockBits = max 1 (ceilLog2 (ownCells + 4))
    let threadCells = target.threads <<< blockBits
    let sizes = [ for allocator in allocators -> 2 + allocator.blocks * (allocator.cells + 1) ]
    let areas = sizes |> List.scan (+) threadCells
    let kernelAt = List.last areas

    { head = ownCells
      tail = ownCells + 1
      ring = ownCells + 2
      size = ownCells + 3
      blockBits = blockBits
      areas = List.take allocators.Length areas
      freeRings = kernelAt
      ringsTaken = kernelAt + 1
      growingAt = kernelAt + 2
      growingSize = kernelAt + 3
      ringsAt = kernelAt + 4
      ringCells = target.rings
      memoryCells = kernelAt + 4 + target.rings }

let private kernelSource (kernel: Kernel) (allocators: Allocator list) (spawned: string list) : string =
    let shifted = String.replicate kernel.blockBits "2* "
    let plus (n: int) = if n = 0 then "" else $"%d{n} + "
    let words = System.Text.StringBuilder()
    let line (text: string) = words.AppendLine text |> ignore
    let field (place: int) = $"r@ {plus place}kernel@"

    line $": kernel-block ( name -- address ) {shifted};"

    line ": kernel-ring-take ( size -- address )"
    line $"  >r %d{kernel.freeRings}"
    line "  begin dup kernel@ dup while"
    line "    dup 1 + kernel@ r@ = if dup kernel@ rot kernel! r> drop exit then"
    line "    nip"
    line "  repeat 2drop"
    line $"  %d{kernel.ringsTaken} kernel@ dup r@ + dup %d{kernel.ringCells} u> if break then %d{kernel.ringsTaken} kernel! r> drop %d{kernel.ringsAt} + ;"
    line $": kernel-ring-give ( address size -- ) over 1 + kernel! %d{kernel.freeRings} kernel@ over kernel! %d{kernel.freeRings} kernel! ;"

    line ": kernel-grow ( need block -- )"
    line "  >r 8 begin 2dup u> while 2* repeat nip"
    line $"  dup %d{kernel.growingSize} kernel! kernel-ring-take %d{kernel.growingAt} kernel!"
    line $"  {field kernel.tail} {field kernel.head}"
    line "  begin 2dup = 0= while"
    line $"    dup {field kernel.size} 1 - and {field kernel.ring} + kernel@"
    line $"    over %d{kernel.growingSize} kernel@ 1 - and %d{kernel.growingAt} kernel@ + kernel! 1 +"
    line "  repeat 2drop"
    line $"  {field kernel.size} ?dup if {field kernel.ring} swap kernel-ring-give then"
    line $"  %d{kernel.growingAt} kernel@ r@ {plus kernel.ring}kernel! %d{kernel.growingSize} kernel@ r> {plus kernel.size}kernel! ;"

    for cells in 1..messageCellsMost do
        let reads =
            String.concat " " [ for i in 0 .. cells - 1 -> $"r@ {plus i}kernel-size own@ 1 - and kernel-ring own@ + kernel@" ]

        line $": kernel-receive-%d{cells}"
        line "  kernel-hold"
        line $"  begin kernel-tail own@ kernel-head own@ - %d{cells} u< while kernel-wait kernel-hold repeat"
        line $"  kernel-head own@ >r {reads} r> %d{cells} + kernel-head own! kernel-release ;"

        let writes =
            String.concat " " [ for i in cells - 1 .. -1 .. 0 -> $"swap over {plus i}{field kernel.size} 1 - and {field kernel.ring} + kernel!" ]

        line $": kernel-send-%d{cells}"
        line "  kernel-hold dup >r kernel-block >r"
        line $"  {field kernel.tail} {field kernel.head} - %d{cells} + dup {field kernel.size} u> if r@ kernel-grow else drop then"
        line $"  {field kernel.tail} {writes} %d{cells} + r@ {plus kernel.tail}kernel! r> drop r> kernel-wake kernel-release ;"

    for cells in 0 .. messageCellsMost - 1 do
        line $": kernel-spawn-%d{cells}"
        line "  kernel-hold nip kernel-make"
        line $"  0 over kernel-block {plus kernel.head}kernel! 0 over kernel-block {plus kernel.tail}kernel! kernel-release"
        line (if cells = 0 then "  drop ;" else $"  kernel-send-%d{cells} ;")

        if cells > 0 then
            for name in spawned do
                line $": kernel-start-%d{cells}-{name} kernel-receive-%d{cells} {name} end-thread ;"

    for allocator, area in List.zip allocators kernel.areas do
        let stride = allocator.cells + 1
        line $": kernel-allocate-{allocator.name} ( -- address )"
        line $"  kernel-hold %d{area} kernel@ ?dup if dup kernel@ %d{area} kernel! else"
        line $"  %d{area + 1} kernel@ dup %d{allocator.blocks * stride} = if break then"
        line $"  dup %d{stride} + %d{area + 1} kernel! %d{area + 3} + %d{area} over 1 - kernel! then kernel-release ;"

    line ": kernel-free ( address -- ) kernel-hold dup 1 - kernel@ 2dup kernel@ swap kernel! kernel! kernel-release ;"
    words.ToString()

let compileFor (target: CoreTarget) (kind: ForthKind) (source: string) (roots: string list) : ForthProgram =
    let operations = externalOperations kind |> List.indexed
    let cellWidth = kind.cellWidth

    let source, kernels =
        try
            Kernels.kernelsIn source
        with Kernels.KernelError(line, message) ->
            refuse line message

    let user = parse source

    // On the core with one slot a thread's mailbox follows its own cells,
    // which are those before the first record.
    let user, kernel =
        match target with
        | Layered -> user, None
        | OneSlot oneSlot ->
            for definition in user.definitions do
                if definition.name.StartsWith "kernel-" then
                    refuse definition.line $"'{definition.name}': a word whose name begins 'kernel-' is the kernel's"

            let firstRecord = List.fold min user.owned.Length user.records
            let own = user.owned |> List.take firstRecord
            let kernel = kernelOf oneSlot (List.sumBy snd own) user.allocators
            let mailbox = [ "kernel-head", 1; "kernel-tail", 1; "kernel-ring", 1; "kernel-size", 1 ]

            { user with
                owned = own @ mailbox @ List.skip firstRecord user.owned
                records = [ for record in user.records -> record + mailbox.Length ] },
            Some kernel

    let spawned =
        tokenize source
        |> List.pairwise
        |> List.choose (fun (first, second) -> if first.text = "spawn" then Some second.text else None)
        |> List.distinct

    let shipped =
        match kernel with
        | Some kernel -> parse (library + kernelSource kernel user.allocators spawned)
        | None -> parse library

    for kernel in kernels do
        match (shipped.definitions @ user.definitions) |> List.tryFind (fun definition -> definition.name = Kernels.nameOf kernel) with
        | Some definition -> refuse definition.line $"'{definition.name}' is a kernel and a word; one of them needs another name"
        | None -> ()

    let definitions =
        (shipped.definitions @ user.definitions) |> List.fold (fun known definition -> Map.add definition.name definition known) Map.empty

    let constants = Map.ofList user.constants
    let variables = user.variables |> List.indexed |> List.map (fun (index, name) -> name, int64 index) |> Map.ofList

    for name in user.variables do
        if (user.variables |> List.filter ((=) name)).Length > 1 then
            raise (ForthError $"'{name}' is a variable twice over, by `variable` or by `slider`; one of them needs another name")

    for widget, line in user.widgets do
        match widget with
        | Monitor name
        | Plot name when not (Map.containsKey name variables) ->
            refuse line $"'{name}' is shown and is not a variable: `variable {name}`, or a slider of that name, says it is one"
        | Button(word, _) when not (Map.containsKey word definitions) -> refuse line $"`button {word}`: '{word}' is not a word of this program"
        | _ -> ()

    if not (Map.isEmpty variables) then
        match findPort kind dataWindow with
        | Some(Window(_, words, _, ReadWrite)) when words >= variables.Count -> ()
        | Some(Window(_, words, _, ReadWrite)) ->
            raise (ForthError $"the program has %d{variables.Count} variables and core kind '{kind.name}' has a '{dataWindow}' window of %d{words} words")
        | _ ->
            raise (ForthError $"the program has variables, and core kind '{kind.name}' has no read-write window called '{dataWindow}' to keep them in")

    // A cell's place is counted from the start of a block, and from 0
    // again where a record begins.
    let placedCells =
        (([], 0), List.indexed user.owned)
        ||> List.fold (fun (placed, next) (index, (name, cells)) ->
            let at = if List.contains index user.records then 0 else next
            placed @ [ name, at, cells ], at + cells)
        |> fst

    let owned = Map.ofList [ for name, at, _ in placedCells -> name, int64 at ]
    let ownedCells = placedCells |> List.fold (fun most (_, at, cells) -> max most (at + cells)) 0

    for name, _ in user.owned do
        if (user.owned |> List.filter (fst >> (=) name)).Length > 1 then
            raise (ForthError $"`own {name}` is written more than once")

        if Map.containsKey name definitions || Map.containsKey name constants || Map.containsKey name variables then
            raise (ForthError $"'{name}' is an own cell and also a word, a constant or a variable; one of them needs another name")

    let ownedMost = 1 <<< 16
    let namedMost = 1 <<< ownPlaceWidth

    for index, allocator in List.indexed user.allocators do
        if user.allocators |> List.take index |> List.exists (fun earlier -> earlier.name = allocator.name) then
            raise (ForthError $"`allocator {allocator.name}` is written more than once")

        if Map.containsKey allocator.name definitions || Map.containsKey allocator.name constants || Map.containsKey allocator.name variables || Map.containsKey allocator.name owned then
            raise (ForthError $"'{allocator.name}' is an allocator and also a word, a constant, a variable or an own cell; one of them needs another name")

    if ownedCells > 0 && user.allocators.IsEmpty && kernel.IsNone then
        raise (ForthError "the program declares own cells and no allocator for a thread to take them from: `24 64 allocator small`, and `small own-block` where a thread begins")

    if ownedCells > ownedMost then
        raise (ForthError $"the program has %d{ownedCells} own cells; an instruction can place %d{ownedMost}")

    let operationIndex (line: int) (what: string) (pick: ExternalOperation -> bool) =
        match operations |> List.tryFind (snd >> pick) with
        | Some(index, operation) -> Fixed(External(externalInstruction index operation))
        | None -> refuse line what

    let compiledWords = System.Collections.Generic.Dictionary<string, Compiled>()
    let spawnedWords = ResizeArray<string>()
    let spawnedDepths = ResizeArray<int * int>()
    let longestMessage = ref 0
    let compiling = System.Collections.Generic.HashSet<string>()
    let recursive = ref false

    let rec compiled (line: int) (name: string) : Compiled =
        match compiledWords.TryGetValue name with
        | true, word -> word
        | _ ->
            if compiling.Contains name then
                // The word is still being compiled: it is reached from
                // inside itself. What it takes and leaves is then what its
                // stack comment says, and how deep it goes is not derived.
                match definitions[name].declared with
                | Some(takes, leaves) ->
                    { emitted = []
                      effect = { consumes = takes; produces = leaves; peak = 0; returnPeak = 0 }
                      calls = [] }
                | None ->
                    refuse
                        line
                        $"'{name}' is reached from inside itself and has no stack comment; write `: {name} ( a -- b )` so the compiler knows what it takes and leaves"
            else
                compiling.Add name |> ignore
                let word = compileWord definitions[name]
                compiling.Remove name |> ignore
                compiledWords[name] <- word
                word

    and compileWord (definition: Definition) : Compiled =
        let isEntry = definition.name = entryWord

        let emit (items: Emitted list) (b: Building) = { b with emitted = List.rev items @ b.emitted }

        let apply (line: int) (what: string) (effect: Effect) (returnMove: int) (b: Building) =
            if returnMove < 0 && b.returnDepth + returnMove < 0 then
                refuse line $"`{what}` takes from the return stack and this word has put nothing there"

            let depth = b.depth - effect.consumes + effect.produces

            { b with
                depth = depth
                low = min b.low (b.depth - effect.consumes)
                peak = max b.peak (max depth (b.depth + effect.peak))
                returnDepth = b.returnDepth + returnMove
                returnPeak = max b.returnPeak (b.returnDepth + max effect.returnPeak returnMove) }

        let simple consumes produces = { consumes = consumes; produces = produces; peak = 0; returnPeak = 0 }

        let callWord (line: int) (name: string) (b: Building) =
            let word = compiled line name
            let called = { word.effect with returnPeak = word.effect.returnPeak + 1 }
            { (b |> emit [ CallWord name ] |> apply line name called 0) with calls = name :: b.calls }
        let fixedWord line what instructions consumes produces = emit (List.map Fixed instructions) >> apply line what (simple consumes produces) 0
        let fresh (b: Building) = b.labels, { b with labels = b.labels + 1 }
        let depths (b: Building) = { data = b.depth; returns = b.returnDepth }
        let at (d: Depths) (b: Building) = { b with depth = d.data; returnDepth = d.returns; alive = true }

        let agree (line: int) (what: string) (expected: Depths) (b: Building) =
            if b.alive && depths b <> expected then
                refuse
                    line
                    $"{what} in '{definition.name}': the data stack is %d{b.depth - expected.data} cells and the return stack %d{b.returnDepth - expected.returns} cells from where they must be"

        let merge (line: int) (what: string) (other: Depths option) (b: Building) =
            match other with
            | Some depths' ->
                agree line what depths' b
                at depths' b
            | None -> b

        let openControl (control: Control) (b: Building) = { b with control = control :: b.control }

        let closeControl (line: int) (word: string) (b: Building) =
            match b.control with
            | control :: rest -> control, { b with control = rest }
            | [] -> refuse line $"`{word}` in '{definition.name}' closes nothing"

        let literalWord (line: int) (text: string) (value: int64) =
            let instructions, rise = literal cellWidth value
            emit (List.map Fixed instructions) >> apply line text { consumes = 0; produces = 1; peak = rise; returnPeak = 0 } 0

        let builtIn (line: int) (operation: ExternalOperation) =
            operationIndex line "this operation is every kind's" ((=) operation)

        let token (b: Building) (item: Token) : Building =
            let line = item.line
            let mismatch (word: string) (opener: string) = refuse line $"`{word}` in '{definition.name}' does not close a `{opener}`"

            let openIf (extra: Instruction list) (dropsOnTrue: bool) (dropsOnFalse: bool) (fused: bool) (b: Building) =
                let label, b = fresh b
                let b = if fused then fixedWord line item.text (dupInstruction :: extra) 1 2 b else b
                let b = b |> emit [ BranchTo label ] |> apply line item.text (simple 1 0) 0
                let falseDepths = { depths b with data = b.depth - (if dropsOnFalse then 1 else 0) }
                let b = if dropsOnTrue then fixedWord line item.text [ dropInstruction ] 1 0 b else b
                openControl (IfOpen(label, dropsOnFalse, falseDepths, line)) b

            match item.text with
            | "if" -> openIf [] false false false b
            | "?dup if" -> openIf [] false true true b
            | "?dup 0= if" -> openIf [ computeWith IsZero false false 0 0 ] true false true b
            | "else" ->
                match closeControl line "else" b with
                | IfOpen(falseLabel, falseDrop, falseDepths, opened), b ->
                    let endLabel, b = fresh b
                    let trueEnd = if b.alive then Some(depths b) else None
                    let b = b |> emit [ JumpTo endLabel; Label falseLabel ]
                    let b = at { falseDepths with data = falseDepths.data + (if falseDrop then 1 else 0) } b
                    let b = if falseDrop then fixedWord line "else" [ dropInstruction ] 1 0 b else b
                    openControl (ElseOpen(endLabel, trueEnd, opened)) b
                | _ -> mismatch "else" "if"
            | "then" ->
                match closeControl line "then" b with
                | IfOpen(falseLabel, false, falseDepths, _), b ->
                    b |> emit [ Label falseLabel ] |> merge line "the two sides of an `if`" (Some falseDepths)
                | IfOpen(falseLabel, true, falseDepths, _), b ->
                    let endLabel, b = fresh b
                    let trueEnd = if b.alive then Some(depths b) else None
                    let b = b |> emit [ JumpTo endLabel; Label falseLabel ]
                    let b = at { falseDepths with data = falseDepths.data + 1 } b
                    let b = fixedWord line "then" [ dropInstruction ] 1 0 b
                    b |> emit [ Label endLabel ] |> merge line "the two sides of a `?dup if`" trueEnd
                | ElseOpen(endLabel, trueEnd, _), b -> b |> emit [ Label endLabel ] |> merge line "the two sides of an `if … else`" trueEnd
                | _ -> mismatch "then" "if"
            | "begin" ->
                let label, b = fresh b
                b |> emit [ Label label ] |> openControl (BeginOpen(label, depths b, line))
            | "again" ->
                match closeControl line "again" b with
                | BeginOpen(start, entry, _), b ->
                    agree line "a `begin … again` loop" entry b
                    { emit [ JumpTo start ] b with alive = false }
                | _ -> mismatch "again" "begin"
            | "until" ->
                match closeControl line "until" b with
                | BeginOpen(start, entry, _), b ->
                    let b = b |> emit [ BranchTo start ] |> apply line "until" (simple 1 0) 0
                    agree line "a `begin … until` loop" entry b
                    b
                | _ -> mismatch "until" "begin"
            | "?dup until" ->
                match closeControl line "until" b with
                | BeginOpen(start, entry, _), b ->
                    let zero, b = fresh b
                    let leave, b = fresh b
                    let b = fixedWord line item.text [ dupInstruction ] 1 2 b
                    let b = b |> emit [ BranchTo zero; JumpTo leave; Label zero ] |> apply line item.text (simple 1 0) 0
                    let left = depths b
                    let b = fixedWord line item.text [ dropInstruction ] 1 0 b
                    agree line "a `begin … ?dup until` loop" entry b
                    b |> emit [ JumpTo start; Label leave ] |> at left
                | _ -> mismatch "until" "begin"
            | "while"
            | "?dup while" ->
                match closeControl line "while" b with
                | BeginOpen(start, entry, opened), b ->
                    let fused = item.text <> "while"
                    let exit, b = fresh b
                    let b = if fused then fixedWord line item.text [ dupInstruction ] 1 2 b else b
                    let b = b |> emit [ BranchTo exit ] |> apply line item.text (simple 1 0) 0
                    let exitDepths = { depths b with data = b.depth - (if fused then 1 else 0) }
                    openControl (WhileOpen(start, exit, entry, fused, exitDepths, opened)) b
                | _ -> mismatch "while" "begin"
            | "repeat" ->
                match closeControl line "repeat" b with
                | WhileOpen(start, exit, entry, exitDrop, exitDepths, _), b ->
                    agree line "a `begin … while … repeat` loop" entry b
                    let b = b |> emit [ JumpTo start; Label exit ]

                    if exitDrop then
                        at { exitDepths with data = exitDepths.data + 1 } b |> fixedWord line "repeat" [ dropInstruction ] 1 0
                    else
                        at exitDepths b
                | _ -> mismatch "repeat" "while"
            | "exit" ->
                if b.returnDepth <> 0 then refuse line $"`exit` in '{definition.name}' with %d{b.returnDepth} cells still on the return stack"

                { emit [ Fixed exitInstruction ] b with
                    exits = (if b.alive then depths b :: b.exits else b.exits)
                    alive = false }
            | "with" -> openControl (WithOpen(b.depth, line)) b
            | "send" ->
                match closeControl line "send" b with
                | WithOpen(depth, _), b ->
                    let cells = b.depth - depth - 1

                    if cells < 1 then
                        refuse line "`send` needs `with`, the message's cells and then its destination: `with 10 20 friend send`"

                    if cells > messageCellsMost then
                        refuse line $"`send` has %d{cells} cells; a message has %d{messageCellsMost} at most"

                    longestMessage.Value <- max longestMessage.Value cells

                    match kernel with
                    | Some _ ->
                        b |> callWord line $"kernel-send-%d{cells}"
                    | None -> b |> emit [ builtIn line (SendCells cells) ] |> apply line "send" (simple (cells + 1) 0) 0
                | _ -> mismatch "send" "with"
            | "send-run" ->
                match closeControl line "send-run" b with
                | WithOpen(depth, _), b ->
                    let cells = b.depth - depth - 4

                    if cells < 0 then
                        refuse line "`send-run` needs `with`, the message's first cells if it has any, the run's first place, its step and its count, and then its destination: `with 7 edge 1 18 friend send-run`"

                    if cells > runCellsMost then
                        refuse line $"`send-run` has %d{cells} cells before its run; a message has %d{runCellsMost} there at most"

                    b |> emit [ builtIn line (SendRun cells) ] |> apply line "send-run" (simple (cells + 4) 0) 0
                | _ -> mismatch "send-run" "with"
            | text when text.EndsWith " store" ->
                let port = text.Substring(0, text.Length - 6)

                let most =
                    match findPort kind port with
                    | Some(Runs(_, _, _, most)) -> most
                    | _ -> refuse line $"'{port}' does not take runs of words"

                match closeControl line text b with
                | WithOpen(depth, _), b ->
                    let words = b.depth - depth - 1

                    if words < 1 || words > most then
                        refuse line $"`{text}` needs `with`, the place and then 1 to %d{most} words; this has %d{words}"

                    let put (field: int) (b: Building) =
                        b |> emit [ operationIndex line text ((=) (PutField(port, field))) ] |> apply line text (simple 1 0) 0

                    (b, [ words + 1 .. -1 .. 2 ])
                    ||> List.fold (fun b field -> put field b)
                    |> literalWord line text (int64 words)
                    |> put 1
                    |> emit [ operationIndex line text ((=) (Offer port)) ]
                    |> apply line text (simple 1 0) 0
                | _ -> mismatch text "with"
            | text when text.StartsWith "spawn " ->
                let name = text.Substring 6

                match closeControl line "spawn" b, Map.tryFind name definitions with
                | (WithOpen(depth, _), b), Some definition ->
                    let cells = b.depth - depth - 1
                    spawnedWords.Add name

                    if cells < 0 then
                        refuse line $"`spawn` needs `with`, the thread's cells and then where to start it: `with 1 2 this-core spawn {name}`"

                    let word = compiled line name

                    match definition.declared with
                    | Some(declared, _) when declared <> cells ->
                        refuse line $"`spawn {name}` hands over %d{cells} cells and '{name}' says it takes %d{declared}"
                    | _ when word.effect.consumes > cells ->
                        refuse line $"`spawn {name}` hands over %d{cells} cells and '{name}' takes %d{word.effect.consumes}"
                    | _ -> ()

                    if cells + 1 > messageCellsMost then
                        refuse line $"`spawn {name}` hands over %d{cells} cells; a thread is made with %d{messageCellsMost - 1} at most"

                    longestMessage.Value <- max longestMessage.Value (cells + 1)
                    match kernel with
                    | Some _ ->
                        let start = if cells = 0 then name else $"kernel-start-%d{cells}-{name}"
                        let started = compiled line start
                        let b = b |> emit [ AddressOf start ] |> apply line "spawn" (simple 0 1) 0
                        spawnedDepths.Add(started.effect.peak, started.effect.returnPeak)
                        { b with calls = start :: b.calls } |> callWord line $"kernel-spawn-%d{cells}"
                    | None ->
                        let b = b |> emit [ AddressOf name ] |> apply line "spawn" (simple 0 1) 0
                        let b = b |> emit [ builtIn line (SpawnCells cells) ] |> apply line "spawn" (simple (cells + 2) 0) 0

                        spawnedDepths.Add(cells + word.effect.peak, word.effect.returnPeak)
                        { b with calls = name :: b.calls }
                | (WithOpen _, _), None -> refuse line $"`spawn {name}`: '{name}' is not a word of this program"
                | _ -> mismatch "spawn" "with"
            | text when text.EndsWith " own-block" ->
                let name = text.Substring(0, text.Length - 10)
                let index = user.allocators |> List.findIndex (fun allocator -> allocator.name = name)

                match kernel with
                | Some _ -> b
                | None -> b |> emit [ builtIn line (OwnBlock index) ]
            | "own-block" -> refuse line "`own-block` needs the allocator's name before it: `small own-block`"
            | text when text.EndsWith " allocate" ->
                let name = text.Substring(0, text.Length - 9)
                let index = user.allocators |> List.findIndex (fun allocator -> allocator.name = name)

                match kernel with
                | Some _ -> b |> callWord line $"kernel-allocate-{name}"
                | None -> b |> emit [ builtIn line (Allocate index) ] |> apply line text (simple 0 1) 0
            | "allocate" -> refuse line "`allocate` needs the allocator's name before it: `small allocate`"
            | "free"
            | "block@"
            | "block!" when user.allocators.IsEmpty -> refuse line $"`{item.text}` is for a block of an allocator, and the program declares none"
            | "free" when kernel.IsSome -> b |> callWord line "kernel-free"
            | "free" -> b |> emit [ builtIn line Free ] |> apply line "free" (simple 1 0) 0
            | "block@" when kernel.IsSome ->
                b
                |> emit [ Fixed(computeWith Add false false -1 0); Fixed(Own { writes = false; place = None; returns = false; absolute = true; inUse = false }) ]
                |> apply line "block@" (simple 2 1) 0
            | "block!" when kernel.IsSome ->
                b
                |> emit [ Fixed(computeWith Add false false -1 0); Fixed(Own { writes = true; place = None; returns = false; absolute = true; inUse = false }); Fixed dropInstruction ]
                |> apply line "block!" (simple 3 0) 0
            | "kernel@" when kernel.IsSome ->
                b |> emit [ Fixed(Own { writes = false; place = None; returns = false; absolute = true; inUse = false }) ] |> apply line "kernel@" (simple 1 1) 0
            | "kernel!" when kernel.IsSome ->
                b
                |> emit [ Fixed(Own { writes = true; place = None; returns = false; absolute = true; inUse = false }); Fixed dropInstruction ]
                |> apply line "kernel!" (simple 2 0) 0
            | "kernel-hold" when kernel.IsSome -> b |> emit [ builtIn line Hold ]
            | "kernel-release" when kernel.IsSome -> b |> emit [ builtIn line Release ]
            | "kernel-wait" when kernel.IsSome -> b |> emit [ builtIn line Wait ]
            | "kernel-yield" when kernel.IsSome -> b |> emit [ builtIn line Yield ]
            | "kernel-wake" when kernel.IsSome -> b |> emit [ builtIn line Wake ] |> apply line "kernel-wake" (simple 1 0) 0
            | "kernel-make" when kernel.IsSome -> b |> emit [ builtIn line MakeThread ] |> apply line "kernel-make" (simple 1 1) 0
            | "send-run"
            | "receive-run" when kernel.IsSome -> refuse line $"`{item.text}` is not on the core with one slot yet"
            | text when kernel.IsSome && text.StartsWith "receive-head" -> refuse line "`receive-head` is not on the core with one slot yet"
            | "block@" ->
                b
                |> emit [ builtIn line BlockPlace ]
                |> apply line "block@" (simple 2 1) 0
                |> emit [ Fixed(Own { writes = false; place = None; returns = false; absolute = true; inUse = false }) ]
                |> apply line "block@" (simple 1 1) 0
            | "block!" ->
                b
                |> emit [ builtIn line BlockPlace ]
                |> apply line "block!" (simple 2 1) 0
                |> emit [ Fixed(Own { writes = true; place = None; returns = false; absolute = true; inUse = false }); Fixed dropInstruction ]
                |> apply line "block!" (simple 2 0) 0
            | "own@"
            | "own!" when ownedCells = 0 -> refuse line $"`{item.text}` reaches a cell the program declares with `own`, and it declares none"
            | "own@" -> b |> emit [ Fixed(Own { writes = false; place = None; returns = false; absolute = false; inUse = false }) ] |> apply line "own@" (simple 1 1) 0
            | "own!" ->
                b
                |> emit [ Fixed(Own { writes = true; place = None; returns = false; absolute = false; inUse = false }); Fixed dropInstruction ]
                |> apply line "own!" (simple 2 0) 0
            | text when text.EndsWith " own@" || text.EndsWith " own!" || text.EndsWith " field@" || text.EndsWith " field!" ->
                let name = text.Substring(0, text.LastIndexOf ' ')
                let place = int owned[name]
                let writes = text.EndsWith "!"
                let inUse = text.Contains " field"

                if place >= namedMost then
                    refuse line $"`{text}`: '{name}' is cell %d{place} of its block, and an instruction names one of the first %d{namedMost}; declare it before the long runs of cells, or reach it by its place: `{name} 0 + {text.Substring(text.LastIndexOf ' ' + 1)}`"

                b
                |> emit [ Fixed(Own { writes = writes; place = Some place; returns = false; absolute = false; inUse = inUse }) ]
                |> apply line text (if writes then simple 1 0 else simple 0 1) 0
            | "field@"
            | "field!"
            | "use" when user.allocators.IsEmpty -> refuse line $"`{item.text}` is for a block of an allocator, and the program declares none"
            | "use" -> b |> emit [ builtIn line UseBlock ] |> apply line "use" (simple 1 0) 0
            | "field@" -> b |> emit [ Fixed(Own { writes = false; place = None; returns = false; absolute = false; inUse = true }) ] |> apply line "field@" (simple 1 1) 0
            | "field!" ->
                b
                |> emit [ Fixed(Own { writes = true; place = None; returns = false; absolute = false; inUse = true }); Fixed dropInstruction ]
                |> apply line "field!" (simple 2 0) 0
            | "self" -> b |> emit [ builtIn line OwnName ] |> apply line "self" (simple 0 1) 0
            | "this-core" -> b |> emit [ builtIn line OwnCore ] |> apply line "this-core" (simple 0 1) 0
            | "break" -> b |> emit [ builtIn line Break ]
            | "end-thread" -> { (b |> emit [ builtIn line EndThread ]) with alive = false }
            | "receive-run" -> b |> emit [ builtIn line ReceiveRun ] |> apply line "receive-run" (simple 2 1) 0
            | text when text = "receive-head" || text.StartsWith "receive-head " ->
                let cells = if text = "receive-head" then 1 else int (text.Substring 13)

                if cells < 1 || cells > runCellsMost then
                    refuse line $"`receive-head` takes the first 1 to %d{runCellsMost} cells of a message; this says %d{cells}"

                b |> emit [ builtIn line (ReceiveHead cells) ] |> apply line "receive-head" (simple 0 cells) 0
            | text when text.StartsWith "receive" && (text = "receive" || text.StartsWith "receive ") ->
                let cells = if text = "receive" then 1 else int (text.Substring 8)

                if cells < 1 || cells > messageCellsMost then
                    refuse line $"`receive` takes a message of 1 to %d{messageCellsMost} cells; this says %d{cells}"

                match kernel with
                | Some _ -> b |> callWord line $"kernel-receive-%d{cells}"
                | None -> b |> emit [ builtIn line (ReceiveCells cells) ] |> apply line "receive" (simple 0 cells) 0
            | "@" -> b |> emit [ operationIndex line $"`@` reads the '{dataWindow}' window, which core kind '{kind.name}' does not have" ((=) (Exchange(dataWindow, 1))) ] |> apply line "@" (simple 1 1) 0
            | "!" ->
                b
                |> emit [ operationIndex line $"`!` writes the '{dataWindow}' window, which core kind '{kind.name}' does not have" ((=) (WriteWord dataWindow)); Fixed dropInstruction ]
                |> apply line "!" (simple 2 0) 0
            | text when text.EndsWith " in" ->
                let port = text.Substring(0, text.Length - 3)

                (b, [ 0 .. (streamFields kind port).Length - 1 ])
                ||> List.fold (fun b field ->
                    b
                    |> emit [ operationIndex line text (function TakeField(p, f, _) -> p = port && f = field | _ -> false) ]
                    |> apply line text (simple 0 1) 0)
            | text when text.EndsWith " out" ->
                let port = text.Substring(0, text.Length - 4)
                let fields = (streamFields kind port).Length

                let puts =
                    [ for field in fields - 1 .. -1 .. 1 -> operationIndex line text ((=) (PutField(port, field))) ]

                b |> emit (puts @ [ operationIndex line text ((=) (Offer port)) ]) |> apply line text (simple fields 0) 0
            | text ->
                let socket (name: string) =
                    match findPort kind name with
                    | Some(Socket(_, operands, _)) ->
                        Some(emit [ operationIndex line text ((=) (Exchange(name, operands.Length))) ] >> apply line text (simple operands.Length 1) 0)
                    | _ -> None

                let window (suffix: string) (access: WindowAccess) (pick: string -> ExternalOperation) (consumes: int) (produces: int) (after: Emitted list) =
                    if text.EndsWith suffix then
                        let name = text.Substring(0, text.Length - 1)

                        match findPort kind name with
                        | Some(Window(_, _, _, has)) ->
                            if has = access then
                                refuse line $"`{text}`: window '{name}' is declared without that side"

                            Some(emit (operationIndex line text ((=) (pick name)) :: after) >> apply line text (simple consumes produces) 0)
                        | _ -> None
                    else
                        None

                let resolved =
                    [ fun () ->
                          definitions
                          |> Map.tryFind text
                          |> Option.map (fun _ ->
                              fun (b: Building) ->
                                  if compiling.Contains text then recursive.Value <- true
                                  let word = compiled line text
                                  let called = { word.effect with returnPeak = word.effect.returnPeak + 1 }
                                  { (b |> emit [ CallWord text ] |> apply line text called 0) with
                                      calls = text :: b.calls })
                      fun () ->
                          primitives
                          |> Map.tryFind text
                          |> Option.map (fun (instruction, consumes, produces, returnMove) ->
                              emit [ Fixed instruction ] >> apply line text (simple consumes produces) returnMove)
                      fun () ->
                          Map.tryFind text constants
                          |> Option.orElse (Map.tryFind text variables)
                          |> Option.orElse (Map.tryFind text owned)
                          |> Option.map (fun value -> literalWord line text value)
                      fun () ->
                          match findPort kind text with
                          | Some(Destination _) -> Some(emit [ operationIndex line text ((=) (PushDestination text)) ] >> apply line text (simple 0 1) 0)
                          | _ -> None
                      fun () -> socket text
                      fun () -> socketWords |> Map.tryFind text |> Option.bind socket
                      fun () -> window "@" WriteOnly (fun name -> Exchange(name, 1)) 1 1 []
                      fun () -> window "!" ReadOnly WriteWord 2 0 [ Fixed dropInstruction ]
                      fun () -> parseNumber text |> Option.map (literalWord line text) ]
                    |> List.tryPick (fun attempt -> attempt ())

                match resolved with
                | Some build -> build b
                | None ->
                    match Map.tryFind text socketWords with
                    | Some needed -> refuse line $"`{text}` needs a socket called '{needed}', which core kind '{kind.name}' does not declare"
                    | None -> refuse line $"'{text}' is not a word, a number or a port of core kind '{kind.name}'"

        let built =
            (fuse kind (List.map fst user.owned) [ for allocator in user.allocators -> allocator.name ] definition.body)
            |> List.fold
                token
                { emitted = []
                  depth = 0
                  returnDepth = 0
                  alive = true
                  low = 0
                  peak = 0
                  returnPeak = 0
                  control = []
                  labels = 0
                  exits = []
                  calls = [] }

        match built.control with
        | (IfOpen(_, _, _, line) | ElseOpen(_, _, line)) :: _ -> refuse line $"an `if` in '{definition.name}' has no `then`"
        | (BeginOpen(_, _, line) | WhileOpen(_, _, _, _, _, line)) :: _ -> refuse line $"a `begin` in '{definition.name}' is not closed"
        | WithOpen(_, line) :: _ -> refuse line $"a `with` in '{definition.name}' has no `send` or `spawn`"
        | [] -> ()

        let final =
            match (if built.alive then [ { data = built.depth; returns = built.returnDepth } ] else []) @ built.exits with
            | [] -> None
            | first :: rest ->
                if rest |> List.exists ((<>) first) then
                    refuse definition.line $"'{definition.name}' leaves a different number of cells depending on which way it returns"

                if first.returns <> 0 then
                    refuse definition.line $"'{definition.name}' returns with %d{first.returns} cells of its own still on the return stack"

                Some first.data

        let consumes = -built.low
        // A word that never returns leaves nothing behind it; what its
        // caller counts on is then what its stack comment says.
        let produces =
            match final, definition.declared with
            | Some change, _ -> consumes + change
            | None, Some(declaredIn, declaredOut) -> max 0 (consumes - declaredIn + declaredOut)
            | None, None -> consumes

        match definition.declared, final with
        | Some(declaredIn, declaredOut), Some _ ->
            if declaredIn - declaredOut <> consumes - produces || declaredIn < consumes then
                refuse
                    definition.line
                    $"'{definition.name}' says ( %d{declaredIn} in -- %d{declaredOut} out ) and its body takes %d{consumes} and leaves %d{produces}"
        | _ -> ()

        let emitted =
            let body = List.rev built.emitted

            if isEntry && consumes > 0 then
                refuse definition.line $"'{entryWord}' takes %d{consumes} cells from an empty stack"

            if not built.alive then
                body
            else
                match List.tryLast body with
                | Some(Fixed(Compute c)) when c.returnMove = 0 && not c.writeReturn && not c.returns ->
                    List.take (body.Length - 1) body @ [ Fixed(Compute { c with returns = true; returnMove = -1 }) ]
                // A thread that ends gives its own block back in that
                // turn, so a `free` is not also the turn it ends in.
                | Some(Fixed(External e)) when not e.returns && Some e.index <> (operations |> List.tryFind (snd >> (=) Free) |> Option.map fst) ->
                    List.take (body.Length - 1) body @ [ Fixed(External { e with returns = true }) ]
                | Some(Fixed(Own o)) when not o.returns -> List.take (body.Length - 1) body @ [ Fixed(Own { o with returns = true }) ]
                | Some(CallWord name) -> List.take (body.Length - 1) body @ [ JumpWord name ]
                | _ -> body @ [ Fixed exitInstruction ]

        { emitted = emitted
          effect =
            { consumes = consumes
              produces = produces
              peak = built.peak
              returnPeak = built.returnPeak }
          calls = List.rev built.calls |> List.distinct }

    if not (Map.containsKey entryWord definitions) then
        raise (ForthError $"a program needs a word called '{entryWord}', where a core starts")

    let entry = compiled 0 entryWord

    for root in roots do
        if not (Map.containsKey root definitions) then
            raise (ForthError $"'{root}' is not a word of this program")

        let word = compiled 0 root
        spawnedDepths.Add(word.effect.consumes + word.effect.peak, word.effect.returnPeak)

    let order =
        let rec reach (seen: string list) (name: string) =
            if List.contains name seen then seen else compiledWords[name].calls |> List.fold reach (seen @ [ name ])

        roots |> List.fold reach (reach [] entryWord)

    let sizeOf (word: Compiled) = word.emitted |> List.sumBy (function Label _ -> 0 | _ -> 1)


    let starts =
        order |> List.scan (fun address name -> address + sizeOf compiledWords[name]) 0 |> List.zip (order @ [ "" ]) |> List.take order.Length |> Map.ofList

    let instructions =
        [| for name in order do
               let word = compiledWords[name]

               let labels =
                   ((starts[name], Map.empty), word.emitted)
                   ||> List.fold (fun (address, labels) item ->
                       match item with
                       | Label label -> address, Map.add label address labels
                       | _ -> address + 1, labels)
                   |> snd

               for item in word.emitted do
                   match item with
                   | Fixed instruction -> yield instruction
                   | JumpTo label -> yield Jump labels[label]
                   | BranchTo label -> yield Branch labels[label]
                   | CallWord callee -> yield Call starts[callee]
                   | JumpWord callee -> yield Jump starts[callee]
                   | AddressOf callee -> yield Literal starts[callee]
                   | Label _ -> () |]

    if instructions.Length > (1 <<< addressWidth) then
        raise (ForthError $"the program is %d{instructions.Length} instructions and a core holds %d{1 <<< addressWidth}")

    { instructions = instructions
      dataDepth = spawnedDepths |> Seq.map fst |> Seq.fold max (max 1 entry.effect.peak)
      returnDepth = spawnedDepths |> Seq.map snd |> Seq.fold max (max 1 entry.effect.returnPeak)
      words = [ for name in order -> name, starts[name] ]
      messageCells = longestMessage.Value
      recursive = recursive.Value
      kernels = kernels
      owned = [ for name, _ in user.owned -> name, int owned[name] ]
      ownCells = ownedCells
      allocators = user.allocators
      variables =
        [ for index, name in List.indexed user.variables ->
              let start =
                  user.widgets
                  |> List.tryPick (function
                      | Slider(variable, _, _, _, value), _ when variable = name -> Some(uint64 value &&& cellMask cellWidth)
                      | _ -> None)
                  |> Option.defaultValue 0UL

              name, index, start ]
      widgets = List.map fst user.widgets
      threadBlockBits = (match kernel with Some kernel -> kernel.blockBits | None -> 0)
      memoryCells = (match kernel with Some kernel -> kernel.memoryCells | None -> 0) }

let compileWith (kind: ForthKind) (source: string) (roots: string list) : ForthProgram = compileFor Layered kind source roots

/// Compile `source` for `kind`.
let compile (kind: ForthKind) (source: string) : ForthProgram = compileWith kind source []
