import Cohesive.Portable.Application

/-!
# Monadic authoring of scheduled workflows

Lean's `do` elaborator sequences the authoring operations. A bind passes a
symbolic result into the rest of the declaration. Materialization consumes
those functions immediately. Only ordinary workflow bodies, named edges
and binding paths reach the linker, reference interpreter and schedulers.
-/

namespace Cohesive.Portable.Workflow
open IR.Process

/-- Symbolic access to the one immutable workflow input. Helpers can pass
this handle around without observing a runtime row during elaboration. -/
structure Input (i : Shape) where
  private mk ::

/-- An outer input remains readable inside the scope of one result row. -/
class InScope (i scope : Shape) where
  /-- Embed a checked request selector in the current lexical scope. -/
  lift : Path i k → Path scope k

instance : InScope i i := ⟨fun p => p⟩
instance : InScope i (Focus i row) := ⟨Path.next⟩

/-- Resolve a selector against the immutable request, even inside a row action. -/
def Input.field (_ : Input i) (path : Path i k) [InScope i scope] : Path scope k :=
  InScope.lift path

/-- Retain a direct scalar input as a recurrence operand without computing a new value. -/
def Input.policyField (_ : Input i) (p : Path i (.scalar k))
    (direct : p.directName.isSome := by rfl) : PolicyValue :=
  {fields := [p.directName.get direct]}

/-- A symbolic occurrence, distinct from the workflow request even for equal shapes. -/
structure Item (i row : Shape) where
  private mk ::

/-- A result field is selectable only in the matching row scope. -/
def Item.field (_ : Item i row) (path : Path row k) : Path (Focus i row) k :=
  .down .here path

/-- A lexical reference to a complete observation, with its exact query type. -/
structure Rows (i : Shape) (r : EnumSchema) (db : Catalog) (params row : Shape) where
  private mk ::
  private name : String
  private query : CatalogQuery db params row

/-- Supply the symbolic input once when materializing either workflow syntax.
The expected workflow type determines both schemas. -/
def bindInput {i : Schema} (build : Input i.shape → Workflow i r) : Workflow i r := build ⟨⟩

/-- A scoped two-outcome request for the whole workflow input. The receipt
schema identifies the value available on the accepted edge. -/
structure Request where
  /-- Exact external request contract. -/
  contract : Ref
  /-- Type of the settled receipt. -/
  receipt : Ref
  /-- Scope used to reconcile a confirmed request. -/
  scope : String
  /-- Contract case that produces a receipt. -/
  accepted : String
  /-- Contract case that exits without a receipt. -/
  refused : String

/-- A symbolic receipt. It can be forwarded to another instruction, while
its runtime value is unavailable at authoring time. -/
structure Receipt (schema : Ref) where
  private mk ::
  private name : String

/-- An immutable result visible only to its success continuation. -/
structure ResultRef (row : Shape) where
  private mk ::
  private name : String

/-- Select a scalar using the producer's declared shape. -/
def ResultRef.select (ref : ResultRef row) (p : Path row (.scalar k)) : IR.Expression BoundField k :=
  .field {binding := ref.name, fields := p.segments}

/-- Lexical handle visible only inside a pure row projection. -/
structure RowRef (row : Shape) where
  private mk ::

/-- Select a scalar field of the current row. -/
def RowRef.select (_ : RowRef row) (p : Path row (.scalar k)) : IR.Expression (List String) k :=
  .field p.segments

/-- Child inputs are either the complete row or a required subrecord. -/
inductive PartitionInput (row : Shape) : Shape → Type where
  /-- Pass the complete element. -/
  | whole : PartitionInput row row
  /-- Pass the required child record at this path. -/
  | field (path : Path row (.object child)) : PartitionInput row child

private def PartitionInput.fields : PartitionInput row child → List String
  | .whole => []
  | .field p => p.segments

/-- A symbolic collection over an ordered result. Filtering preserves the
original row type and never increases the admitted cardinality bound. -/
structure Collection (row : Shape) where
  private mk ::
  private source : ValuePath
  private predicate : Option (RowTerm .flag)

/-- Resolve the collection owner and its item shape once. -/
def ResultRef.collection (ref : ResultRef row) (p : Path row (.collection child)) :
    Collection child :=
  ⟨⟨ref.name, p.segments⟩, none⟩

private def Collection.observe (xs : Collection row) (op : RowOp) : IR.Expression BoundField k :=
  .field {toValuePath := xs.source, rows := some (op, xs.predicate)}

/-- Compose successive filters in declaration order with short-circuiting. -/
def Collection.filter (xs : Collection row)
    (f : RowRef row → IR.Expression (List String) .flag) : Collection row :=
  let test := f ⟨⟩
  let combined := match xs.predicate with
    | none => test
    | some prior => .both prior.term test
  {xs with predicate := some ⟨combined⟩}

/-- Count only matching rows. -/
def Collection.length (xs : Collection row) : IR.Expression BoundField .integer :=
  xs.observe .count

/-- Select a field by zero-based position in the filtered collection. -/
def Collection.elementAt (xs : Collection row) (index : Nat) (field : Path row (.scalar k)) :
    IR.Expression BoundField k :=
  xs.observe (.elementAt index field.segments)

/-- A scalar projection is consumed by a reduction without materializing a list. -/
structure Projection (row : Shape) (kind : Scalar) where
  private mk ::
  private source : Collection row
  private selector : RowTerm kind

/-- Project a scalar from each selected row. -/
def Collection.map (xs : Collection row)
    (f : RowRef row → IR.Expression (List String) k) : Projection row k :=
  ⟨xs, ⟨f ⟨⟩⟩⟩

/-- Sum the projected integers. -/
def Projection.sum (xs : Projection row .integer) : IR.Expression BoundField .integer :=
  xs.source.observe (.sum xs.selector)

/-- Select the least projected integer. -/
def Projection.minimum (xs : Projection row .integer) : IR.Expression BoundField .integer :=
  xs.source.observe (.minimum xs.selector)

/-- Select the greatest projected integer. -/
def Projection.maximum (xs : Projection row .integer) : IR.Expression BoundField .integer :=
  xs.source.observe (.maximum xs.selector)

/-- Test whether any selected row satisfies the predicate. -/
def Collection.any (xs : Collection row) (f : RowRef row → IR.Expression (List String) .flag) :
    IR.Expression BoundField .flag :=
  xs.observe (.any ⟨f ⟨⟩⟩)

/-- Test every selected row against the predicate. -/
def Collection.all (xs : Collection row) (f : RowRef row → IR.Expression (List String) .flag) :
    IR.Expression BoundField .flag :=
  xs.observe (.all ⟨f ⟨⟩⟩)

-- Preserve direct authoring APIs and lower them through the same collection.
/-- Count elements at a bound collection path. -/
def ResultRef.rowCount (ref : ResultRef row) (p : Path row (.collection child)) :=
  (ref.collection p).length

/-- Reduce the selected field across a bound collection. -/
def ResultRef.reduceRows (ref : ResultRef row) (p : Path row (.collection child))
    (op : RowTerm k → RowOp) (selector : RowRef child → IR.Expression (List String) k) :
    IR.Expression BoundField k :=
  (ref.collection p).observe (op ⟨selector ⟨⟩⟩)

/-- Read a scalar from a zero-based element. -/
def ResultRef.elementAt (ref : ResultRef row) (p : Path row (.collection child))
    (index : Nat) (field : Path child (.scalar k)) :=
  (ref.collection p).elementAt index field

/-- Select from the immutable input in the same expression as a recorded value. -/
def Input.select (_ : Input i) (p : Path i (.scalar k)) : IR.Expression BoundField k :=
  .field {fields := p.segments}

/-- Preserve an entire subrecord or collection without introducing scalar coercions. -/
def ResultRef.resultField (ref : ResultRef row) (p : Path row k) : PolicyValue :=
  match k with
  | .scalar s => {computed? := some (.expr (k := s) (.field {binding := ref.name, fields := p.segments}))}
  | _ => {binding := ref.name, fields := p.segments}

/-- An input scalar may supply a projected field directly. -/
def Input.resultField (ref : Input i) (p : Path i (.scalar k)) : PolicyValue :=
  {computed? := some (.expr (ref.select p))}

/-- Only the decision is public. The transition's attestation stays separate. -/
def Decision := Shape.field "applied" flag (.field "outcome" text .nil)

-- A block chooses its entry and accumulates the remaining labeled nodes.
-- All successful paths out of a branch share the same named join. Labels
-- depend on lexical edges and length-delimited branch IDs, never locations,
-- elaborator name supplies, binder spellings or sibling traversal order.
private abbrev Blocks (i : Shape) (r : EnumSchema) := Std.TreeMap String (Body i r × SourceMap)
private abbrev Block (i : Shape) (r : EnumSchema) :=
  String → StateM (Blocks i r) (String × Body i r × SourceMap)

/-- A pure authoring program with request layout `i`, outcome schema `r`
and symbolic intermediate value `α`. Use ordinary Lean `do` and `let ←`. -/
structure Script (i : Shape) (r : EnumSchema) (α : Type) where
  private mk ::
  private lower : (α → Block i r) → Block i r

instance : Monad (Script i r) where
  pure a := ⟨fun k => k a⟩
  bind a f := ⟨fun k => a.lower fun value => (f value).lower k⟩

namespace Script

/-- Associate a syntax range with the first inline step of a script. Binding
the next statement keeps its own range, including in specialized branches. -/
def located (site : Span) (action : Script i r α) : Script i r α :=
  ⟨fun k label => do
    let (target, body, sites) ← action.lower k label
    return (target, body, sites.locate site)⟩

private def edge (block : Block i r) (label : String) :
    StateM (Blocks i r) Continuation := do
  let (target, body) ← block label
  modify (·.insert target body)
  return { target }

private def rejected (outcome : Case r) : Block i r :=
  fun label => pure (label, .fail outcome, .empty)

/-- Terminate without committing an atomic attempt. The declared outcome
remains observable by the caller. -/
def abort (outcome : Case r) : Script i r α := ⟨fun _ => rejected outcome⟩

private def finish (value : Case r) : Block i r :=
  fun label => pure (label, .done value, .empty)

-- Specialize a handler at each typed abort. The result case is known on
-- this edge, so neither a closure nor a dynamic variable crosses the wire.
private def handleAbort (handler : Case r → Script i r (Case r)) (label : String)
    (sites : SourceMap) : Body i r → StateM (Blocks i r) (Body i r × SourceMap)
  | .fail reason => do
    let (_, recovery, recoverySites) ← (handler reason).lower finish (label ++ "_handler")
    return (.rollback reason recovery, .node sites.span? [recoverySites])
  | .perform task yes no => do
    let (a, left) ← handleAbort handler (label ++ "_yes") (sites.child 0) yes
    let (b, right) ← handleAbort handler (label ++ "_no") (sites.child 1) no
    return (.perform task a b, .node sites.span? [left, right])
  | .choice test yes no => do
    let (a, left) ← handleAbort handler (label ++ "_yes") (sites.child 0) yes
    let (b, right) ← handleAbort handler (label ++ "_no") (sites.child 1) no
    return (.choice test a b, .node sites.span? [left, right])
  | .matchText key pattern yes no => do
    let (a, left) ← handleAbort handler (label ++ "_yes") (sites.child 0) yes
    let (b, right) ← handleAbort handler (label ++ "_no") (sites.child 1) no
    return (.matchText key pattern a b, .node sites.span? [left, right])
  | other => pure (other, sites)

/-- Commit on fallthrough, then continue. A handler runs outside the failed
transaction and returns the workflow's terminal case. Faults bypass it. -/
def transaction (level : IR.Isolation) (steps : Script i r Unit)
    (handler : Option (Case r → Script i r (Case r)) := none) : Script i r Unit :=
  ⟨fun k label => do
    let (_, body, bodySites) ← steps.lower (fun _ pos => pure (pos, .advance, .empty)) (label ++ "_body")
    let (body, bodySites) ← match handler with
      | some f => handleAbort f label bodySites body
      | none => pure (body, bodySites)
    let (_, next, nextSites) ← k () (label ++ "_next")
    return (label, .atomic level body next, .node none [bodySites, nextSites])⟩

/-- Register a correction only on normal fallthrough of a forward block.
The remainder of the workflow is its lexical recovery boundary. -/
def compensate (level : IR.Isolation) (forward : Script i r Unit)
    (undoLevel : IR.Isolation) (undo : Script i r Unit) : Script i r Unit :=
  ⟨fun k label => do
    let fallthrough : Unit → Block i r := fun _ pos => pure (pos, .advance, .empty)
    let (_, body, bodySites) ← forward.lower fallthrough (label ++ "_body")
    let (_, correction, correctionSites) ← undo.lower fallthrough (label ++ "_undo")
    let (_, next, nextSites) ← k () (label ++ "_next")
    return (label, .saga level body undoLevel correction next, .node none [bodySites, correctionSites, nextSites])⟩

/-- Materialize a complete program. Its final value is the successful result.
The entry body stays inline, as in a handwritten workflow. -/
def workflowOf {i : Schema} (id : String) (revision : Nat) (source : String)
    (program : Script i.shape r (Case r)) :
    Workflow i r :=
  let ((_, body, sites), blocks) := (program.lower finish "entry").run {}
  {id, revision, source, body, sites, continuations := blocks.toList.map fun (label, b, _) => (label, b)
   continuationSites := blocks.map fun _ pair => pair.2
   durability := if body.hasSaga then .required else .optional}

/-- Bind one observation. Its stable label comes from the control-flow edge,
independent of the spelling of the author's local variable. -/
def fetch (q : CatalogQuery db params row) (args : Expr i .nil (object params)) :
    Script i r (Rows i r db params row) :=
  ⟨fun k label => do
    let name := label ++ "_rows"
    let (_, next, nextSites) ← k ⟨name, q⟩ (label ++ "_next")
    return (label, .fetch name q args next, .node none [nextSites])⟩

-- Tasks and predicates share the same typed decline and abort branches.
private def guardOr (branch : Body i r → Body i r → Body i r)
    (fallback : Script i r (Case r)) : Script i r Unit :=
  ⟨fun k label => do
    let (_, next, nextSites) ← k () (label ++ "_next")
    let (_, recovery, recoverySites) ← fallback.lower finish (label ++ "_rejected")
    return (label, branch next recovery, .node none [nextSites, recoverySites])⟩

/-- Continue only when the named task group meets its join policy. -/
def requireGroup (branches : List (Workflow.Branch i)) (limits : WorkLimits)
    (policy : JoinPolicy) (otherwise : Case r) : Script i r Unit :=
  guardOr (.parallel branches limits policy) (pure otherwise)

/-- Run the terminal fallback when a predicate fails. -/
def testOr (test : Expr i .nil flag) (fallback : Script i r (Case r)) : Script i r Unit :=
  guardOr (.choice test) fallback

/-- Return normally on a false predicate. -/
def requireTrue (test : Expr i .nil flag) (otherwise : Case r) : Script i r Unit :=
  testOr test (pure otherwise)

/-- Require a particular returned case of a resumable child.
An authored failure or another case takes the parent's rejection exit.
The child owns its continuation labels. Its parent owns admission, so the child
cannot require independent durable admission. Cancellation finalizers still require
an adapter with cancellation support. -/
def requireChild (child : Workflow params out) (args : Expr i .nil (object params.shape))
    (accepted : Case out) (rejected : Case r)
    (_ : (child.atomicIsolation?.isNone && child.durability == .optional && child.recovery == .continueAttempt && child.finalizer.isNone) = true :=
      by decide) : Script i r Unit :=
  ⟨fun k label => do
    let (_, next, _) ← k () (label ++ "_next")
    let blocks := child.continuations.mergeSort (fun a b => a.1 ≤ b.1)
    return (label, .invokeProcess (params := params) ⟨child.id, child.revision⟩ child.body
      (blocks.map Prod.fst) (fun i => (blocks[i.val]'(by simpa using i.isLt)).2) args accepted rejected next, .empty)⟩

/-- The same nominal record contract belongs to every successful exit of a child. -/
structure RecordResult where
  /-- Versioned result identity. -/
  contract : Ref
  /-- Ordered fields, including nested records and collections. -/
  row : Shape
  /-- The record must have a portable layout. -/
  valid : ((Wire.nestedFields row).run {}).toOption.isSome := by rfl

private def RecordResult.layout (s : RecordResult) : Wire.Layout :=
  (((Wire.nestedFields s.row).run {}).toOption.get s.valid).1

/-- Finish with an existing immutable result. No flattening or field selection is required. -/
def returnRecord (s : RecordResult) (outcome : Case r) (value : ResultRef s.row) : Script i r α :=
  ⟨fun _ label => pure (label, .effect (.completeRecord ⟨s.contract, outcome.wire, s.layout⟩
    (some value.name) []), .empty)⟩

/-- Construct a result from typed symbolic expressions in declaration order. -/
def projectResult (s : RecordResult) (outcome : Case r) (args : List (String × PolicyValue)) : Script i r α :=
  ⟨fun _ label => pure (label, .effect (.completeRecord ⟨s.contract, outcome.wire, s.layout⟩ none args), .empty)⟩

/-- A pinned local workflow and its four exact terminal outcome identities. -/
structure ChildProtocol (params : Schema) (out : EnumSchema) where
  /-- The exact workflow definition checked at link time. -/
  child : Workflow params out
  /-- Nominal request protocol identity. -/
  contract : IR.Ref
  /-- Total stable outcome mapping. -/
  mapping : ChildMapping
  /-- Omit for an enum-valued child. -/
  result? : Option RecordResult := none

/-- Only successful completion supplies the child's own enum result. -/
structure ChildResult (out : EnumSchema) where
  private mk ::
  private name : String

/-- Compare with a declared case of this exact child result enum. -/
def ChildResult.isCase (value : ChildResult out) (expected : Case out) : IR.Expression BoundField .flag :=
  .eq (.field {binding := value.name}) (.lit (k := .text) expected.wire)

/-- Stable failure evidence kept separate from ordinary business outcomes. -/
def ChildFailure := Shape.field "terminalNode" text (.field "diagnostic" text .nil)

/-- The completion handler sees exactly the result type selected by its protocol. -/
abbrev Completion (out : EnumSchema) : Option RecordResult → Type
  | none => ChildResult out
  | some s => ResultRef s.row

private def completionRef (out : EnumSchema) (name : String) : (s : Option RecordResult) → Completion out s
  | none => ChildResult.mk name
  | some _ => ResultRef.mk name

/-- Join one private attempt. Cancellation and termination carry no result. -/
def invokeOwned (spec : ChildProtocol params out) (args : List (String × Computation)) (ms : Nat)
    (completed : Completion out spec.result? → Script i r α) (failed : ResultRef ChildFailure → Script i r α)
    (cancelled terminated : Script i r α)
    (_ : (spec.child.durability == .required && spec.child.recovery != .restartAttempt &&
      spec.child.atomicIsolation?.isNone && spec.child.finalizer.isNone) = true := by decide) :
    Script i r α :=
  ⟨fun k label => do
    let child := spec.child
    let process : IR.Ref := ⟨child.id, child.revision⟩
    let value := label ++ "_childResult"
    let fault := label ++ "_childFailure"
    let ok ← edge ((completed (completionRef out value spec.result?)).lower k) (label ++ "_completed")
    let bad ← edge ((failed ⟨fault⟩).lower k) (label ++ "_failed")
    let cancel ← edge (cancelled.lower k) (label ++ "_cancelled")
    let stop ← edge (terminated.lower k) (label ++ "_terminated")
    let mapping := spec.mapping
    let schema := spec.result?.map (·.contract) |>.getD process
    let instruction := Effect.invokeOwned process spec.contract mapping .propagate args ms [
      {caseId := mapping.completed, next := {ok with output := some ⟨value, schema⟩},
        reply? := spec.result?.map RecordResult.layout},
      {caseId := mapping.failed, next := {bad with output := some ⟨fault, ⟨"process/childFailure", 1⟩⟩}},
      {caseId := mapping.cancelled, next := cancel},
      {caseId := mapping.terminated, next := stop}]
    let blocks := child.continuations.mergeSort (fun a b => a.1 ≤ b.1)
    return (label, .ownedWork (params := params) child.body
      (blocks.map Prod.fst) (fun i => (blocks[i.val]'(by simpa using i.isLt)).2) instruction, .empty)⟩

/-- A named set of arguments for a common, versioned branch definition. -/
abbrev Branches := List (String × List (String × Computation))

private def forkWork (child : Workflow params out) (contract : IR.Ref) (jobs : Branches)
    (mode : JoinMode) (ms : Nat) (caseId : String) (result : Option RecordResult)
    (success : String → Script i r α) (failure : Script i r α) : Script i r α :=
  ⟨fun k label => do
    let name := label ++ "_join"
    let ok ← edge ((success name).lower k) (label ++ "_joined")
    let bad ← edge (failure.lower k) (label ++ "_failed")
    let instruction := Effect.forkOwned ⟨child.id, child.revision⟩ contract
      (jobs.map fun (id, args) => ⟨id, args⟩) mode ms {
      caseId, next := {ok with output := result.map fun s => ⟨name, s.contract⟩},
      reply? := result.map RecordResult.layout } bad
    let blocks := child.continuations.mergeSort (fun a b => a.1 ≤ b.1)
    return (label, .ownedWork (params := params) child.body
      (blocks.map Prod.fst) (fun i => (blocks[i.val]'(by simpa using i.isLt)).2) instruction, .empty)⟩

private def durableBranch (spec : ChildProtocol params out) : Bool :=
  spec.child.durability == .required && spec.child.recovery != .restartAttempt &&
    spec.child.atomicIsolation?.isNone && spec.child.finalizer.isNone

/-- Identity and structured result of a successful branch. -/
def Winner (result : RecordResult) := Shape.field "Branch" text (.field "Result" (.object result.row) .nil)

/-- An existential workflow package. Only the member's own typed result
enters its projection, before the branch-local binding goes out of scope. -/
structure ProjectedBranch where
  private mk ::
  /-- Input schema specific to this branch. -/
  params : Schema
  /-- Closed outcomes of the child workflow. -/
  out : EnumSchema
  /-- Workflow whose completion supplies the local projection. -/
  child : Workflow params out
  /-- Bound arguments and projection onto the common branch result. -/
  job : ProjectedJob

/-- Build a branch expression using the result declared by this protocol. -/
def projectBranch (id : String) (spec : ChildProtocol params out)
    (args : List (String × Computation))
    (project : Completion out spec.result? → List (String × PolicyValue))
    (h : spec.result?.isSome = true := by rfl)
    (_ : durableBranch spec = true := by decide) : ProjectedBranch :=
  let src := spec.result?.get h
  let name := "branchResult"
  ⟨params, out, spec.child, {
    job := ⟨id, args⟩, process := ⟨spec.child.id, spec.child.revision⟩, contract := spec.contract,
    source := ⟨name, src.contract⟩, payload := src.layout,
    projection := project (completionRef out name spec.result?) }⟩

/-- Keep distinct child definitions through linking and expose only the common result. -/
def projectedFork (result : RecordResult) (branches : List ProjectedBranch)
    (count : Option Nat) (ms : Nat)
    (joined : ResultRef (match count with
      | none => Winner result
      | some _ => .field "winners" (.collection (Winner result)) .nil) → Script i r α)
    (failed : Script i r α) : Script i r α :=
  ⟨fun k label => do
    let name := label ++ "_join"
    let ok ← edge ((joined ⟨name⟩).lower k) (label ++ "_joined")
    let bad ← edge (failed.lower k) (label ++ "_failed")
    let mode := (count.map JoinMode.requiredCount).getD .any
    let blocks := fun (i : Fin branches.length) =>
      branches[i].child.continuations.mergeSort (fun a b => a.1 ≤ b.1)
    return (label, .projectedWork (n := branches.length) (fun i => branches[i].job)
      (fun i => branches[i].params) (fun i => branches[i].out) (fun i => branches[i].child.body)
      (fun i => (blocks i).map Prod.fst)
      (fun i j => ((blocks i)[j.val]'(by simpa using j.isLt)).2) mode ms
      {caseId := "completed", next := {ok with output := some ⟨name, result.contract⟩},
       reply? := some result.layout} bad, .empty)⟩

/-- Select one winner as a record. -/
def raceRecord (spec : ChildProtocol params out) (result : RecordResult)
    (jobs : Branches) (ms : Nat) (joined : ResultRef (Winner result) → Script i r α)
    (failed : Script i r α) (_ : spec.result? = some result := by rfl)
    (_ : durableBranch spec = true := by decide) : Script i r α :=
  forkWork spec.child spec.contract jobs .any ms "completed" (some result)
    (fun name => joined ⟨name⟩) failed

/-- Select a bounded collection of successful branch records in settlement order. -/
def forkRecords (spec : ChildProtocol params out) (result : RecordResult)
    (jobs : Branches) (count ms : Nat)
    (joined : ResultRef (.field "winners" (.collection (Winner result)) .nil) → Script i r α)
    (failed : Script i r α)
    (_ : spec.result? = some result := by rfl)
    (_ : durableBranch spec = true := by decide) : Script i r α :=
  forkWork spec.child spec.contract jobs (.requiredCount count) ms "completed" (some result)
    (fun name => joined ⟨name⟩) failed

/-- Await every forward receipt before normal continuation or cancellation cleanup. -/
def settleGroup (spec : ChildProtocol params out) (jobs : Branches) (accepted : Case out)
    (joined failed : Script i r α)
    (_ : durableBranch spec = true := by decide) : Script i r α :=
  forkWork spec.child spec.contract jobs .all 0 accepted.wire none (fun _ => joined) failed

/-- Schedule one child per recorded row. The progress key identifies work
across restarts. A separate domain can limit concurrent starts across keys. -/
def forEachPartition (items : Collection row)
    (progress : Path row text) (child : Workflow params out)
    (payload : PartitionInput row params.shape) (returned failed : Case out)
    (limits : WorkLimits) (failure : PartitionFailure) (otherwise : Case r)
    (capacity : Option (Path row text) := none)
    (_ : items.predicate.isNone = true := by rfl)
    (_ : (child.atomicIsolation?.isNone && child.finalizer.isNone &&
      (if child.continuations.isEmpty then
        child.durability == .optional && child.recovery == .ephemeral
       else child.durability == .required && child.recovery != .restartAttempt)) = true :=
        by decide) : Script i r Unit :=
  ⟨fun k label => do
    let yes ← edge (k ()) (label ++ "_completed")
    let no ← edge (finish otherwise) (label ++ "_failed")
    let name := label ++ "_partition"
    let target : IR.Ref := ⟨child.id, child.revision⟩
    let work : Partitions := {
      items := items.source
      partition := ⟨name, target⟩
      progress := ⟨name, progress.segments⟩
      child := ⟨target, target, returned.wire, failed.wire, .propagate⟩
      payload := ⟨name, payload.fields⟩
      limits, failure
      capacity := capacity.map fun p => ⟨name, p.segments⟩ }
    let blocks := child.continuations.mergeSort (fun a b => a.1 ≤ b.1)
    return (label, .ownedWork (params := params) child.body
      (blocks.map Prod.fst) (fun i => (blocks[i.val]'(by simpa using i.isLt)).2) (.forEachPartition work yes no), .empty)⟩

/-- Issue a request. Only acceptance supplies a receipt to the next statement. -/
def issue (spec : Request) (refusal : Case r) (binding : Option String := none) : Script i r (Receipt spec.receipt) :=
  ⟨fun k label => do
    let name := binding.getD (label ++ "_receipt")
    let yes ← edge (k ⟨name⟩) (label ++ "_accepted")
    let no ← edge (rejected refusal) (label ++ "_refused")
    return (label, .effect (.request spec.contract {} (some ⟨name, spec.receipt⟩)
      (some {scope := spec.scope}) [
        {caseId := spec.accepted, next := yes},
        {caseId := spec.refused, next := no}]), .empty)⟩

/-- A successful request binds the declared reply on the accepted edge.
The receipt remains in the recovery scope under its own nominal contract. -/
def requestRecord (spec : Request) (row : Shape) (refusal : Case r)
    (valid : ((Wire.nestedFields row).run {}).toOption.isSome := by rfl) :
    Script i r (ResultRef row) :=
  ⟨fun k label => do
    let name := label ++ "_result"
    let yes ← edge (k ⟨name⟩) (label ++ "_accepted")
    let no ← edge (rejected refusal) (label ++ "_refused")
    let fields := (((Wire.nestedFields row).run {}).toOption.get valid).1
    return (label, .effect (.request spec.contract {} (some ⟨label ++ "_receipt", spec.receipt⟩)
      (some {scope := spec.scope}) [
        {caseId := spec.accepted, reply? := some fields,
         next := {yes with output := some ⟨name, spec.contract⟩}},
        {caseId := spec.refused, next := no}]), .empty)⟩

/-- A missing row or rejected command runs a separate terminal program.
Only success continues with the next statement of the enclosing script. -/
def requireOr (task : Task i) (fallback : Script i r (Case r)) : Script i r Unit :=
  guardOr (.perform task) fallback

/-- Lower capture to a projection and an ordinary typed continuation output. -/
def captureResult (name field : String) (action : Task i) (missing : Case r) :
    Script i r Unit :=
  ⟨fun k label => do
    let next ← edge (k ()) (label ++ "_next")
    return (label, .performInto action (some field) name next.target missing, .empty)⟩

private def record (action : Task i) (missing : Case r) : Script i r (ResultRef row) :=
  ⟨fun k label => do
    let name := label ++ "_result"
    let next ← edge (k ⟨name⟩) (label ++ "_next")
    return (label, .performInto action none name next.target missing, .empty)⟩

/-- Bind the complete declared query projection on presence. -/
def readRecord (q : IR.PointRead root) (key : Path i text) (missing : Case r) :
    Script i r (ResultRef q.result) :=
  record (.read q key) missing

/-- Bind both applied and rejected decisions on subject presence. -/
def commandRecord (op : Transition root cmd result event) (key : Path i text)
    (args : IR.Process.Arguments) (missing : Case r) : Script i r (ResultRef Decision) :=
  record (.forward op key args) missing

/-- A false condition follows the authored fallback. -/
def requireBound (test : IR.Expression BoundField .flag) (otherwise : Case r) : Script i r Unit :=
  guardOr (.boundChoice test) (pure otherwise)

/-- Select an authored query column. The missing edge never binds a value. -/
def captureRead (name : String) (q : IR.PointRead root) (key : Path i text)
    (field : Path q.result (.scalar k)) (missing : Case r)
    (direct : field.directName.isSome := by rfl) : Script i r Unit :=
  captureResult name (field.directName.get direct) (.read q key) missing

/-- Branch on a typed value without an implicit terminal failure edge. -/
def decideBound (test : IR.Expression BoundField .flag) : Script i r Bool :=
  ⟨fun k label => do
    let (_, yes, yesSites) ← k true (label ++ "_yes")
    let (_, no, noSites) ← k false (label ++ "_no")
    return (label, .boundChoice test yes no, .node none [yesSites, noSites])⟩

/-- Specialize the continuation on the two recorded task decisions.
An adapter error never selects the false branch. -/
def taskPassed (task : Task i) : Script i r Bool :=
  ⟨fun k label => do
    let (_, yes, yesSites) ← k true (label ++ "_yes")
    let (_, no, noSites) ← k false (label ++ "_no")
    return (label, .perform task yes no, .node none [yesSites, noSites])⟩

/-- One named body with an explicit return to the same recurrence.
A carried state enters the body once to initialize it. Each later repeat
requires another activation. Normal completion resumes the enclosing script. -/
def repeatAcrossActivation (policy : Recurrence) (exhausted stalled : Case r)
    (body : Script i r Unit) : Script i r Unit :=
  ⟨fun k label => do
    let completed ← edge (k ()) (label ++ "_completed")
    let limit ← edge (finish exhausted) (label ++ "_exhausted")
    let stuck ← edge (finish stalled) (label ++ "_stalled")
    let target := label ++ "_again"
    let decision : Body i r := .effect
      (.repeatAcrossActivation policy {target} completed limit stuck)
    let (_, block) ← body.lower (fun _ pos => pure (pos, decision, .empty)) target
    modify (·.insert target block)
    return (label, decision, .empty)⟩

/-- Limit finite expansion of a multi-step loop. -/
def maxIterations : Nat := 16

-- State is symbolic. Lower each outcome with its own next state, so the
-- selected path through recorded decisions reconstructs progress on replay.
private def iterations (more : σ → Expr i .nil flag) (body : σ → Script i r σ)
    (exhausted : Case r) (next : σ → Block i r) : Nat → σ → Block i r
  | fuel, state => fun label => do
    let test := more state
    -- Prune known stops before expanding another copy of the body.
    if let .lit false := test then return ← next state label
    let (_, yes, yesSites) ← match fuel with
      | 0 => pure (label, Body.done exhausted, .empty)
      | n + 1 => (body state).lower (iterations more body exhausted next n) (label ++ "_step")
    if let .lit true := test then return (label, yes, yesSites)
    let (_, no, noSites) ← next state (label ++ "_exit")
    return (label, .choice test yes no, .node none [yesSites, noSites])

/-- Test before every pass, including after the last allowed pass. A false
guard yields the final state. A true guard without fuel exits immediately. -/
def iterateWhile (initial : σ) (more : σ → Expr i .nil flag) (maximum : Nat)
    (exhausted : Case r) (body : σ → Script i r σ)
    (_ : 0 < maximum ∧ maximum ≤ maxIterations := by decide) : Script i r σ :=
  ⟨fun k => iterations more body exhausted k maximum initial⟩

/-- A create-if-absent participant checks the negative edge of its point
read in the same transaction. Concurrent insertion can still force retry. -/
def requireAbsent (q : IR.PointRead root) (key : Path i text) (reason : Case r) : Script i r Unit :=
  ⟨fun k label => do
    let (_, next, sites) ← k () (label ++ "_next")
    return (label, .perform (.read q key) (.fail reason) next, .node none [.empty, sites])⟩

/-- End with the given outcome on absence or rejection. -/
def requireTask (task : Task i) (otherwise : Case r) : Script i r Unit :=
  requireOr task (pure otherwise)

private def step (instruction : Continuation → IR.Process.Effect) : Script i r Unit :=
  ⟨fun k label => do
    let next ← edge (k ()) (label ++ "_next")
    return (label, .effect (instruction next), .empty)⟩

/-- Publish through the participant mailbox. No workflow input can
supply a conversation address, ticket, emission identity or credentials. -/
def sendExchange (target sender receiver : Ref) (fields : Shape) (args : IR.Process.Arguments) :
    Script i r Unit :=
  ⟨fun k label => do
    let next ← edge (k ()) (label ++ "_next")
    return (label, .sendExchange target sender receiver fields args next none, .empty)⟩

/-- Atomically stage the outbound message and open a private wait. Only
the exact next response binds a value. Other outcomes take the fallback. -/
def sendAwaiting (target sender receiver : Ref) (fields : Shape) (args : IR.Process.Arguments)
    (response peer owner : Ref) (row : Shape) (missed : Case r) : Script i r (ResultRef row) :=
  ⟨fun k label => do
    let name := label ++ "_reply"
    let next ← edge (k ⟨name⟩) (label ++ "_next")
    return (label, .sendExchange target sender receiver fields args
      { next with output := some ⟨name, response⟩ } (some (response, peer, owner, row, missed)), .empty)⟩

/-- Record a durable cut before the next statement. -/
def checkpoint : Script i r Unit := step .durableCut

/-- Suspend until an absolute deadline supplied in the workflow input. -/
def sleepUntil (due : Path i integer) (direct : due.directName.isSome := by rfl) :
    Script i r Unit :=
  step (.timer {fields := [due.directName.get direct]})

-- Each decline consumes one deadline. Separate success edges keep any
-- subsequent effects and their receipt bindings local to that attempt.
private def attempts (task : Task i) (exhausted : Case r) (next : Block i r) :
    List { p : Path i integer // p.directName.isSome } → Block i r
  | [] => fun label => do
    let (_, yes, yesSites) ← next (label ++ "_ok")
    return (label, .perform task yes (.done exhausted), .node none [yesSites])
  | due :: rest => fun label => do
    let (_, yes, yesSites) ← next (label ++ "_ok")
    let retry ← edge (attempts task exhausted next rest) (label ++ "_retry")
    let timer := IR.Process.Effect.timer {fields := [due.val.directName.get due.property]} retry
    return (label, .perform task yes (.effect timer), .node none [yesSites])

/-- Limit the number of copies of a task and its success continuation. -/
def maxTaskAttempts : Nat := 16

/-- Try immediately, then only on rejection at each declared absolute time.
The explicit attempt budget includes the first try. The finite expansion
assigns independent journal slots without introducing a cyclic continuation. -/
def retryTask (task : Task i) (maximum : Nat)
    (schedule : List { p : Path i integer // p.directName.isSome }) (exhausted : Case r)
    (_ : maximum = schedule.length + 1 := by rfl)
    (_ : maximum ≤ maxTaskAttempts := by decide) : Script i r Unit :=
  ⟨fun k => attempts task exhausted (k ()) schedule⟩

/-- Publish a previously bound receipt and continue on acknowledgement. -/
def publish (event : Ref) (value : Receipt schema) : Script i r Unit :=
  step (.emitEvent event {binding := value.name})

/-- An immutable guard evaluated separately for each delivery. -/
inductive SignalGuard (i row : Shape) where
  /-- Accept every well-typed delivery. -/
  | always
  /-- Evaluate against one candidate and the enclosing continuation bindings. -/
  | predicate (test : ResultRef row → IR.Expression BoundField .flag)
  /-- Require a direct flag on the incoming record. -/
  | payload (p : Path row flag) (direct : p.directName.isSome := by rfl)
  /-- Require a direct flag on the immutable workflow input. -/
  | input (p : Path i flag) (direct : p.directName.isSome := by rfl)

/-- One branch of a bounded exclusive choice. -/
structure Alternative (i : Shape) (r : EnumSchema) (α : Type) where
  private mk ::
  private id : String
  private priority : Int
  private build : String → AwaitSource × Script i r α

-- Preserve the compact path form of existing direct guards and deadlines.
private def waitOperand (expr : IR.Expression BoundField k) (candidate : Option String := none) : PolicyValue :=
  match expr with
  | .field p =>
    if p.rows.isNone && p.fields.length == 1 &&
        (p.binding == "input" || candidate == some p.binding) then
      {toValuePath := p.toValuePath}
    else {computed? := some (.expr expr)}
  | _ => {computed? := some (.expr expr)}

private def SignalGuard.path (name : String) : SignalGuard i row → Option PolicyValue
  | .always => none
  | .predicate test => some (waitOperand (test ⟨name⟩) (some name))
  | .payload p h => some {binding := name, fields := [p.directName.get h]}
  | .input p h => some {fields := [p.directName.get h]}

/-- Bind the selected signal record only within its continuation. -/
def onSignal (id : String) (priority : Int) (contract : Ref) (row : Shape)
    (run : ResultRef row → Script i r α) (guard : SignalGuard i row := .always)
    (valid : ((Wire.nestedFields row).run {}).toOption.isSome := by rfl) : Alternative i r α :=
  ⟨id, priority, fun name =>
    let fields := (((Wire.nestedFields row).run {}).toOption.get valid).1
    (.signal ⟨name, contract⟩ fields (guard.path name), run ⟨name⟩)⟩

/-- One versioned reply contract and its typed terminal payload. -/
structure ReplyCase where
  /-- Versioned identity of this response. -/
  contract : Ref
  /-- Terminal case of the owning request. -/
  outcome : String
  /-- Public reply payload shape. -/
  row : Shape
  /-- Evidence that the reply layout can be encoded. -/
  valid : ((Wire.nestedFields row).run {}).toOption.isSome := by rfl

private def ReplyCase.lower (c : ReplyCase) : Response :=
  ⟨c.contract, c.outcome, (((Wire.nestedFields c.row).run {}).toOption.get c.valid).1⟩

/-- A versioned settlement workflow and its group of input projections. -/
structure ScopedGroup where
  private mk ::
  /-- Request arguments accepted by this group’s handler. -/
  params : Schema
  /-- Outcome cases including the one that commits a receipt. -/
  out : EnumSchema
  /-- Durable settlement workflow shared by the members of this group. -/
  child : Workflow params out
  /-- Pinned jobs and the evidence needed to reverse them. -/
  group : ReceiptGroup

/-- Pin the precise receipt that permits a correction and its required acknowledgement. -/
def scopedGroup (id : String) (spec : ChildProtocol params out) (jobs : Branches)
    (accepted : Case out) (receipt acknowledgement : ReplyCase)
    (_ : durableBranch spec = true := by decide) (_ : spec.result?.isNone = true := by rfl) :
    ScopedGroup :=
  ⟨params, out, spec.child, ⟨id, ⟨spec.child.id, spec.child.revision⟩, spec.contract,
    jobs.map (fun (key, args) => ⟨key, args⟩), accepted.wire, receipt.lower, acknowledgement.lower, none⟩⟩

/-- Annotate the lexical child without adding an execution or journal step. -/
def nestedGroups (name : String) (reverse : Bool) (levels : List ScopedGroup) : List ScopedGroup :=
  levels.map fun level =>
    { level with group := { level.group with
        owners? := some ((name, reverse) :: level.group.owners?.getD []) } }

/-- Successful completion discharges the scope. Refusal and cancellation
reverse its confirmed prefix. A failed correction retains earlier dependencies. -/
def compensateGroups (name : String) (levels : List ScopedGroup)
    (completed refused intervention : Script i r α)
    (withdraw : Option (IR.Expression BoundField .flag × Script i r α)) : Script i r α :=
  ⟨fun k label => do
    let ok ← edge (completed.lower k) (label ++ "_completed")
    let no ← edge (refused.lower k) (label ++ "_refused")
    let review ← edge (intervention.lower k) (label ++ "_intervention")
    let guardEdge ← withdraw.mapM fun (test, undo) => do
      return (Computation.expr test, ← edge (undo.lower k) (label ++ "_withdrawn"))
    let blocks := fun (i : Fin levels.length) =>
      levels[i].child.continuations.mergeSort (fun a b => a.1 ≤ b.1)
    return (label, .scopedWork (n := levels.length) (fun i => levels[i].group)
      (fun i => levels[i].params) (fun i => levels[i].out) (fun i => levels[i].child.body)
      (fun i => (blocks i).map Prod.fst)
      (fun i j => ((blocks i)[j.val]'(by simpa using j.isLt)).2) name ok no review guardEdge, .empty)⟩

/-- A shared request declaration pins its payload and complete response family. -/
structure Protocol where
  /-- Exact request identity. -/
  contract : Ref
  /-- Required input record. -/
  row : Shape
  /-- All possible business outcomes. -/
  responses : List ReplyCase
  /-- The input must have a portable record encoding. -/
  valid : ((Wire.nestedFields row).run {}).toOption.isSome := by rfl

/-- A continuation can only read the record for its own outcome. -/
structure Handler (i : Shape) (r : EnumSchema) (α : Type) where
  /-- Declared terminal case. -/
  choice : ReplyCase
  /-- Branch-local symbolic response. -/
  run : ResultRef choice.row → Script i r α
  /-- After cancellation, settle this exact response and finish outside the normal continuation. -/
  cancel? : Option (ResultRef choice.row → Script i r (Case r)) := none

/-- Specialize an optional receipt on each edge. Only the single declared
result supplies a value. The timeout has no settlement at all. -/
def settledHandlers (result : ReplyCase) (refusals : List ReplyCase)
    (normal : Option (ResultRef result.row) → Script i r α)
    (cancel : Option (ResultRef result.row) → Script i r (Case r)) : List (Handler i r α) :=
  {choice := result, run := fun v => normal (some v), cancel? := some fun v => cancel (some v)} ::
    refusals.map fun refusal =>
      {choice := refusal, run := fun _ => normal none, cancel? := some fun _ => cancel none}

-- Check both directions definitionally, including named protocol declarations.
-- The linker separately rejects duplicate contracts and outcome identities.
private def covers (available : List ReplyCase) : List ReplyCase → Prop
  | [] => True
  | c :: cs => c ∈ available ∧ covers available cs

/-- Issue once and resume exactly one typed branch or the explicit timeout.
Both directions use the same nominal response contracts. -/
def exchange (spec : Protocol) (destination : Option (Path i text))
    (args : List (String × Computation)) (ms : Nat)
    (handlers : List (Handler i r α)) (timeout : Script i r α)
    (_complete : covers (handlers.map (·.choice)) spec.responses ∧
        covers spec.responses (handlers.map (·.choice)) ∧ handlers.length = spec.responses.length := by
      first
      | solve
        | repeat' first | rfl | exact True.intro | apply And.intro | exact List.Mem.head _ | apply List.Mem.tail
      | fail "expected exactly one handler for every declared response") :
    Script i r α :=
  ⟨fun k label => do
    let expired ← edge (timeout.lower k) (label ++ "_timeout")
    let outcomes ← handlers.zipIdx.mapM fun (h, index) => do
      let branch := label ++ "_outcome" ++ toString index
      let name := branch ++ "_result"
      let next ← edge ((h.run ⟨name⟩).lower k) branch
      let response := h.choice.lower
      let output := some (⟨name, response.contract⟩ : IR.Process.Binding)
      let onCancellation ← h.cancel?.mapM fun cancel => do
        let route ← edge ((cancel ⟨name⟩).lower finish) (branch ++ "_cancel")
        pure {route with output}
      pure ({caseId := response.outcome, reply? := some response.payload, onCancellation,
             next := {next with output}} : Outcome)
    let fields := (((Wire.nestedFields spec.row).run {}).toOption.get spec.valid).1
    let target := destination.map fun p => ({fields := p.segments} : ValuePath)
    return (label, .effect (.exchange spec.contract target fields args ms expired outcomes), .empty)⟩

/-- Only the winning branch receives this handle. The linker checks linear use. -/
structure ReplyTo (responses : List ReplyCase) where
  private mk ::
  private name : String

/-- Accept a request with a finite family of terminal responses. -/
def onRequest (id : String) (priority : Int) (contract : Ref) (row : Shape)
    (responses : List ReplyCase) (run : ResultRef row → ReplyTo responses → Script i r α)
    (guard : SignalGuard i row := .always)
    (valid : ((Wire.nestedFields row).run {}).toOption.isSome := by rfl) : Alternative i r α :=
  ⟨id, priority, fun name =>
    let fields := (((Wire.nestedFields row).run {}).toOption.get valid).1
    let ticket := name ++ "_reply"
    (.inbound ⟨name, contract⟩ fields (guard.path name) ticket (responses.map ReplyCase.lower),
      run ⟨name⟩ ⟨ticket⟩)⟩

/-- Emit one response from the request's declared family and consume the handle. -/
def replyWith {responses : List ReplyCase} (ticket : ReplyTo responses) (choice : ReplyCase)
    (value : ResultRef choice.row) (_ : choice ∈ responses := by simp) :
    Script i r Unit :=
  step (.reply choice.contract ticket.name {binding := value.name})

/-- Discharge this particular request using a declared case and its typed record. -/
def ReplyTo.reply {responses : List ReplyCase} (ticket : ReplyTo responses) (choice : ReplyCase)
    (value : ResultRef choice.row) (member : choice ∈ responses := by
      first | simp | repeat' first | exact List.Mem.head _ | apply List.Mem.tail) : Script i r Unit :=
  replyWith ticket choice value member

/-- Send a bound record to the exact registration carried in the workflow input. -/
def sendSignal (contract : Ref) (registration : Path i text) (value : ResultRef row)
    (direct : registration.directName.isSome := by rfl) : Script i r Unit :=
  step (.sendSignal contract {fields := [registration.directName.get direct]} {binding := value.name})

/-- An absolute timer competes at its declared priority once due. -/
def onTimer (id : String) (priority : Int) (due : Path i integer) (run : Script i r α)
    (direct : due.directName.isSome := by rfl) : Alternative i r α :=
  ⟨id, priority, fun _ => (.timer {fields := [due.directName.get direct]}, run)⟩

/-- Compute an absolute Unix millisecond deadline from the entering token. -/
def onDeadline (id : String) (priority : Int) (due : IR.Expression BoundField .integer)
    (run : Script i r α) : Alternative i r α :=
  ⟨id, priority, fun _ => (.timer (waitOperand due), run)⟩

/-- Highest priority wins, breaking ties by ordinal clause and emission IDs. -/
def awaitMatch (policy : AwaitPolicy) (choices : List (Alternative i r α)) : Script i r α :=
  ⟨fun k label => do
    let clauses ← choices.zipIdx.mapM fun (choice, index) => do
      let branch := label ++ "_case" ++ toString index
      let (source, run) := choice.build (branch ++ "_signal")
      let next ← edge (run.lower k) branch
      pure ({id := choice.id, priority := choice.priority, source, next} : Clause)
    return (label, .effect (.awaitMatch clauses policy), .empty)⟩

/-- Select a notice or an absolute deadline. Notice wins an equal-time tie.
The retention period is in milliseconds. Time comes from the adapter. -/
private def waitWithGuard (signal : Ref) (due : Path i integer) (retentionMs : Nat)
    (timeout : Case r) (guard : Option ValuePath) (direct : due.directName.isSome) : Script i r Unit :=
  ⟨fun k label => do
    let yes ← edge (k ()) (label ++ "_received")
    let no ← edge (rejected timeout) (label ++ "_expired")
    return (label, .effect (.awaitMatch [
      { id := "delivery", priority := 0, next := yes,
        source := .interaction signal ⟨label ++ "_notice", signal⟩ none guard },
      { id := "deadline", priority := 1, next := no,
        source := .timer {fields := [due.directName.get direct]} }
    ] {retentionMs}), .empty)⟩

/-- Await a correlated signal with an explicit timeout edge. -/
def waitFor (signal : Ref) (due : Path i integer) (retentionMs : Nat) (timeout : Case r)
    (direct : due.directName.isSome := by rfl) : Script i r Unit :=
  waitWithGuard signal due retentionMs timeout none direct

/-- A false immutable guard disables delivery while preserving the timeout. -/
def waitWhen (signal : Ref) (enabled : Path i flag) (due : Path i integer)
    (retentionMs : Nat) (timeout : Case r) (direct : due.directName.isSome := by rfl)
    (field : enabled.directName.isSome := by rfl) : Script i r Unit :=
  waitWithGuard signal due retentionMs timeout (some {fields := [enabled.directName.get field]}) direct

private def scheduled (policy : JoinPolicy) (branches : List (String × Script i r Unit)) : Script i r Unit :=
  ⟨fun k label => do
    let next ← edge (k ()) (label ++ "_next")
    let joinId := label ++ "_join"
    let arrive : Unit → Block i r := fun _ _ => pure (joinId, .effect (.join policy next), .empty)
    let mut entries := []
    for (name, branch) in branches do
      let entry ← edge (branch.lower arrive) (label ++ s!"_b{name.length}_{name}")
      entries := {id := name, entry : ScheduledBranch} :: entries
    let n := branches.length
    let capacity := if policy.mode matches .eventScope _ then n else 1
    return (label, .effect (.fork entries.reverse ⟨n, n, n, capacity, []⟩ joinId), .empty)⟩

/-- Start named branches under an all-join. Successful branches share a single exit. -/
def parallelAll (branches : List (String × Script i r Unit)) : Script i r Unit :=
  scheduled {} branches

/-- Own one serial subscription per handler. Each starts with awaitMatch. A further
awaitMatch after additional work rearms that handler until the body finishes. -/
def eventScope (body : String × Script i r Unit)
    (handlers : List (String × HandlerMode × Script i r Unit)) : Script i r Unit :=
  scheduled { mode := .eventScope (handlers.map fun (id, mode, _) => (id, mode)), failure := .failFast }
    (body :: handlers.map fun (id, _, run) => (id, run))

end Script

/-- Exit on an empty observation. This guard neither visits rows nor issues another read. -/
def Rows.requireNonempty (rows : Rows i r db params row) (empty : Case r) : Script i r Unit :=
  ⟨fun k label => do
    let (_, next, nextSites) ← k () (label ++ "_next")
    return (label, .nonempty rows.name rows.query empty next, .node none [nextSites])⟩

/-- Iterate a captured result once per occurrence. The empty case does no work.
A terminal outcome stops further admission after the current batch drains. -/
def Rows.iterate (rows : Rows i r db params row) (policy : Iteration (Path row text))
    (action : Item i row → Script (Focus i row) r Unit) : Script i r Unit :=
  ⟨fun k label => do
    let ((_, body, bodySites), _) := ((action ⟨⟩).lower
      (fun _ position => pure (position, .advance, .empty)) (label ++ "_item")).run {}
    let (_, next, nextSites) ← k () (label ++ "_next")
    return (label, .forEach rows.name rows.query policy body next, .node none [bodySites, nextSites])⟩

/-- Introduce a typed singleton for the remaining statements. Only the success
branch has a row. Its terminal outcome completes the enclosing workflow. -/
def Rows.requireOne (rows : Rows i r db params row) (empty multiple : Script i r (Case r))
    (rest : Item i row → Script (Focus i row) r (Case r)) : Script i r (Case r) :=
  ⟨fun _ label => do
    let ((_, next, nextSites), _) := ((rest ⟨⟩).lower Script.finish (label ++ "_one")).run {}
    let (_, onEmpty, onEmptySites) ← empty.lower Script.finish (label ++ "_empty")
    let (_, onMany, onManySites) ← multiple.lower Script.finish (label ++ "_many")
    return (label, .one rows.name rows.query onEmpty onMany next, .node none [onEmptySites, onManySites, nextSites])⟩

end Cohesive.Portable.Workflow
