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

/-- Expanded under the original statement reference, before do-notation
introduces synthetic binders or moves the rest of a singleton selection. -/
elab "statementSpan%" : term => do
  let ref ← getRef
  let map ← getFileMap
  let some start := ref.getPos? | throwError "missing workflow statement start"
  let some stop := ref.getTailPos? | throwError "missing workflow statement end"
  let a := map.toPosition start
  let b := map.toPosition stop
  let file := System.FilePath.mk (← getFileName)
  return mkAppN (mkConst ``Workflow.Span.mk) #[mkStrLit file.fileName.get!,
    mkNatLit a.line, mkNatLit (a.column + 1), mkNatLit b.line, mkNatLit (b.column + 1)]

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
/-- A finite set of named workflow branches. -/
declare_syntax_cat workflowGroup
/-- Bounded work in named branches. Each branch is sequential and stops at its first rejection. -/
scoped syntax "parallel" ident (num)? "limit" num (ident)? "{" (ident ":=" "{" workflowTask+ "}")+ "}" : workflowGroup
/-- Follow the group with its failure and success programs. -/
scoped syntax workflowGroup "else" workflowElse workflowBody : workflowBody
/-- A typed scheduler instruction, referencing labeled continuations. -/
scoped syntax "effect" term:max : workflowBody

/-- Internal expansion of a workflow selector. Keep the full dotted name for
diagnostics while checking the suffix with the ordinary path elaborator. -/
scoped syntax (name := workflowPath) "workflowPath% " ident ident : term
@[term_elab workflowPath] private def elabWorkflowPath : Elab.Term.TermElab := fun stx expected? => do
  let `(workflowPath% $id:ident $path:ident) := stx | Elab.throwUnsupportedSyntax
  try
    Elab.Term.withoutErrToSorry <| Elab.Term.elabTermEnsuringType (← `(path% $path)) expected?
  catch
    | .error _ msg =>
      throwErrorAt id "[workflow.field] In '{id.getId.eraseMacroScopes}', {msg}"
    | ex => throw ex

-- Lean resolves the receiver, including aliases and helper parameters.
-- The existing path elaborator checks each field against that input shape.
private def key (id : Ident) : MacroM Term := withRef id do
  let (receiver, p) ← ExpressionSyntax.splitField id "expected a workflow input field"
  `(($receiver).field (workflowPath% $id $p))

private def expression (e : TSyntax `cohesiveExpr) : MacroM Term :=
  ExpressionSyntax.lowerWith (fun id => do `(Expr.left $(← key id))) e

/-- Quote a workflow input expression inside a helper or bounded loop predicate. -/
scoped syntax "inputExpr% " "(" cohesiveExpr ")" : term
/-- Select a direct recurrence input while preserving its field identity. -/
scoped syntax "policyField% " ident : term
macro_rules
  | `(inputExpr% ($e:cohesiveExpr)) => expression e
  | `(policyField% $id:ident) => do
    let (owner, path) ← ExpressionSyntax.splitField id "expected a workflow input field"
    `(($owner).policyField (workflowPath% $id $path))

/-- Count rows in a recorded collection. -/
scoped syntax "rowsOf(" ident ")" : cohesiveExpr

/-- Read one scalar from a selected row. -/
scoped syntax "atRow(" ident "," num "," ident ")" : cohesiveExpr
/-- Sum an integer selector. -/
scoped syntax "sumOf(" ident "," ident "=>" cohesiveExpr ")" : cohesiveExpr
/-- Least projected integer. -/
scoped syntax "minOf(" ident "," ident "=>" cohesiveExpr ")" : cohesiveExpr
/-- Greatest projected integer. -/
scoped syntax "maxOf(" ident "," ident "=>" cohesiveExpr ")" : cohesiveExpr
/-- Test whether some row matches. -/
scoped syntax "anyOf(" ident "," ident "=>" cohesiveExpr ")" : cohesiveExpr
/-- Test whether every row matches. -/
scoped syntax "allOf(" ident "," ident "=>" cohesiveExpr ")" : cohesiveExpr

/-- Pipeline stages use the shared expression grammar for the selector.
The generated terms use Lean field notation on typed symbolic collections. -/
scoped syntax "·" "." ident : cohesiveExpr
/-- Compare integer expressions. -/
scoped syntax:50 cohesiveExpr:51 " >= " cohesiveExpr:51 : cohesiveExpr
/-- Apply a symbolic collection stage with dot syntax. -/
scoped syntax:25 cohesiveExpr:25 " |>." ident
  ("(" ("fun" ident "=>")? cohesiveExpr ")")? : cohesiveExpr

/-- Apply a symbolic collection stage with the forward pipe. -/
scoped syntax:25 cohesiveExpr:25 " |> " ident
  ("(" ("fun" ident "=>")? cohesiveExpr ")")? : cohesiveExpr

private def collectionSource (id : Ident) : MacroM Term := do
  if id.getId.eraseMacroScopes.isAtomic then return id
  let (ref, path) ← ExpressionSyntax.splitField id "expected a recorded collection"
  `(($ref).collection (workflowPath% $id $path))

/-- Name a symbolic collection in an ordinary Lean let binding. -/
scoped syntax "collection% " ident : term
macro_rules
  | `(collection% $id:ident) => collectionSource id

-- Bind fields through typed result handles, preserving their individual
-- schemas even when an expression mentions multiple previous operations.
/-- Test an exact child result case using its declared enum. -/
scoped syntax "isCase(" ident "," "." ident ")" : cohesiveExpr

private partial def boundExpression (e : TSyntax `cohesiveExpr) (current : Option Ident := none) :
    MacroM Term := withRef e do
  let go := fun expr => boundExpression expr current
  let reduce := fun (id binder : Ident) (body : TSyntax `cohesiveExpr) (op : Term) => do
    let (ref, path) ← ExpressionSyntax.splitField id "expected a recorded collection"
    `(($ref).reduceRows (workflowPath% $id $path) $op (fun $binder => $(← go body)))
  match e with
  | `(cohesiveExpr| $lhs:cohesiveExpr |> $stage:ident $[($[fun $binder:ident =>]? $body:cohesiveExpr)]?) => do
    go (← `(cohesiveExpr| $lhs:cohesiveExpr |>.$stage:ident $[($[fun $binder:ident =>]? $body:cohesiveExpr)]?))
  | `(cohesiveExpr| $lhs:cohesiveExpr |>.$stage:ident $[($[fun $binder:ident =>]? $body:cohesiveExpr)]?) => do
    let source ← match lhs with
      | `(cohesiveExpr| $id:ident) => collectionSource id
      | _ => go lhs
    match body with
    | none =>
      match stage.getId.eraseMacroScopes with
      | `length => `(($source) |>.length)
      | `sum => `(($source) |>.sum)
      | `minimum => `(($source) |>.minimum)
      | `maximum => `(($source) |>.maximum)
      | _ => Macro.throwErrorAt stage "expected length, sum, minimum or maximum"
    | some expr =>
      let x ← match binder.join with
        | some id => pure id
        | none => `(ident| currentRow)
      let term ← boundExpression expr (if binder.join.isSome then none else some x)
      let f ← `(fun $x => $term)
      match stage.getId.eraseMacroScopes with
      | `filter => `(($source) |>.filter $f)
      | `map => `(($source) |>.map $f)
      | `all => `(($source) |>.all $f)
      | `any => `(($source) |>.any $f)
      | _ => Macro.throwErrorAt stage "expected filter, map, any or all"
  | `(cohesiveExpr| ·.$field:ident) => do
    let some x := current | Macro.throwErrorAt e "expected an anonymous row selector"
    `(($x).select (path% $field))
  | `(cohesiveExpr| $a:cohesiveExpr >= $b:cohesiveExpr) =>
    `(IR.Expression.le $(← go b) $(← go a))
  | `(cohesiveExpr| isCase($result:ident, .$key:ident)) =>
    `(Workflow.Script.ChildResult.isCase $result (EnumSchema.member _ $(quote (Schema.label key))))
  | `(cohesiveExpr| atRow($id:ident, $idx:num, $field:ident)) => do
    `(($(← collectionSource id)).elementAt $idx (path% $field))
  | `(cohesiveExpr| sumOf($id:ident, $x:ident => $body:cohesiveExpr)) => do
    reduce id x body (← `(IR.Process.RowOp.sum))
  | `(cohesiveExpr| minOf($id:ident, $x:ident => $body:cohesiveExpr)) => do
    reduce id x body (← `(IR.Process.RowOp.minimum))
  | `(cohesiveExpr| maxOf($id:ident, $x:ident => $body:cohesiveExpr)) => do
    reduce id x body (← `(IR.Process.RowOp.maximum))
  | `(cohesiveExpr| anyOf($id:ident, $x:ident => $body:cohesiveExpr)) => do
    reduce id x body (← `(IR.Process.RowOp.any))
  | `(cohesiveExpr| allOf($id:ident, $x:ident => $body:cohesiveExpr)) => do
    reduce id x body (← `(IR.Process.RowOp.all))

  | `(cohesiveExpr| rowsOf($id:ident)) => do
    `(($(← collectionSource id)).length)
  | `(cohesiveExpr| $name:ident($value:term)) =>
    if name.getId.eraseMacroScopes == `expr then pure value else Macro.throwUnsupported
  | `(cohesiveExpr| true) => `(IR.Expression.lit (k := .flag) true)
  | `(cohesiveExpr| false) => `(IR.Expression.lit (k := .flag) false)
  | `(cohesiveExpr| $id:ident) => do
    if id.getId.eraseMacroScopes.isAtomic then
      return ← `(IR.Expression.field (F := IR.Process.BoundField) {binding := $(quote (Schema.label id))})
    let (ref, path) ← ExpressionSyntax.splitField id "expected a result or input field"
    `(($ref).select (workflowPath% $id $path))
  | `(cohesiveExpr| $v:str) => `(IR.Expression.lit (k := .text) $v)
  | `(cohesiveExpr| $v:num) => `(IR.Expression.lit (k := .integer) $v)
  | `(cohesiveExpr| - $v:num) => `(IR.Expression.lit (k := .integer) (-$v))
  | `(cohesiveExpr| ($v:cohesiveExpr)) => go v
  | `(cohesiveExpr| if $p:cohesiveExpr then $a:cohesiveExpr else $b:cohesiveExpr) =>
    `(IR.Expression.choose $(← go p) $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr + $b:cohesiveExpr) => `(IR.Expression.add $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr - $b:cohesiveExpr) => `(IR.Expression.sub $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr || $b:cohesiveExpr) => `(IR.Expression.choose $(← go a) (.lit true) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr == $b:cohesiveExpr) => `(IR.Expression.eq $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr <= $b:cohesiveExpr) => `(IR.Expression.le $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr && $b:cohesiveExpr) => `(IR.Expression.both $(← go a) $(← go b))
  | _ => Macro.throwErrorAt e "expected a scalar expression over input and recorded results"

/-- Bind a symbolic pipeline or expression in an ordinary Lean let. -/
scoped syntax "bound% " "(" cohesiveExpr ")" : term
macro_rules
  | `(bound% ($e:cohesiveExpr)) => boundExpression e

/-- A scalar expression evaluated at a bounded recurrence decision. -/
scoped syntax "policyExpr% " "(" cohesiveExpr ")" : term
macro_rules
  | `(policyExpr% ($e:cohesiveExpr)) => do
    `(({computed? := some (.expr $(← boundExpression e))} : IR.Process.PolicyValue))

private def boundArguments (args : TSyntax `projectionFields) : MacroM Term := do
  let `(projectionFields| { $[$names:ident := $values:cohesiveExpr],* }) := args
    | Macro.throwUnsupported
  Schema.checkFieldNames names
  let fields := names.map fun name => quote (Schema.label name)
  let sources ← values.mapM fun (value : TSyntax `cohesiveExpr) => do
    if let `(cohesiveExpr| $id:ident) := value then
      if id.getId.eraseMacroScopes.isAtomic then
        return ← `(IR.Process.Argument.bound {binding := $(quote (Schema.label id))})
    `(IR.Process.Argument.computed $(← boundExpression value))
  `([$[($fields, $sources)],*])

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

private def group (g : TSyntax `workflowGroup) : MacroM (Term × Term × Term) := do
  match g with
  | `(workflowGroup| parallel $mode:ident $[$n:num]? limit $width:num $[$disposition:ident]? {
        $[$ids:ident := { $[$steps:workflowTask]* }]* }) =>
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
      let policy ← match disposition.map Schema.label with
        | none | some "awaitRemaining" => `({ mode := $join : IR.Process.JoinPolicy })
        | some "cancelRemaining" =>
          `({ mode := $join, cancellation := .cancelRemaining : IR.Process.JoinPolicy })
        | some "failFast" =>
          unless Schema.label mode == "all" do Macro.throwErrorAt mode "failFast requires an all join"
          `({ mode := $join, failure := .failFast, cancellation := .cancelRemaining : IR.Process.JoinPolicy })
        | _ => Macro.throwErrorAt mode "expected awaitRemaining, cancelRemaining or failFast"
      let mut branches := #[]
      for id in ids, ts in steps do
        let actions ← ts.mapM task
        branches := branches.push (← `(Workflow.Branch.mk $(quote (Schema.label id)) [$actions,*] none))
      return (← `([$branches,*]), ← `(⟨$(quote count), $(quote count), $width, 1, []⟩), policy)
  | _ => Macro.throwUnsupported

-- Expand graph syntax and its source map together, in body operand order.
private def graphStep (term : Term) (children : Array Term := #[]) : MacroM (Term × Term) := do
  return (term, ← `(Workflow.SourceMap.node (some statementSpan%) [$children,*]))

mutual
  private partial def fallback (b : TSyntax `workflowElse) : MacroM (Term × Term) := withRef b do
    match b with
    | `(workflowElse| return .$id:ident) => graphStep (← `(Workflow.Body.done $(← terminal id)))
    | `(workflowElse| { $inner:workflowBody }) => body inner
    | _ => Macro.throwUnsupported

  private partial def body (b : TSyntax `workflowBody) : MacroM (Term × Term) := withRef b do
    match b with
    | `(workflowBody| return .$id:ident) => graphStep (← `(Workflow.Body.done $(← terminal id)))
    | `(workflowBody| fail .$id:ident) => graphStep (← `(Workflow.Body.fail $(← terminal id)))
    | `(workflowBody| require exists $q:ident ($k:ident) else .$id:ident $yes:workflowBody) =>
      let (a, left) ← body yes
      graphStep (← `(Workflow.Body.perform (.read $q $(← key k) none) $a (.done $(← terminal id)))) #[left]
    | `(workflowBody| $t:workflowTask else $no:workflowElse $yes:workflowBody) =>
      let (a, left) ← body yes
      let (c, right) ← fallback no
      graphStep (← `(Workflow.Body.perform $(← task t) $a $c)) #[left, right]
    | `(workflowBody| if $p:cohesiveExpr then { $yes:workflowBody } else { $no:workflowBody }) =>
      let (a, left) ← body yes
      let (c, right) ← body no
      graphStep (← `(Workflow.Body.choice $(← expression p) $a $c)) #[left, right]
    | `(workflowBody| match $k:ident with $v:str => { $yes:workflowBody } else { $no:workflowBody }) =>
      let (a, left) ← body yes
      let (c, right) ← body no
      graphStep (← `(Workflow.Body.matchText $(← key k) $v $a $c)) #[left, right]
    | `(workflowBody| $g:workflowGroup else $no:workflowElse $yes:workflowBody) => do
      let (branches, limits, policy) ← group g
      let (a, left) ← body yes
      let (c, right) ← fallback no
      graphStep (← `(Workflow.Body.parallel $branches $limits $policy $a $c)) #[left, right]
    | `(workflowBody| effect $spec:term) => graphStep (← `(Workflow.Body.effect $spec))
    | _ => Macro.throwUnsupported
end

open Lean.Parser.Term

/-- Internal expansion shared by script and graph workflows. Check the expected
signature before issuing field or enum errors from an untyped body. -/
scoped syntax (name := workflowSignature) "workflowSignature% " term:max : term
@[term_elab workflowSignature] private def elabSignature : Elab.Term.TermElab := fun stx expected? => do
  let `(workflowSignature% $body) := stx | Elab.throwUnsupportedSyntax
  let some expected ← Elab.Term.tryPostponeIfHasMVars? expected? | do
    -- A typed helper in the body may itself supply the missing contract.
    -- Retain successful inference, but avoid cascading field and enum errors.
    try
      return ← Elab.Term.withoutErrToSorry <| Elab.Term.elabTermEnsuringType body expected?
    catch
      | .error .. => throwError "[workflow.signature] Declare the input and result with ': Workflow Input Outcome' or use the inline 'input ... returns ...' form."
      | ex => throw ex
  Elab.Term.elabTermEnsuringType body expected

/-- A typed workflow with explicit control flow and optional resumption labels. -/
scoped syntax "workflow" str num "fun" funBinder "=>" "{" workflowBody
  ("resume" ident "{" workflowBody "}")* "}" : term
macro_rules
  | `(workflow $id:str $revision:num fun $arg:funBinder => { $entry:workflowBody
      $[resume $names:ident { $blocks:workflowBody }]* }) => do
    Schema.checkFieldNames names
    let labels := names.map fun n => quote (Schema.label n)
    let (handlers, ranges) := (← blocks.mapM body).unzip
    let (first, sites) ← body entry
    `(workflowSignature% (Workflow.bindInput fun $arg:funBinder =>
      { id := $id, revision := $revision, source := location%, body := $first, sites := $sites,
        continuations := [$[($labels, $handlers)],*],
        continuationSites := Std.TreeMap.ofList [$[($labels, $ranges)],*] (compare : String → String → Ordering) }))

/-- Suspend until a direct integer field in the workflow input. -/
scoped syntax:lead "sleepUntil" ident : term
/-- End this activation and persist the next statement. -/
scoped syntax:lead "checkpoint" : term
/-- Capture a complete query result in a lexical workflow binding. -/
scoped syntax:lead "fetch" ident projectionFields : term
/-- Explicit guard on an already fetched result. -/
scoped syntax:lead "require" &"nonempty" ident "else" "." ident : term
/-- Terminal handler for a cardinality mismatch. -/
declare_syntax_cat rowFallback
/-- Return normally. -/
scoped syntax "return" "." ident : rowFallback
private def abortKeyword := Parser.nonReservedSymbol "abort" (includeIdent := true)
/-- Abort the current attempt. -/
scoped syntax abortKeyword "." ident : rowFallback
/-- Execute a local recovery program in the original request scope. -/
scoped syntax "do" doSeq : rowFallback
/-- Use the same normal return for both cardinality mismatches. -/
scoped syntax:lead "require" &"one" ident "else" "." ident : term
/-- Abort on either cardinality mismatch. -/
scoped syntax:lead "require" &"one" ident "else" &"abort" "." ident : term
/-- Handle empty and ambiguous results independently, in either order. -/
scoped syntax:lead "require" &"one" ident "else" ("|" "." ident "=>" rowFallback)+ : term
/-- Legacy spelling for two normal returns. -/
scoped syntax:lead "require" &"one" ident &"empty" "." ident &"many" "." ident : term
/-- Test a predicate over the input and the current row. -/
scoped syntax:lead "require" cohesiveExpr "else" "." ident : term
/-- Roll back the active transaction on a false predicate. -/
scoped syntax:lead "require" cohesiveExpr "else" &"abort" "." ident : term
/-- Start one typed process per keyed row and require its named return case. -/
scoped syntax:lead "require" &"child" ident projectionFields &"returns" "." ident "else" "." ident : term
/-- Abort if the target point read already has a row. -/
scoped syntax:lead "require" &"absent" ident "(" ident ")" "else" &"abort" "." ident : term
private def forwardKeyword := Parser.nonReservedSymbol "forward" (includeIdent := true)
/-- Invoke a transition with named scalar continuation outputs. -/
scoped syntax:lead atomic(forwardKeyword ident "(") ident ")" projectionFields "else" "." ident : term
/-- Require a structured reply under the request contract. -/
scoped syntax:lead "requestRecord" ident ident "else" "fail" "." ident : term
/-- A present row or decision supplies a symbolic record on this edge. -/
scoped syntax:lead "captureRecord" workflowTask "else" "." ident : term
/-- Test a typed expression over earlier results and request fields. -/
scoped syntax:lead "requireBound" cohesiveExpr "else" "." ident : term
private def captureKeyword := Parser.nonReservedSymbol "capture" (includeIdent := true)
/-- Bind a selected scalar from the point projection or transition receipt. -/
scoped syntax:lead atomic(captureKeyword ident ":=") ident &"from" workflowTask "else" "." ident : term
/-- Give the accepted receipt a stable name in the recurrence policy. -/
scoped syntax:lead atomic(captureKeyword ident ":=" &"request") term:max "else" "fail" "." ident : term
private def iterateKeyword := Parser.nonReservedSymbol "iterate" (includeIdent := true)
private def passedKeyword := Parser.nonReservedSymbol "taskPassed" (includeIdent := true)
/-- Bind the decision of a read or command for use in a typed step. -/
scoped syntax:lead atomic(passedKeyword workflowTask) : term
/-- Use the portable across-activation policy with explicit budget and stall outcomes. -/
scoped syntax:lead atomic(iterateKeyword &"acrossActivations") term:max
  &"exhausted" "." ident &"stalled" "." ident "do" doSeq : term
/-- Carry a typed state through a finite sequence of guarded steps. -/
scoped syntax:lead atomic(iterateKeyword ident ":=") term:max "while" term:max
  &"atMost" num "else" "." ident "do" doSeq : term
private def retryKeyword := Parser.nonReservedSymbol "retry" (includeIdent := true)
/-- Retry a rejected task on a bounded schedule of absolute timestamps. -/
scoped syntax:lead atomic(retryKeyword workflowTask &"atMost") num &"retryAt" "[" ident,* "]" "else" "." ident : term
/-- A local task may follow a scheduled continuation. -/
scoped syntax:lead "require" workflowTask "else" "." ident : term
/-- Explicit failure edge, rolling back a transaction instead of returning normally. -/
scoped syntax:lead "require" workflowTask "else" &"abort" "." ident : term
/-- End an attempt with a typed failure. -/
scoped syntax:lead &"abort" "." ident : term
private def atomicKeyword := Parser.nonReservedSymbol "atomic" (includeIdent := true)
/-- Commit a finite serial block before continuing with its successor. -/
scoped syntax:lead atomic(atomicKeyword term:max "do") doSeq ("else" ident "=>" "do" doSeq)? : term
/-- Pair each reversible block with its typed correction. -/
scoped syntax:lead "saga" "do" doSeq : term
/-- A correction inherits its forward isolation unless explicitly overridden. -/
scoped syntax:lead "compensate" (&"atomic" term:max)? "do" doSeq : term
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
scoped syntax:lead "await" term:max &"when" ident &"until" ident &"retainMs" num "else" "fail" "." ident : term
/-- Wait without an input guard until the deadline. -/
scoped syntax:lead "await" term:max &"until" ident &"retainMs" num "else" "fail" "." ident : term
/-- Admit bounded batches of independent rows. An optional direct text field
serializes equal keys in result order. Each body runs sequentially. -/
scoped syntax:lead "parallel" "for" ident "in" ident
  (&"partition" "by" ident)? &"limit" num "do" doSeq : term
/-- A structured task group can precede or follow a durable suspension. -/
scoped syntax:lead workflowGroup "else" "." ident : term
/-- Named scheduled branches, each an ordinary Lean program returning Unit. -/
scoped syntax:lead "parallel" &"all" "{" (ident ":=" term),+ "}" : term

-- A singleton adds a typed field to the symbolic input. Wrap the remaining
-- statements in the matching row scope, preserving their lexical binders.
private partial def script (seq : TSyntax ``doSeq) : MacroM Term := do
  let mut items : List (TSyntax ``doSeqItem) := []
  for elem in (Parser.Term.getDoElems seq).reverse do
    let item ← match elem with
      | `(doElem| saga do $_:doSeq) =>
        unless items.isEmpty do Macro.throwErrorAt elem "saga must terminate the workflow"
        pure elem
      | `(doElem| return .$name:ident) => `(doElem| return $(← terminal name))
      | `(doElem| let $x:ident ← $rhs:term) => do
        let lowerArm (arm : TSyntax `rowFallback) : MacroM Term := withRef arm do
          match arm with
          | `(rowFallback| return .$id:ident) => `(pure $(← terminal id))
          | `(rowFallback| abort .$id:ident) => `(Workflow.Script.abort $(← terminal id))
          | `(rowFallback| do $body:doSeq) => script body
          | _ => Macro.throwUnsupported
        let selection ← match rhs with
          | `(require one $rows:ident else .$out:ident) => do
            let both ← `(pure $(← terminal out))
            pure (some (rows, both, both))
          | `(require one $rows:ident else abort .$out:ident) => do
            let both ← `(Workflow.Script.abort $(← terminal out))
            pure (some (rows, both, both))
          | `(require one $rows:ident else $[| .$tags:ident => $arms:rowFallback]*) => do
            Schema.checkFieldNames tags "cardinality case"
            for tag in tags do
              unless ["empty", "many"].contains (Schema.label tag) do
                Macro.throwErrorAt tag "expected .empty or .many"
            let branch (name : String) : MacroM Term := do
              let some (_, arm) := (tags.zip arms).find? (fun (t, _) => Schema.label t == name)
                | Macro.throwErrorAt rhs s!"missing .{name} case"
              lowerArm arm
            pure (some (rows, ← branch "empty", ← branch "many"))
          | `(require one $rows:ident empty .$zero:ident many .$many:ident) => do
            pure (some (rows, ← `(pure $(← terminal zero)), ← `(pure $(← terminal many))))
          | _ => pure none
        if let some (rows, zero, many) := selection then
          if items.isEmpty then Macro.throwErrorAt elem "expected a continuation after require one"
          let rest := items.toArray
          items := []
          withRef elem `(doElem| Workflow.Script.located statementSpan%
            (Workflow.Rows.requireOne $rows $zero $many fun $x => do $rest:doSeqItem*))
        else withRef elem `(doElem| let $x ← Workflow.Script.located statementSpan% $rhs)
      | `(doElem| $action:term) => withRef elem `(doElem| Workflow.Script.located statementSpan% $action)
      | _ => pure elem
    items := (← `(doSeqItem| $item:doElem)) :: items
  let body := items.toArray
  `(do $body:doSeqItem*)

-- Extend Lean's loop only for fetched workflow rows. Ordinary collections
-- still use Lean's ForIn, even inside the same authoring script.
@[scoped doElem_elab Lean.Parser.Term.doFor]
private def elabRowsFor : Lean.Elab.Do.DoElab := fun stx cont => do
  let `(doElem| for $x:ident in $rows:ident do $body:doSeq) := stx | Elab.throwUnsupportedSyntax
  let some decl := (← getLCtx).findFromUserName? rows.getId | Elab.throwUnsupportedSyntax
  unless (← Meta.whnf decl.type).isAppOf ``Workflow.Rows do Elab.throwUnsupportedSyntax
  let steps ← Elab.liftMacroM <| script body
  let action ← withRef stx `(doElem| Workflow.Script.located statementSpan%
    (Workflow.Rows.iterate $rows .sequential fun $x => $steps))
  Lean.Elab.Do.elabDoElem action cont

private def projectedPayload (args : TSyntax `projectionFields) (result := false) : MacroM Term := do
    let `(projectionFields| { $[$names:ident := $values:cohesiveExpr],* }) := args
      | Macro.throwUnsupported
    Schema.checkFieldNames names
    let fields := names.map fun name => quote (Schema.label name)
    let terms ← values.mapM fun (e : TSyntax `cohesiveExpr) => do
      if result then
        if let `(cohesiveExpr| $id:ident) := e then
          unless id.getId.eraseMacroScopes.isAtomic do
            let (ref, path) ← ExpressionSyntax.splitField id "expected a result or input field"
            return ← `(($ref).resultField (workflowPath% $id $path))
        return ← `(({computed? := some (.expr $(← boundExpression e))} : IR.Process.PolicyValue))
      `(IR.Process.Computation.expr $(← boundExpression e))
    `([$[($fields, $terms)],*])

/-- Complete a child with a bound record or a computed projection. -/
scoped syntax:lead "completeWith" ident "." ident (ident <|> projectionFields) : term
macro_rules
  | `(completeWith $s:ident .$out:ident $value:ident) => do
    `(Workflow.Script.returnRecord $s $(← terminal out) $value)
  | `(completeWith $s:ident .$out:ident $args:projectionFields) => do
    `(Workflow.Script.projectResult $s $(← terminal out) $(← projectedPayload args true))

/-- Join a child with explicit propagation, a deadline and exhaustive typed continuations. -/
scoped syntax:lead "invokeProcess" ident projectionFields &"propagate" &"withinMs" num "{"
  &"completed" "as" ident "=>" "do" doSeq
  &"failed" "as" ident "=>" "do" doSeq
  &"cancelled" "=>" "do" doSeq
  &"terminated" "=>" "do" doSeq "}" : term

macro_rules
  | `(invokeProcess $spec:ident $args:projectionFields propagate withinMs $ms:num {
      completed as $result:ident => do $yes:doSeq
      failed as $err:ident => do $no:doSeq
      cancelled => do $cancel:doSeq
      terminated => do $stop:doSeq }) => do
    if ms.getNat == 0 || ms.getNat > 86400000 then
      Macro.throwErrorAt ms "expected child deadline of 1 to 86400000 milliseconds"
    `(Workflow.Script.invokeOwned $spec $(← projectedPayload args) $ms
      (fun $result => $(← script yes)) (fun $err => $(← script no))
      $(← script cancel) $(← script stop))

/-- Each branch projects its own result into the common join contract. -/
declare_syntax_cat projectedMember
/-- Bind a child completion and project fields for the join. -/
scoped syntax str ident projectionFields "as" ident "=>" projectionFields : projectedMember
/-- Join the first successful projected record within the deadline. -/
scoped syntax:lead "raceRecord" ident "[" projectedMember,+ "]"
  &"withinMs" num "{" &"joined" "as" ident "=>" "do" doSeq
  &"failed" "=>" "do" doSeq "}" : term
/-- Join the required number of projected child results within the deadline. -/
scoped syntax:lead "forkRecords" ident "[" projectedMember,+ "]"
  &"required" num &"withinMs" num "{" &"joined" "as" ident "=>" "do" doSeq
  &"failed" "=>" "do" doSeq "}" : term

private def projectedMemberTerm (member : TSyntax `projectedMember) : MacroM Term := do
  let `(projectedMember| $id:str $spec:ident $args:projectionFields as $value:ident => $fields:projectionFields) := member
    | Macro.throwUnsupported
  `(Workflow.Script.projectBranch $id $spec $(← projectedPayload args)
    (fun $value => $(← projectedPayload fields true)))

macro_rules
  | `(raceRecord $result:ident [$members:projectedMember,*] withinMs $ms:num {
      joined as $value:ident => do $yes:doSeq
      failed => do $no:doSeq }) => do
    let jobs ← members.getElems.mapM projectedMemberTerm
    `(Workflow.Script.projectedFork $result [$jobs,*] none $ms
      (fun $value => $(← script yes)) $(← script no))
  | `(forkRecords $result:ident [$members:projectedMember,*] required $count:num withinMs $ms:num {
      joined as $value:ident => do $yes:doSeq
      failed => do $no:doSeq }) => do
    let jobs ← members.getElems.mapM projectedMemberTerm
    `(Workflow.Script.projectedFork $result [$jobs,*] (some $count) $ms
      (fun $value => $(← script yes)) $(← script no))

/-- Select the first successful record with its branch identity. -/
scoped syntax:lead "raceRecord" ident ident "[" (str projectionFields),+ "]"
  &"withinMs" num "{" &"joined" "as" ident "=>" "do" doSeq
  &"failed" "=>" "do" doSeq "}" : term
/-- All named branches are admitted together under a single parent. -/
scoped syntax:lead "forkRecords" ident ident "[" (str projectionFields),+ "]"
  &"required" num &"withinMs" num "{" &"joined" "as" ident "=>" "do" doSeq
  &"failed" "=>" "do" doSeq "}" : term
/-- Join all request branches with cancellation-aware settlement. -/
scoped syntax:lead "settleGroup" ident "[" (str projectionFields),+ "]"
  &"accept" "." ident "{" &"joined" "=>" "do" doSeq &"failed" "=>" "do" doSeq "}" : term

macro_rules
  | `(raceRecord $spec:ident $result:ident [$[$ids:str $args:projectionFields],*]
      withinMs $ms:num {
      joined as $value:ident => do $yes:doSeq
      failed => do $no:doSeq }) => do
    let jobs ← args.mapM fun arg => projectedPayload arg
    `(Workflow.Script.raceRecord $spec $result [$[($ids, $jobs)],*] $ms
      (fun $value => $(← script yes)) $(← script no))
  | `(forkRecords $spec:ident $result:ident [$[$ids:str $args:projectionFields],*]
      required $count:num withinMs $ms:num {
      joined as $value:ident => do $yes:doSeq
      failed => do $no:doSeq }) => do
    let jobs ← args.mapM fun arg => projectedPayload arg
    `(Workflow.Script.forkRecords $spec $result [$[($ids, $jobs)],*] $count $ms
      (fun $value => $(← script yes)) $(← script no))
  | `(settleGroup $spec:ident [$[$ids:str $args:projectionFields],*] accept .$out:ident {
      joined => do $yes:doSeq
      failed => do $no:doSeq }) => do
    let jobs ← args.mapM fun arg => projectedPayload arg
    `(Workflow.Script.settleGroup $spec [$[($ids, $jobs)],*] $(← terminal out)
      $(← script yes) $(← script no))

/-- Dependency levels run in declaration order. Each member owns one receipt. -/
declare_syntax_cat compensationLevel
/-- Name a group, its requests, accepted outcome and reversal contracts. -/
scoped syntax str ident "[" (str projectionFields),+ "]" &"accept" "." ident
  &"receipt" ident &"ack" ident : compensationLevel
private def stepKeyword := Parser.nonReservedSymbol "step" (includeIdent := true)
private def nestedKeyword := Parser.nonReservedSymbol "nested" (includeIdent := true)
/-- Record one independently reversible settlement. -/
scoped syntax stepKeyword str ident projectionFields &"accept" "." ident
  &"receipt" ident &"ack" ident : compensationLevel
/-- Hand confirmed child receipts to the enclosing scope. -/
scoped syntax nestedKeyword str "[" compensationLevel,+ "]" &"complete" : compensationLevel
/-- Reverse the nested scope before the enclosing scope continues. -/
scoped syntax nestedKeyword str "[" compensationLevel,+ "]" &"compensate" : compensationLevel
/-- Run ordered groups with explicit refusal, intervention and optional withdrawal paths. -/
scoped syntax:lead "compensationScope" str "[" compensationLevel,+ "]" "{"
  &"completed" "=>" "do" doSeq &"refused" "=>" "do" doSeq
  &"intervention" "=>" "do" doSeq
  (&"compensateWhen" cohesiveExpr "=>" "do" doSeq)? "}" : term

private partial def levelTerm (level : TSyntax `compensationLevel) : MacroM Term := do
  match level with
  | `(compensationLevel| nested $name:str [$children:compensationLevel,*] complete) =>
    let body ← children.getElems.mapM levelTerm
    `(Workflow.Script.nestedGroups $name false (List.flatten [$body,*]))
  | `(compensationLevel| nested $name:str [$children:compensationLevel,*] compensate) =>
    let body ← children.getElems.mapM levelTerm
    `(Workflow.Script.nestedGroups $name true (List.flatten [$body,*]))
  | `(compensationLevel| step $name:str $spec:ident $args:projectionFields
      accept .$out:ident receipt $receipt:ident ack $ack:ident) =>
    `([Workflow.Script.scopedGroup $name $spec [($name, $(← projectedPayload args))]
        $(← terminal out) $receipt $ack])
  | `(compensationLevel| $name:str $spec:ident [$[$ids:str $args:projectionFields],*]
      accept .$out:ident receipt $receipt:ident ack $ack:ident) =>
    if ids.size < 2 then Macro.throwErrorAt level "use step for an individual request"
    let jobs ← args.mapM fun arg => projectedPayload arg
    `([Workflow.Script.scopedGroup $name $spec [$[($ids, $jobs)],*] $(← terminal out) $receipt $ack])
  | _ => Macro.throwUnsupported

macro_rules
  | `(compensationScope $name:str [$levels:compensationLevel,*] {
      completed => do $ok:doSeq
      refused => do $no:doSeq
      intervention => do $review:doSeq
      $[compensateWhen $test:cohesiveExpr => do $withdraw:doSeq]? }) => do
    let guardEdge ← match test, withdraw with
      | some p, some body => `(some ($(← boundExpression p), $(← script body)))
      | _, _ => `(none)
    let groups ← levels.getElems.mapM levelTerm
    `(Workflow.Script.compensateGroups $name (List.flatten [$groups,*])
      $(← script ok) $(← script no) $(← script review) $guardEdge)

private def outcomeKeyword := Parser.nonReservedSymbol "onOutcome" (includeIdent := true)
/-- Handle the exact record declared by a terminal response. -/
declare_syntax_cat requestArm
/-- Name the response case and its branch-local result. -/
scoped syntax outcomeKeyword term:max ("as" ident)? "=>" "do" doSeq
  (&"onCancel" "=>" "do" doSeq)? : requestArm
/-- A projected external or addressed local request always includes a timeout path. -/
scoped syntax:lead atomic(requestKeyword ident (&"to" ident)? projectionFields &"withinMs")
  num "{" requestArm+ &"onTimeout" "=>" "do" doSeq "}" : term

macro_rules
  | `(request $spec:ident $[to $dest:ident]? $args:projectionFields withinMs $ms:num {
        $arms:requestArm* onTimeout => do $timeout:doSeq }) => do
    if ms.getNat == 0 || ms.getNat > 86400000 then
      Macro.throwErrorAt ms "expected request timeout of 1 to 86400000 milliseconds"
    let payload ← projectedPayload args
    let target ← match dest with
      | some id => do `(some $(← key id))
      | none => `(none)
    let mut count := 0
    let mut cases := #[]
    for a in arms do
      let `(requestArm| onOutcome $choice:term $[as $binder:ident]? => do $body:doSeq
          $[onCancel => do $cleanup:doSeq]?) := a | Macro.throwUnsupported
      let x := binder.getD (mkIdent (← MonadQuotation.addMacroScope `_ignored))
      let cancel ← match cleanup with
        | some c => do `(some (fun $x => $(← script c)))
        | none => `(none)
      if cleanup.isSome then count := count + 1
      cases := cases.push (← `(Workflow.Script.Handler.mk $choice (fun $x => $(← script body)) $cancel))
    if count != 0 && count != arms.size then
      Macro.throwErrorAt spec "supply onCancel for every outcome or omit it on all outcomes"
    `(Workflow.Script.exchange $spec $target $payload $ms [$cases,*] $(← script timeout))

/-- A settled request has exactly one concrete result and explicitly named
definitive refusals. An unresolved request cannot enter either handler. -/
scoped syntax:lead "settleRequest" ident (&"to" ident)? projectionFields &"withinMs" num
  &"result" ident &"refusals" "[" ident,+ "]" "{"
  &"onSettled" "as" ident "=>" "do" doSeq
  &"onCancel" "as" ident "=>" "do" doSeq
  &"onTimeout" "=>" "do" doSeq "}" : term

/-- Inspect the typed receipt only where the settled result is present. -/
scoped syntax:lead "ifSettled" ident "as" ident "then" "do" doSeq "else" "do" doSeq : term

macro_rules
  | `(ifSettled $value:ident as $receipt:ident then do $yes:doSeq else do $no:doSeq) => do
    `(Option.elim $value $(← script no) (fun $receipt => $(← script yes)))
  | `(settleRequest $spec:ident $[to $dest:ident]? $args:projectionFields withinMs $ms:num
        result $success:ident refusals [$refusals:ident,*] {
          onSettled as $normal:ident => do $yes:doSeq
          onCancel as $recovery:ident => do $cancel:doSeq
          onTimeout => do $timeout:doSeq }) => do
    if ms.getNat == 0 || ms.getNat > 86400000 then
      Macro.throwErrorAt ms "expected request timeout of 1 to 86400000 milliseconds"
    let target ← match dest with
      | some id => do `(some $(← key id))
      | none => `(none)
    `(Workflow.Script.exchange $spec $target $(← projectedPayload args) $ms
       (Workflow.Script.settledHandlers $success [$refusals,*]
         (fun $normal => $(← script yes)) (fun $recovery => $(← script cancel)))
       $(← script timeout))

private def onSignalKeyword := Parser.nonReservedSymbol "onSignal" (includeIdent := true)
private def onTimerKeyword := Parser.nonReservedSymbol "onTimer" (includeIdent := true)
private def onRequestKeyword := Parser.nonReservedSymbol "onRequest" (includeIdent := true)
/-- A named alternative in a bounded wait. -/
declare_syntax_cat workflowArm
/-- Bind an incoming signal record for the duration of this arm. -/
scoped syntax onSignalKeyword str term:max "as" ident ":" term:max &"priority" term:max
  (&"when" cohesiveExpr)? "=>" "do" doSeq : workflowArm
/-- Bind a request and the handle for its declared response family. -/
scoped syntax onRequestKeyword str term:max "as" ident ":" term:max &"reply" ident term:max
  &"priority" term:max (&"when" cohesiveExpr)? "=>" "do" doSeq : workflowArm
/-- Receive the same protocol used by the outbound caller. -/
scoped syntax onRequestKeyword str ident "as" ident &"reply" ident
  &"priority" term:max (&"when" cohesiveExpr)? "=>" "do" doSeq : workflowArm
/-- An absolute deadline from the entering token. -/
scoped syntax onTimerKeyword str cohesiveExpr &"priority" term:max "=>" "do" doSeq : workflowArm

private def partitionKeyword := Parser.nonReservedSymbol "forEachPartition" (includeIdent := true)
/-- Start one bounded child per item, optionally limiting starts by a row field. -/
scoped syntax:lead atomic(partitionKeyword ident "in") ident "by" ident
  (&"capacity" ident)? &"call" ident "(" ident ")" &"returns" "." ident &"fails" "." ident
  &"limits" term:max &"failure" term:max "else" "." ident : term

private def matchKeyword := Parser.nonReservedSymbol "awaitMatch" (includeIdent := true)
private def exchangeKeyword := Parser.nonReservedSymbol "send" (includeIdent := true)
/-- Stage a typed exchange in the admitting conversation. With
`awaiting`, bind the peer's next response or take the declared exit. -/
scoped syntax:lead atomic(exchangeKeyword ident projectionFields) (&"awaiting" ident "else" "." ident)? : term
private def sendKeyword := Parser.nonReservedSymbol "sendSignal" (includeIdent := true)
/-- The braces delimit an exclusive choice with a required deadline. -/
scoped syntax:lead atomic(matchKeyword &"retainMs") num "{" workflowArm+ "}" : term
/-- Forward a typed result to the registration in the selected input field. -/
scoped syntax:lead atomic(sendKeyword term:max ident ident) : term
/-- Branch on an expression over input and bound records. -/
scoped syntax:lead "ifBound" cohesiveExpr "then" "do" doSeq "else" "do" doSeq : term

-- Only the candidate payload is visible here. A request ticket exists after arbitration.
private def armGuard (binder : Ident) (test : Option (TSyntax `cohesiveExpr)) : MacroM Term := do
  let some e := test | `(.always)
  `(.predicate (fun $binder => $(← boundExpression e)))

private def arm (a : TSyntax `workflowArm) : MacroM Term := withRef a do
  match a with
  | `(workflowArm| onSignal $id:str $contract:term as $x:ident : $row:term priority $p:term
      $[when $flag:cohesiveExpr]? => do $body:doSeq) =>
    `(Workflow.Script.onSignal $id $p $contract $row (fun $x => $(← script body))
      $(← armGuard x flag))
  | `(workflowArm| onRequest $id:str $contract:term as $x:ident : $row:term reply $ticket:ident
      $cases:term priority $p:term $[when $flag:cohesiveExpr]? => do $body:doSeq) => do
    if ticket.getId == x.getId then Macro.throwErrorAt ticket "use a distinct reply handle"
    `(Workflow.Script.onRequest $id $p $contract $row $cases
      (fun $x $ticket => $(← script body)) $(← armGuard x flag))
  | `(workflowArm| onRequest $id:str $spec:ident as $x:ident reply $ticket:ident
      priority $p:term $[when $flag:cohesiveExpr]? => do $body:doSeq) => do
    if ticket.getId == x.getId then Macro.throwErrorAt ticket "use a distinct reply handle"
    `(Workflow.Script.onRequest $id $p ($spec).contract ($spec).row ($spec).responses
      (fun $x $ticket => $(← script body)) $(← armGuard x flag) ($spec).valid)
  | `(workflowArm| onTimer $id:str $due:cohesiveExpr priority $p:term => do $body:doSeq) =>
    `(Workflow.Script.onDeadline $id $p $(← boundExpression due) $(← script body))
  | _ => Macro.throwUnsupported

macro_rules
  | `(forEachPartition $row:ident in $items:ident by $progress:ident $[capacity $cap:ident]?
      call $child:ident ($arg:ident) returns .$yes:ident fails .$no:ident
      limits $limits:term failure $failure:term else .$fallback:ident) => do
    let field (id : Ident) : MacroM Term := do
      let path ← ExpressionSyntax.scopedPath row id
      withRef id `(path% $path)
    let payload ← if row.getId == arg.getId then `(Workflow.PartitionInput.whole)
      else do `(Workflow.PartitionInput.field $(← field arg))
    let capacity ← match cap with
      | some id => do `(some $(← field id))
      | none => `(none)
    `(Workflow.Script.forEachPartition $(← collectionSource items) $(← field progress) $child
      $payload $(← terminal yes) $(← terminal no) $limits $failure $(← terminal fallback) $capacity)
  | `(awaitMatch retainMs $ms:num { $arms:workflowArm* }) => do
    if ms.getNat == 0 || ms.getNat > 86400000 then
      Macro.throwErrorAt ms "expected retention of 1 to 86400000 milliseconds"
    let choices ← arms.mapM arm
    `(Workflow.Script.awaitMatch {retentionMs := $ms} [$choices,*])
  | `(send $e:ident $args:projectionFields awaiting $reply:ident else .$missed:ident) => do
    `(Workflow.Script.sendAwaiting ($e).target ($e).sender ($e).receiver ($e).fields
      $(← boundArguments args) ($reply).target ($reply).sender ($reply).receiver ($reply).fields
      $(← terminal missed))
  | `(send $exchange:ident $args:projectionFields) => do
    `(Workflow.Script.sendExchange ($exchange).target ($exchange).sender ($exchange).receiver
        ($exchange).fields $(← boundArguments args))
  | `(sendSignal $contract:term $address:ident $value:ident) => do
    let dest ← if address.getId.eraseMacroScopes.isAtomic then pure (address : Term) else key address
    `(Workflow.Script.sendSignal $contract $dest $value)
  | `(ifBound $test:cohesiveExpr then do $yes:doSeq else do $no:doSeq) => do
    let expr ← boundExpression test
    let left ← script yes
    let right ← script no
    `(do
      let decision ← Workflow.Script.decideBound $expr
      if decision then ($left) else ($right))

-- Read backward so each compensation is consumed by its immediate owner.
-- The final unpaired transaction can complete or reject the saga.
private def sagaScript (seq : TSyntax ``doSeq) : MacroM Term := do
  let last :: rest := (Parser.Term.getDoElems seq).reverse.toList
    | Macro.throwErrorAt seq "expected saga steps"
  let exit ← match last with
    | `(doElem| return .$out:ident) => `(doSeqItem| return $(← terminal out))
    | `(doElem| abort .$out:ident) => `(doSeqItem| Workflow.Script.abort $(← terminal out))
    | _ => Macro.throwErrorAt last "end a saga with return or abort"
  let mut pending : Option (Option Term × TSyntax ``doSeq × Syntax) := none
  let mut steps : List (TSyntax ``doSeqItem) := []
  let mut paired := false
  for elem in rest do
    match elem with
    | `(doElem| compensate $[atomic $level:term]? do $undo:doSeq) =>
      if pending.isSome then Macro.throwErrorAt elem "duplicate compensation"
      pending := some (level, undo, elem)
    | `(doElem| atomic $level:term do $body:doSeq $[else $name:ident => do $handler:doSeq]?) =>
      if handler.isSome || name.isSome then Macro.throwErrorAt elem "use a compensation in a saga"
      let step ← match pending with
        | some (override?, undo, endStep) =>
          paired := true
          let isolation := override?.getD level
          withRef (mkNullNode #[elem, endStep]) `(doSeqItem| Workflow.Script.located statementSpan%
            (Workflow.Script.compensate $level $(← script body) $isolation $(← script undo)))
        | none =>
          unless steps.isEmpty do Macro.throwErrorAt elem "only the last block may omit compensation"
          withRef elem `(doSeqItem| Workflow.Script.located statementSpan% (Workflow.Script.transaction $level $(← script body)))
      pending := none
      steps := step :: steps
    | _ => Macro.throwErrorAt elem "expected an atomic block or compensation"
  if pending.isSome || !paired then Macro.throwErrorAt seq "expected a paired atomic block"
  let items := steps.toArray.push exit
  `(do $items:doSeqItem*)

private def missingRowBinder : MacroM Term :=
  Macro.throwError "use 'let row ← require one rows else .conflict' in a workflow"

macro_rules
  | `(saga do $steps:doSeq) => sagaScript steps
  | `(compensate $[atomic $_:term]? do $_:doSeq) =>
    Macro.throwError "compensate must follow an atomic block in a saga"
  | `(atomic $level:term do $steps:doSeq $[else $reason:ident => do $handler:doSeq]?) => do
    if let (some name, some recovery) := (reason, handler) then
      `(Workflow.Script.transaction $level $(← script steps) (some fun $name => $(← script recovery)))
    else
      `(Workflow.Script.transaction $level $(← script steps))
  | `(fetch $q:ident $args:projectionFields) => do
    let arg ← expression (← `(cohesiveExpr| $args:projectionFields))
    `(Workflow.Script.fetch $q $arg)
  | `(require one $_:ident empty .$_:ident many .$_:ident) => missingRowBinder
  | `(require one $_:ident else .$_:ident) => missingRowBinder
  | `(require one $_:ident else abort .$_:ident) => missingRowBinder
  | `(require one $_:ident else $[| .$_:ident => $_:rowFallback]*) => missingRowBinder
  | `(require nonempty $rows:ident else .$empty:ident) => do
    `(Workflow.Rows.requireNonempty $rows $(← terminal empty))
  | `(require $test:cohesiveExpr else abort .$outcome:ident) => do
    `(Workflow.Script.testOr $(← expression test) (Workflow.Script.abort $(← terminal outcome)))
  | `(require $test:cohesiveExpr else .$outcome:ident) => do
    `(Workflow.Script.requireTrue $(← expression test) $(← terminal outcome))
  | `(forward $op:ident ($id:ident) $args:projectionFields else .$out:ident) => do
    `(Workflow.Script.requireTask (.forward $op $(← key id) $(← boundArguments args)) $(← terminal out))
  | `(requireBound $test:cohesiveExpr else .$out:ident) => do
    `(Workflow.Script.requireBound $(← boundExpression test) $(← terminal out))
  | `(requestRecord $spec:ident $row:ident else fail .$out:ident) => do
    `(Workflow.Script.requestRecord $spec $row $(← terminal out))
  | `(captureRecord $action:workflowTask else .$out:ident) => do
    match action with
    | `(workflowTask| exists $q:ident ($id:ident)) =>
      `(Workflow.Script.readRecord $q $(← key id) $(← terminal out))
    | `(workflowTask| call $op:ident ($id:ident) $args:projectionFields) =>
      `(Workflow.Script.commandRecord $op $(← key id) $(← boundArguments args) $(← terminal out))
    | _ => Macro.throwErrorAt action "expected a point read or transition"
  | `(capture $name:ident := request $spec:term else fail .$out:ident) => do
    `(discard (Workflow.Script.issue $spec $(← terminal out) (some $(quote (Schema.label name)))))
  | `(capture $name:ident := $field:ident from $action:workflowTask else .$out:ident) => do
    let binding := quote (Schema.label name)
    match action with
    | `(workflowTask| exists $q:ident ($id:ident)) =>
      `(Workflow.Script.captureRead $binding $q $(← key id) (path% $field) $(← terminal out))
    | `(workflowTask| call $_:ident ($_:ident) $_:projectionFields) =>
      `(Workflow.Script.captureResult $binding $(quote (Schema.label field)) $(← task action) $(← terminal out))
    | _ => Macro.throwErrorAt action "expected a point read or command"
  | `(taskPassed $action:workflowTask) => do
    `(Workflow.Script.taskPassed $(← task action))
  | `(iterate acrossActivations $policy:term exhausted .$budgetExit:ident stalled .$stuck:ident do $seq:doSeq) => do
    `(Workflow.Script.repeatAcrossActivation $policy $(← terminal budgetExit) $(← terminal stuck)
      (do $seq:doSeq))
  | `(iterate $state:ident := $initial:term while $test:term atMost $n:num else .$outcome:ident do $seq:doSeq) => do
    if n.getNat == 0 || n.getNat > Workflow.Script.maxIterations then
      Macro.throwErrorAt n s!"expected 1 to {Workflow.Script.maxIterations} iterations"
    `(Workflow.Script.iterateWhile $initial (fun $state => $test) $n $(← terminal outcome)
      (fun $state => do $seq:doSeq))
  | `(retry $action:workflowTask atMost $n:num retryAt [$times:ident,*] else .$outcome:ident) => do
    if n.getNat == 0 || n.getNat > Workflow.Script.maxTaskAttempts then
      Macro.throwErrorAt n s!"expected 1 to {Workflow.Script.maxTaskAttempts} attempts"
    unless n.getNat == times.getElems.size + 1 do
      Macro.throwErrorAt n "provide one retry time per attempt after the first"
    let deadlines ← times.getElems.mapM fun t => do `(⟨$(← key t), rfl⟩)
    `(Workflow.Script.retryTask $(← task action) $n [$deadlines,*] $(← terminal outcome))
  | `(checkpoint) => `(Workflow.Script.checkpoint)
  | `(sleepUntil $due:ident) => do
    `(Workflow.Script.sleepUntil $(← key due))
  | `(require child $child:ident $args:projectionFields returns .$accepted:ident else .$no:ident) => do
    let arg ← expression (← `(cohesiveExpr| $args:projectionFields))
    `(Workflow.Script.requireChild $child $arg $(← terminal accepted) $(← terminal no))
  | `(abort .$outcome:ident) => do `(Workflow.Script.abort $(← terminal outcome))
  | `(require absent $q:ident ($k:ident) else abort .$outcome:ident) => do
    `(Workflow.Script.requireAbsent $q $(← key k) $(← terminal outcome))
  | `(require $action:workflowTask else abort .$outcome:ident) => do
    `(Workflow.Script.requireOr $(← task action) (Workflow.Script.abort $(← terminal outcome)))
  | `(require $action:workflowTask else .$outcome:ident) => do
    `(Workflow.Script.requireTask $(← task action) $(← terminal outcome))
  | `(require $action:workflowTask else do $seq:doSeq) => do
    `(Workflow.Script.requireOr $(← task action) $(← script seq))
  | `(request $spec:term else fail .$outcome:ident) => do
    `(Workflow.Script.issue $spec $(← terminal outcome))
  | `(emit $event:term $receipt:term) =>
    `(Workflow.Script.publish $event $receipt)
  | `(await $signal:term when $enabled:ident until $due:ident retainMs $ms:num else fail .$outcome:ident) => do
    if ms.getNat == 0 then Macro.throwErrorAt ms "expected positive retention in milliseconds"
    `(Workflow.Script.waitWhen $signal $(← key enabled) $(← key due) $ms $(← terminal outcome))
  | `(await $signal:term until $due:ident retainMs $ms:num else fail .$outcome:ident) => do
    if ms.getNat == 0 then Macro.throwErrorAt ms "expected positive retention in milliseconds"
    `(Workflow.Script.waitFor $signal $(← key due) $ms $(← terminal outcome))
  | `(parallel for $x:ident in $rows:ident $[partition by $field:ident]? limit $n:num do $body:doSeq) => do
    if let .error message := Workflow.Iteration.checkLimit n.getNat then
      Macro.throwErrorAt n message
    let policy ← match field with
      | none => `(Workflow.Iteration.parallel $n)
      | some id => do
        let (receiver, column) ← ExpressionSyntax.splitField id "expected a partition column on the loop row"
        unless receiver.getId == x.getId do
          Macro.throwErrorAt id s!"partition by must select a field of '{x.getId}'"
        withRef id `(Workflow.Iteration.partitioned $n (path% $column))
    `(Workflow.Rows.iterate $rows $policy fun $x => $(← script body))
  | `($g:workflowGroup else .$outcome:ident) => do
    let (branches, limits, policy) ← group g
    `(Workflow.Script.requireGroup $branches $limits $policy $(← terminal outcome))
  | `(parallel all { $[$names:ident := $actions:term],* }) => do
    Schema.checkFieldNames names
    if names.size < 2 then Macro.throwError "parallel requires at least two named branches"
    let ids := names.map fun name => quote (Schema.label name)
    `(Workflow.Script.parallelAll [$[($ids, $actions)],*])

/-- The surrounding `Workflow` type supplies both schemas. The binder names
a symbolic input in an ordinary Lean script returning a declared case. -/
scoped syntax "workflow" term:max num "fun" funBinder "=>" "do" doSeq : term
macro_rules
  | `(workflow $id:term $revision:num fun $arg:funBinder => do $seq:doSeq) => do
    `(workflowSignature% (Workflow.bindInput fun $arg:funBinder =>
      Workflow.Script.workflowOf $id $revision location% $(← script seq)))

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
