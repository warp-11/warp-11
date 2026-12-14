/// What a core kind can reach, declared by name — and the numbered list of
/// external operations that declaration becomes, the same list for the
/// compiler, the twin and the hardware.
module Warp11.Forth.Ports

open Warp11
open Warp11.Forth.Instructions

/// Which way a window is used. A side nobody uses costs nothing, because it
/// is not on the core's boundary.
type WindowAccess =
    | ReadOnly
    | WriteOnly
    | ReadWrite

type ForthPort =
    /// A stream the core takes beats from, a cell a field.
    | StreamIn of name: string * fields: (string * NumberFormat) list
    /// A stream the core offers beats on.
    | StreamOut of name: string * fields: (string * NumberFormat) list
    /// An operation the core needs and the parent serves: one or two
    /// operands out, one result back.
    | Socket of name: string * operands: (string * NumberFormat) list * result: (string * NumberFormat)
    /// Memory addressed by index, `{name}@` and `{name}!` in a program.
    | Window of name: string * words: int * word: NumberFormat * access: WindowAccess
    /// Memory addressed by index that takes a run of words at a place in
    /// one write, `{name} store` in a program; `most` is the longest run.
    | Runs of name: string * words: int * word: NumberFormat * most: int
    /// Somewhere messages can be sent that the parent decides: a word that
    /// pushes the address wired there.
    | Destination of name: string
    /// The cells every actor of this kind owns, `own@` and `own!` in a
    /// program: the index is a cell of the running actor's. A kind that
    /// states them is a kind whose cores hold actors.
    | OwnCells of words: int * word: NumberFormat
    /// Memory each actor of this kind owns `words` words of, `{name}@` and
    /// `{name}!` in a program: the index is a place among the running
    /// actor's words, and which actor is the core's to say.
    | OwnWindow of name: string * words: int * word: NumberFormat * access: WindowAccess

/// The window a program's `variable`s live in, and what plain `@` and `!`
/// reach.
let dataWindow = "data"

/// What a program calls the running actor's own cells.
let ownCells = "own"

let portName (port: ForthPort) =
    match port with
    | StreamIn(name, _)
    | StreamOut(name, _)
    | Socket(name, _, _)
    | Window(name, _, _, _)
    | Runs(name, _, _, _)
    | OwnWindow(name, _, _, _)
    | Destination name -> name
    | OwnCells _ -> ownCells

/// A core kind: its cell, and what it can reach. With a program, a core.
type ForthKind =
    { name: string
      cellWidth: int
      ports: ForthPort list }

/// One thing an external instruction can ask for.
type ExternalOperation =
    /// A field of the beat a stream in is offering, pushed. `consumes` on
    /// the last field, which takes the beat.
    | TakeField of port: string * field: int * consumes: bool
    /// The top popped into a stream out's register for that field.
    | PutField of port: string * field: int
    /// A stream out offered: the top is its first field, the registers the
    /// rest.
    | Offer of port: string
    /// Operands out, a result back: a socket, or a window read.
    | Exchange of port: string * operands: int
    /// `(index, word)` from the top two cells into a window.
    | WriteWord of port: string
    /// The running thread's own name, pushed.
    | OwnName
    /// The running thread's core as a destination that creates threads,
    /// pushed.
    | OwnCore
    /// A declared destination's address, pushed.
    | PushDestination of port: string
    /// The top popped as the destination of the message that follows, the
    /// core's sending held for this thread until that message is whole.
    | SendTo
    /// The top popped into the message being made, which is filled from
    /// its last cell to its first; `whole` on the first, which lets it go.
    | SendCell of whole: bool
    /// One cell of the thread's oldest waiting message, pushed. The
    /// instruction is done at the message's last cell and repeats until
    /// then.
    | Receive
    /// The thread ends and its slot is free.
    | EndThread
    /// The thread stops where it is and whoever is debugging is told.
    | Break
    /// As `SendTo`, with the destination marked as naming its handler: the
    /// message's first cell is then the word the actor runs.
    | TellTo
    /// The running actor's default handler replaced: the word's address
    /// from the top, and from under it the cells a message for it carries.
    | Become

/// How wide an index over `words` entries is.
let indexWidthOf (words: int) = bitsToHold words

/// What a run of words is offered as: the place of its first word, how
/// many words it is, and room for the longest; a shorter run leaves the
/// words past its count as they were.
let runFields (words: int) (word: NumberFormat) (most: int) : (string * NumberFormat) list =
    [ yield "place", unsignedInt (indexWidthOf words)
      yield "count", unsignedInt (bitsToHold most)
      for position in 0 .. most - 1 -> $"word%d{position}", word ]

/// Whether a kind's cores hold actors: it states the cells an actor owns.
let holdsActors (kind: ForthKind) =
    kind.ports |> List.exists (function OwnCells _ -> true | _ -> false)

let private checkKind (kind: ForthKind) =
    if kind.cellWidth < instructionWidth || kind.cellWidth > 64 then
        failwith $"core kind '{kind.name}': a cell is %d{kind.cellWidth} bits; it must be 16 to 64"

    let names = kind.ports |> List.map portName

    for name in names |> List.countBy id |> List.filter (fun (_, n) -> n > 1) |> List.map fst do
        failwith $"core kind '{kind.name}' declares '{name}' more than once"

    let checkField (port: string) (field: string, format: NumberFormat) =
        if format.totalWidth > kind.cellWidth then
            failwith
                $"core kind '{kind.name}': field '{field}' of '{port}' is %d{format.totalWidth} bits and a cell is %d{kind.cellWidth} — widen this kind's cell, or split the field where the port is declared"

    for port in kind.ports do
        match port with
        | StreamIn(name, fields)
        | StreamOut(name, fields) ->
            if List.isEmpty fields then
                failwith $"core kind '{kind.name}': stream '{name}' has no fields"

            fields |> List.iter (checkField name)
        | Socket(name, operands, result) ->
            if operands.Length < 1 || operands.Length > 2 then
                failwith
                    $"core kind '{kind.name}': socket '{name}' has %d{operands.Length} operands; a socket instruction carries one or two"

            operands |> List.iter (checkField name)
            checkField name result
        | Window(name, words, word, _) ->
            if words < 1 then failwith $"core kind '{kind.name}': window '{name}' has no words"
            checkField name ("word", word)

            if indexWidthOf words > kind.cellWidth then
                failwith $"core kind '{kind.name}': window '{name}' has more words than a cell can index"
        | Runs(name, words, word, most) ->
            if words < 1 then failwith $"core kind '{kind.name}': '{name}' has no words"
            if most < 1 then failwith $"core kind '{kind.name}': the longest run '{name}' takes is %d{most} words"
            runFields words word most |> List.iter (checkField name)
        | Destination _ -> ()
        | OwnCells(words, word) ->
            if words < 1 then failwith $"core kind '{kind.name}': an actor owns no cells"
            checkField ownCells ("word", word)
        | OwnWindow(name, words, word, _) ->
            if words < 1 then failwith $"core kind '{kind.name}': window '{name}' has no words"
            checkField name ("word", word)

            if indexWidthOf words > kind.cellWidth then
                failwith $"core kind '{kind.name}': window '{name}' has more words than a cell can index"

            if not (holdsActors kind) then
                failwith $"core kind '{kind.name}': '{name}' is memory an actor owns, and the kind states no own cells"

/// The external operations of a core kind, in the order their index counts.
let externalOperations (kind: ForthKind) : ExternalOperation list =
    checkKind kind

    let operations =
        [ for port in kind.ports do
              match port with
              | StreamIn(name, fields) ->
                  for position in 0 .. fields.Length - 1 do
                      yield TakeField(name, position, position = fields.Length - 1)
              | StreamOut(name, fields) ->
                  for position in 1 .. fields.Length - 1 do
                      yield PutField(name, position)

                  yield Offer name
              | Socket(name, operands, _) -> yield Exchange(name, operands.Length)
              | Window(name, _, _, access) ->
                  if access <> WriteOnly then
                      yield Exchange(name, 1)

                  if access <> ReadOnly then
                      yield WriteWord name
              | Runs(name, words, word, most) ->
                  for position in 1 .. (runFields words word most).Length - 1 do
                      yield PutField(name, position)

                  yield Offer name
              | Destination name -> yield PushDestination name
              | OwnCells _ ->
                  yield Exchange(ownCells, 1)
                  yield WriteWord ownCells
              | OwnWindow(name, _, _, access) ->
                  if access <> WriteOnly then
                      yield Exchange(name, 1)

                  if access <> ReadOnly then
                      yield WriteWord name

          yield! [ OwnName; OwnCore; SendTo; SendCell false; SendCell true; Receive; EndThread; Break ]

          if holdsActors kind then
              yield! [ TellTo; Become ] ]

    if operations.Length > (1 <<< externalIndexWidth) then
        failwith
            $"core kind '{kind.name}' has %d{operations.Length} external operations; an instruction can name %d{1 <<< externalIndexWidth}"

    operations

/// The instruction that asks for operation `index`, whose shape fixes how
/// the data stack moves.
let externalInstruction (index: int) (operation: ExternalOperation) : External =
    let shaped takesResult dataMove =
        { index = index
          returns = false
          takesResult = takesResult
          dataMove = dataMove }

    match operation with
    | TakeField _
    | PushDestination _
    | OwnName
    | OwnCore
    | Receive -> shaped true 1
    | PutField _
    | Offer _
    | SendTo
    | TellTo
    | Become
    | SendCell _
    | WriteWord _ -> shaped false -1
    | EndThread
    | Break -> shaped false 0
    | Exchange(_, 2) -> shaped true -1
    | Exchange _ -> shaped true 0

let findPort (kind: ForthKind) (name: string) =
    kind.ports |> List.tryFind (fun port -> portName port = name)

/// A field's bits as a cell: extended by the format's sign coming in.
let cellOfField (cellWidth: int) (format: NumberFormat) (bits: uint64) =
    let narrow = bits &&& cellMask format.totalWidth

    if format.signed && format.totalWidth < 64 && (narrow >>> (format.totalWidth - 1)) = 1UL then
        (narrow ||| ~~~(cellMask format.totalWidth)) &&& cellMask cellWidth
    else
        narrow

/// A cell's bits as a field: the low bits.
let fieldOfCell (format: NumberFormat) (cell: uint64) = cell &&& cellMask format.totalWidth

/// What a socket or a window read sends and gets back, as formats.
let exchangeFormats (kind: ForthKind) (port: string) : NumberFormat list * NumberFormat =
    match findPort kind port with
    | Some(Socket(_, operands, result)) -> List.map snd operands, snd result
    | Some(Window(_, words, word, _))
    | Some(OwnWindow(_, words, word, _))
    | Some(OwnCells(words, word)) -> [ unsignedInt (indexWidthOf words) ], word
    | _ -> failwith $"core kind '{kind.name}' has no socket or window called '{port}'"

let streamFields (kind: ForthKind) (port: string) : (string * NumberFormat) list =
    match findPort kind port with
    | Some(StreamIn(_, fields))
    | Some(StreamOut(_, fields)) -> fields
    | Some(Runs(_, words, word, most)) -> runFields words word most
    | _ -> failwith $"core kind '{kind.name}' has no stream called '{port}'"

/// How a name is laid in a cell: at the bottom the generation count of
/// its slot, then the slot, then a bit that says the destination is the
/// core's thread creator and no thread; at the top the node. A build that
/// holds actors has a bit above the creator's that says the name is an
/// actor's, whose row is where a thread's slot would be, and under the
/// node a bit that says the message names its handler.
type NameLayout =
    { cellWidth: int
      generationBits: int
      slotBits: int
      nodeBits: int
      /// Bits that say an actor's row; zero when the build holds none.
      rowBits: int }

    member this.holdsActors = this.rowBits > 0

    /// Bits of a slot or a row, whichever takes more.
    member this.numberBits = max this.slotBits this.rowBits

    member this.width = this.generationBits + this.numberBits + 1 + (if this.holdsActors then 2 else 0) + this.nodeBits

/// What a thread's name says, taken apart.
type Name =
    { node: int
      creator: bool
      slot: int
      generation: int }

let nameCell (layout: NameLayout) (name: Name) : uint64 =
    uint64 name.generation
    ||| (uint64 name.slot <<< layout.generationBits)
    ||| ((if name.creator then 1UL else 0UL) <<< (layout.generationBits + layout.numberBits))
    ||| (uint64 name.node <<< (layout.cellWidth - layout.nodeBits))

let nameOfCell (layout: NameLayout) (cell: uint64) : Name =
    let field (low: int) (bits: int) = int ((cell >>> low) &&& cellMask bits)

    { generation = field 0 layout.generationBits
      slot = field layout.generationBits layout.numberBits
      creator = field (layout.generationBits + layout.numberBits) 1 = 1
      node = field (layout.cellWidth - layout.nodeBits) layout.nodeBits }

/// What an actor's name says, taken apart.
type ActorName =
    { node: int
      row: int
      generation: int }

/// The bit of a name that says it is an actor's.
let private actorBit (layout: NameLayout) = layout.generationBits + layout.numberBits + 1

let actorCell (layout: NameLayout) (name: ActorName) : uint64 =
    uint64 name.generation
    ||| (uint64 name.row <<< layout.generationBits)
    ||| (1UL <<< actorBit layout)
    ||| (uint64 name.node <<< (layout.cellWidth - layout.nodeBits))

let isActorCell (layout: NameLayout) (cell: uint64) = layout.holdsActors && (cell >>> actorBit layout) &&& 1UL = 1UL

let actorOfCell (layout: NameLayout) (cell: uint64) : ActorName =
    let field (low: int) (bits: int) = int ((cell >>> low) &&& cellMask bits)

    { generation = field 0 layout.generationBits
      row = field layout.generationBits layout.numberBits
      node = field (layout.cellWidth - layout.nodeBits) layout.nodeBits }

/// The bit a destination carries when its message names its handler: the
/// one under the node, wherever the rest of the name is laid, so a core
/// can mark a name another core's build laid out.
let namedBit (layout: NameLayout) : uint64 = 1UL <<< (layout.cellWidth - layout.nodeBits - 1)

let isNamedCell (layout: NameLayout) (cell: uint64) = cell &&& namedBit layout <> 0UL

/// A word an actor runs for a message.
type Handler =
    { word: string
      address: int
      /// The cells a message for it carries.
      cells: int }

/// A compiled program for one core kind, and what the compiler derived
/// from it.
type ForthProgram =
    { instructions: Instruction[]
      /// The most cells the data stack ever holds.
      dataDepth: int
      /// The most cells the return stack ever holds.
      returnDepth: int
      /// Where each compiled word starts.
      words: (string * int) list
      /// The most cells one message holds, its destination not counted.
      messageCells: int
      /// A word calls itself, directly or through another. The two depths
      /// are then only what one pass through each word needs: how deep the
      /// program really goes is the program's own affair, and a thread that
      /// outgrows the stacks its core was built with is stopped by the
      /// core's fault.
      recursive: bool
      /// The kernels written in the program, for the arrays that run them.
      kernels: Kernels.Kernel list
      /// The words marked `handler`, each where it starts.
      handlers: Handler list
      /// The handler an actor runs for a plain message until it becomes
      /// another: the one marked `default`, or the only one.
      defaultHandler: Handler option
      /// Where each named own cell is among an actor's cells: what a host
      /// that writes an actor's cells goes by.
      owned: (string * int) list }
