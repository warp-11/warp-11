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

/// The window a program's `variable`s live in, and what plain `@` and `!`
/// reach.
let dataWindow = "data"

let portName (port: ForthPort) =
    match port with
    | StreamIn(name, _)
    | StreamOut(name, _)
    | Socket(name, _, _)
    | Window(name, _, _, _)
    | Runs(name, _, _, _)
    | Destination name -> name

/// A core kind: its cell, and what it can reach. With a program, a core.
type ForthKind =
    { name: string
      cellWidth: int
      ports: ForthPort list }

/// The most allocators a program declares.
let allocatorsMost = 4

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
    /// A message sent from the stack: the top is its destination and the
    /// `cells` under it are its cells, the deepest first. The thread waits
    /// off the core while a sender beside it takes them, and all are
    /// dropped.
    | SendCells of cells: int
    /// A thread made from the stack: the top is the address its word
    /// starts at, the cell under it the core that makes it, and the
    /// `cells` under that are handed to it. Sent as `SendCells` is.
    | SpawnCells of cells: int
    /// The thread's oldest waiting message, pushed whole: `cells` cells,
    /// the first deepest. The thread waits off the core until it has one
    /// and while the mailbox machine writes it onto the stack.
    | ReceiveCells of cells: int
    /// The thread ends and its slot is free.
    | EndThread
    /// A block of the program's allocator `allocator` is taken and is the
    /// thread's own from here on: what `own@` and `own!` reach. A thread
    /// has one; the block goes back when the thread ends. With no block
    /// left the thread is stopped by the core's fault.
    | OwnBlock of allocator: int
    /// A block of the program's allocator `allocator` is taken and its
    /// handle pushed: the core's number, a mark, and where the block
    /// starts. With no block left the thread is stopped by the core's
    /// fault.
    | Allocate of allocator: int
    /// The block whose handle is on top is given back to its allocator.
    | Free
    /// `(handle, place)` to the address of that cell of the block: the
    /// handle with the place added. A place outside the block, or a
    /// handle that is not this core's, stops the thread.
    | BlockPlace
    /// The block whose handle is on top is the one the thread has in use
    /// from here on: what `field@` and `field!` reach. A handle that is
    /// not this core's stops the thread.
    | UseBlock
    /// The thread stops where it is and whoever is debugging is told.
    | Break
    /// A message sent from the stack and then from the block the thread
    /// has in use: `cells` cells of the stack, and after them a run of the
    /// block's cells. Above the stack's cells are the run's first place,
    /// its step and its count, and on top where the message goes. The
    /// thread waits off the core while the run is read from the block. A
    /// run that is empty, longer than a message may be, or not inside the
    /// block sends nothing and stops the thread.
    | SendRun of cells: int
    /// The first `cells` cells of the message at the head of the thread's
    /// mailbox, onto its stack; the cells after them stay where they are,
    /// for a `ReceiveRun`. A message with no cell after them stops the
    /// thread.
    | ReceiveHead of cells: int
    /// The cells of the message at the head of the thread's mailbox, each
    /// written to the block the thread has in use: the first at the place
    /// under the top, each after it a step on, the step on top. What is
    /// left is how many there were. With no cell waiting, or a cell that
    /// falls outside the block, the thread is stopped.
    | ReceiveRun
    /// The core with one slot: the thread keeps the core, whatever its
    /// slice and whoever is woken, until it releases it or waits.
    | Hold
    | Release
    /// The thread leaves the core until it is woken, unless it was woken
    /// since it last waited. It releases the core either way.
    | Wait
    /// The thread whose number is on top is put among the ready if it is
    /// waiting, or will not wait the next time it does.
    | Wake
    /// The thread gives the core to a ready thread, if there is one and it
    /// does not hold the core.
    | Yield
    /// A thread made to start at the address on top, whose number replaces
    /// it. Waits in place for a number to be free.
    | MakeThread

/// How wide an index over `words` entries is.
let indexWidthOf (words: int) = bitsToHold words

/// What a run of words is offered as: the place of its first word, how
/// many words it is, and room for the longest; a shorter run leaves the
/// words past its count as they were.
let runFields (words: int) (word: NumberFormat) (most: int) : (string * NumberFormat) list =
    [ yield "place", unsignedInt (indexWidthOf words)
      yield "count", unsignedInt (bitsToHold most)
      for position in 0 .. most - 1 -> $"word%d{position}", word ]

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

/// The most cells a message may have, its destination not counted: each
/// count is an external operation of every kind.
let messageCellsMost = 16

/// The most cells of the stack a message has before a run of a block.
let runCellsMost = 7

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

          yield! [ OwnName; OwnCore; EndThread; Break ]

          for cells in 1..messageCellsMost do
              yield ReceiveCells cells

          for cells in 1..messageCellsMost do
              yield SendCells cells

          for cells in 0 .. messageCellsMost - 1 do
              yield SpawnCells cells

          for allocator in 0 .. allocatorsMost - 1 do
              yield OwnBlock allocator

          for allocator in 0 .. allocatorsMost - 1 do
              yield Allocate allocator

          yield! [ Free; BlockPlace; UseBlock ]

          // After every other, so that a core built without them has the
          // encodings it had.
          for cells in 0..runCellsMost do
              yield SendRun cells

          for cells in 1..runCellsMost do
              yield ReceiveHead cells

          yield ReceiveRun

          // The core with one slot's, after the rest for the same reason.
          yield! [ Hold; Release; Wait; Wake; Yield; MakeThread ] ]

    if operations.Length > externalOperationsMost then
        failwith
            $"core kind '{kind.name}' has %d{operations.Length} external operations; an instruction can name %d{externalOperationsMost}"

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
    | Allocate _
    | OwnCore -> shaped true 1
    | ReceiveCells _
    | ReceiveHead _ -> shaped true 0
    | PutField _
    | Offer _
    | Free
    | UseBlock
    | WriteWord _ -> shaped false -1
    | BlockPlace
    | ReceiveRun -> shaped true -1
    | Hold
    | Release
    | Wait
    | Yield -> shaped false 0
    | Wake -> shaped false -1
    | MakeThread -> shaped true 0
    | SendRun _
    | SendCells _
    | SpawnCells _ -> shaped true -1
    | EndThread
    | OwnBlock _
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
    | Some(Window(_, words, word, _)) -> [ unsignedInt (indexWidthOf words) ], word
    | _ -> failwith $"core kind '{kind.name}' has no socket or window called '{port}'"

let streamFields (kind: ForthKind) (port: string) : (string * NumberFormat) list =
    match findPort kind port with
    | Some(StreamIn(_, fields))
    | Some(StreamOut(_, fields)) -> fields
    | Some(Runs(_, words, word, most)) -> runFields words word most
    | _ -> failwith $"core kind '{kind.name}' has no stream called '{port}'"

/// How a thread's name is laid in a cell: at the bottom the generation
/// count of its slot, then the slot, then a bit that says the destination
/// is the core's thread creator and no thread; at the top the node.
type NameLayout =
    { cellWidth: int
      generationBits: int
      slotBits: int
      nodeBits: int }

    member this.width = this.generationBits + this.slotBits + 1 + this.nodeBits

/// What a name says, taken apart.
type Name =
    { node: int
      creator: bool
      slot: int
      generation: int }

let nameCell (layout: NameLayout) (name: Name) : uint64 =
    uint64 name.generation
    ||| (uint64 name.slot <<< layout.generationBits)
    ||| ((if name.creator then 1UL else 0UL) <<< (layout.generationBits + layout.slotBits))
    ||| (uint64 name.node <<< (layout.cellWidth - layout.nodeBits))

let nameOfCell (layout: NameLayout) (cell: uint64) : Name =
    let field (low: int) (bits: int) = int ((cell >>> low) &&& cellMask bits)

    { generation = field 0 layout.generationBits
      slot = field layout.generationBits layout.slotBits
      creator = field (layout.generationBits + layout.slotBits) 1 = 1
      node = field (layout.cellWidth - layout.nodeBits) layout.nodeBits }

/// A piece of a model's interface: how one of the program's variables is
/// shown or set, or a word that can be started. A program says them
/// outside any definition. They are for whoever shows the model, and cost
/// the core nothing.
type Widget =
    /// `1 501 2 101 slider number`: a variable, with the least and the
    /// most it may be set to, the step between, and what it starts as.
    | Slider of variable: string * least: int64 * most: int64 * step: int64 * value: int64
    /// `monitor history`: a variable, shown.
    | Monitor of variable: string
    /// `plot ones`: a variable, drawn against the model's ticks.
    | Plot of variable: string
    /// `button setup`, or `forever button go`: a word, started once or
    /// again and again until told to stop.
    | Button of word: string * forever: bool

/// Blocks of one size that a program's threads take and give back:
/// `24 64 allocator small` is 64 blocks of 24 cells on every core.
type Allocator =
    { name: string
      /// Cells in a block.
      cells: int
      /// Blocks each core has.
      blocks: int }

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
      /// Where each cell declared with `own` or `field` is in a block, by
      /// name: the first of each record is at 0.
      owned: (string * int) list
      /// The cells of the largest record the program declares.
      ownCells: int
      /// The allocators the program declares, in the order written.
      allocators: Allocator list
      /// The program's variables, each with the word of the `data` window
      /// it is and what it starts as: zero, or a slider's value.
      variables: (string * int * uint64) list
      /// The model's interface, in the order written.
      widgets: Widget list
      /// For the core with one slot: a thread's block is 2 to this many
      /// cells, the thread's number above the place in its address.
      threadBlockBits: int
      /// For the core with one slot: the cells of its memory, every
      /// thread's block and every allocator's. Zero for the other core.
      memoryCells: int }
