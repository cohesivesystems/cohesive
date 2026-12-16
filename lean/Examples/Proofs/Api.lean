import Examples.Benchmark

/-! Policy resolution is part of linking. Equal effective budgets give the
same portable bindings regardless of which scope supplied each field. -/
open Cohesive Cohesive.Portable Benchmark
namespace ApiExamples

private def orders : Api where
  name := "orders"
  defaults := { viewLimits := { maxRows := 25 } }
  endpoints := [
    .view "smaller" "/smaller/{id}" availability (limits := { maxBytes := 100 }),
    .getView "one" "/one/{id}" details (limits := { maxRows := 1 }) fun o =>
      for r in o.reservations orderBy r.id => reservationLine "id" r,
    .view "normal" "/normal/{id}" orderDetails ]

private def reports : Api where
  name := "reports"
  endpoints := [.view "report" "/report/{id}" availability]

private def app : Application :=
  { service with
    defaults := { viewLimits := { maxBytes := 4096 } }
    apis := [orders, reports] }

private def uses (a : Application) (name : String) (rows bytes : EffectiveLimit) : Bool :=
  (a.explainViewLimits name).toOption.any fun limits =>
    limits.maxRows == rows && limits.maxBytes == bytes

-- Mirror the independent C# overrides and check the next endpoint and API.
#guard uses app "smaller" ⟨25, .api "orders"⟩ ⟨100, .endpoint "smaller"⟩
#guard uses app "one" ⟨1, .endpoint "one"⟩ ⟨4096, .application⟩
#guard uses app "normal" ⟨25, .api "orders"⟩ ⟨4096, .application⟩
#guard uses app "report" ⟨1000, .framework⟩ ⟨4096, .application⟩
#guard uses { app with defaults := {} } "report" ⟨1000, .framework⟩ ⟨1_000_000, .framework⟩
#guard uses service "details" ⟨1000, .api "orders"⟩ ⟨1_000_000, .api "orders"⟩
#guard !(app.explainViewLimits "missing").isOk

private def explicit : Application :=
  { service with apis := [{ endpoints := [
    .view "smaller" "/smaller/{id}" availability { maxRows := 25, maxBytes := 100 },
    .view "one" "/one/{id}" (view details fun o =>
      for r in o.reservations orderBy r.id => reservationLine "id" r) { maxRows := 1, maxBytes := 4096 },
    .view "normal" "/normal/{id}" orderDetails { maxRows := 25, maxBytes := 4096 },
    .view "report" "/report/{id}" availability { maxRows := 1000, maxBytes := 4096 } ] }] }

#guard app.lower.toOption.any fun grouped =>
  explicit.lower.toOption.any fun flat => grouped.endpoints == flat.endpoints

private def rejects (a : Application) (reason : String) : Bool :=
  match a.checkLinks with
  | .error message => message.contains reason
  | .ok _ => false

-- An invalid outer budget must not disappear behind a valid inner cap.
#guard rejects { app with defaults := { viewLimits := { maxRows := 0 } }, apis := [orders] }
  "application: maxRows"
#guard rejects { app with apis := [{ orders with defaults := { viewLimits := { maxBytes := (2^64 : Nat) } } }] }
  "API 'orders': maxBytes"
#guard rejects { app with apis := [orders, orders] } "duplicate API name"
#guard rejects { app with apis := [{ orders with name := " " }] } "empty or duplicate API"
#guard rejects { app with apis := [] } "endpoints"
#guard rejects { app with apis := [orders, { reports with endpoints := [
  .view "conflict" "/normal/{id}" availability] }] } "ambiguous route"
#guard rejects { app with apis := [orders, { reports with endpoints := [
  .view "normal" "/other/{id}" availability] }] } "duplicate name"
#guard rejects { app with apis := [
  { name := "first", endpoints := [.jsonLines "stock" stockSummary] },
  { name := "second", endpoints := [.jsonLines "stock" stockSummary] }] } "duplicate JSON Lines"

-- The two bindings follow the workflow's revision independently of the
-- application revision. Omitting the offline API leaves HTTP unchanged.
private def checkTransports (a : Application) (w : Workflow Request Outcome) : Bool := Id.run do
  let some linked := a.lower.toOption | return false
  let some http := ({ a with apis := [entityApi, viewApi, workflowApi w] } : Application).lower.toOption
    | return false
  let expected : IR.Ref := ⟨w.id, w.revision⟩
  let [.admission "fulfill" "/fulfillment" target policy] :=
    http.endpoints.toList.filter (· matches .admission ..) | return false
  let [.jsonLines "draft" _, .jsonLines "order" _, .jsonLines "submit" _,
       .jsonLines "stock" _, .jsonLines "fulfill" (.workflow direct),
       .jsonLines "reservation" _] :=
    linked.endpoints.toList.filter (· matches .jsonLines ..) | return false
  return target == expected && direct == expected && policy.pollName == "poll" &&
    policy.pollPath == "/fulfillment/results/{id}" &&
    (linked.endpoints.filter fun e => !(e matches .jsonLines ..)) == http.endpoints

#guard checkTransports service fulfill
#guard checkTransports durableService durableFulfill
#guard rejects { service with apis := [localApi durableFulfill] } "stale target"
#guard rejects { service with partition := "east", partitionValid := by decide } "out-of-scope initializer"

end ApiExamples
