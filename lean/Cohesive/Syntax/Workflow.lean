import Cohesive.Portable.Application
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

private def key (id : Ident) : MacroM Term := do
  let [`input, field] := id.getId.components
    | Macro.throwErrorAt id "expected input.field"
  let p := mkIdentFrom id field
  `(path% $p)

private def terminal (id : Ident) : MacroM Term :=
  `(EnumSchema.member _ $(quote id.getId.toString))

private def task (t : TSyntax `workflowTask) : MacroM Term := withRef t do
  match t with
  | `(workflowTask| exists $q:ident ($k:ident)) =>
    `(Workflow.Task.read $q $(← key k) none)
  | `(workflowTask| call $op:ident ($k:ident) $args:projectionFields) =>
    let arg ← ExpressionSyntax.lower "input" none (← `(cohesiveExpr| $args:projectionFields))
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
      `(Workflow.Body.choice $(← ExpressionSyntax.lower "input" none p) $(← body yes) $(← body no))
    | `(workflowBody| match $k:ident with $v:str => { $yes:workflowBody } else { $no:workflowBody }) =>
      `(Workflow.Body.matchText $(← key k) $v $(← body yes) $(← body no))
    | `(workflowBody| parallel $mode:ident $[$n:num]? limit $width:num {
        $[$ids:ident := { $[$steps:workflowTask]* }]* } else $no:workflowElse $yes:workflowBody) =>
      Schema.checkFieldNames ids
      let count := ids.size
      unless count >= 2 do Macro.throwErrorAt mode "parallel requires at least two named branches"
      if width.getNat == 0 then Macro.throwErrorAt width "expected positive parallelism"
      let join ← match mode.getId.toString, n with
        | "all", none => `(IR.Process.JoinMode.all)
        | "any", none => `(IR.Process.JoinMode.any)
        | "required", some v =>
          if v.getNat == 0 || v.getNat > count then Macro.throwErrorAt v "invalid join threshold"
          `(IR.Process.JoinMode.requiredCount $v)
        | _, _ => Macro.throwErrorAt mode "expected all, any or required N"
      let mut branches := #[]
      for id in ids, ts in steps do
        let actions ← ts.mapM task
        branches := branches.push (← `(Workflow.Branch.mk $(quote id.getId.toString) [$actions,*] none))
      `(Workflow.Body.parallel [$branches,*] ⟨$(quote count), $(quote count), $width, 1, []⟩
        { mode := $join } $(← body yes) $(← fallback no))
    | `(workflowBody| effect $spec:term) => `(Workflow.Body.effect $spec)
    | _ => Macro.throwUnsupported
end

/-- Define a workflow using the same operation and query references as endpoints.
The request and result contracts check every branch during elaboration. -/
scoped syntax "workflow" str num "{" &"input" term:max &"returns" term:max workflowBody
  ("resume" ident "{" workflowBody "}")* "}" : term
macro_rules
  | `(workflow $id:str $revision:num { input $request:term returns $result:term $entry:workflowBody
      $[resume $names:ident { $blocks:workflowBody }]* }) => do
    Schema.checkFieldNames names
    let labels := names.map fun n => quote n.getId.toString
    let handlers ← blocks.mapM body
    `(({ id := $id, revision := $revision, source := location%, body := $(← body entry),
         continuations := [$[($labels, $handlers)],*] } : Workflow $request $result))

end Cohesive.WorkflowSyntax
