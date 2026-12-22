/// Each ported module beside the upstream module it is a translation of, and
/// what a tool needs to hold one to the other. `notes/HAZARD3_PORT.md`,
/// section 5.
module Warp11.Hazard3.Checks

open System.IO
open Warp11

/// One ported module at one setting of its parameters.
type Check =
    { /// Upstream's name for the module.
      upstreamModule: string
      /// Which setting this is, for the directory's name and the table.
      label: string
      /// What an instance of upstream's module is given, each value as Verilog.
      parameters: (string * string) list
      port: ModuleDef
      /// Whether a module with state is also proven by induction. Not where
      /// the proof would have to find two multipliers equal, which a SAT
      /// solver does not do in reasonable time.
      induction: bool
      /// The clock pins upstream's module has. The port has one clock, `clk`,
      /// where upstream has `clk`, or `clk_always_on` (the clock no gate
      /// stops), or both; here they are all given the one clock.
      upstreamClocks: string list
      /// Whether the lock-step resets only at the start. Set where upstream
      /// has a register with no reset that samples on every clock: through a
      /// reset in the middle of a run upstream's goes on sampling and the
      /// emitter's holds (`notes/HAZARD3_PORT.md`, section 9), and the two
      /// differ until the register is next used.
      resetOnlyAtStart: bool
      /// Instances of the module under check that the proof does not look
      /// inside: on both sides the instance is one cell, the proof shows it
      /// is given the same inputs, and its outputs are taken to be the same.
      /// For a module held to upstream's by its own proof at the same
      /// configuration (and the fast multiplier, held by lock-step: two
      /// multipliers that a SAT solver will not find equal in reasonable
      /// time). What is proven is then the module's own logic, in seconds
      /// where the whole of the core in one piece is minutes.
      blackboxed: string list
      /// Registers upstream declares inside a named `generate` block, whose
      /// name therefore has the block's in front: upstream's name and the
      /// port's, so that the induction can pair them.
      renamed: (string * string) list }

/// Whether anything in the module or under it remembers.
let rec private hasState (m: ModuleDef) =
    m.decls
    |> List.exists (function
        | Reg _
        | Memory _ -> true
        | _ -> false)
    || m.instances |> List.exists (fun instance -> hasState instance.child)

/// Whether the module itself has a register with no reset.
let private hasNoResetRegister (m: ModuleDef) =
    m.decls
    |> List.exists (function
        | Reg (_, _, None) -> true
        | _ -> false)

let private flag (value: bool) = if value then "1" else "0"
let private bothWays = [ false; true ]

/// Upstream's name for a ported module: the port's, less the parameters a
/// module with parameters of its own has after it.
let private upstreamNameOf (m: ModuleDef) =
    match m.name.IndexOf "__" with
    | -1 -> m.name
    | at -> m.name.Substring(0, at)

/// A module's own signals that have one name upstream and another here:
/// those upstream declares inside a named `generate` block, whose name has
/// the block's in front, and an array's elements, which are signals of their
/// own here. Upstream's name first.
let private localRenames (upstreamModule: string) (config: Config) : (string * string) list =
    match upstreamModule with
    | "hazard3_regfile_1w2r" ->
        let words = if config.EXTENSION_E then 16 else 32

        [ for i in 0 .. words - 1 ->
              if config.RESET_REGFILE then
                  $"real_dualport_reset.mem[%d{i}]", $"mem_%d{i}"
              else
                  $"real_dualport_noreset.mem[%d{i}]", $"mem[%d{i}]" ]
    | "hazard3_instr_decompress" -> if config.EXTENSION_ZCMP then [ "have_uop_ctr.uop_ctr_r", "uop_ctr_r" ] else []
    | "hazard3_decode" ->
        if config.EXTENSION_ZILSD then
            [ "have_lspair_reg_sel.d_lspair_phase_r", "d_lspair_phase_r" ]
        else
            []
    | "hazard3_frontend" ->
        [ // The queue's arrays, an element a signal here.
          for name in
              [ "fifo_mem"
                "fifo_err"
                "fifo_break_any"
                "fifo_break_d_mode"
                "fifo_predbranch"
                "fifo_valid_hw"
                "fifo_valid"
                "fifo_valid_m1" ] do
              for index in 0..2 -> $"{name}[%d{index}]", $"{name}_%d{index}"
          if config.BRANCH_PREDICTOR then
              for name in [ "btb_src_addr_r"; "btb_src_size_r"; "btb_target_addr_r"; "btb_valid_r" ] ->
                  $"have_btb.{name}", name
          if config.PMP_REGIONS > 0 || config.DEBUG_SUPPORT then
              for name in [ "check_addr_dph"; "check_m_mode_dph" ] -> $"have_check_reg.{name}", name ]
    | "hazard3_irq_ctrl" ->
        [ for g in 0 .. config.NUM_IRQS - 1 do
              if not config.IRQ_INPUT_BYPASS[g] then
                  $"irq_reg_loop[%d{g}].have_reg.q", $"irq_q_%d{g}" ]
    | "hazard3_pmp" ->
        let regions = [ 0 .. config.PMP_REGIONS - 1 ]

        [ if config.PMP_REGIONS > 0 then
              for name in [ "pmpcfg_l"; "pmpcfg_x"; "pmpcfg_w"; "pmpcfg_r"; "pmpcfg_m" ] do
                  yield $"have_pmp.{name}", name

              for i in regions do
                  yield $"have_pmp.pmpcfg_a[%d{i}]", $"pmpcfg_a_%d{i}"
                  yield $"have_pmp.pmpaddr[%d{i}]", $"pmpaddr_%d{i}"

              // What is worked out on the way to the two kills, so that each
              // comparison is proven by itself: without these the prover has
              // sixteen regions' comparators to take in one piece, and does
              // not finish.
              for name in
                  [ "region_locked"
                    "pmp_region_is_tor"
                    "d_match_napot"
                    "i_match_napot"
                    "d_match_tor"
                    "i_match_tor"
                    "d_m"
                    "d_l"
                    "d_r"
                    "d_w"
                    "i_m"
                    "i_l"
                    "i_x" ] do
                  yield $"have_pmp.{name}", name

              if config.PMP_MATCH_NAPOT then
                  for i in regions do
                      yield $"have_pmp.have_napot.match_mask[%d{i}]", $"match_mask_%d{i}"
                      yield $"have_pmp.have_napot.match_addr[%d{i}]", $"match_addr_%d{i}"

              if config.PMP_MATCH_TOR then
                  yield "have_pmp.have_tor.d_lt", "d_lt"
                  yield "have_pmp.have_tor.i_lt", "i_lt"

                  for i in regions do
                      yield $"have_pmp.have_tor.watermark[%d{i}]", $"watermark_%d{i}" ]
    | "hazard3_triggers" ->
        if not config.DEBUG_SUPPORT then
            []
        else
            [ for name in
                  [ "tselect"
                    "icount_m"
                    "icount_u"
                    "trigger_irq_m"
                    "trigger_irq_u"
                    "trigger_irq_dmode"
                    "trigger_irq_cause"
                    "trigger_exception_m"
                    "trigger_exception_u"
                    "trigger_exception_dmode"
                    "trigger_exception_cause"
                    "break_ie"
                    "break_on_step" ] do
                  yield $"have_triggers.{name}", name
              for name in [ "bp_tdata1_dmode"; "mcontrol_action"; "mcontrol_m"; "mcontrol_u"; "mcontrol_execute"; "bp_tdata2" ] do
                  for i in 0 .. config.BREAKPOINT_TRIGGERS - 1 do
                      yield $"have_triggers.{name}[%d{i}]", $"{name}_%d{i}" ]
    | "hazard3_csr" ->
        if config.EXTENSION_XH3IRQ then
            []
        else
            [ "no_irq_ctrl.external_irq_pending_r", "external_irq_pending_r" ]
    | "hazard3_core" ->
        [ if config.EXTENSION_M then
              yield "has_muldiv.x_muldiv_posted", "x_muldiv_posted"
              yield "has_muldiv.x_muldiv_op_vld", "x_muldiv_op_vld"

              if config.MUL_FAST then
                  yield "has_muldiv.has_fast_mul.x_issue_fast_mul", "x_issue_fast_mul"
          if config.PMP_REGIONS > 0 then
              yield "have_pmp.x_loadstore_pmp_badperm", "x_loadstore_pmp_badperm" ]
    | _ -> []

/// Where an instance is in upstream's netlist, where upstream has it inside
/// a named `generate` block and the port has it by its own name.
let private instancePath (upstreamModule: string) (instance: string) =
    match upstreamModule, instance with
    | "hazard3_core", "muldiv" -> "has_muldiv.muldiv"
    | "hazard3_core", "mul_fast" -> "has_muldiv.has_fast_mul.mul_fast"
    | "hazard3_core", "branchcmp_u" -> "fast_branchcmp.branchcmp_u"
    | "hazard3_core", "pmp" -> "have_pmp.pmp"
    | "hazard3_core", "triggers" -> "have_triggers.triggers"
    | "hazard3_frontend", "decomp" -> "have_decompress.decomp"
    | "hazard3_csr", "irq_ctrl" -> "have_irq_ctrl.irq_ctrl"
    | _ -> instance

/// Every signal of a module and of what is under it that the proof must be
/// told is the same one under two names: each module's own (`localRenames`),
/// and, for an instance upstream has inside a block, its registers and its
/// outputs. A register the port has for an output upstream declares as a
/// register (`x_r` driving `x`) is paired through the output.
let rec private renamesUnder
    (config: Config)
    (blackboxed: string list)
    (theirs: string)
    (ours: string)
    (m: ModuleDef)
    : (string * string) list =
    let upstreamModule = upstreamNameOf m
    let local = localRenames upstreamModule config
    let renamedHere = local |> List.map snd |> Set.ofList

    let outputs =
        set
            [ for decl in m.decls do
                  match decl with
                  | Output (name, _) -> name
                  | _ -> () ]

    let standsForOutput (name: string) = name.EndsWith "_r" && outputs.Contains(name.Substring(0, name.Length - 2))

    [ for upstream, port in local do
          yield theirs + upstream, ours + port
      if theirs <> ours then
          for decl in m.decls do
              match decl with
              | Reg (name, _, _) when not (renamedHere.Contains name) && not (standsForOutput name) ->
                  yield theirs + name, ours + name
              | Output (name, _) -> yield theirs + name, ours + name
              | _ -> ()
      for instance in m.instances do
          let theirPath = theirs + instancePath upstreamModule instance.instName
          let ourPath = ours + instance.instName

          if blackboxed |> List.contains ourPath then
              // The cell itself, and nothing inside it.
              if theirPath <> ourPath then
                  yield theirPath, ourPath
          else
              yield! renamesUnder config blackboxed (theirPath + ".") (ourPath + ".") instance.child ]

/// A module whose parameters are the configuration, at one configuration.
let private atConfiguration (upstreamModule: string) (port: Config -> ModuleDef) (label: string, config: Config) =
    let ported = port config

    { upstreamModule = upstreamModule
      label = label
      parameters = verilogParameters config
      port = ported
      induction = true
      upstreamClocks = [ "clk" ]
      resetOnlyAtStart = false
      blackboxed = []
      renamed = renamesUnder config [] "" "" ported }

/// The same check with none of its instances looked inside.
let private closingEveryInstance (config: Config) (check: Check) =
    let instances = check.port.instances |> List.map (fun instance -> instance.instName)

    { check with
        blackboxed = instances
        renamed = renamesUnder config instances "" "" check.port }

/// The same check with some instances not looked inside.
let private blackboxing (config: Config) (instances: string list) (check: Check) =
    let present = instances |> List.filter (fun name -> check.port.instances |> List.exists (fun i -> i.instName = name))

    { check with
        blackboxed = present
        renamed = renamesUnder config present "" "" check.port }

/// The same at each configuration the port is checked at that has the module.
let private atConfigurations (has: Config -> bool) (upstreamModule: string) (port: Config -> ModuleDef) =
    configurations |> List.filter (fun (_, config) -> has config) |> List.map (atConfiguration upstreamModule port)

let private atEveryConfiguration = atConfigurations (fun _ -> true)

/// A module with parameters of its own and no configuration.
let private atSetting (upstreamModule: string) (label: string) (parameters: (string * string) list) (port: ModuleDef) =
    { upstreamModule = upstreamModule
      label = label
      parameters = parameters
      port = port
      induction = true
      upstreamClocks = [ "clk" ]
      resetOnlyAtStart = false
      blackboxed = []
      renamed = [] }

let private withClocks (clocks: string list) (check: Check) = { check with upstreamClocks = clocks }

let checks: Check list =
    List.concat
        [ [ for W_REQ in [ 2; 5; 16; 32 ] ->
                atSetting
                    "hazard3_onehot_encode"
                    $"W_REQ%d{W_REQ}"
                    [ "W_REQ", string W_REQ ]
                    (OnehotEncode.hazard3_onehot_encode W_REQ).def ]
          [ for W_REQ in [ 1; 2; 5; 16; 32 ] do
                for HIGHEST_WINS in bothWays ->
                    atSetting
                        "hazard3_onehot_priority"
                        $"W_REQ%d{W_REQ}_HIGHEST_WINS{flag HIGHEST_WINS}"
                        [ "W_REQ", string W_REQ; "HIGHEST_WINS", flag HIGHEST_WINS ]
                        (OnehotPriority.hazard3_onehot_priority W_REQ HIGHEST_WINS).def ]
          [ for W_REQ in [ 2; 5; 16; 32 ] do
                for HIGHEST_WINS in bothWays ->
                    atSetting
                        "hazard3_priority_encode"
                        $"W_REQ%d{W_REQ}_HIGHEST_WINS{flag HIGHEST_WINS}"
                        [ "W_REQ", string W_REQ; "HIGHEST_WINS", flag HIGHEST_WINS ]
                        (PriorityEncode.hazard3_priority_encode W_REQ HIGHEST_WINS).def ]
          [ for W_REQ, N_PRIORITIES in [ 8, 2; 5, 3; 32, 16 ] do
                for PRIORITY_HIGHEST_WINS in bothWays do
                    for TIEBREAK_HIGHEST_WINS in bothWays ->
                        atSetting
                            "hazard3_onehot_priority_dynamic"
                            $"W_REQ%d{W_REQ}_N_PRIORITIES%d{N_PRIORITIES}_PRIORITY_HIGHEST_WINS{flag PRIORITY_HIGHEST_WINS}_TIEBREAK_HIGHEST_WINS{flag TIEBREAK_HIGHEST_WINS}"
                            [ "W_REQ", string W_REQ
                              "N_PRIORITIES", string N_PRIORITIES
                              "PRIORITY_HIGHEST_WINS", flag PRIORITY_HIGHEST_WINS
                              "TIEBREAK_HIGHEST_WINS", flag TIEBREAK_HIGHEST_WINS ]
                            (OnehotPriorityDynamic.hazard3_onehot_priority_dynamic
                                W_REQ
                                N_PRIORITIES
                                PRIORITY_HIGHEST_WINS
                                TIEBREAK_HIGHEST_WINS)
                                .def ]
          atEveryConfiguration "hazard3_shift_barrel" (fun config -> (ShiftBarrel.hazard3_shift_barrel config).def)
          atEveryConfiguration "hazard3_branchcmp" (fun _ -> Branchcmp.hazard3_branchcmp.def)
          atEveryConfiguration "hazard3_alu" (fun config -> (Alu.hazard3_alu config).def)
          // Upstream's core has each multiplier only where the configuration
          // asks for it, and neither elaborates everywhere.
          atConfigurations (fun config -> config.MUL_FAST) "hazard3_mul_fast" (fun config ->
              (MulFast.hazard3_mul_fast config).def)
          |> List.map (fun check -> { check with induction = false })
          atConfigurations (fun config -> config.EXTENSION_M) "hazard3_muldiv_seq" (fun config ->
              (MuldivSeq.hazard3_muldiv_seq config).def)
          atEveryConfiguration "hazard3_regfile_1w2r" (fun config -> (Regfile.hazard3_regfile_1w2r config).def)
          |> List.map (fun check -> { check with resetOnlyAtStart = hasNoResetRegister check.port })
          atEveryConfiguration "hazard3_instr_decompress" (fun config ->
              (InstrDecompress.hazard3_instr_decompress config).def)
          atEveryConfiguration "hazard3_decode" (fun config -> (Decode.hazard3_decode config).def)
          atEveryConfiguration "hazard3_frontend" (fun config -> (Frontend.hazard3_frontend config).def)
          // The power controller has no parameter that changes it. Its only
          // clock upstream is the one no gate stops.
          [ atConfiguration "hazard3_power_ctrl" (fun _ -> PowerCtrl.hazard3_power_ctrl.def) ("any", defaults)
            |> withClocks [ "clk_always_on" ] ]
          // The interrupt controller, where the core has it, and at a
          // configuration of its own: IRQs that are not a power of two in
          // number, two bits of priority, every third input not registered.
          configurations
          @ [ "irqs_11",
              { upstreamDefault with
                  NUM_IRQS = 11
                  IRQ_PRIORITY_BITS = 2
                  IRQ_INPUT_BYPASS = [ for g in 0..10 -> g % 3 = 0 ] } ]
          |> List.filter (fun (_, config) -> config.EXTENSION_XH3IRQ)
          |> List.map (atConfiguration "hazard3_irq_ctrl" (fun config -> (IrqCtrl.hazard3_irq_ctrl config).def))
          |> List.map (withClocks [ "clk"; "clk_always_on" ])
          // The PMP, at every configuration, and at three of its own for what
          // none of those has: a grain of one and of three, regions
          // hardwired, and NAPOT matching left out.
          (let hardwiredRegions (config: Config) =
              { config with
                  PMP_HARDWIRED = [ true; false; true; false ]
                  PMP_HARDWIRED_ADDR = [ 0x20001fffUL; 0UL; 0x08000000UL; 0UL ]
                  PMP_HARDWIRED_CFG = [ 0x9fUL; 0UL; 0x8bUL; 0UL ] }

           configurations
           @ [ "pmp_grain_1", { upstreamDefault with PMP_GRAIN = 1 }
               "pmp_grain_3_hardwired", hardwiredRegions { upstreamDefault with PMP_GRAIN = 3 }
               "pmp_tor_only", { upstreamDefault with PMP_MATCH_NAPOT = false } ]
           |> List.map (atConfiguration "hazard3_pmp" (fun config -> (Pmp.hazard3_pmp config).def)))
          atEveryConfiguration "hazard3_triggers" (fun config -> (Triggers.hazard3_triggers config).def)
          atEveryConfiguration "hazard3_csr" (fun config -> (Csr.hazard3_csr config).def)
          |> List.map (withClocks [ "clk"; "clk_always_on" ])
          [ for label, config in configurations ->
                atConfiguration "hazard3_core" (fun config -> (Core.hazard3_core config).def) (label, config)
                |> withClocks [ "clk"; "clk_always_on" ]
                |> closingEveryInstance config ]
          // The two bus wrappers. The core inside is held to upstream's by
          // its own proof, so these prove what is around it, and the
          // lock-step runs the whole of it.
          [ for label, config in configurations do
                atConfiguration "hazard3_cpu_2port" (fun config -> (Cpu2Port.hazard3_cpu_2port config).def) (label, config)
                |> withClocks [ "clk"; "clk_always_on" ]
                |> blackboxing config [ "core" ]

                atConfiguration "hazard3_cpu_1port" (fun config -> (Cpu1Port.hazard3_cpu_1port config).def) (label, config)
                |> withClocks [ "clk"; "clk_always_on" ]
                |> blackboxing config [ "core" ] ] ]

let private ports (m: ModuleDef) =
    [ for decl in m.decls do
          match decl with
          | Input (name, t) -> yield "input", name, t.Width
          | Output (name, t) -> yield "output", name, t.Width
          | _ -> () ]

/// A module of the port's ports with one instance in it, called `original`
/// on both sides so that a signal inside has the same name in each once the
/// two are flattened, and the prover can pair them.
///
/// A module with state is given a clock and has its reset held released:
/// the induction proves that two copies whose registers are equal stay
/// equal and give equal outputs, whatever the inputs, and it is the
/// lock-step that shows they are equal after a reset.
let private around
    (name: string)
    (inner: string)
    (clocks: string list)
    (parameters: (string * string) list)
    (m: ModuleDef)
    =
    let clocked = hasState m

    let declared =
        [ if clocked then
              yield "    input wire clk"
          for direction, port, width in ports m -> $"    {direction} wire [%d{width - 1}:0] {port}" ]
        |> String.concat ",\n"

    let given =
        match parameters with
        | [] -> ""
        | _ ->
            let each = [ for parameter, value in parameters -> $"        .{parameter}({value})" ] |> String.concat ",\n"
            $" #(\n{each}\n    )"

    let connected =
        [ if clocked then
              for clock in clocks do
                  yield $"        .{clock}(clk)"

              yield "        .rst_n(1'b1)"
          for _, port, _ in ports m -> $"        .{port}({port})" ]
        |> String.concat ",\n"

    $"module {name} (\n{declared}\n);\n    {inner}{given} original (\n{connected}\n    );\nendmodule\n"

/// The yosys script that proves the port equal to upstream's module for every
/// input: each side flattened into one circuit, then every output, and every
/// signal inside with the same name on both sides, proven equal. Where the
/// module has state the registers are among those signals, and what cannot be
/// proven from the inputs alone is proven by induction over them.
///
/// **A value upstream leaves undefined is zero here.** `setundef` makes
/// upstream's don't-cares and its undriven signals zero before the two are
/// compared, so the port is held to zero wherever upstream says `x`.
///
/// **Every named wire is given a buffer of its own** (`insbuf`, after the
/// cleaning that would take the buffers out again). Without it, two names
/// that are one net in one design and two in the other are joined in the
/// circuit `equiv_make` builds: the frontend without the C extension, whose
/// predecoded register numbers are bits of its instruction buffer here and
/// come out of a mux upstream, could not be proven for that reason alone, and
/// a join of that kind is also an assumption no one made.
///
/// **Nothing with a name is cleaned away** (`keep` on every wire before the
/// cleaning). A named signal that nothing reads at some configuration would
/// otherwise lose what drives it on one side and not the other, and the pair
/// could not be proven: the CSRs' `wen_m_mode` without the trap CSRs, which
/// upstream's tied-off registers still read and the port's do not.
let private proof (upstream: string) (sources: string list) (check: Check) =
    let files = sources |> List.map (fun source -> Path.Combine(upstream, source)) |> String.concat " "

    // The modules of the instances not looked inside, by the port's name for
    // them, which is upstream's.
    let closedInstances =
        check.port.instances |> List.filter (fun instance -> check.blackboxed |> List.contains instance.instName)

    let closed = closedInstances |> List.map (fun instance -> instance.child.name) |> List.distinct

    // The clock and reset pins a closed module has on one side and not on
    // the other: upstream's stateless modules have them for their
    // assertions, and some of upstream's have the clock no gate stops, with
    // or without the other. Each is given to the cell that lacks it, so that
    // the two cells have the same pins.
    let shared = [ "clk"; "clk_always_on"; "rst_n" ]

    let pinsOf (child: ModuleDef) =
        let source = sources |> List.find (fun source -> Path.GetFileName source = upstreamNameOf child + ".v")
        let text = File.ReadAllText(Path.Combine(upstream, source))

        let theirs =
            shared
            |> List.filter (fun pin -> System.Text.RegularExpressions.Regex.IsMatch(text, $@"input\s+wire\s+{pin}\s*,"))

        let ours = if hasState child then [ "clk"; "rst_n" ] else []

        theirs |> List.except ours, ours |> List.except theirs

    let tied (pin: string) = if pin = "rst_n" then "original.rst_n" else "original.clk"

    // An output of a closed instance that upstream's module leaves
    // unconnected (`.pin()`), which the port's instance always has a wire
    // on: upstream's cell is given a wire of its own there, so that the two
    // cells' pins are the same size.
    let leftOpen =
        let source = sources |> List.find (fun source -> Path.GetFileName source = check.upstreamModule + ".v")
        let text = File.ReadAllText(Path.Combine(upstream, source))

        set
            [ for found in System.Text.RegularExpressions.Regex.Matches(text, @"\.(\w+)\s*\(\s*(/\*.*?\*/)?\s*\)") ->
                  found.Groups[1].Value ]

    let openPinsWired =
        [ for instance in closedInstances do
              for decl in instance.child.decls do
                  match decl with
                  | Output (pin, t) when leftOpen.Contains pin ->
                      yield $"add -wire original.{instance.instName}_open_{pin} %d{t.Width} gold"
                      yield "cd gold"
                      yield $"connect -port original.{instance.instName} {pin} original.{instance.instName}_open_{pin}"
                      yield "cd .."
                  | _ -> () ]

    let pinsGiven (side: string) (pick: string list * string list -> string list) =
        [ for instance in closedInstances do
              for pin in pick (pinsOf instance.child) do
                  yield $"cd {side}"
                  yield $"connect -port original.{instance.instName} {pin} {tied pin}"
                  yield "cd .." ]

    [ yield $"read_verilog -I{upstream} {files}"
      yield "read_verilog gold.v"
      yield "hierarchy -top gold"
      // Upstream's module with its parameters has a name yosys made, which
      // ends in upstream's; its cells are given upstream's name for a type,
      // which is the port's module's name.
      for name in closed do
          yield $"setattr -mod -set keep_hierarchy 1 *{name}"
      yield "flatten"
      for name in closed do
          yield $"chtype -set {name} gold/t:*{name}"
      yield "proc"
      yield "memory_map"
      yield "setundef -undriven -zero"
      yield "async2sync"
      yield "setattr -set keep 1 w:*"
      yield "opt_merge"
      yield "opt_clean"
      yield "insbuf"
      if not (List.isEmpty check.renamed) then
          yield "cd gold"

          for theirs, ours in check.renamed do
              yield $"rename original.{theirs} original.{ours}"

          yield "cd .."
      yield! pinsGiven "gold" snd
      yield! openPinsWired
      yield "design -stash gold"
      yield "read_verilog port.v gate.v"
      yield "hierarchy -top gate"
      for name in closed do
          yield $"setattr -mod -set keep_hierarchy 1 {name}"
      yield "flatten"
      yield "proc"
      yield! pinsGiven "gate" fst
      yield "memory_map"
      yield "async2sync"
      yield "setattr -set keep 1 w:*"
      yield "opt_merge"
      yield "opt_clean"
      yield "insbuf"
      yield "design -stash gate"
      yield "design -copy-from gold -as gold gold"
      yield "design -copy-from gate -as gate gate"
      for name in closed do
          yield $"design -copy-from gate -as {name} {name}"
          yield $"blackbox {name}"

          for pin in fst (pinsOf (closedInstances |> List.find (fun instance -> instance.child.name = name)).child) do
              yield $"add -input {pin} 1 {name}"
      yield "equiv_make gold gate equiv"
      yield "hierarchy -top equiv"
      yield "equiv_simple"
      yield "equiv_induct"
      yield "equiv_status -assert" ]
    |> String.concat "\n"

/// The same modules under names upstream's do not have, so that both can be
/// in one simulation.
let rec private prefixed (prefix: string) (m: ModuleDef) : ModuleDef =
    { m with
        name = prefix + m.name
        instances = [ for instance in m.instances -> { instance with child = prefixed prefix instance.child } ] }

let private portedPrefix = "ported_"

/// How many cycles a lock-step run is.
let private lockstepCycles = 200_000

/// The testbench that runs upstream's module and the port side by side on
/// the same inputs and compares every output on every cycle.
///
/// The inputs are random and shaped, so that a module is not only ever
/// hammered: every 256 cycles each one-bit input is given how often it is
/// high (never, one cycle in sixteen, half, fifteen in sixteen, always), and
/// a wider input is now and then all zeros, all ones, the most negative or
/// most positive number, one, or small. Reset comes at the start and now and
/// then after it. **Every input is held at zero while reset is asserted**:
/// a register with no reset holds through reset in what the emitter writes
/// and goes on sampling in upstream's Verilog, and with the inputs quiet
/// neither has anything to sample.
let private lockstep (check: Check) =
    let all = ports check.port
    let inputs = [ for direction, name, width in all do if direction = "input" then name, width ]
    let outputs = [ for direction, name, width in all do if direction = "output" then name, width ]

    for name, width in inputs do
        if width > 64 then
            failwith $"{check.upstreamModule}: input {name} is %d{width} bits, more than the lock-step's stimulus makes"

    let lines =
        [ yield "// Written by Warp11.Hazard3's `checks` verb."
          yield "module lockstep;"
          yield "    reg clk = 1'b0;"
          yield "    reg rst_n = 1'b0;"
          for name, width in inputs do
              yield $"    reg [%d{width - 1}:0] {name} = %d{width}'d0;"
          for name, width in outputs do
              yield $"    wire [%d{width - 1}:0] gold_{name};"
              yield $"    wire [%d{width - 1}:0] gate_{name};"
          yield ""
          let given = [ for parameter, value in check.parameters -> $"        .{parameter}({value})" ] |> String.concat ",\n"
          yield $"    {check.upstreamModule} #(\n{given}\n    ) gold ("
          for clock in check.upstreamClocks do
              yield $"        .{clock}(clk),"
          yield "        .rst_n(rst_n),"
          for name, _ in inputs do
              yield $"        .{name}({name}),"
          yield [ for name, _ in outputs -> $"        .{name}(gold_{name})" ] |> String.concat ",\n"
          yield "    );"
          yield $"    {portedPrefix}{check.port.name} gate ("
          yield "        .clk(clk), .rst_n(rst_n),"
          for name, _ in inputs do
              yield $"        .{name}({name}),"
          yield [ for name, _ in outputs -> $"        .{name}(gate_{name})" ] |> String.concat ",\n"
          yield "    );"
          yield ""
          yield "    function automatic integer often(input integer choice);"
          yield "        case (choice % 5)"
          yield "            0: often = 0;"
          yield "            1: often = 1;"
          yield "            2: often = 8;"
          yield "            3: often = 15;"
          yield "            default: often = 16;"
          yield "        endcase"
          yield "    endfunction"
          yield ""
          yield "    function automatic [63:0] operand(input integer choice, input [63:0] random, input integer width);"
          yield "        case (choice % 16)"
          yield "            0: operand = 64'd0;"
          yield "            1: operand = ~64'd0;"
          yield "            2: operand = 64'd1 << (width - 1);"
          yield "            3: operand = (64'd1 << (width - 1)) - 64'd1;"
          yield "            4: operand = 64'd1;"
          yield "            5: operand = random & 64'hff;"
          yield "            default: operand = random;"
          yield "        endcase"
          yield "    endfunction"
          yield ""
          yield "    integer cycle = 0;"
          yield "    integer differences = 0;"
          // How often each output changed, said at the end: a run in which
          // an output never moved has compared nothing.
          for name, width in outputs do
              yield $"    integer changes_{name} = 0;"
              yield $"    reg [%d{width - 1}:0] last_{name} = %d{width}'d0;"
          for name, width in inputs do
              if width = 1 then
                  yield $"    integer often_{name} = 8;"
          yield ""
          yield "    always #5 clk = ~clk;"
          yield ""
          yield "    // Compared and then driven half a cycle from the edge the two are clocked on."
          yield "    always @(negedge clk) begin"
          yield "        if (cycle > 1) begin"
          for name, _ in outputs do
              yield $"            if (gold_{name} !== gate_{name}) begin"
              yield "                differences = differences + 1;"
              yield "                if (differences <= 10)"
              yield
                  $"                    $display(\"cycle %%0d: {name} is %%h upstream and %%h in the port\", cycle, gold_{name}, gate_{name});"
              yield "            end"
          yield "        end"
          for name, _ in outputs do
              yield $"        if (gold_{name} !== last_{name}) changes_{name} = changes_{name} + 1;"
              yield $"        last_{name} = gold_{name};"
          yield $"        if (cycle == %d{lockstepCycles}) begin"
          for name, _ in outputs do
              yield $"            $display(\"{name} changed %%0d times\", changes_{name});"
          yield "            if (differences == 0) $display(\"LOCKSTEP PASS %0d cycles\", cycle);"
          yield "            else $display(\"LOCKSTEP FAIL %0d differences in %0d cycles\", differences, cycle);"
          yield "            $finish;"
          yield "        end"
          yield "        cycle = cycle + 1;"
          yield "        if (cycle % 256 == 1) begin"
          for name, width in inputs do
              if width = 1 then
                  yield $"            often_{name} = often($urandom);"
          yield "        end"
          if check.resetOnlyAtStart then
              yield "        rst_n = cycle > 3;"
          else
              yield "        rst_n = cycle > 3 && ($urandom % 5000) != 0;"
          for name, width in inputs do
              if width = 1 then
                  yield $"        {name} = rst_n && ($urandom %% 16) < often_{name};"
              else
                  yield
                      $"        {name} = rst_n ? %d{width}'(operand($urandom, {{$urandom, $urandom}}, %d{width})) : %d{width}'d0;"
          yield "    end"
          yield "endmodule" ]

    String.concat "\n" lines + "\n"

/// A directory a check under `outDir`, and `checks.txt` listing them: the
/// directory, the module, the setting, and how it is to be checked.
/// `upstream` is upstream's `hdl` directory.
/// A module made restartable (`Restart.fs`) held to the module it was made
/// from: the two in one proof by induction, the original's reset asserted
/// where the other's `restart` is and the other's own reset released, every
/// register and wire paired by its name. The reset nets are the one thing
/// meant to differ, and are given no name to be paired by.
let private restartProof (original: ModuleDef) (restartable: ModuleDef) =
    let pins = ports original

    let wrapper (name: string) (inner: string) (reset: string) (more: string list) =
        let declared =
            [ yield "    input wire clk"
              yield "    input wire restart"
              for direction, port, width in pins -> $"    {direction} wire [%d{width - 1}:0] {port}" ]
            |> String.concat ",\n"

        let connected =
            [ yield "        .clk(clk)"
              yield $"        .rst_n({reset})"
              yield! more
              for _, port, _ in pins -> $"        .{port}({port})" ]
            |> String.concat ",\n"

        $"module {name} (\n{declared}\n);\n    {inner} original (\n{connected}\n    );\nendmodule\n"

    let side (files: string) (top: string) =
        [ $"read_verilog {files}"
          $"hierarchy -top {top}"
          "flatten"
          "proc"
          "memory_map"
          "async2sync"
          "setattr -set keep 1 w:*"
          "opt_merge"
          "opt_clean"
          "insbuf"
          "rename -hide w:*rst_n w:*rst_n_pos"
          $"design -stash {top}" ]

    let script =
        side "port.v gold.v" "gold"
        @ side "restartable.v gate.v" "gate"
        @ [ "design -copy-from gold -as gold gold"
            "design -copy-from gate -as gate gate"
            "equiv_make gold gate equiv"
            "hierarchy -top equiv"
            // The two are the same circuit but for the restart, so most of
            // what is to be proven is found by its structure.
            "equiv_struct"
            "equiv_simple"
            "equiv_induct"
            "equiv_status -assert" ]
        |> String.concat "\n"

    wrapper "gold" original.name "!restart" [], wrapper "gate" restartable.name "1'b1" [ "        .restart(restart)" ], script

/// The configurations the restartable CPU is held to the CPU at: the two a
/// design is built with (`Cluster.fs`).
let private restartedAt = [ "bench_rv32i"; "bench_rv32im" ]

let write (outDir: string) (upstream: string) =
    let sources =
        File.ReadAllLines(Path.Combine(upstream, "hazard3.f"))
        |> Array.filter (fun line -> line.StartsWith "file ")
        |> Array.map (fun line -> line.Substring 5)
        |> List.ofArray

    let listed =
        [ for check in checks ->
              let name = $"{check.upstreamModule}__{check.label}"
              let dir = Path.Combine(outDir, name)
              Directory.CreateDirectory dir |> ignore
              let stateful = hasState check.port
              let listing (how: string) = $"{name}\t{check.upstreamModule}\t{check.label}\t{how}"

              // The port twice: under its own names for the proof, and under
              // names upstream's do not have for the lock-step.
              if stateful then
                  File.WriteAllText(Path.Combine(dir, "ported.v"), emitDesign (prefixed portedPrefix check.port))
                  File.WriteAllText(Path.Combine(dir, "lockstep.v"), lockstep check)

              // Upstream's module with the port's ports given to it: what
              // the proof compares against, and what shows a port missing,
              // unknown or of another width.
              File.WriteAllText(Path.Combine(dir, "gold.v"), around "gold" check.upstreamModule check.upstreamClocks check.parameters check.port)

              if not stateful || check.induction then
                  File.WriteAllText(Path.Combine(dir, "port.v"), emitDesign check.port)
                  File.WriteAllText(Path.Combine(dir, "gate.v"), around "gate" check.port.name [ "clk" ] [] check.port)
                  File.WriteAllText(Path.Combine(dir, "equiv.ys"), proof upstream sources check + "\n")

              [ yield listing "ports"
                if not stateful then
                    yield listing "proof"
                if stateful && check.induction then
                    yield listing "induction"
                if stateful then
                    yield listing (if check.resetOnlyAtStart then "lock-step, reset at the start only" else "lock-step") ] ]
        |> List.concat

    let restarts =
        [ for label, config in configurations do
              if List.contains label restartedAt then
                  let cpu = Cpu2Port.hazard3_cpu_2port config
                  let made = (Restart.restartable cpu).def
                  let name = $"{cpu.def.name}_restartable__{label}"
                  let dir = Path.Combine(outDir, name)
                  Directory.CreateDirectory dir |> ignore
                  let gold, gate, script = restartProof cpu.def made
                  File.WriteAllText(Path.Combine(dir, "port.v"), emitDesign cpu.def)
                  File.WriteAllText(Path.Combine(dir, "restartable.v"), emitDesign made)
                  File.WriteAllText(Path.Combine(dir, "gold.v"), gold)
                  File.WriteAllText(Path.Combine(dir, "gate.v"), gate)
                  File.WriteAllText(Path.Combine(dir, "equiv.ys"), script + "\n")
                  $"{name}\t{cpu.def.name}, restartable, against itself under reset\t{label}\tinduction" ]

    let listed = listed @ restarts

    File.WriteAllLines(Path.Combine(outDir, "checks.txt"), listed)
    printfn $"wrote %d{List.length listed} checks to {outDir}"

/// The port's two-port CPU under upstream's name for it, taking upstream's
/// parameters and its second clock and using neither: what goes into
/// upstream's own testbench in the place of upstream's CPU, so that
/// upstream's tests run on the port (`tests.sh`).
let private standIn (port: ModuleDef) =
    let declared =
        [ yield "    input wire clk"
          yield "    input wire clk_always_on"
          yield "    input wire rst_n"
          for direction, name, width in ports port -> $"    {direction} wire [%d{width - 1}:0] {name}" ]
        |> String.concat ",\n"

    let connected =
        [ yield "        .clk(clk)"
          yield "        .rst_n(rst_n)"
          for _, name, _ in ports port -> $"        .{name}({name})" ]
        |> String.concat ",\n"

    $"module {port.name} #(\n`include \"hazard3_config.vh\"\n) (\n{declared}\n);\n    {portedPrefix}{port.name} port (\n{connected}\n    );\nendmodule\n"

/// For each configuration, a directory with the port's CPU and its stand-in.
let writeTestbenches (outDir: string) =
    for label, config in configurations do
        let port = (Cpu2Port.hazard3_cpu_2port config).def
        let dir = Path.Combine(outDir, label)
        Directory.CreateDirectory dir |> ignore
        File.WriteAllText(Path.Combine(dir, "ported.v"), emitDesign (prefixed portedPrefix port))
        File.WriteAllText(Path.Combine(dir, port.name + ".v"), standIn port)
