/// Kernels: arithmetic for an array of lanes, written as named formulas
/// in a block of a Forth program. A map kernel works an element out on
/// its own, its `step` repeated until its `until` holds; a sum kernel
/// adds products up over data. Nothing here is hardware: a kernel is
/// read, held to its kinds, turned into the steps a lane runs, and run
/// in software.
module Warp11.Forth.Kernels

open System

/// A kernel that is refused, and the line of the program where.
exception KernelError of line: int * message: string

let private refuse (line: int) (message: string) = raise (KernelError(line, message))

/// What a value is: a whole number, a number with a point at the array's
/// format, or the answer to a test.
type Kind =
    | Whole
    | Fixed
    | Flag

/// How many numbers a `given` name stands for.
type Shape =
    | One
    | Vector
    | Matrix

type Given =
    { name: string
      kind: Kind
      shape: Shape
      line: int }

type Operator =
    | Plus
    | Minus
    | Times
    | Less
    | LessOrEqual
    | Greater
    | GreaterOrEqual
    | Equal
    | Unequal
    | Both
    | Either
    | Smaller
    | Larger

type Expression =
    | WholeNumber of value: int64 * line: int
    | RealNumber of value: decimal * line: int
    | Value of name: string * line: int
    /// A number of a vector or a matrix, by the names it is indexed with.
    | Element of name: string * indexes: string list * line: int
    | Negated of Expression * line: int
    | Opposite of Expression * line: int
    | Binary of Operator * Expression * Expression * line: int
    | Choice of test: Expression * held: Expression * otherwise: Expression * line: int

type Formula =
    { name: string
      value: Expression
      line: int }

/// A kernel that works each element out on its own.
type MapKernel =
    { name: string
      line: int
      given: Given list
      first: Formula list
      step: Formula list
      /// The test that ends an element's steps; none when there is no `step`.
      until: Expression option
      gives: Expression
      result: Kind }

/// A kernel whose every result is a sum over data.
type SumKernel =
    { name: string
      line: int
      given: Given list
      result: string
      /// The index a result has, and the index the sum runs over.
      each: string
      over: string
      term: Expression
      kind: Kind }

type Kernel =
    | MapOver of MapKernel
    | SumOver of SumKernel

let nameOf (kernel: Kernel) =
    match kernel with
    | MapOver map -> map.name
    | SumOver sum -> sum.name

// ---- reading -----------------------------------------------------------------

type private Token = { text: string; line: int }

let private sections = [ "given"; "first"; "step"; "until"; "gives" ]

/// Names the array supplies: which element this is, and how many times
/// `step` has run for it.
let private supplied = [ "index"; "steps" ]

let private keywords =
    set (
        sections
        @ [ "if"; "then"; "else"; "or"; "and"; "not"; "min"; "max"; "sum"; "over"; "of"; "whole"; "fixed"; "matrix"; "vector"; "kernel"; "end" ]
    )

let private tokensOf (line: int) (text: string) : Token list =
    let text = text.ToLowerInvariant()

    let rec through (at: int) (belongs: char -> bool) =
        if at < text.Length && belongs text[at] then through (at + 1) belongs else at

    let rec go (at: int) (found: Token list) =
        if at >= text.Length || text[at] = '\\' then
            List.rev found
        elif Char.IsWhiteSpace text[at] then
            go (at + 1) found
        else
            let stop =
                if Char.IsLetter text[at] then
                    through at (fun c -> Char.IsLetterOrDigit c || c = '_')
                elif Char.IsDigit text[at] then
                    let whole = through at Char.IsDigit

                    if whole + 1 < text.Length && text[whole] = '.' && Char.IsDigit text[whole + 1] then
                        through (whole + 1) Char.IsDigit
                    else
                        whole
                elif at + 1 < text.Length && List.contains (text.Substring(at, 2)) [ "<="; ">="; "<>" ] then
                    at + 2
                elif "+-*<>=()[],".Contains(text[at]) then
                    at + 1
                else
                    refuse line $"'{text[at]}' has no meaning in a kernel"

            go stop ({ text = text.Substring(at, stop - at); line = line } :: found)

    go 0 []

let private isName (token: Token) = Char.IsLetter token.text[0] && not (keywords.Contains token.text)

let private expect (line: int) (text: string) (tokens: Token list) : Token list =
    match tokens with
    | token :: rest when token.text = text -> rest
    | token :: _ -> refuse token.line $"`{text}` is expected where '{token.text}' is"
    | [] -> refuse line $"the line ends where `{text}` is expected"

let private parseExpression (line: int) (tokens: Token list) : Expression * Token list =
    let chain (next: Token list -> Expression * Token list) (operators: (string * Operator) list) (repeats: bool) (tokens: Token list) =
        let rec more (left: Expression) (tokens: Token list) =
            match tokens with
            | token :: rest when operators |> List.exists (fst >> (=) token.text) ->
                let operator = operators |> List.find (fst >> (=) token.text) |> snd
                let right, rest = next rest
                let joined = Binary(operator, left, right, token.line)
                if repeats then more joined rest else joined, rest
            | _ -> left, tokens

        let left, rest = next tokens
        more left rest

    let rec whole (tokens: Token list) =
        match tokens with
        | { text = "if" } as word :: rest ->
            let test, rest = whole rest
            let held, rest = whole (expect line "then" rest)
            let otherwise, rest = whole (expect line "else" rest)
            Choice(test, held, otherwise, word.line), rest
        | _ -> either tokens

    and either tokens = chain both [ "or", Either ] true tokens
    and both tokens = chain opposite [ "and", Both ] true tokens

    and opposite tokens =
        match tokens with
        | { text = "not" } as word :: rest ->
            let value, rest = opposite rest
            Opposite(value, word.line), rest
        | _ -> compared tokens

    and compared tokens =
        chain
            added
            [ "<", Less; "<=", LessOrEqual; ">", Greater; ">=", GreaterOrEqual; "=", Equal; "<>", Unequal ]
            false
            tokens

    and added tokens = chain multiplied [ "+", Plus; "-", Minus ] true tokens
    and multiplied tokens = chain signed [ "*", Times ] true tokens

    and signed tokens =
        match tokens with
        | { text = "-" } as word :: rest ->
            let value, rest = signed rest
            Negated(value, word.line), rest
        | _ -> single tokens

    and single tokens =
        match tokens with
        | [] -> refuse line "the line ends where a value is expected"
        | { text = "(" } :: rest ->
            let value, rest = whole rest
            value, expect line ")" rest
        | { text = ("min" | "max") } as word :: rest ->
            let a, rest = whole (expect line "(" rest)
            let b, rest = whole (expect line "," rest)
            Binary((if word.text = "min" then Smaller else Larger), a, b, word.line), expect line ")" rest
        | token :: rest when Char.IsDigit token.text[0] ->
            if token.text.Contains '.' then
                RealNumber(Decimal.Parse(token.text, Globalization.CultureInfo.InvariantCulture), token.line), rest
            else
                match Int64.TryParse token.text with
                | true, value -> WholeNumber(value, token.line), rest
                | _ -> refuse token.line $"'{token.text}' is too large a number"
        | token :: rest when isName token ->
            let rec indexes (found: string list) (tokens: Token list) =
                match tokens with
                | { text = "[" } :: index :: { text = "]" } :: rest when isName index -> indexes (found @ [ index.text ]) rest
                | { text = "[" } as bracket :: _ -> refuse bracket.line $"'{token.text}' is indexed by one name in brackets, as in `{token.text}[i]`"
                | _ -> found, tokens

            match indexes [] rest with
            | [], rest -> Value(token.text, token.line), rest
            | found, rest -> Element(token.text, found, token.line), rest
        | token :: _ -> refuse token.line $"a value is expected where '{token.text}' is"

    whole tokens

let private kindName (kind: Kind) =
    match kind with
    | Whole -> "a whole number"
    | Fixed -> "a number with a point"
    | Flag -> "the answer to a test"

let private symbolOf (operator: Operator) =
    match operator with
    | Plus -> "+"
    | Minus -> "-"
    | Times -> "*"
    | Less -> "<"
    | LessOrEqual -> "<="
    | Greater -> ">"
    | GreaterOrEqual -> ">="
    | Equal -> "="
    | Unequal -> "<>"
    | Both -> "and"
    | Either -> "or"
    | Smaller -> "min"
    | Larger -> "max"

// ---- steps -------------------------------------------------------------------

/// The numbers an array works in: bits in one, and how many of them come
/// after the point of a number that has one.
type ArrayFormat = { width: int; fractionBits: int }

/// Which multiply a product is: only two numbers with a point lose the
/// bits after the point of their product.
type Product =
    | WholeByWhole
    | WholeByFixed
    | FixedByFixed

type Comparison =
    | IsLess
    | IsLessOrEqual
    | IsEqual
    | IsUnequal

/// What one step of a lane does. A whole number wraps where it does not
/// fit; a number with a point is held at the largest or the smallest.
type Operation =
    | Copy
    | Add of Kind
    | Subtract of Kind
    | Negate of Kind
    | Multiply of Product
    | Compare of Comparison
    | TakeSmaller
    | TakeLarger
    | AllOf
    | AnyOf
    | NoneOf
    /// The second of its three values where the first holds, else the third.
    | Choose

type Operand =
    | Register of int
    | GivenValue of int
    | Constant of int64
    | Index
    | Steps

type Step =
    { target: int
      operation: Operation
      values: Operand list }

/// A map kernel as a lane runs it.
type MapProgram =
    { name: string
      format: ArrayFormat
      given: Given list
      /// A register a named value, then the ones formulas work in.
      registers: string list
      first: Step list
      step: Step list
      /// The steps of the test run after `step`, and where its answer is.
      until: (Step list * Operand) option
      gives: Step list * Operand
      result: Kind }

let private operationOf (line: int) (operator: Operator) (a: Kind) (b: Kind) : (Operation * bool) * Kind =
    let straight operation kind = (operation, false), kind
    let swapped operation kind = (operation, true), kind

    match operator, a, b with
    | Plus, Whole, Whole -> straight (Add Whole) Whole
    | Plus, Fixed, Fixed -> straight (Add Fixed) Fixed
    | Minus, Whole, Whole -> straight (Subtract Whole) Whole
    | Minus, Fixed, Fixed -> straight (Subtract Fixed) Fixed
    | Times, Whole, Whole -> straight (Multiply WholeByWhole) Whole
    | Times, Fixed, Fixed -> straight (Multiply FixedByFixed) Fixed
    | Times, Whole, Fixed
    | Times, Fixed, Whole -> straight (Multiply WholeByFixed) Fixed
    | (Less | LessOrEqual | Greater | GreaterOrEqual | Equal | Unequal), (Whole | Fixed), _ when a = b ->
        match operator with
        | Less -> straight (Compare IsLess) Flag
        | LessOrEqual -> straight (Compare IsLessOrEqual) Flag
        | Greater -> swapped (Compare IsLess) Flag
        | GreaterOrEqual -> swapped (Compare IsLessOrEqual) Flag
        | Equal -> straight (Compare IsEqual) Flag
        | _ -> straight (Compare IsUnequal) Flag
    | Both, Flag, Flag -> straight AllOf Flag
    | Either, Flag, Flag -> straight AnyOf Flag
    | Smaller, (Whole | Fixed), _ when a = b -> straight TakeSmaller a
    | Larger, (Whole | Fixed), _ when a = b -> straight TakeLarger a
    | (Both | Either), _, _ -> refuse line $"`{symbolOf operator}` joins two tests, and has {kindName a} and {kindName b}"
    | _ ->
        refuse
            line
            $"`{symbolOf operator}` has {kindName a} and {kindName b}; a whole number is written with a point, as 2.0, to be a number with one"

/// What a name is in a kernel, while its formulas are read in order.
type private Scope =
    { given: Given list
      kinds: Map<string, Kind>
      /// The names a sum's numbers are indexed with.
      indexes: string list }

let rec private kindOf (scope: Scope) (expression: Expression) : Kind =
    match expression with
    | WholeNumber _ -> Whole
    | RealNumber _ -> Fixed
    | Value(name, line) ->
        match Map.tryFind name scope.kinds, scope.given |> List.tryFind (fun given -> given.name = name) with
        | Some kind, _ -> kind
        | None, Some given when given.shape = One -> given.kind
        | None, Some _ -> refuse line $"'{name}' is many numbers; one of them is `{name}[i]`"
        | None, None when List.contains name supplied -> refuse line $"`{name}` has no meaning here"
        | None, None -> refuse line $"'{name}' has no value yet"
    | Element(name, indexes, line) ->
        let unknown = indexes |> List.tryFind (fun index -> not (List.contains index scope.indexes))

        match scope.given |> List.tryFind (fun given -> given.name = name), unknown with
        | _, Some index when scope.indexes.IsEmpty -> refuse line $"`{name}[{index}]` is a number out of many, which only a sum kernel reads"
        | _, Some index -> refuse line $"'{index}' is not an index of this sum"
        | Some given, None when given.shape = Vector && indexes.Length = 1 -> given.kind
        | Some given, None when given.shape = Matrix && indexes = scope.indexes -> given.kind
        | Some given, None when given.shape = Matrix ->
            let wanted = scope.indexes |> List.map (fun index -> $"[{index}]") |> String.concat ""
            refuse line $"'{name}' is a matrix, read as `{name}{wanted}`"
        | Some given, None when given.shape = Vector -> refuse line $"'{name}' is a vector, read with one index"
        | Some _, None -> refuse line $"'{name}' is one number and takes no index"
        | None, None -> refuse line $"'{name}' is not given"
    | Negated(value, line) ->
        match kindOf scope value with
        | Flag -> refuse line "`-` is for a number; the opposite of a test is `not`"
        | kind -> kind
    | Opposite(value, line) ->
        match kindOf scope value with
        | Flag -> Flag
        | kind -> refuse line $"`not` is for a test, and has {kindName kind}"
    | Binary(operator, a, b, line) -> operationOf line operator (kindOf scope a) (kindOf scope b) |> snd
    | Choice(test, held, otherwise, line) ->
        match kindOf scope test, kindOf scope held, kindOf scope otherwise with
        | Flag, a, b when a = b -> a
        | Flag, a, b -> refuse line $"the two sides of `if` are {kindName a} and {kindName b}"
        | kind, _, _ -> refuse line $"`if` is followed by a test, and has {kindName kind}"

/// The lines of one section: its name, the line it starts on, and what
/// is written in it a line at a time.
type private Section =
    { title: string
      line: int
      lines: Token list list }

let private sectionsOf (name: string) (lines: Token list list) : Section list =
    let found =
        (([]: Section list), lines)
        ||> List.fold (fun found tokens ->
            match tokens, found with
            | head :: rest, _ when List.contains head.text sections ->
                { title = head.text; line = head.line; lines = (if rest.IsEmpty then [] else [ rest ]) } :: found
            | _, current :: earlier -> { current with lines = current.lines @ [ tokens ] } :: earlier
            | head :: _, [] ->
                let titles = sections |> List.map (fun title -> $"`{title}`") |> String.concat ", "
                refuse head.line $"'{head.text}' is in no part of kernel '{name}'; its parts are {titles}"
            | [], _ -> found)
        |> List.rev

    let places = found |> List.map (fun section -> List.findIndex ((=) section.title) sections)

    for (earlier, earlierPlace), (later, laterPlace) in List.pairwise (List.zip found places) do
        if laterPlace <= earlierPlace then
            let order = String.concat ", " sections
            refuse later.line $"`{later.title}` comes after `{earlier.title}` in kernel '{name}'; the parts go in the order {order}, each once"

    found

let private givenOf (lines: Token list list) : Given list =
    [ for tokens in lines do
          match tokens with
          | { text = ("whole" | "fixed") } as kind :: rest ->
              let shape, names =
                  match rest with
                  | { text = "matrix" } :: names -> Matrix, names
                  | { text = "vector" } :: names -> Vector, names
                  | names -> One, names

              if names.IsEmpty then
                  refuse kind.line $"`{kind.text}` is followed by the names that are given"

              for name in names do
                  if not (isName name) || List.contains name.text supplied then
                      refuse name.line $"'{name.text}' is a word of the kernel language, and cannot be the name of something given"

                  yield
                      { name = name.text
                        kind = (if kind.text = "whole" then Whole else Fixed)
                        shape = shape
                        line = name.line }
          | head :: _ -> refuse head.line $"what is given starts with its kind, `whole` or `fixed`, and this line starts with '{head.text}'"
          | [] -> () ]

let private formulaOf (tokens: Token list) : Formula =
    match tokens with
    | name :: { text = "=" } :: value when isName name ->
        if List.contains name.text supplied then
            refuse name.line $"`{name.text}` is the array's to set"

        match parseExpression name.line value with
        | expression, [] -> { name = name.text; value = expression; line = name.line }
        | _, extra :: _ -> refuse extra.line $"'{extra.text}' is left over after the formula for '{name.text}'"
    | head :: _ -> refuse head.line "a formula is a name, `=`, and what it is"
    | [] -> failwith "a formula with no tokens"

let private wholeLine (title: string) (section: Section) : Token list =
    match section.lines with
    | [ tokens ] -> tokens
    | [] -> refuse section.line $"`{title}` has nothing after it"
    | _ :: second :: _ -> refuse second.Head.line $"`{title}` is one line"

let private mapOf (name: string) (line: int) (given: Given list) (found: Section list) : MapKernel =
    let part title = found |> List.tryFind (fun section -> section.title = title)
    let formulas title = part title |> Option.map (fun section -> section.lines |> List.map formulaOf) |> Option.defaultValue []

    for item in given do
        if item.shape <> One then
            refuse item.line $"'{item.name}' is many numbers, which only a sum kernel is given"

    let settle (scope: Scope) (formula: Formula) =
        if given |> List.exists (fun item -> item.name = formula.name) then
            refuse formula.line $"'{formula.name}' is given, and a kernel does not change what it is given"

        let kind = kindOf scope formula.value

        match Map.tryFind formula.name scope.kinds with
        | Some earlier when earlier <> kind -> refuse formula.line $"'{formula.name}' was {kindName earlier} and this makes it {kindName kind}"
        | _ -> { scope with kinds = Map.add formula.name kind scope.kinds }

    let first = formulas "first"
    let step = formulas "step"
    let starting = { given = given; kinds = Map.ofList [ "index", Whole ]; indexes = [] }
    let afterFirst = first |> List.fold settle starting
    let stepping = { afterFirst with kinds = Map.add "steps" Whole afterFirst.kinds }
    let afterStep = step |> List.fold settle stepping

    let until =
        match part "until", part "step" with
        | Some section, Some _ ->
            match parseExpression section.line (wholeLine "until" section) with
            | test, [] ->
                match kindOf afterStep test with
                | Flag -> Some test
                | kind -> refuse section.line $"`until` is a test, and has {kindName kind}"
            | _, extra :: _ -> refuse extra.line $"'{extra.text}' is left over after the test"
        | Some section, None -> refuse section.line "`until` ends the steps of a `step`, and this kernel has none"
        | None, Some section -> refuse section.line "`step` needs an `until` to say when an element is finished"
        | None, None -> None

    let closing = if step.IsEmpty then afterFirst else afterStep

    match part "gives" with
    | None -> refuse line $"kernel '{name}' has no `gives`"
    | Some section ->
        match parseExpression section.line (wholeLine "gives" section) with
        | gives, [] ->
            { name = name
              line = line
              given = given
              first = first
              step = step
              until = until
              gives = gives
              result = kindOf closing gives }
        | _, extra :: _ -> refuse extra.line $"'{extra.text}' is left over after what the kernel gives"

let private sumOf (name: string) (line: int) (given: Given list) (found: Section list) (gives: Token list) : SumKernel =
    for section in found do
        if section.title <> "given" && section.title <> "gives" then
            refuse section.line $"a sum kernel is `given` and `gives`; it has no `{section.title}`"

    match gives with
    | result :: { text = "[" } :: each :: { text = "]" } :: { text = "=" } :: { text = "sum" } :: { text = "over" } :: over :: { text = "of" } :: term when
        isName result && isName each && isName over
        ->
        if each.text = over.text then
            refuse over.line $"the sum runs over '{over.text}', which is already the index of '{result.text}'"

        if given |> List.exists (fun item -> item.name = result.text) then
            refuse result.line $"'{result.text}' is given, and a kernel does not change what it is given"

        match parseExpression result.line term with
        | expression, [] ->
            let scope = { given = given; kinds = Map.empty; indexes = [ each.text; over.text ] }

            match kindOf scope expression with
            | Flag -> refuse result.line "a sum adds numbers up, and this is a test"
            | kind ->
                { name = name
                  line = line
                  given = given
                  result = result.text
                  each = each.text
                  over = over.text
                  term = expression
                  kind = kind }
        | _, extra :: _ -> refuse extra.line $"'{extra.text}' is left over after what is summed"
    | head :: _ -> refuse head.line "a sum is written `y[i] = sum over j of` and what is added up"
    | [] -> refuse line "a sum is written `y[i] = sum over j of` and what is added up"

let private kernelOf (name: string) (line: int) (lines: Token list list) : Kernel =
    let found = sectionsOf name lines
    let given = found |> List.tryFind (fun section -> section.title = "given") |> Option.map (fun section -> givenOf section.lines) |> Option.defaultValue []

    for (_, same) in given |> List.groupBy (fun item -> item.name) do
        if same.Length > 1 then
            refuse same[1].line $"'{same[1].name}' is given twice"

    match found |> List.tryFind (fun section -> section.title = "gives") with
    | Some { lines = [ tokens ] } when tokens |> List.exists (fun token -> token.text = "sum") -> SumOver(sumOf name line given found tokens)
    | _ -> MapOver(mapOf name line given found)

/// The kernels written in `source`, and the source with their lines
/// emptied, so that every other line keeps its number. A kernel runs from
/// a line `kernel` and its name to a line that is only `end`.
let kernelsIn (source: string) : string * Kernel list =
    let lines = source.Split '\n'
    let words (line: string) = line.Split([| ' '; '\t'; '\r' |], StringSplitOptions.RemoveEmptyEntries) |> List.ofArray

    let rec go (at: int) (found: Kernel list) =
        if at >= lines.Length then
            List.rev found
        else
            match words lines[at] with
            | head :: rest when head.ToLowerInvariant() = "kernel" ->
                let name =
                    match rest with
                    | [ name ] -> name.ToLowerInvariant()
                    | _ -> refuse (at + 1) "`kernel` is followed by the kernel's name, and its parts start on the next line"

                let ends =
                    [ at + 1 .. lines.Length - 1 ]
                    |> List.tryFind (fun line -> words lines[line] |> List.map (fun word -> word.ToLowerInvariant()) = [ "end" ])

                match ends with
                | None -> refuse (at + 1) $"kernel '{name}' has no line that is only `end`"
                | Some last ->
                    let body = [ for line in at + 1 .. last - 1 -> tokensOf (line + 1) lines[line] ] |> List.filter (List.isEmpty >> not)

                    if found |> List.exists (fun kernel -> nameOf kernel = name) then
                        refuse (at + 1) $"there are two kernels called '{name}'"

                    let kernel = kernelOf name (at + 1) body

                    for line in at..last do
                        lines[line] <- ""

                    go (last + 1) (kernel :: found)
            | _ -> go (at + 1) found

    let kernels = go 0 []
    String.concat "\n" lines, kernels

// ---- a map kernel as steps -------------------------------------------------------

let private smallest (format: ArrayFormat) = -(1L <<< (format.width - 1))
let private largest (format: ArrayFormat) = (1L <<< (format.width - 1)) - 1L

let private constantOf (format: ArrayFormat) (expression: Expression) : int64 option =
    let fitting (line: int) (what: string) (value: decimal) =
        if value < decimal (smallest format) || value > decimal (largest format) then
            refuse line $"{what} does not fit the array's numbers of %d{format.width} bits, %d{format.fractionBits} after the point"

        Some(int64 value)

    let rec go (sign: decimal) (expression: Expression) =
        match expression with
        | WholeNumber(value, line) -> fitting line $"%d{value}" (sign * decimal value)
        | RealNumber(value, line) -> fitting line $"{value}" (Math.Round(sign * value * decimal (1L <<< format.fractionBits)))
        | Negated(value, _) -> go (-sign) value
        | _ -> None

    go 1m expression

/// The steps a lane runs for `kernel` on an array of `format`.
let stepsOf (format: ArrayFormat) (kernel: MapKernel) : MapProgram =
    let named = (kernel.first @ kernel.step) |> List.map (fun formula -> formula.name) |> List.distinct
    let most = ref 0

    let kinds =
        let settle (kinds: Map<string, Kind>) (formula: Formula) =
            Map.add formula.name (kindOf { given = kernel.given; kinds = kinds; indexes = [] } formula.value) kinds

        (kernel.first @ kernel.step) |> List.fold settle (Map.ofList [ "index", Whole; "steps", Whole ])

    let scope = { given = kernel.given; kinds = kinds; indexes = [] }

    /// The steps that work `expression` out, in order, with the last
    /// writing `target` when there is one; and where the value then is.
    let compile (target: int option) (expression: Expression) : Step list * Operand =
        let steps = ResizeArray<Step>()
        let working = ref 0

        let fresh () =
            working.Value <- working.Value + 1
            most.Value <- max most.Value working.Value
            named.Length + working.Value - 1

        let rec operand (expression: Expression) : Operand =
            match constantOf format expression, expression with
            | Some value, _ -> Constant value
            | None, Value("index", _) -> Index
            | None, Value("steps", _) -> Steps
            | None, Value(name, _) ->
                match kernel.given |> List.tryFindIndex (fun given -> given.name = name) with
                | Some at -> GivenValue at
                | None -> Register(List.findIndex ((=) name) named)
            | None, _ ->
                let into = fresh ()
                compute into expression
                Register into

        and compute (into: int) (expression: Expression) : unit =
            let step operation values = steps.Add { target = into; operation = operation; values = values }

            match constantOf format expression, expression with
            | Some _, _
            | None, Value _ -> step Copy [ operand expression ]
            | None, Negated(value, _) -> step (Negate(kindOf scope value)) [ operand value ]
            | None, Opposite(value, _) -> step NoneOf [ operand value ]
            | None, Binary(operator, a, b, line) ->
                let (operation, swapped), _ = operationOf line operator (kindOf scope a) (kindOf scope b)
                let left = operand a
                let right = operand b
                step operation (if swapped then [ right; left ] else [ left; right ])
            | None, Choice(test, held, otherwise, _) ->
                let test = operand test
                let held = operand held
                step Choose [ test; held; operand otherwise ]
            | None, (WholeNumber _ | RealNumber _ | Element _) -> failwith "a kernel that was not held to its kinds"

        match target with
        | Some into ->
            compute into expression
            List.ofSeq steps, Register into
        | None ->
            let value = operand expression
            List.ofSeq steps, value

    let formulas (list: Formula list) =
        list |> List.collect (fun formula -> compile (Some(List.findIndex ((=) formula.name) named)) formula.value |> fst)

    let first = formulas kernel.first
    let step = formulas kernel.step
    let until = kernel.until |> Option.map (compile None)
    let gives = compile None kernel.gives

    { name = kernel.name
      format = format
      given = kernel.given
      registers = named @ [ for at in 0 .. most.Value - 1 -> $"t%d{at}" ]
      first = first
      step = step
      until = until
      gives = gives
      result = kernel.result }

/// The steps of `program` as text, a line a step.
let describe (program: MapProgram) : string list =
    let operand (value: Operand) =
        match value with
        | Register at -> program.registers[at]
        | GivenValue at -> program.given[at].name
        | Constant value -> string value
        | Index -> "index"
        | Steps -> "steps"

    let line (step: Step) =
        let values = step.values |> List.map operand
        let target = program.registers[step.target]

        let infix symbol = $"    {target} = {values[0]} {symbol} {values[1]}"

        match step.operation with
        | Copy -> $"    {target} = {values[0]}"
        | Add _ -> infix "+"
        | Subtract _ -> infix "-"
        | Negate _ -> $"    {target} = - {values[0]}"
        | Multiply FixedByFixed -> infix "*" + "    with a point"
        | Multiply _ -> infix "*"
        | Compare IsLess -> infix "<"
        | Compare IsLessOrEqual -> infix "<="
        | Compare IsEqual -> infix "="
        | Compare IsUnequal -> infix "<>"
        | TakeSmaller -> $"    {target} = min({values[0]}, {values[1]})"
        | TakeLarger -> $"    {target} = max({values[0]}, {values[1]})"
        | AllOf -> infix "and"
        | AnyOf -> infix "or"
        | NoneOf -> $"    {target} = not {values[0]}"
        | Choose -> $"    {target} = if {values[0]} then {values[1]} else {values[2]}"

    let part (title: string) (steps: Step list) (closing: string option) =
        if steps.IsEmpty && closing.IsNone then
            []
        else
            [ yield $"  {title}"
              yield! steps |> List.map line
              match closing with
              | Some text -> yield $"    {text}"
              | None -> () ]

    let multiplies (steps: Step list) =
        steps
        |> List.filter (fun step ->
            match step.operation with
            | Multiply _ -> true
            | _ -> false)
        |> List.length

    let untilSteps, untilAt =
        match program.until with
        | Some(steps, at) -> steps, Some $"finished when {operand at}"
        | None -> [], None

    let pass = program.step @ untilSteps

    [ yield $"kernel {program.name}: %d{program.registers.Length} registers"
      yield! part "first" program.first None
      yield! part "step" program.step None
      yield! part "until" untilSteps untilAt
      yield! part "gives" (fst program.gives) (Some $"the result is {operand (snd program.gives)}")
      if not pass.IsEmpty then
          yield $"  a pass is %d{pass.Length} steps, %d{multiplies pass} of them multiplies" ]

// ---- in software -------------------------------------------------------------

let private wrapped (format: ArrayFormat) (value: int64) : int64 =
    let spare = 64 - format.width
    (value <<< spare) >>> spare

let private held (format: ArrayFormat) (value: int64) : int64 = max (smallest format) (min (largest format) value)

let private fitted (format: ArrayFormat) (kind: Kind) (value: int64) : int64 =
    match kind with
    | Fixed -> held format value
    | Whole
    | Flag -> wrapped format value

let private flag (holds: bool) = if holds then 1L else 0L

/// What an operation makes of its values, for numbers of 32 bits or fewer.
let private applied (format: ArrayFormat) (operation: Operation) (values: int64 list) : int64 =
    match operation, values with
    | Copy, [ a ] -> a
    | Add kind, [ a; b ] -> fitted format kind (a + b)
    | Subtract kind, [ a; b ] -> fitted format kind (a - b)
    | Negate kind, [ a ] -> fitted format kind (-a)
    | Multiply WholeByWhole, [ a; b ] -> wrapped format (a * b)
    | Multiply WholeByFixed, [ a; b ] -> held format (a * b)
    | Multiply FixedByFixed, [ a; b ] -> held format ((a * b) >>> format.fractionBits)
    | Compare IsLess, [ a; b ] -> flag (a < b)
    | Compare IsLessOrEqual, [ a; b ] -> flag (a <= b)
    | Compare IsEqual, [ a; b ] -> flag (a = b)
    | Compare IsUnequal, [ a; b ] -> flag (a <> b)
    | TakeSmaller, [ a; b ] -> min a b
    | TakeLarger, [ a; b ] -> max a b
    | AllOf, [ a; b ] -> a &&& b
    | AnyOf, [ a; b ] -> a ||| b
    | NoneOf, [ a ] -> 1L - a
    | Choose, [ test; a; b ] -> if test <> 0L then a else b
    | _ -> failwith $"a step of %A{operation} with %d{values.Length} values"

/// What a run of a map kernel gave.
type MapRun =
    { /// A result an element, in order; a test's answer is 1 or 0.
      results: int64[]
      /// Passes through `step`, all elements together.
      passes: int64 }

let private givenValues (what: string) (wanted: Given list) (given: (string * 'value) list) : 'value list =
    for name, _ in given do
        if not (wanted |> List.exists (fun item -> item.name = name)) then
            failwith $"{what} is not given '{name}'"

    [ for item in wanted ->
          match given |> List.tryFind (fst >> (=) item.name) with
          | Some(_, value) -> value
          | None -> failwith $"{what} is given '{item.name}', and the run does not say what it is" ]

/// `program` in software, for `count` elements from `start`.
let runMap (program: MapProgram) (given: (string * int64) list) (start: int) (count: int) : MapRun =
    let format = program.format
    let values = givenValues $"kernel '{program.name}'" program.given given |> Array.ofList

    let element (index: int) =
        let registers = Array.zeroCreate<int64> program.registers.Length
        let steps = ref 0L

        let read (operand: Operand) =
            match operand with
            | Register at -> registers[at]
            | GivenValue at -> values[at]
            | Constant value -> value
            | Index -> wrapped format (int64 index)
            | Steps -> steps.Value

        let run (list: Step list) =
            for step in list do
                registers[step.target] <- applied format step.operation (step.values |> List.map read)

        run program.first

        match program.until with
        | Some(test, answer) ->
            let mutable finished = false

            while not finished do
                run program.step
                steps.Value <- steps.Value + 1L
                run test
                finished <- read answer <> 0L

                if not finished && steps.Value > largest format then
                    failwith $"kernel '{program.name}' never finishes element %d{index}"
        | None -> ()

        run (fst program.gives)
        struct (read (snd program.gives), steps.Value)

    let worked = Array.Parallel.init count (fun at -> element (start + at))

    { results = worked |> Array.map (fun (struct (result, _)) -> result)
      passes = worked |> Array.sumBy (fun (struct (_, steps)) -> steps) }

/// Results that are tests' answers, 32 to a cell, the first in the lowest
/// bit: what an array sends for results of one bit.
let packed (results: int64[]) : uint32[] =
    results
    |> Array.chunkBySize 32
    |> Array.map (fun cell -> cell |> Array.indexed |> Array.fold (fun bits (at, result) -> bits ||| (uint32 result <<< at)) 0u)

/// The numbers a sum kernel is run on.
type SumData =
    { ones: (string * int64) list
      vectors: (string * int64[]) list
      matrices: (string * int64[][]) list }

/// `kernel` in software on an array of `format`: a result for each row.
let runSum (format: ArrayFormat) (kernel: SumKernel) (data: SumData) : int64[] =
    let what = $"kernel '{kernel.name}'"
    let pick (shape: Shape) = kernel.given |> List.filter (fun given -> given.shape = shape)
    let ones = List.zip (pick One |> List.map (fun given -> given.name)) (givenValues what (pick One) data.ones) |> Map.ofList
    let vectors = List.zip (pick Vector |> List.map (fun given -> given.name)) (givenValues what (pick Vector) data.vectors) |> Map.ofList
    let matrices = List.zip (pick Matrix |> List.map (fun given -> given.name)) (givenValues what (pick Matrix) data.matrices) |> Map.ofList
    let scope = { given = kernel.given; kinds = Map.empty; indexes = [ kernel.each; kernel.over ] }

    let rec uses (expression: Expression) : (string * string list) list =
        match expression with
        | Element(name, indexes, _) -> [ name, indexes ]
        | Negated(value, _)
        | Opposite(value, _) -> uses value
        | Binary(_, a, b, _) -> uses a @ uses b
        | Choice(test, a, b, _) -> uses test @ uses a @ uses b
        | WholeNumber _
        | RealNumber _
        | Value _ -> []

    let lengths (index: string) =
        [ for name, indexes in uses kernel.term do
              match indexes with
              | [ only ] when only = index -> yield name, vectors[name].Length
              | [ each; _ ] when each = index -> yield name, matrices[name].Length
              | [ _; over ] when over = index -> yield! matrices[name] |> Array.map (fun row -> name, row.Length)
              | _ -> () ]

    let extent (index: string) =
        match lengths index |> List.distinctBy snd with
        | [ _, length ] -> length
        | [] -> failwith $"{what} reads nothing by '{index}', so nothing says how far it runs"
        | (first, a) :: (second, b) :: _ -> failwith $"{what}: '{first}' has %d{a} by '{index}' and '{second}' has %d{b}"

    let rows = extent kernel.each
    let columns = extent kernel.over

    let term (row: int) (column: int) : int64 =
        let at (index: string) = if index = kernel.each then row else column

        let rec value (expression: Expression) : int64 =
            match constantOf format expression, expression with
            | Some constant, _ -> constant
            | None, Value(name, _) -> ones[name]
            | None, Element(name, [ index ], _) -> vectors[name][at index]
            | None, Element(name, _, _) -> matrices[name][row][column]
            | None, Negated(inner, _) -> applied format (Negate(kindOf scope inner)) [ value inner ]
            | None, Opposite(inner, _) -> applied format NoneOf [ value inner ]
            | None, Binary(operator, a, b, line) ->
                let (operation, swapped), _ = operationOf line operator (kindOf scope a) (kindOf scope b)
                applied format operation (if swapped then [ value b; value a ] else [ value a; value b ])
            | None, Choice(test, a, b, _) -> if value test <> 0L then value a else value b
            | None, (WholeNumber _ | RealNumber _) -> failwith "a number that is no constant"

        value kernel.term

    Array.Parallel.init rows (fun row ->
        (0L, [ 0 .. columns - 1 ]) ||> List.fold (fun sum column -> applied format (Add kernel.kind) [ sum; term row column ]))
