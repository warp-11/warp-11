[<AutoOpen>]
module Warp11.Hazard3.Clocked

open Warp11

/// The former for every module of the port with state: upstream's pins,
/// `clk` and an active-low `rst_n`. The reset is synchronous here where
/// upstream's is asynchronous (`notes/HAZARD3_PORT.md`, fork 1).
let defClocked name (io: Ports -> 'io) (body: 'io -> unit) =
    defModuleClocked
        { clockPort = "clk"
          resetPort = "rst_n"
          resetActiveLow = true }
        name
        io
        body

/// A value given upstream's name for it, so that it can be sliced and so
/// that it is found by that name in a waveform.
let named (name: string) (value: Expr) =
    let signal = wire name (typeOf value)
    value ==> signal
    signal

/// Whether some value is taken by both patterns: there is no bit that both
/// name and name differently.
let private overlap (a: BitPattern) (b: BitPattern) =
    a.patternMask &&& b.patternMask &&& (a.patternBits ^^^ b.patternBits) = 0UL

/// Whether a value is a pattern's, worked out a field at a time, a field a
/// run of bits (`hi`, `lo`). Patterns of an encoding with fields mostly
/// differ in a few of them and agree in the rest, so each field's comparison
/// is made once, under a name, and a pattern's match is the AND of its
/// fields'. The bits of a pattern outside every field are compared as they
/// are.
type FieldMatches(value: Expr, fields: (int * int) list) =
    let made = System.Collections.Generic.Dictionary<int * int * uint64 * uint64, Expr>()

    member _.Of(pattern: BitPattern) : Expr =
        let ones (bits: int) = if bits >= 64 then System.UInt64.MaxValue else (1UL <<< bits) - 1UL

        let inFields =
            [ for hi, lo in fields do
                  let fieldWidth = hi - lo + 1
                  let mask = (pattern.patternMask >>> lo) &&& ones fieldWidth
                  let bits = (pattern.patternBits >>> lo) &&& ones fieldWidth

                  if mask <> 0UL then
                      match made.TryGetValue((hi, lo, mask, bits)) with
                      | true, existing -> existing
                      | _ ->
                          let text =
                              System.String
                                  [| for bit in fieldWidth - 1 .. -1 .. 0 ->
                                         if (mask >>> bit) &&& 1UL = 0UL then 'x'
                                         elif (bits >>> bit) &&& 1UL = 1UL then '1'
                                         else '0' |]

                          let fieldPattern =
                              { patternWidth = fieldWidth
                                patternMask = mask
                                patternBits = bits }

                          let matched = named $"field_%d{hi}_%d{lo}_is_{text}" (matches fieldPattern (slice hi lo value))
                          made.Add((hi, lo, mask, bits), matched)
                          matched ]

        let covered = fields |> List.fold (fun all (hi, lo) -> all ||| (ones (hi - lo + 1) <<< lo)) 0UL
        let outside = pattern.patternMask &&& ~~~covered

        let rest =
            if outside = 0UL then
                []
            else
                [ matches
                      { pattern with
                          patternMask = outside
                          patternBits = pattern.patternBits &&& outside }
                      value ]

        match inFields @ rest with
        | [] -> lit 1UL 1
        | parts -> List.reduce (&&&) parts

/// A signal an arm of `casezTable` gives a value, and when: always, or only
/// where a condition the arm reads holds.
type Drive =
    { target: Expr
      value: Expr
      condition: Expr option }

/// A signal given a value by an arm; a bare number takes the signal's width.
let inline (<--) (target: Expr) value : Drive =
    { target = target
      value = (Widen $ value) (width target)
      condition = None }

/// The same drives, only where the condition holds.
let whenever (condition: Expr) (drives: Drive list) : Drive list =
    [ for drive in drives ->
          { drive with
              condition =
                  Some(
                      match drive.condition with
                      | Some inner -> inner &&& condition
                      | None -> condition
                  ) } ]

/// Verilog's `casez` over patterns as a table: each arm is a list of the
/// signals it gives values, `defaults` is what every signal has where no arm
/// says, and `otherwise` is what holds where no arm's pattern takes the
/// value. An arm with no list does what `otherwise` does.
///
/// Every signal comes out as an OR of terms, a term an arm that drives it:
/// the arm's pattern taking the value, and the value given. That is the shape
/// a synthesiser makes of a `casez`, and it is why this is not a ladder of
/// conditions, which means the same and which Vivado built 90 LUTs larger for
/// the decoder. Which patterns can take the same value is worked out at
/// elaboration, so an arm waits only for the earlier arms it overlaps.
/// `fields` are the runs of bits the patterns are compared by (`FieldMatches`).
let casezTable
    (value: Expr)
    (fields: (int * int) list)
    (defaults: Drive list)
    (arms: (string * BitPattern * Drive list option) list)
    (otherwise: Drive list)
    =
    let overlapsLater (index: int) (pattern: BitPattern) =
        arms
        |> List.skip (index + 1)
        |> List.exists (fun (_, later, drives) -> drives.IsSome && overlap pattern later)

    let fieldMatches = FieldMatches(value, fields)

    let hits =
        [ for index, (label, pattern, drives) in List.indexed arms ->
              if drives.IsSome || overlapsLater index pattern then
                  Some(named $"is_{label}" (fieldMatches.Of pattern))
              else
                  None ]

    // Each arm that does something, with the condition it runs under.
    let taken =
        [ for index, (label, pattern, drives) in List.indexed arms do
              match drives, hits[index] with
              | Some drives, Some hit ->
                  let ahead =
                      [ for earlier in 0 .. index - 1 do
                            let _, earlierPattern, _ = arms[earlier]

                            match hits[earlier] with
                            | Some earlierHit when overlap earlierPattern pattern -> earlierHit
                            | _ -> () ]

                  match ahead with
                  | [] -> hit, drives
                  | _ -> named $"takes_{label}" (hit &&& bnot (List.reduce (|||) ahead)), drives
              | _ -> () ]

    let noArm =
        match taken with
        | [] -> lit 1UL 1
        | _ -> named "is_none" (bnot (taken |> List.map fst |> List.reduce (|||)))

    let name (signal: Expr) =
        match signal with
        | Ref (name, _) -> name
        | _ -> failwith "casezTable: a drive's target must be a declared signal"

    for fallback in defaults do
        let signal = name fallback.target

        // What one arm gives this signal: terms no two of which hold
        // together, a later drive in the arm taking over from an earlier one
        // where its condition holds.
        let termsOf (runs: Expr) (drives: Drive list) =
            drives
            |> List.filter (fun drive -> name drive.target = signal)
            |> List.fold
                (fun terms drive ->
                    match drive.condition with
                    | None -> [ runs, drive.value ]
                    | Some condition ->
                        [ for select, given in terms -> select &&& bnot condition, given ] @ [ runs &&& condition, drive.value ])
                []

        let terms =
            [ for runs, drives in taken do
                  yield! termsOf runs drives
              yield! termsOf noArm otherwise ]
            // A term that gives what the signal has anyway says nothing.
            |> List.filter (fun (_, given) -> given <> fallback.value)

        let width = width fallback.target
        let gated (select: Expr) (given: Expr) = if width = 1 then select &&& given else fill width select &&& given

        let fallbackTerm =
            match terms, fallback.value with
            | [], _ -> [ fallback.value ]
            | _, Lit (0UL, _) -> []
            | _ -> [ gated (bnot (terms |> List.map fst |> List.reduce (|||))) fallback.value ]

        [ for select, given in terms -> gated select given ] @ fallbackTerm |> List.reduce (|||) ==> fallback.target

    for _, drives in taken do
        for drive in drives do
            if not (defaults |> List.exists (fun fallback -> name fallback.target = name drive.target)) then
                failwith $"casezTable: an arm drives '{name drive.target}', which has no default"
