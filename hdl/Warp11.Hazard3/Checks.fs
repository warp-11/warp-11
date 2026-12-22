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
      /// Whether the lock-step resets only at the start. Set where upstream
      /// has a register with no reset that samples on every clock: through a
      /// reset in the middle of a run upstream's goes on sampling and the
      /// emitter's holds (`notes/HAZARD3_PORT.md`, section 9), and the two
      /// differ until the register is next used.
      resetOnlyAtStart: bool
      /// Registers upstream declares inside a named `generate` block, whose
      /// name therefore has the block's in front: upstream's name and the
      /// port's, so that the induction can pair them.
      renamed: (string * string) list }

/// A module whose parameters are the configuration, at each configuration
/// the port is checked at that has the module.
let private atConfigurations (has: Config -> bool) (upstreamModule: string) (port: Config -> ModuleDef) =
    [ for label, config in configurations do
          if has config then
              { upstreamModule = upstreamModule
                label = label
                parameters = verilogParameters config
                port = port config
                induction = true
                resetOnlyAtStart = false
                renamed = [] } ]

let private atEveryConfiguration = atConfigurations (fun _ -> true)

/// The same, for a module some of whose registers upstream has inside a named
/// block: what they are called there and here, at each configuration.
let private atConfigurationsRenamed
    (has: Config -> bool)
    (upstreamModule: string)
    (port: Config -> ModuleDef)
    (renamed: Config -> (string * string) list)
    =
    [ for label, config in configurations do
          if has config then
              { upstreamModule = upstreamModule
                label = label
                parameters = verilogParameters config
                port = port config
                induction = true
                resetOnlyAtStart = false
                renamed = renamed config } ]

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

let checks: Check list =
    List.concat
        [ [ for W_REQ in [ 2; 5; 16; 32 ] ->
                { upstreamModule = "hazard3_onehot_encode"
                  label = $"W_REQ%d{W_REQ}"
                  parameters = [ "W_REQ", string W_REQ ]
                  port = (OnehotEncode.hazard3_onehot_encode W_REQ).def
                  induction = true
                  resetOnlyAtStart = false
                  renamed = [] } ]
          [ for W_REQ in [ 1; 2; 5; 16; 32 ] do
                for HIGHEST_WINS in bothWays ->
                    { upstreamModule = "hazard3_onehot_priority"
                      label = $"W_REQ%d{W_REQ}_HIGHEST_WINS{flag HIGHEST_WINS}"
                      parameters = [ "W_REQ", string W_REQ; "HIGHEST_WINS", flag HIGHEST_WINS ]
                      port = (OnehotPriority.hazard3_onehot_priority W_REQ HIGHEST_WINS).def
                      induction = true
                      resetOnlyAtStart = false
                      renamed = [] } ]
          [ for W_REQ in [ 2; 5; 16; 32 ] do
                for HIGHEST_WINS in bothWays ->
                    { upstreamModule = "hazard3_priority_encode"
                      label = $"W_REQ%d{W_REQ}_HIGHEST_WINS{flag HIGHEST_WINS}"
                      parameters = [ "W_REQ", string W_REQ; "HIGHEST_WINS", flag HIGHEST_WINS ]
                      port = (PriorityEncode.hazard3_priority_encode W_REQ HIGHEST_WINS).def
                      induction = true
                      resetOnlyAtStart = false
                      renamed = [] } ]
          [ for W_REQ, N_PRIORITIES in [ 8, 2; 5, 3; 32, 16 ] do
                for PRIORITY_HIGHEST_WINS in bothWays do
                    for TIEBREAK_HIGHEST_WINS in bothWays ->
                        { upstreamModule = "hazard3_onehot_priority_dynamic"
                          label =
                            $"W_REQ%d{W_REQ}_N_PRIORITIES%d{N_PRIORITIES}_PRIORITY_HIGHEST_WINS{flag PRIORITY_HIGHEST_WINS}_TIEBREAK_HIGHEST_WINS{flag TIEBREAK_HIGHEST_WINS}"
                          parameters =
                            [ "W_REQ", string W_REQ
                              "N_PRIORITIES", string N_PRIORITIES
                              "PRIORITY_HIGHEST_WINS", flag PRIORITY_HIGHEST_WINS
                              "TIEBREAK_HIGHEST_WINS", flag TIEBREAK_HIGHEST_WINS ]
                          port =
                            (OnehotPriorityDynamic.hazard3_onehot_priority_dynamic
                                W_REQ
                                N_PRIORITIES
                                PRIORITY_HIGHEST_WINS
                                TIEBREAK_HIGHEST_WINS)
                                .def
                          induction = true
                          resetOnlyAtStart = false
                          renamed = [] } ]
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
          atConfigurationsRenamed
              (fun _ -> true)
              "hazard3_regfile_1w2r"
              (fun config -> (Regfile.hazard3_regfile_1w2r config).def)
              (fun config ->
                  let words = if config.EXTENSION_E then 16 else 32

                  [ for i in 0 .. words - 1 ->
                        if config.RESET_REGFILE then
                            $"real_dualport_reset.mem[%d{i}]", $"mem_%d{i}"
                        else
                            $"real_dualport_noreset.mem[%d{i}]", $"mem[%d{i}]" ])
          |> List.map (fun check -> { check with resetOnlyAtStart = hasNoResetRegister check.port })
          atConfigurationsRenamed
              (fun _ -> true)
              "hazard3_instr_decompress"
              (fun config -> (InstrDecompress.hazard3_instr_decompress config).def)
              (fun config -> if config.EXTENSION_ZCMP then [ "have_uop_ctr.uop_ctr_r", "uop_ctr_r" ] else [])
          atConfigurationsRenamed
              (fun _ -> true)
              "hazard3_decode"
              (fun config -> (Decode.hazard3_decode config).def)
              (fun config ->
                  if config.EXTENSION_ZILSD then
                      [ "have_lspair_reg_sel.d_lspair_phase_r", "d_lspair_phase_r" ]
                  else
                      []) ]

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
let private around (name: string) (inner: string) (parameters: (string * string) list) (m: ModuleDef) =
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
              yield "        .clk(clk)"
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
let private proof (upstream: string) (sources: string list) (check: Check) =
    let files = sources |> List.map (fun source -> Path.Combine(upstream, source)) |> String.concat " "

    [ yield $"read_verilog -I{upstream} {files}"
      yield "read_verilog gold.v"
      yield "hierarchy -top gold"
      yield "flatten"
      yield "proc"
      yield "memory_map"
      yield "setundef -undriven -zero"
      yield "async2sync"
      yield "opt_clean"
      if not (List.isEmpty check.renamed) then
          yield "cd gold"

          for theirs, ours in check.renamed do
              yield $"rename original.{theirs} original.{ours}"

          yield "cd .."
      yield "design -stash gold"
      yield "read_verilog port.v gate.v"
      yield "hierarchy -top gate"
      yield "flatten"
      yield "proc"
      yield "memory_map"
      yield "async2sync"
      yield "opt_clean"
      yield "design -stash gate"
      yield "design -copy-from gold -as gold gold"
      yield "design -copy-from gate -as gate gate"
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
          yield "        .clk(clk), .rst_n(rst_n),"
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
              File.WriteAllText(Path.Combine(dir, "gold.v"), around "gold" check.upstreamModule check.parameters check.port)

              if not stateful || check.induction then
                  File.WriteAllText(Path.Combine(dir, "port.v"), emitDesign check.port)
                  File.WriteAllText(Path.Combine(dir, "gate.v"), around "gate" check.port.name [] check.port)
                  File.WriteAllText(Path.Combine(dir, "equiv.ys"), proof upstream sources check + "\n")

              [ yield listing "ports"
                if not stateful then
                    yield listing "proof"
                if stateful && check.induction then
                    yield listing "induction"
                if stateful then
                    yield listing (if check.resetOnlyAtStart then "lock-step, reset at the start only" else "lock-step") ] ]
        |> List.concat

    File.WriteAllLines(Path.Combine(outDir, "checks.txt"), listed)
    printfn $"wrote %d{List.length listed} checks to {outDir}"
