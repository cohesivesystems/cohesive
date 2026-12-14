import Cohesive.Portable.Script
import Cohesive.Syntax.Expression
import Cohesive.Syntax.Shape

namespace Cohesive.Portable
open Lean

/-- Capture a source range start without embedding a machine-specific checkout path. -/
elab "location%" : term => do
  let pos := (← getFileMap).toPosition (← getRef).getPos?.get!
  let file := System.FilePath.mk (← getFileName)
  return mkStrLit s!"{file.fileName.get!}:{pos.line}:{pos.column + 1}"

end Cohesive.Portable

namespace Cohesive.WorkflowSyntax
open Lean Cohesive.Portable
open scoped Cohesive.ExpressionSyntax

/-- An independently interpretable workflow step. -/
declare_syntax_cat workflowTask
/-- A direct point observation. -/
scoped syntax "exists" ident "(" ident ")" : workflowTask
/-- A parameterized observation succeeds for a nonempty top-level result. -/
scoped syntax "exists" ident projectionFields : workflowTask
/-- The declared command shape checks the name, order and type of each argument. -/
scoped syntax "call" ident "(" ident ")" projectionFields : workflowTask
/-- A complete block ending in a terminal or adapter instruction. -/
declare_syntax_cat workflowBody
/-- A rejection edge can use a short return or an entire compensation block. -/
declare_syntax_cat workflowElse
/-- Short rejection exit. -/
scoped syntax "return" "." ident : workflowElse
/-- Explicit recovery sequence. -/
scoped syntax "{" workflowBody "}" : workflowElse
/-- Successful exit. -/
scoped syntax "return" "." ident : workflowBody
/-- Authored failure exit. -/
scoped syntax "fail" "." ident : workflowBody
/-- Guard an observation before any subsequent work. -/
scoped syntax "require" "exists" ident "(" ident ")" "else" "." ident workflowBody : workflowBody
/-- A command with an explicit rejection continuation. -/
scoped syntax workflowTask "else" workflowElse workflowBody : workflowBody
/-- Boolean choice over input fields. -/
scoped syntax "if" cohesiveExpr "then" "{" workflowBody "}" "else" "{" workflowBody "}" : workflowBody
/-- Exact pattern with a fallback. -/
scoped syntax "match" ident "with" str "=>" "{" workflowBody "}" "else" "{" workflowBody "}" : workflowBody
/-- Bounded work in named branches. Each branch is sequential and stops at its first rejection. -/
scoped syntax "parallel" ident (num)? "limit" num "{" (ident ":=" "{" workflowTask+ "}")+ "}"
  "else" workflowElse workflowBody : workflowBody
/-- A typed scheduler instruction, referencing labeled continuations. -/
scoped syntax "effect" term:max : workflowBody

-- Lean resolves the receiver, including aliases and helper parameters.
-- The existing path elaborator checks each field against that input shape.
private def key (id : Ident) : MacroM Term := withRef id do
  let (receiver, p) ← ExpressionSyntax.splitField id "expected a workflow input field"
  `(($receiver).field (path% $p))

private def expression (e : TSyntax `cohesiveExpr) : MacroM Term :=
  ExpressionSyntax.lowerWith (fun id => do `(Expr.left $(← key id))) e

private def terminal (id : Ident) : MacroM Term :=
  `(EnumSchema.member _ $(quote (Schema.label id)))

private def task (t : TSyntax `workflowTask) : MacroM Term := withRef t do
  match t with
  | `(workflowTask| exists $q:ident ($k:ident)) =>
    `(Workflow.Task.read $q $(← key k) none)
  | `(workflowTask| exists $q:ident $args:projectionFields) =>
    let arg ← expression (← `(cohesiveExpr| $args:projectionFields))
    `(Workflow.Task.someRows $q $arg)
  | `(workflowTask| call $op:ident ($k:ident) $args:projectionFields) =>
    let arg ← expression (← `(cohesiveExpr| $args:projectionFields))
    `(Workflow.Task.invoke $op $(← key k) $arg)
  | _ => Macro.throwUnsupported

mutual
  private partial def fallback (b : TSyntax `workflowElse) : MacroM Term := do
    match b with
    | `(workflowElse| return .$id:ident) => `(Workflow.Body.done $(← terminal id))
    | `(workflowElse| { $inner:workflowBody }) => body inner
    | _ => Macro.throwUnsupported

  private partial def body (b : TSyntax `workflowBody) : MacroM Term := withRef b do
    match b with
    | `(workflowBody| return .$id:ident) => `(Workflow.Body.done $(← terminal id))
    | `(workflowBody| fail .$id:ident) => `(Workflow.Body.fail $(← terminal id))
    | `(workflowBody| require exists $q:ident ($k:ident) else .$id:ident $yes:workflowBody) =>
      `(Workflow.Body.perform (.read $q $(← key k) none) $(← body yes) (.done $(← terminal id)))
    | `(workflowBody| $t:workflowTask else $no:workflowElse $yes:workflowBody) =>
      `(Workflow.Body.perform $(← task t) $(← body yes) $(← fallback no))
    | `(workflowBody| if $p:cohesiveExpr then { $yes:workflowBody } else { $no:workflowBody }) =>
      `(Workflow.Body.choice $(← expression p) $(← body yes) $(← body no))
    | `(workflowBody| match $k:ident with $v:str => { $yes:workflowBody } else { $no:workflowBody }) =>
      `(Workflow.Body.matchText $(← key k) $v $(← body yes) $(← body no))
    | `(workflowBody| parallel $mode:ident $[$n:num]? limit $width:num {
        $[$ids:ident := { $[$steps:workflowTask]* }]* } else $no:workflowElse $yes:workflowBody) =>
      Schema.checkFieldNames ids
      let count := ids.size
      unless count >= 2 do Macro.throwErrorAt mode "parallel requires at least two named branches"
      if width.getNat == 0 then Macro.throwErrorAt width "expected positive parallelism"
      let join ← match Schema.label mode, n with
        | "all", none => `(IR.Process.JoinMode.all)
        | "any", none => `(IR.Process.JoinMode.any)
        | "required", some v =>
          if v.getNat == 0 || v.getNat > count then Macro.throwErrorAt v "invalid join threshold"
          `(IR.Process.JoinMode.requiredCount $v)
        | _, _ => Macro.throwErrorAt mode "expected all, any or required N"
      let mut branches := #[]
      for id in ids, ts in steps do
        let actions ← ts.mapM task
        branches := branches.push (← `(Workflow.Branch.mk $(quote (Schema.label id)) [$actions,*] none))
      `(Workflow.Body.parallel [$branches,*] ⟨$(quote count), $(quote count), $width, 1, []⟩
        { mode := $join } $(← body yes) $(← fallback no))
    | `(workflowBody| effect $spec:term) => `(Workflow.Body.effect $spec)
    | _ => Macro.throwUnsupported
end

open Lean.Parser.Term

/-- A typed workflow with explicit control flow and optional resumption labels. -/
scoped syntax "workflow" str num "fun" funBinder "=>" "{" workflowBody
  ("resume" ident "{" workflowBody "}")* "}" : term
macro_rules
  | `(workflow $id:str $revision:num fun $arg:funBinder => { $entry:workflowBody
      $[resume $names:ident { $blocks:workflowBody }]* }) => do
    Schema.checkFieldNames names
    let labels := names.map fun n => quote (Schema.label n)
    let handlers ← blocks.mapM body
    `(Workflow.bindInput fun $arg:funBinder =>
      { id := $id, revision := $revision, source := location%, body := $(← body entry),
        continuations := [$[($labels, $handlers)],*] })

-- Expand only the script's enum shorthand. Leave ordinary Lean statements
-- and the scope of their bindings to the native do elaborator.
private def script (seq : TSyntax ``doSeq) : MacroM Term := do
  let mut items := #[]
  for elem in Parser.Term.getDoElems seq do
    let item ← match elem with
      | `(doElem| return .$name:ident) => `(doElem| return $(← terminal name))
      | _ => pure elem
    items := items.push (← `(doSeqItem| $item:doElem))
  `(do $items:doSeqItem*)

/-- Suspend until a direct integer field in the workflow input. -/
scoped syntax:lead "sleepUntil" ident : term
/-- Capture a complete query result in a lexical workflow binding. -/
scoped syntax:lead "fetch" ident projectionFields : term
/-- Visit all observed rows, returning the supplied outcome on an empty bag. -/
scoped syntax:lead "eachRow" ident "in" ident "else" "." ident "do" doSeq : term
/-- Enter a singleton scope with separate empty and multiple outcomes. -/
scoped syntax:lead "oneRow" ident "in" ident &"empty" "." ident &"many" "." ident "do" doSeq : term
/-- Test a predicate over the input and the current row. -/
scoped syntax:lead "require" &"that" cohesiveExpr "else" "." ident : term
/-- A local task may follow a scheduled continuation. -/
scoped syntax:lead "require" workflowTask "else" "." ident : term
/-- A rejection can run a terminal recovery script, including compensation. -/
scoped syntax:lead "require" workflowTask "else" "do" doSeq : term
-- A leading contextual keyword must also be indexed as an identifier.
-- This permits both `fun request =>` and `request shipment else fail ...`.
private def requestKeyword := Parser.nonReservedSymbol "request" (includeIdent := true)
/-- Issue a request and bind its receipt on acceptance. -/
scoped syntax:lead atomic(requestKeyword term:max "else" "fail") "." ident : term
/-- Forward an in-scope receipt to an event contract. -/
scoped syntax:lead "emit" term:max term:max : term
/-- Wait for a typed signal or fail at a deadline read from the request. -/
scoped syntax:lead "await" term:max &"until" ident &"retainMs" num "else" "fail" "." ident : term
/-- Named scheduled branches, each an ordinary Lean program returning Unit. -/
scoped syntax:lead "parallel" &"all" "{" (ident ":=" term),+ "}" : term
macro_rules
  | `(fetch $q:ident $args:projectionFields) => do
    let arg ← expression (← `(cohesiveExpr| $args:projectionFields))
    `(Workflow.Script.fetch $q $arg)
  | `(eachRow $item:ident in $rows:ident else .$empty:ident do $seq:doSeq) => do
    `(Workflow.Rows.each $rows $(← terminal empty) fun $item => do $seq:doSeq)
  | `(oneRow $item:ident in $rows:ident empty .$zero:ident many .$many:ident do $seq:doSeq) => do
    `(Workflow.Rows.one $rows $(← terminal zero) $(← terminal many) fun $item => do $seq:doSeq)
  | `(require that $test:cohesiveExpr else .$outcome:ident) => do
    `(Workflow.Script.requireTrue $(← expression test) $(← terminal outcome))
  | `(sleepUntil $due:ident) => do
    `(Workflow.Script.sleepUntil $(← key due))
  | `(require $action:workflowTask else .$outcome:ident) => do
    `(Workflow.Script.requireTask $(← task action) $(← terminal outcome))
  | `(require $action:workflowTask else do $seq:doSeq) => do
    `(Workflow.Script.requireOr $(← task action) $(← script seq))
  | `(request $spec:term else fail .$outcome:ident) => do
    `(Workflow.Script.issue $spec $(← terminal outcome))
  | `(emit $event:term $receipt:term) =>
    `(Workflow.Script.publish $event $receipt)
  | `(await $signal:term until $due:ident retainMs $ms:num else fail .$outcome:ident) => do
    if ms.getNat == 0 then Macro.throwErrorAt ms "expected positive retention in milliseconds"
    `(Workflow.Script.waitFor $signal $(← key due) $ms $(← terminal outcome))
  | `(parallel all { $[$names:ident := $actions:term],* }) => do
    Schema.checkFieldNames names
    if names.size < 2 then Macro.throwError "parallel requires at least two named branches"
    let ids := names.map fun name => quote (Schema.label name)
    `(Workflow.Script.parallelAll [$[($ids, $actions)],*])

/-- The surrounding `Workflow` type supplies both schemas. The binder names
a symbolic input in an ordinary Lean script returning a declared case. -/
scoped syntax "workflow" str num "fun" funBinder "=>" "do" doSeq : term
macro_rules
  | `(workflow $id:str $revision:num fun $arg:funBinder => do $seq:doSeq) => do
    `(Workflow.bindInput fun $arg:funBinder =>
      Workflow.Script.workflowOf $id $revision location% $(← script seq))

/-- Inline contracts abbreviate the same typed declaration with binder `input`. -/
scoped syntax "workflow" str num "{" hygieneInfo &"input" term:max &"returns" term:max "do" doSeq "}" : term
/-- Inline contracts for the explicit graph form. -/
scoped syntax "workflow" str num "{" hygieneInfo &"input" term:max &"returns" term:max workflowBody
  ("resume" ident "{" workflowBody "}")* "}" : term
macro_rules
  | `(workflow $id:str $rev:num { $h:hygieneInfo input $req:term returns $result:term do $seq:doSeq }) => do
    let arg := HygieneInfo.mkIdent h `input
    `((workflow $id $rev fun $arg => do $seq:doSeq : Workflow $req $result))
  | `(workflow $id:str $rev:num { $h:hygieneInfo input $req:term returns $result:term $entry:workflowBody
      $[resume $names:ident { $blocks:workflowBody }]* }) => do
    let arg := HygieneInfo.mkIdent h `input
    `((workflow $id $rev fun $arg => { $entry:workflowBody
        $[resume $names { $blocks:workflowBody }]* } : Workflow $req $result))

end Cohesive.WorkflowSyntax
