import Examples.Store

open Cohesive Cohesive.Portable
open scoped Cohesive.ExpressionSyntax

-- Generate the entity and its projection independently. Lean adds distinct
-- scopes to these identifiers, but the portable keys and labels must agree.
section
open scoped Cohesive.Entity

local macro "sampleInventory" : term => `(entitySchema "test/stock" 1 {
  sku : text, partition : text, available : integer
} identifiedBy sku partitionedBy partition)

private def sample := sampleInventory

local macro "sampleSummary" root:term:max : term => `(query $root "test/read" 1 {
  select { key := entity.sku, count := entity.available }
})

private def summary := sampleSummary sample
example : summary.result = shape { key : text, count : integer } := rfl
example : summary.eval [("one", "scope", 4, ())] ⟨"scope", "one"⟩ = some ("one", 4, ()) := rfl

-- The macro resolves to exactly the original IR, including the enum schema.
example : orderSummary = ({
    id := "orders/summary"
    revision := 1
    result := shape { id : text, status : enumeration OrderStatus }
    project := .cons (.left (path% id)) (.cons (.left (path% status)) .nil)
  } : IR.PointRead Order) := rfl

private def renamed := query Order "orders/renamed" 2 {
  select { state := entity.status, key := entity.id }
}

example : renamed.result = shape { state : enumeration OrderStatus, key : text } := rfl
example : renamed.eval [draft.initial] (Order.key draft.initial) =
    some (OrderStatus.member "draft", "", ()) := rfl

example : True := by
  fail_if_success
    let _ := query Order "bad" 1 { select { id := entity.missing } }
  fail_if_success
    let _ := query Order "bad" 1 { select { id := cmd.id } }
  fail_if_success
    let _ := query Order "bad" 1 { select { id := entity.status.id } }
  fail_if_success
    let _ := query Order "bad" 1 { select { id := entity.id, id := entity.status } }
  fail_if_success
    let _ := query Order "bad" 0 { select { id := entity.id } }
  fail_if_success
    let _ := query Order "bad" 1 { select { bad := if true then entity.status else "draft" } }
  fail_if_success
    let _ := query Order "bad" 1 { select { bad := if entity.id then 0 else 1 } }
  trivial

end

open scoped Cohesive.TransitionSyntax

-- The declaration captures the source automatically and the decision is a
-- member of the same enum used by the endpoint, before any HTTP interpretation.
#guard submit.source.startsWith "Store.lean:"
example : (submit.action.decide draft.initial ()).toOption.map (·.outcome) =
    some (SubmissionResult.member "submitted") := rfl

-- Both spellings elaborate to the same decision, including the refinement
-- on quantity. A plain integer row with the same layout is a different command.
local macro "inlineReservation" root:term:max : term => `(transition $root "inventory/reserve" 1 {
  command Adjust
  returns ReserveResult
  require cmd.quantity <= entity.available else .insufficient
  set available := entity.available - cmd.quantity
  return .reserved
})

private def inlineReserve := inlineReservation InventoryItem
example : { inlineReserve with source := reserve.source } = reserve := rfl
#guard !(reserve.input.violations (0, ())).isEmpty
#guard (reserve.input.violations (1, ())).isEmpty

-- The event observes the old row after the candidate write. The command and
-- entity intentionally have a field with the same name and scalar contract.
private def Counts := shape { available : integer }
private def observedReserve : Transition InventoryItem Counts ReserveResult Counts :=
  transition "inventory/observed" 1 fun before requested => do
    require requested.available <= before.available else .insufficient
    set available := before.available - requested.available
    if requested.available == 1 then {
      emit { available := before.available }
      return .reserved
    } else { return .reserved }

example : observedReserve.action.decide ("sku1", "local", 5, ()) (1, ()) =
    .ok ⟨("sku1", "local", 4, ()), [(5, ())], ReserveResult.member "reserved"⟩ := rfl
example : observedReserve.action.decide ("sku1", "local", 5, ()) (6, ()) =
    .error (ReserveResult.member "insufficient") := rfl

example : True := by
  fail_if_success
    let _ : Transition InventoryItem (shape { quantity : integer }) ReserveResult := reserve
  fail_if_success
    let _ : Transition Order Adjust ReserveResult := reserve
  fail_if_success
    let _ : Transition InventoryItem Adjust ReserveResult :=
      transition "bad" 1 fun item amount => do
        require cmd.quantity <= item.available else .insufficient
        return .reserved
  fail_if_success
    let _ : Transition InventoryItem Adjust ReserveResult :=
      transition "bad" 1 fun item amount => do
        set available := amount.available
        return .reserved
  fail_if_success
    let _ : Transition InventoryItem Adjust ReserveResult :=
      transition "bad" 1 fun _ _ => do
        emit { available := 1 }
        return .reserved
  fail_if_success
    let _ : Transition InventoryItem Adjust ReserveResult :=
      transition "bad" 1 fun _ _ => do
        return .released
  trivial

private def notified := transition Order "orders/notify" 1 {
  emits (shape { id : text })
  returns SubmissionResult
  require entity.status == .draft else .notDraft
  emit { id := entity.id }
  return .submitted
}

example : (notified.action.decide draft.initial ()).toOption.map (·.emissions) =
    some [("", ())] := rfl

example : True := by
  fail_if_success
    let _ := transition Order "bad" 1 { returns SubmissionResult return .unknown }
  fail_if_success
    let _ := transition Order "bad" 1 { returns SubmissionResult return "Submitted" }
  fail_if_success
    let _ := transition Order "bad" 1 {
      returns SubmissionResult
      require entity.status == .draft else .unknown
      return .submitted
    }
  fail_if_success
    let _ : Endpoint := .post "submit" "/orders/{id}/submit" submit
  fail_if_success
    let _ : Endpoint := .post "submit" "/orders/{id}/submit" submit (respond { submitted => 200 })
  fail_if_success
    let _ : Endpoint := .post "submit" "/orders/{id}/submit" submit
      (respond { reserved => 200, insufficient => 409 })
  trivial

-- Reject invalid kinds, untyped targets, unrelated result enums and key paths
-- at elaboration time, before the linker has a catalog to examine.
example (_next : Workflow.Body FulfillmentRequest.shape FulfillmentResult) : True := by
  fail_if_success
    let _ := Endpoint.get "submit" "/submit/{id}" submit
  fail_if_success
    let _ := Endpoint.post "order" "/orders/{id}" orderSummary
  fail_if_success
    let _ := Endpoint.jsonLines "run" ("store/fulfill", 2)
  fail_if_success
    let _ : Workflow.Body FulfillmentRequest.shape FulfillmentResult :=
      .perform (.read submit (path% order) none) _next _next
  fail_if_success
    let _ : Workflow.Body FulfillmentRequest.shape FulfillmentResult :=
      .perform (.invoke reserve (path% sku) (.lit ())) _next _next
  fail_if_success
    let _ : Workflow.Body FulfillmentRequest.shape FulfillmentResult :=
      .perform (.invoke submit (path% missing) (.lit ())) _next _next
  fail_if_success
    let _ : Workflow.Body FulfillmentRequest.shape FulfillmentResult :=
      .done (CheckResult.member "unknown")
  trivial

private def diagnostic (app : Application) : String :=
  match app.checkLinks with
  | .ok _ => ""
  | .error reason => reason

#guard diagnostic store == ""
#guard diagnostic { store with workflows := [check] } == "unresolved target 'store/fulfill'"
#guard diagnostic { store with workflows := [check, fulfill, fulfill] } ==
  "duplicate operation 'store/fulfill'"

#guard (diagnostic { store with apis := [{ endpoints := [
    .post "submit" "/submit/{id}" submit (respond { submitted => 204, notDraft => 409 })] }]
  }).contains "invalid HTTP status"

-- A record update must not redirect the public binding or a private step.
private def changed : Transition Order Shape.nil SubmissionResult :=
  { submit with action := transition { return .submitted } }

#guard diagnostic { store with apis := [{ endpoints := [
    .post "submit" "/submit/{id}" changed (respond { submitted => 200, notDraft => 409 })] }] } ==
  "conflicting definition for 'orders/submit@1'"
-- The workflow conflict belongs to the third step, after both guards succeed.
#guard ((fulfill.sites.child 0).child 0).span?.any fun site =>
  diagnostic { store with entities := [{ orders with transitions := [.pack changed] }, stock] } ==
    s!"{site} (store/fulfill@2): conflicting definition for 'orders/submit@1'"

-- Different projections, initializers and even kinds can reuse a name in
-- independent Lean declarations. Linking must reject all three aliases.
private def partialOrder : IR.PointRead Order where
  id := orderSummary.id
  revision := orderSummary.revision
  result := shape { id : text }
  project := .cons (.left (path% id)) .nil

private def submitted : IR.Create Order :=
  { draft with initial := ("", "local", OrderStatus.member "submitted", ()) }

private def impostor : Transition Order Shape.nil SubmissionResult :=
  { submit with id := orderSummary.id }

#guard diagnostic { store with apis := [{ endpoints := [.get "order" "/orders/{id}" partialOrder] }] } ==
  "conflicting definition for 'orders/summary@1'"
#guard diagnostic { store with apis := [{ endpoints := [.post "create" "/orders" submitted] }] } ==
  "conflicting definition for 'orders/create@1'"
#guard diagnostic { store with apis := [{ endpoints := [.jsonLines "lookup" impostor] }] } ==
  "conflicting definition for 'orders/summary@1'"

private def other : Workflow CheckRequest CheckResult :=
  { check with
    body := .perform (.read stockSummary (path% sku) none)
      (.done (CheckResult.member "unknown")) (.done (CheckResult.member "present")) }

#guard diagnostic { store with apis := [{ endpoints := [.jsonLines "check" other] }] } ==
  "conflicting definition for 'store/check@1'"

private def unused : Workflow StoreKeys CheckResult :=
  { id := check.id, revision := check.revision
    body := .perform (.read stockSummary (path% sku) none)
      (.done (CheckResult.member "present")) (.done (CheckResult.member "unknown")) }

private def incomplete : Workflow CheckRequest CheckResult :=
  { check with
    body := .perform (.read stockSummary (path% sku) none)
      (.done (CheckResult.member "present")) (.done (CheckResult.member "present")) }

#guard (diagnostic { store with workflows := [unused] }).contains "[workflow.inputs]"
#guard (diagnostic { store with workflows := [incomplete] }).contains "[workflow.outcomes]"

open scoped Cohesive.WorkflowSyntax

example : True := by
  fail_if_success
    let _ := workflow "bad" 1 {
      input CheckRequest returns CheckResult
      call reserve(input.sku) { wrong := 2 } else return .unknown
      return .present
    }
  fail_if_success
    let _ := workflow "bad" 1 {
      input CheckRequest returns CheckResult
      call reserve(input.sku) { quantity := input.sku } else return .unknown
      return .present
    }
  fail_if_success
    let _ := workflow "bad" 1 {
      input CheckRequest returns CheckResult
      parallel all limit 2 {
        a := { exists stockSummary(input.sku) }
        a := { exists stockSummary(input.sku) }
      } else return .unknown return .present
    }
  fail_if_success
    let _ := workflow "bad" 1 {
      input CheckRequest returns CheckResult
      parallel required 3 limit 2 {
        a := { exists stockSummary(input.sku) }
        b := { exists stockSummary(input.sku) }
      } else return .unknown return .present
    }
  fail_if_success
    let _ := workflow "bad" 1 { input CheckRequest returns CheckResult fail .missing }
  trivial

-- Receivers are lexical Lean values. A stale name or a shadowing local
-- must not silently select fields of the original workflow request.
example : True := by
  fail_if_success
    let _ : Workflow CheckRequest CheckResult := workflow "bad" 1 fun item => do
      require exists stockSummary(input.sku) else .unknown
      return .present
  fail_if_success
    let _ : Workflow CheckRequest CheckResult := workflow "bad" 1 fun item => do
      let item := "sku1"
      require exists stockSummary(item.sku) else .unknown
      return .present
  fail_if_success
    let _ : Workflow CheckRequest CheckResult := workflow "bad" 1 fun item => do
      require exists stockSummary(item.order) else .unknown
      return .present
  fail_if_success
    let _ : Workflow CheckRequest CheckResult := workflow "bad" 1 fun item => do
      require call reserve(item.sku) { quantity := item.sku } else .unknown
      return .present
  fail_if_success
    let _ : Workflow CheckRequest CheckResult := workflow "bad" 1 fun item => do
      require exists stockSummary(item.sku) else do
        return .released
      return .present
  trivial

-- Begin shared runtime probes
private def BatchRequest := shape { first : text, second : text, units : integer }

private def batch : Workflow BatchRequest CheckResult :=
  workflow "store/batch" 1 fun request => {
    if request.units <= 4 then {
      parallel required 2 limit 2 {
        a := { call reserve(request.first) { quantity := request.units } }
        b := { exists stockSummary(request.second)
               call reserve(request.second) { quantity := 1 } }
      } else { fail .unknown }
      return .present
    } else {
      match request.second with "skip" => { return .present } else { return .unknown }
    }
  }

private def eitherRow : Workflow StoreKeys CheckResult :=
  workflow "store/either" 1 fun keys => {
    parallel any limit 1 {
      stock := { exists stockSummary(keys.sku) }
      order := { exists orderSummary(keys.order) }
    } else return .unknown
    return .present
  }

-- End shared runtime probes
#guard (batch.preflight ("sku1", "sku1", 1, ())).isOk == false
#guard (batch.preflight ("sku1", "sku2", 0, ())).isOk == false
#guard (batch.preflight ("sku1", "sku2", 2, ())).isOk
#guard (diagnostic { store with workflows := [check, fulfill, ready, batch] }) == ""

-- Inspect a linked graph without decoding wire tags. The inner command
-- keeps its versioned reference, while the exit keeps a semantic enum case.
private def linkedReservation : Bool := Id.run do
  let .ok #[_, doc, _] := store.processDefinitions | return false
  let d := doc.definition
  let .perform (.evaluateRelation query (.request "order") none)
      (.perform (.invokeTransition op (.request "sku") args) _ (.done missing)) _ := d.entry
    | return false
  return doc.target == ⟨fulfill.id, fulfill.revision⟩ && doc.source == fulfill.source &&
    d.input.fields.map (·.spec) == [Units] && d.result == FulfillmentResult &&
    query == ⟨orderSummary.id, orderSummary.revision⟩ && op == ⟨reserve.id, reserve.revision⟩ &&
    args == [("quantity", .input (.request "quantity"))] && missing.id == "unavailable"

#guard linkedReservation

-- A source move is harmless for linking. A changed predicate or recovery
-- policy with the same ID, revision and result contract is a different process.
private def batchLink (w : Workflow BatchRequest CheckResult) : String :=
  diagnostic { store with workflows := [batch], apis := [{ endpoints := [.jsonLines "batch" w] }] }

#guard batchLink {batch with source := "elsewhere.lean:1"} == ""
#guard batchLink {batch with recovery := .continueAttempt} == "conflicting definition for 'store/batch@1'"
#guard batchLink {batch with body := match batch.body with
    | .choice _ yes no => .choice (.le (.left (path% units)) (.lit 5)) yes no
    | body => body} == "conflicting definition for 'store/batch@1'"

-- A fully literal command is checked directly against its command contract.
private def literalReservation (quantity : Int) : Workflow CheckRequest CheckResult :=
  { id := "test/literal", revision := 1
    body := .perform (.invoke reserve (path% sku) (.cons (.lit quantity) (.lit ())))
      (.done (CheckResult.member "present")) (.done (CheckResult.member "unknown")) }

private def literalLink (quantity : Int) : String :=
  diagnostic { store with
    workflows := [literalReservation 1]
    apis := [{ endpoints := [.jsonLines "reserve" (literalReservation quantity)] }] }

#guard literalLink 1 == ""
#guard literalLink 0 == "inventory/reserve: invalid workflow command"
#guard literalLink 2 == "conflicting definition for 'test/literal@1'"

-- Choices and terminals are indexed by their respective contracts.
example : True := by
  fail_if_success
    let _ : IR.Process.Flow CheckResult := .done (FulfillmentResult.member "submitted")
  fail_if_success
    let _ : IR.Process.Test .flag := .le (.lit "1") (.lit 2)
  trivial

-- The interpreter chooses the same outcome independently of branch order.
private def observed (w : Workflow StoreKeys CheckResult) : Option String :=
  (w.run (m := Except String) "local" ("1", "sku1", ()) fun
    | .existsRow q _ => pure (q.id == stockSummary.id)
    | .call .. => throw "unexpected command").toOption.map (·.outcome.wire)

#guard observed ready == some "Unknown"
#guard observed eitherRow == some "Present"

-- Aliasing the input and passing it through a Lean helper leaves no trace.
private def requireStock (keys : Workflow.Input CheckRequest) :
    Workflow.Script CheckRequest CheckResult Unit := do
  require exists stockSummary(keys.sku) else .unknown

private def withHelper : Workflow CheckRequest CheckResult :=
  workflow "store/check" 1 fun request => do
    let alias := request
    requireStock alias
    return .present

example : withHelper.body = check.body := rfl
example : withHelper.continuations = [] := rfl

-- An outer macro adds hygiene scopes to both the variable and the selector.
-- Only the variable should keep them. No generated names may reach the IR.
local macro "stockCheck" : term => `(workflow "store/check" 1 fun item => do
  require exists stockSummary(item.sku) else .unknown
  return .present)

example : (stockCheck : Workflow CheckRequest CheckResult).body = check.body := rfl

-- The inline spelling supplies an implicit binder in the surrounding macro's
-- scope, independently of the caller supplying the input shape.
local macro "inlineCheck" req:term:max : term => `(workflow "store/check" 1 {
  input $req returns CheckResult
  do
    require exists stockSummary(input.sku) else .unknown
    return .present
})

local macro "inlineGraph" req:term:max : term => `(workflow "store/check" 1 {
  input $req returns CheckResult
  require exists stockSummary(input.sku) else .unknown
  return .present
})

example : (inlineCheck CheckRequest).body = check.body := rfl
example : (inlineGraph CheckRequest).body = check.body := rfl

-- A predicate-only workflow has no nested command to supply validation.
-- Even a legal terminal must not be reachable with an invalid quantity.
open scoped Cohesive.Schema in
private def ProbeInput := schema { quantity : Units }

private def probe : Workflow ProbeInput CheckResult :=
  workflow "store/probe" 1 fun input => do
    require 1 <= input.quantity else .unknown
    return .present

#guard (probe.preflight (0, ())) matches .error "quantity.positive: Supply a positive stock quantity."
#guard (probe.preflight (1, ())).isOk
#guard (probe.preflight (maxUnits, ())).isOk
#guard !(probe.preflight (maxUnits + 1, ())).isOk

-- A workflow cannot silently redefine a command's shared refinement.
open scoped Cohesive.Schema in
private def ChangedUnits := schema { quantity : ({ Units with bounds := .range 2 maxUnits } : Refinement) }

private def otherProbe : Workflow ChangedUnits CheckResult :=
  { id := probe.id, revision := probe.revision, body := probe.body }

#guard diagnostic { store with workflows := [check, fulfill, ready, otherProbe] } ==
  "conflicting definitions for refinement 'store/units'"

-- Matching field layouts alone do not authorize a different endpoint contract.
private def unrefinedProbe : Workflow ProbeInput.shape CheckResult :=
  { id := probe.id, revision := probe.revision, body := probe.body }

#guard diagnostic { store with workflows := [probe], apis := [{ endpoints := [.jsonLines "probe" unrefinedProbe] }] } ==
  "conflicting definition for 'store/probe@1'"

-- The terminal compensation never falls through into the success path.
-- Compare the complete body with the previous explicit rejection edges.
private def explicitFulfill := workflow "store/fulfill" 2 {
  input FulfillmentRequest returns FulfillmentResult
  require exists orderSummary(input.order) else .unknownOrder
  call reserve(input.sku) { quantity := input.quantity } else return .unavailable
  call submit(input.order) {} else {
    call release(input.sku) { quantity := input.quantity } else return .releaseFailed
    return .released
  }
  return .submitted
}

example : explicitFulfill.body = fulfill.body := rfl
example : explicitFulfill.continuations = fulfill.continuations := rfl

private def delayed : Workflow (shape { sku : text, dueAt : integer }) CheckResult :=
  workflow "store/delayed" 1 fun request => do
    let item := request
    sleepUntil item.dueAt
    require exists stockSummary(item.sku) else .unknown
    return .present

#guard ({ store with workflows := [check, fulfill, ready, delayed] } : Application).processModels.isOk
#guard !(delayed.preflight ("sku1", 1, ())).isOk
#guard (diagnostic { store with workflows := [Workflow.Packed.pack { delayed with continuations := [] }] }).contains
  "unknown continuation"
