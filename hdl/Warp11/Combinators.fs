/// The small shapes that turned up in more than one place. Compiled before the
/// stream layer so that everything above the IR can reach them — which is the
/// whole point: a helper nobody downstream can call gets written again.
[<AutoOpen>]
module Warp11.Combinators

/// A signal put through `stages` registers — control that has to arrive
/// alongside a result the pipeline is still computing. The registers are named
/// `{name}_d1`..`{name}_dN`, so the delayed copy of `turn` is findable in a
/// waveform beside the thing it describes.
///
/// Unlike `delayOf`, this is inline logic rather than an instantiated module:
/// the delay of a *control* signal belongs in the module whose control it is,
/// and a per-stage `Delay1` instance would put the pipeline's shape in the
/// instance list instead.
let delayChain (name: string) (width: int) (stages: int) (source: Expr) =
    if stages < 0 then
        failwith $"delayChain '{name}' by %d{stages} stages"

    (source, [ 1..stages ])
    ||> List.fold (fun current stage ->
        let r = reg $"{name}_d%d{stage}" width
        current ==> r
        r)

/// How many cycles `memReadPort` takes to answer — a property of the memory
/// rather than of any particular read, so something that has to be *sized*
/// around a read can ask before elaborating one. The AXI-Lite channel does
/// exactly that: it has to know how long to wait before raising the registers
/// that do the waiting, and it cannot elaborate a port to find out because the
/// port needs the address the channel has not held yet.
///
/// One, for every storage there is. It stops being one the day a port is backed
/// by something slower than a block, and everything that asks will follow.
let memReadDepth (_: Mem) = 1

/// What `memReadPort` hands back: the word, and a way to carry anything
/// else across the same distance — the read's latency is the port's own,
/// and does not leave it as a number. A consumer with a fixed schedule asks
/// `answersWithin`; one on a stream reaches for `memReadStream`.
type MemReadPort internal (data: Expr, depth: int, through: string -> Expr -> Expr) =
    /// The word, as many cycles after the address as the storage takes.
    member _.data = data

    /// Carry a signal across the read so it arrives beside `data`. The
    /// registers are named by the caller, so a waveform still reads the way
    /// it did.
    member _.through (name: string) (signal: Expr) = through name signal

    /// Whether the word is there within `cycles` of the address — what a
    /// channel that samples on a schedule asks, instead of the number.
    member _.answersWithin (cycles: int) = depth <= cycles

    member internal _.Depth = depth

/// A memory read that **owns its own latency**, and carries whatever the read
/// was about through it.
///
/// `memReadNextCycle` hands back a word one cycle late and leaves the caller to
/// remember what it asked for. Every site in this tree that had to remember was
/// writing the same registers by hand — GoL's prefetch delays both the address
/// and its valid to meet the data, GEP's lane fetch delays the lane selector —
/// and each one had to know the number 1 to do it.
///
/// ```fsharp
/// let read = memReadPort loadMem prefetchAddr
/// let dataIndex = read.through "prefetch_data_index" prefetchAddr
/// let dataValid = read.through "prefetch_data_valid" prefetching
/// // read.data, dataIndex and dataValid are all about the same read
/// ```
///
/// **`through` delays by the port's depth, whatever the port's depth is.** That
/// is the whole of it: a hand-written `reg` states the latency, so it is wrong
/// the first time the read changes, and nothing anywhere would say so. Depth
/// lives in one place and every carried signal follows it.
///
/// This is `withContext`'s bargain at a scale that does not want a FIFO: no
/// handshake, no backpressure, one register per carried signal, and the caller
/// names them so a waveform still reads the way it did.
let memReadPort (m: Mem) (addr: Expr) : MemReadPort =
    let data = memReadNextCycle m addr
    let depth = memReadDepth m

    MemReadPort(data, depth, fun name signal -> delayChain name (width signal) depth signal)

/// Select from a list by index — a mux network over live values, which is what
/// a row of per-slot registers wants (a mem would add a read cycle and a write
/// port). Index 0 is the fall-through arm, so an out-of-range selector reads as
/// element 0 rather than as nothing.
///
/// The selector's own width sizes the comparison literals; a list shorter than
/// the selector's range simply leaves the high codes on element 0.
let selectIndexed (sel: Expr) (values: Expr list) =
    if List.isEmpty values then
        failwith "selectIndexed needs at least one value"

    values
    |> List.indexed
    |> List.tail
    |> List.fold (fun acc (i, v) -> mux (eq sel (lit (uint64 i) (width sel))) v acc) (List.head values)

/// A ladder of conditions as a **value**, first match wins — the expression-level
/// sibling of `ifElse`.
///
/// `ifElse` is a statement: its arms are `unit -> unit` and they *drive*
/// signals. That is the right shape when arms drive different signals, when a
/// register should hold because nothing matched, or when an arm does something
/// other than driving. It is the wrong shape when every arm produces the same
/// thing, because then the caller has to declare a wire per output, drive it in
/// every arm, and remember to — and forgetting one arm is legal, which is a
/// latch-shaped bug the compiler cannot see.
///
/// This is that case written as a value. Chisel spells it `MuxCase(default,
/// …)`; the fold here nests `mux` first-arm-outermost, so the emitted Verilog is
/// byte-identical to writing the nest by hand and the ordering rule matches
/// `ifElse` exactly: **an arm below a matching one never runs, however true it
/// is.**
///
/// The fallback is a value rather than an `otherwise` arm because in this form
/// it genuinely is not an arm — it is the base of the fold, and a ladder with no
/// total case has no value to be. An empty arm list is legal and is the
/// fallback.
let selectFirst (fallback: Expr) (arms: (Expr * Expr) list) : Expr =
    List.foldBack (fun (cond, value) acc -> mux cond value acc) arms fallback

/// `selectFirst` over a whole payload rather than one signal: every arm supplies
/// every field, and the fold muxes field by field.
///
/// The layout is what makes this possible without the caller writing a
/// pack/unpack recipe — and a `Stream` already carries its own, so the usual
/// call is `selectPayload s.layout (left, right) [ … ]`.
///
/// **Every arm produces the whole payload, and that is the point.** In the
/// statement form an arm that forgets a field still elaborates; here it does not
/// typecheck.
let selectPayload (layout: Layout<'p>) (fallback: 'p) (arms: (Expr * 'p) list) : 'p =
    let packed = arms |> List.map (fun (cond, value) -> cond, layout.pack value)

    List.foldBack (fun (cond, fields) acc -> List.map2 (mux cond) fields acc) packed (layout.pack fallback)
    |> layout.unpack

/// A value some of whose bits do not matter: what an instruction's encoding
/// is, when the encoding is someone else's. `patternMask` has a one wherever
/// the pattern names a bit and `patternBits` holds the bits it names, zero
/// elsewhere.
type BitPattern =
    { patternWidth: int
      patternMask: uint64
      patternBits: uint64 }

/// A pattern written the way an encoding table writes it, most significant bit
/// first: `0` and `1` are bits that must be so, `?` is a bit that may be
/// either, and `_` only separates. `bitPattern "?????????????????000?????1100011"`
/// is RISC-V's `beq`.
///
/// Verilog's `casez` pattern, as a value. The width is the count of `0`, `1`
/// and `?`, and it is checked against whatever the pattern is matched with.
let bitPattern (text: string) : BitPattern =
    let places = text |> Seq.filter (fun c -> c <> '_') |> Array.ofSeq

    if places.Length = 0 || places.Length > 64 then
        failwith $"bitPattern \"{text}\": a pattern is 1 to 64 bits, this is %d{places.Length}"

    let bitsWhere (wanted: char -> bool) =
        places |> Array.fold (fun acc c -> (acc <<< 1) ||| (if wanted c then 1UL else 0UL)) 0UL

    for c in places do
        if c <> '0' && c <> '1' && c <> '?' then
            failwith $"bitPattern \"{text}\": '{c}' is not 0, 1, ? or _"

    { patternWidth = places.Length
      patternMask = bitsWhere (fun c -> c <> '?')
      patternBits = bitsWhere (fun c -> c = '1') }

/// One bit: the value has every bit the pattern names. The value under the
/// pattern's mask, compared with its named bits; a pattern that names every
/// bit is a plain compare, and one that names none is always true.
///
/// A `casez` block is `ifElse` with this as each arm's condition, or
/// `selectFirst` where the block is a value: both take the first arm that
/// matches, as `casez` does, so patterns may overlap and their order is their
/// meaning. Nothing here minimises a table of patterns; that is left to
/// synthesis, as Verilog leaves it.
let matches (pattern: BitPattern) (value: Expr) : Expr =
    let w = width value

    if w <> pattern.patternWidth then
        failwith $"matches: a %d{pattern.patternWidth}-bit pattern against a %d{w}-bit value"

    if pattern.patternMask = 0UL then lit 1UL 1
    elif pattern.patternMask = maskOf w then Eq(value, Lit(pattern.patternBits, typeOf value))
    else Eq(And(value, lit pattern.patternMask w), lit pattern.patternBits w)

/// The lowest set bit, as a one-hot vector — a priority scan, which is what a
/// row of requesters wants when exactly one may win and index order decides.
/// `[0; 1; 1; 0]` gives `[0; 1; 0; 0]`; all-zero gives all-zero.
///
/// A linear fold, so depth grows with the list. That is right for the handful
/// of slots this shape is used on; `priorityPick` is the balanced-tree form for
/// when the fold becomes the timing path, and it also carries fields along.
let oneHotLowest (bits: Expr list) : Expr list =
    (lit 1UL 1, bits)
    ||> List.mapFold (fun noneLower b -> noneLower &&& b, noneLower &&& bnot b)
    |> fst

/// What `edgeDetect` hands back: the sample, and the three comparisons
/// against it.
type EdgeDetect =
    { /// The sampled copy — a register, updated only while `enable` is high.
      previous: Expr
      /// The signal differs from its sample, either direction.
      changed: Expr
      /// Low to high.
      rising: Expr
      /// High to low.
      falling: Expr }

/// Edge detection on a one-bit signal: `previous` samples it whenever `enable`
/// is high, and the three outputs compare the live signal against that sample.
/// With `enable` tied high this is the plain form; gated, it detects edges *in
/// the enabled domain*, which is what a design sampling on a slower tick wants
/// — an I2S receiver sees LRCLK turn once per frame, not once per fast clock.
///
/// `previous` is a reg and `enable` gates only the sample, so a design that
/// wants the raw delayed copy can read it.
let edgeDetect (name: string) (enable: Expr) (signal: Expr) : EdgeDetect =
    if width signal <> 1 then
        failwith $"edgeDetect '{name}' needs a 1-bit signal, got %d{width signal} bits"

    let previous = regBit $"{name}_previous"
    If enable (fun () -> signal ==> previous)

    { previous = previous
      changed = signal ^^^ previous
      rising = signal &&& bnot previous
      falling = bnot signal &&& previous }

/// A maximal-length Galois LFSR: `width` bits shifting one place per `step`,
/// visiting every non-zero state exactly once before repeating — 2^width − 1
/// states. The cheapest pseudo-random source there is (a shift and a masked
/// xor, no multiply, no carry chain), which is why it is the field's default
/// for test stimulus, dithering and traffic generation.
///
/// It is *not* a substitute for `xoshiro128pp` where statistical quality
/// matters: consecutive states share all but one bit, so the low bits are
/// strongly correlated. Use it to stir something, not to sample a distribution.
///
/// Galois form: the state shifts toward the LSB, and the bit shifted out xors
/// a tap mask back in — one xor gate per tap, all in parallel, unlike the
/// Fibonacci form's xor chain into the top bit.
///
/// The polynomials are the standard maximal-length ones; `lfsrPeriodOk` in the
/// design catalog walks the full period of every width offered here and
/// asserts it visits 2^width − 1 distinct states, so a wrong tap mask is a
/// failing check rather than a subtly short sequence.
let lfsrTaps =
    dict [ 2, 0x3UL
           3, 0x5UL
           4, 0x9UL
           5, 0x12UL
           6, 0x21UL
           7, 0x41UL
           8, 0x8EUL
           9, 0x108UL
           10, 0x204UL
           11, 0x402UL
           12, 0x829UL
           13, 0x100DUL
           14, 0x2015UL
           15, 0x4001UL
           16, 0x8016UL
           17, 0x10004UL
           18, 0x20013UL
           19, 0x40013UL
           20, 0x80004UL
           22, 0x200001UL
           24, 0x80000DUL ]

/// One Galois step in software — the reference the hardware is checked against,
/// and what a host-side model uses to predict the sequence.
let lfsrNext (width: int) (state: uint64) =
    let taps =
        match lfsrTaps.TryGetValue width with
        | true, t -> t
        | _ -> failwith $"no maximal-length polynomial recorded for a %d{width}-bit LFSR"

    let shifted = state >>> 1

    if state &&& 1UL = 1UL then
        shifted ^^^ taps
    else
        shifted

/// The LFSR as hardware: returns its state, which advances on `step`. The seed
/// must be non-zero — the all-zero state is the one the sequence cannot leave.
let lfsr (name: string) (width: int) (seed: uint64) (step: Expr) =
    if not (lfsrTaps.ContainsKey width) then
        failwith $"no maximal-length polynomial recorded for a %d{width}-bit LFSR"

    if seed = 0UL || seed >= (1UL <<< width) then
        failwith $"lfsr '{name}' needs a non-zero seed inside %d{width} bits, got %d{seed}"

    let state = regInit name width seed
    let taps = lfsrTaps[width]
    let shifted = wire $"{name}_shifted" width
    cat (lit 0UL 1) (slice (width - 1) 1 state) ==> shifted

    If step (fun () -> mux (slice 0 0 state) (shifted ^^^ lit taps width) shifted ==> state)

    state

// ---------------------------------------------------------------------------
// Width arithmetic, at elaboration. Host-side integers, no hardware: these
// decide how wide a register has to be, and every one of them was written out
// by hand in four or five places before landing here.

/// Bits needed to represent `0 .. n-1` — the width of a counter of `n` things,
/// an index into `n` slots, an address into `n` words. Zero for n <= 1, which is
/// honest but rarely what a declaration wants; `bitsToHold` is the floored form.
let ceilLog2 n =
    let rec go v bits = if v >= n then bits else go (v <<< 1) (bits + 1)
    go 1 0

/// `ceilLog2` with a floor of one bit, because a one-element thing still needs a
/// wire to address it and a zero-width signal is not representable. This is what
/// four separate `addrBits` and one `bitsFor` were each computing.
let bitsToHold n = max 1 (ceilLog2 n)

/// Log base two of an exact power of two, refusing anything else. The refusal is
/// the point: a design that indexes by concatenation rather than by multiply
/// only works on powers of two, and the failure should be at elaboration rather
/// than in a waveform.
let log2Exact n =
    if n <= 0 || n &&& (n - 1) <> 0 then
        failwith $"a power of two is required here, got %d{n}"

    ceilLog2 n

/// The predicate behind `log2Exact`, for a caller that wants to choose rather
/// than to fail.
let isPowerOfTwo n = n > 0 && n &&& (n - 1) = 0

// ---------------------------------------------------------------------------
// Bit shapes.

/// Concatenate a list, first element at the most significant end — Chisel's
/// `Cat`. Folds left, so `catAll [a; b; c]` is `cat (cat a b) c` and matches
/// what the hand-written nests already emitted.
let catAll (values: Expr list) =
    match values with
    | [] -> failwith "catAll of nothing"
    | _ -> List.reduce cat values

/// `n` copies of a value, side by side — Chisel's `Fill`. Width is
/// `n * width value`, so filling a one-bit signal gives an `n`-bit mask of it,
/// which is the usual reason to reach for this.
let fill n (value: Expr) =
    if n < 1 then failwith $"fill needs at least one copy, got %d{n}"
    catAll (List.replicate n value)

/// Bits in the opposite order, same width. The slice rule applies — reversing
/// means part-selecting each bit, and Verilog has no part-select of a computed
/// value — so this takes a declared signal.
let reverse (value: Expr) =
    match value with
    | Ref (_, t) -> catAll [ for i in 0 .. t.Width - 1 -> slice i i value ]
    | _ -> failwith "reverse needs a declared signal — assign the computed value to a wire first"

// ---------------------------------------------------------------------------
// Deep delay.

/// The shortest delay worth a memory. Below this a `delayChain` is smaller,
/// faster and exact at every tap, so the guard sends callers there rather than
/// spending a block RAM on eight samples.
let delayBufferMinimum = 64

/// A delay measured in **accepted beats**, deep enough to need a memory and
/// tapped at a distance the design can change while it runs.
///
/// `delayChain` is the same idea in registers: shallow, fixed, and every tap
/// exposed. This is the other end — thousands of beats, one tap, and the tap is
/// an `Expr`, so a host register can move an echo from 10 ms to half a second
/// without re-elaborating anything. **Capacity is an elaboration constant
/// because it is a resource**; the tap is a setting, and the two are different
/// kinds of thing.
///
/// ```fsharp
/// let heard = delayBuffer "echo" 32768 fired tapSamples (cat left right)
/// ```
///
/// `enable` is what makes the delay a delay: the write pointer, and therefore
/// the read address, move only on beats the stage accepted. A stalled stage
/// freezes the line intact rather than clocking silence through it, which is
/// the difference between a delay and a shift register that happens to be in a
/// pipeline.
///
/// **The storage is block RAM and that is part of the contract here**, unlike
/// `streamFifo` where it is chosen from the depth and invisible. A delay this
/// deep in LUTs is not a trade anyone would take, and the shallow case already
/// has a better answer one function up — so the guard names it instead of
/// silently building the wrong thing.
///
/// **Valid taps are `2 .. capacity - 1`.** The read is presented one beat ahead
/// so the memory's own cycle is spent rather than declared, which is what keeps
/// this a value rather than something that hands a latency back; the cost is
/// that a tap of 1 would need the word being written this beat, and a block RAM
/// reads first. A one-beat delay is a register — `delayChain` — so the bound
/// costs nothing real. A tap outside the range wraps, because the address is
/// masked; it does not fail.
let delayBuffer (name: string) (capacity: int) (enable: Expr) (tap: Expr) (value: Expr) : Expr =
    if not (isPowerOfTwo capacity) then
        failwith
            $"delayBuffer '{name}' needs a power-of-two capacity, got %d{capacity} — the pointer wraps on the array, so a capacity between two powers would quietly hand you the larger buffer"

    if capacity < delayBufferMinimum then
        failwith
            $"delayBuffer '{name}' at capacity %d{capacity} is below %d{delayBufferMinimum} — that is `delayChain '{name}' (width) %d{capacity}` in registers, without a block RAM"

    let addrWidth = log2Exact capacity
    let line = blockMem name addrWidth (width value)

    let writePtr = reg $"{name}_write" addrWidth
    memWrite line writePtr value enable
    If enable (fun () -> writePtr + lit 1UL addrWidth ==> writePtr)

    // The tap is the caller's width, not this buffer's: a host register is 8 or
    // 16 bits whatever the capacity happens to be. Widening pads and narrowing
    // slices, said once here rather than at every call site. It is read as
    // unsigned, which a count of beats is.
    let tapAddr =
        if width tap > addrWidth then slice (addrWidth - 1) 0 tap
        elif width tap < addrWidth then pad addrWidth tap
        else tap

    // The invariant is that the read register holds `line[writePtr - tap]` on
    // every cycle, not only on the ones a beat lands.
    //
    // The read answers a cycle late, so the address presented now is read back
    // after the edge — by which time the pointer has moved if and only if this
    // beat was accepted. **So the address carries `enable`**, and that is not a
    // refinement: with a plain `+ 1` the line advances during a stall, because
    // the memory's read register keeps clocking while the pointer holds. It
    // shows up as a delay one beat short of the tap, only when something
    // upstream stalls — which is exactly what a stall-free test cannot see.
    let readAddr = wire $"{name}_read_addr" addrWidth
    writePtr + pad addrWidth enable - tapAddr ==> readAddr

    (memReadPort line readAddr).data
