/// The canonical instruction set: what an instruction means, and the 16-bit
/// encoding a development build runs. `notes/FORTH_INSTRUCTIONS.md` is the
/// description this file, the twin and the core are each written from.
module Warp11.Forth.Instructions

/// Bits in an instruction.
let instructionWidth = 16

/// Bits in a code address, and so the most instructions a core kind holds.
let addressWidth = 13

/// Bits a literal instruction carries.
let literalWidth = 15

/// Bits naming an external operation.
let externalIndexWidth = 8

/// What a compute instruction makes the new top of the data stack from the
/// old top (`T`), the cell under it (`N`) and the top of the return stack
/// (`R`). Declaration order is the encoding.
type Operation =
    | KeepTop
    | TakeNext
    | TakeReturn
    | Add
    | Subtract
    | And
    | Or
    | Xor
    | Invert
    | Equal
    | LessSigned
    | LessUnsigned
    | IsZero
    | ShiftLeft
    | ShiftRightSigned
    | ShiftRightUnsigned
    | ExtendLiteral

let operations =
    [ KeepTop; TakeNext; TakeReturn; Add; Subtract; And; Or; Xor; Invert; Equal; LessSigned; LessUnsigned; IsZero
      ShiftLeft; ShiftRightSigned; ShiftRightUnsigned; ExtendLiteral ]

let operationCode (operation: Operation) = List.findIndex ((=) operation) operations

/// A compute instruction: one cycle, always.
type Compute =
    { operation: Operation
      /// `pc` := `R`.
      returns: bool
      /// The old top is written to the data stack, where it becomes `N`.
      writeNext: bool
      /// The old top is written to the return stack.
      writeReturn: bool
      /// The data stack pointer moves by this: +1, 0 or -1.
      dataMove: int
      /// The return stack pointer moves by this: +1, 0 or -1.
      returnMove: int }

/// An external instruction: operation `index` of the core kind's ports, held
/// until that operation is done.
type External =
    { index: int
      /// `pc` := `R`, and the return stack drops one.
      returns: bool
      /// The operation hands back a cell, which becomes the top; otherwise
      /// the top becomes `N`.
      takesResult: bool
      dataMove: int }

type Instruction =
    | Literal of value: int
    | Jump of address: int
    | Branch of address: int
    | Call of address: int
    | Compute of Compute
    | External of External

let compute operation =
    { operation = operation
      returns = false
      writeNext = false
      writeReturn = false
      dataMove = 0
      returnMove = 0 }

let private moveBits (what: string) (move: int) =
    match move with
    | 0 -> 0
    | 1 -> 1
    | -1 -> 3
    | _ -> failwith $"{what} moves by %d{move}; a stack pointer moves by +1, 0 or -1"

let private moveOf (bits: int) =
    match bits with
    | 0 -> Some 0
    | 1 -> Some 1
    | 3 -> Some -1
    | _ -> None

let private bit (flag: bool) (position: int) = if flag then 1 <<< position else 0

let private inRange (what: string) (bits: int) (value: int) =
    if value < 0 || value >= (1 <<< bits) then
        failwith $"{what} %d{value} does not fit %d{bits} bits"

    value

let encode (instruction: Instruction) : int =
    match instruction with
    | Literal value -> 0x8000 ||| inRange "literal" literalWidth value
    | Jump address -> inRange "jump address" addressWidth address
    | Branch address -> 0x2000 ||| inRange "branch address" addressWidth address
    | Call address -> 0x4000 ||| inRange "call address" addressWidth address
    | Compute c ->
        0x6000
        ||| bit c.returns 11
        ||| bit c.writeNext 10
        ||| bit c.writeReturn 9
        ||| (moveBits "the data stack" c.dataMove <<< 7)
        ||| (moveBits "the return stack" c.returnMove <<< 5)
        ||| operationCode c.operation
    | External e ->
        0x7000
        ||| bit e.returns 11
        ||| bit e.takesResult 10
        ||| (moveBits "the data stack" e.dataMove <<< 8)
        ||| inRange "external operation" externalIndexWidth e.index

/// The instruction a word encodes, or `None` for a word that is not one: a
/// free operation code, or a stack move of two.
let decode (word: int) : Instruction option =
    let flag position = (word >>> position) &&& 1 = 1

    if flag 15 then
        Some(Literal(word &&& 0x7FFF))
    else
        match (word >>> 13) &&& 0x3 with
        | 0 -> Some(Jump(word &&& 0x1FFF))
        | 1 -> Some(Branch(word &&& 0x1FFF))
        | 2 -> Some(Call(word &&& 0x1FFF))
        | _ when not (flag 12) ->
            match moveOf ((word >>> 7) &&& 3), moveOf ((word >>> 5) &&& 3), List.tryItem (word &&& 0x1F) operations with
            | Some dataMove, Some returnMove, Some operation ->
                Some(
                    Compute
                        { operation = operation
                          returns = flag 11
                          writeNext = flag 10
                          writeReturn = flag 9
                          dataMove = dataMove
                          returnMove = returnMove }
                )
            | _ -> None
        | _ ->
            moveOf ((word >>> 8) &&& 3)
            |> Option.map (fun dataMove ->
                External
                    { index = word &&& 0xFF
                      returns = flag 11
                      takesResult = flag 10
                      dataMove = dataMove })

/// The low `width` bits set.
let cellMask (width: int) = if width >= 64 then System.UInt64.MaxValue else (1UL <<< width) - 1UL

/// All ones, the flag a comparison leaves when it holds.
let trueFlag (width: int) = cellMask width

/// What a compute operation makes of `T`, `N` and `R` at a cell width.
let evaluate (cellWidth: int) (operation: Operation) (top: uint64) (next: uint64) (returnTop: uint64) : uint64 =
    let mask = cellMask cellWidth
    let signBit = 1UL <<< (cellWidth - 1)
    let flag condition = if condition then mask else 0UL
    let biased (cell: uint64) = cell ^^^ signBit

    let result =
        match operation with
        | KeepTop -> top
        | TakeNext -> next
        | TakeReturn -> returnTop
        | Add -> next + top
        | Subtract -> next - top
        | And -> next &&& top
        | Or -> next ||| top
        | Xor -> next ^^^ top
        | Invert -> ~~~top
        | Equal -> flag (next = top)
        | LessSigned -> flag (biased next < biased top)
        | LessUnsigned -> flag (next < top)
        | IsZero -> flag (top = 0UL)
        | ShiftLeft -> top <<< 1
        | ShiftRightSigned -> (top >>> 1) ||| (top &&& signBit)
        | ShiftRightUnsigned -> top >>> 1
        | ExtendLiteral -> (next <<< literalWidth) ||| top

    result &&& mask
