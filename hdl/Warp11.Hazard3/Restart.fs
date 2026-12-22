/// A module that a signal of the design's puts back to its reset state.
///
/// The IR has one reset, the clock's own, which a design does not drive: an
/// instance's reset is its parent's. A core that a host starts again without
/// loading the design again needs one it does drive. A module is data here
/// (declarations, one assignment a register, instances), so a module with
/// such a signal is made from one without: `restartable` adds an input,
/// `restart`, to the module and to every module under it, and while it is
/// high each register does what the emitter has it do under reset. One with
/// a reset value takes it, one without holds, and no memory is written.
///
/// `check.sh` proves the result equal to the module it was made from with
/// that module's reset asserted where `restart` is (`Checks.fs`).
module Warp11.Hazard3.Restart

open Warp11

let restartPort = "restart"

let rec private rewritten (m: ModuleDef) : ModuleDef =
    let restart = Ref(restartPort, UInt 1)

    let registers =
        dict
            [ for decl in m.decls do
                  match decl with
                  | Reg (name, t, init) -> name, (t, init)
                  | _ -> () ]

    for decl in m.decls do
        match decl with
        | Input (name, _)
        | Output (name, _)
        | Wire (name, _)
        | Reg (name, _, _)
        | Memory (name, _, _, _, _) when name = restartPort ->
            failwith $"'{m.name}' already has something called '{restartPort}'"
        | _ -> ()

    let assigned =
        set
            [ for stmt in m.stmts do
                  match stmt with
                  | Assign (target, _) -> target
                  | _ -> () ]

    let stmts =
        [ for stmt in m.stmts do
              match stmt with
              | Assign (target, value) when registers.ContainsKey target ->
                  match registers[target] with
                  | _, Some init -> Assign(target, Mux(restart, Lit(init, typeOf value), value))
                  | t, None -> Assign(target, Mux(restart, Ref(target, t), value))
              | MemWrite (mem, addr, data, enable, mask) -> MemWrite(mem, addr, data, And(enable, Not restart), mask)
              | other -> other
          // A register nothing assigns holds what it has, which may not be
          // its reset value if something under it was rewritten to.
          for KeyValue (name, (t, init)) in registers do
              match init with
              | Some value when not (assigned.Contains name) ->
                  Assign(name, Mux(restart, Lit(value, t), Ref(name, t)))
              | _ -> ()
          for instance in m.instances do
              Assign($"{instance.instName}_{restartPort}", restart) ]

    { m with
        name = m.name + "_restartable"
        decls =
            m.decls
            @ [ Input(restartPort, UInt 1) ]
            @ [ for instance in m.instances -> Wire($"{instance.instName}_{restartPort}", UInt 1) ]
        stmts = stmts
        instances = [ for instance in m.instances -> { instance with child = rewritten instance.child } ] }

/// The module with a `restart` input, which an instance has beside the ports
/// it had.
let restartable (tm: TypedModule<'io>) : TypedModule<'io * Expr> =
    { def = rewritten tm.def
      io =
        fun p ->
            let io = tm.io p
            io, p.inPort restartPort 1 }
