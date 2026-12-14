import Examples.OrderQueries
import Examples.Proofs.Demand

open Cohesive Cohesive.Portable Fulfillment

#guard !({ reads with queries := [coverage] } : Application).checkLinks.isOk

#guard !({ reads with queries := [coverage, CatalogQuery.Packed.pack { demand with revision := 2 }] }
  : Application).checkLinks.isOk
#guard !({ reads with queries := [coverage, CatalogQuery.Packed.pack { demand with plan := correlatedDemand }] }
  : Application).checkLinks.isOk

-- Only this test supplies physical data. Recover the existential source
-- layout through the same schema decoder as a portable snapshot reader.
private def observe : Workflow.Reader (Except String) :=
  fun {db} {_ _} q partition args => do
    let rows ← decode db.snapshotShape (encode sources.snapshotShape withItems.rows)
    (q.plan.eval ⟨rows⟩ partition args).mapError (fun e => reprStr e)

private def runRead (w : Workflow DemandFilter r) (args : Record DemandFilter) : IO String := do
  let result ← IO.ofExcept (w.run reads.partition args (fun _ => throw "unexpected entity access") observe)
  pure result.outcome.wire

open scoped Cohesive.WorkflowSyntax

-- A collection is still present in the query result but cannot be passed
-- as one of the scalar operands of the local workflow profile.
#guard (workflowField (i := Workflow.Focus .nil (.field "lines" (.collection .nil) .nil))
  (k := .collection .nil) (.down .here .here)).isNone

-- Unknown columns, incompatible scalar types and escaped row handles must
-- all fail at elaboration, independently of database admission.
example : True := by
  fail_if_success
    let _ : Workflow DemandFilter Review :=
      workflow "bad" 1 fun input => do
        let xs ← fetch demand { orderId := input.orderId, minimum := input.minimum }
        for x in xs do
          require x.total <= 1 else .bulk
        return .standard
  fail_if_success
    let _ : Workflow DemandFilter Review :=
      workflow "bad" 1 fun input => do
        let xs ← fetch demand { orderId := input.orderId, minimum := input.minimum }
        for x in xs do
          require call assign(x.sku) { orderId := input.orderId, units := x.sku } else .bulk
        return .standard
  fail_if_success
    let _ : Workflow DemandFilter Review :=
      workflow "bad" 1 fun input => do
        let xs ← fetch demand { orderId := input.orderId, minimum := input.minimum }
        for x in xs do
          require x.units <= input.minimum else .bulk
        require x.units <= 4 else .multiple
        return .standard
  trivial

-- A singleton is still checked against the declared row type.
example : True := by
  fail_if_success
    let _ : Workflow DemandFilter Review :=
      workflow "bad" 1 fun input => do
        let rows ← fetch demand { orderId := input.orderId, minimum := input.minimum }
        let item ← require one rows empty .absent many .multiple
        require item.sku <= input.minimum else .bulk
        return .standard
  trivial

-- A parallel limit is a positive literal on the wire. Field checking uses
-- the same typed row and request as sequential iteration.
example : True := by
  fail_if_success
    let _ : Workflow DemandFilter DemandStatus :=
      workflow "bad" 1 fun input => do
        let rows ← fetch demand { orderId := input.orderId, minimum := input.minimum }
        parallel for x in rows limit 0 do
          require x.units <= input.minimum else .absent
        return .present
  fail_if_success
    let _ : Workflow DemandFilter DemandStatus :=
      workflow "bad" 1 fun input => do
        let rows ← fetch demand { orderId := input.orderId, minimum := input.minimum }
        parallel for x in rows limit 4 do
          require x.sku <= input.minimum else .absent
        return .present
  trivial

-- Empty results are valid unless the author opts into a cardinality guard.
-- A nonempty result still enters the body and can exit the whole workflow.
private def scan : Workflow DemandFilter DemandStatus :=
  workflow "test/scan" 1 fun input => do
    let rows ← fetch demand { orderId := input.orderId, minimum := input.minimum }
    -- Ordinary collections still use Lean iteration in a workflow block.
    let checks := [true, true]
    for check in checks do
      if check then pure ()
    let alias := rows
    for item in alias do
      require item.units <= 0 else .present
    return .absent

-- The same observation feeds both passes. Record the exact commands the
-- reference workflow would send, and fail on a second database acquisition.
private abbrev Trace := StateT (Nat × List Lean.Json) (Except String)

private def recordRead : Workflow.Reader Trace := fun q partition args => do
  if (← get).1 != 0 then throw "repeated read"
  modify fun s => (s.1 + 1, s.2)
  ofExcept (observe q partition args)

private def recordStep : Workflow.Step → Trace Bool
  | .call (cmd := c) _ key payload => do
    let command := Lean.Json.mkObj [("sku", .str key.id), ("body", encode c.shape payload)]
    modify fun s => (s.1, command :: s.2)
    return true
  | _ => throw "expected assignment"

private def tracePicks (id : String) (capacity : Int) : IO Lean.Json := do
  let args := (id, capacity, ())
  let (result, count, commands) ← IO.ofExcept
    ((planPicks.run reads.partition args recordStep recordRead).run (0, []))
  unless count == 1 do throw (IO.userError "expected one read")
  return Lean.Json.mkObj [("args", encode PickingRequest args),
    ("outcome", .str result.outcome.wire), ("commands", .arr commands.reverse.toArray)]

-- Observe attempts even when a callback throws. The first row rejects, the
-- second can still complete or fault, and the third is never admitted.
private abbrev Attempts := ExceptT String (StateM (List String))

private def sampleRows (keys : List String) : Workflow.Reader Attempts :=
  fun {_ _ row} _ _ _ => keys.mapM fun key => ofExcept (decode row (Lean.Json.mkObj
    [("orderId", .str "A"), ("sku", .str key), ("units", .num 1), ("reservations", .num 1)]))

private def attempted : Workflow.Step → Attempts Bool
  | .call _ key _ => do
    modify (key.id :: ·)
    if key.id == "fault" then throw "unavailable"
    return key.id != "reject"
  | _ => throw "unexpected read"

private def batch : Workflow DemandFilter Review :=
  workflow "test/batch" 1 fun input => do
    let rows ← fetch demand { orderId := input.orderId, minimum := input.minimum }
    parallel for item in rows limit 2 do
      require call assign(item.sku) { orderId := input.orderId, units := item.units } else .absent
      require item.sku == "ok" else .bulk
    return .standard

private def attempt (keys : List String) : Except String String × List String :=
  let (outcome, log) := (batch.run "west" ("A", 0, ()) attempted (sampleRows keys)).run.run []
  (outcome.map (·.outcome.wire), log.reverse)

#guard (attempt ["reject", "large", "late"]) matches (.ok "Absent", ["reject", "large"])
#guard (attempt ["large", "reject", "late"]) matches (.ok "Bulk", ["large", "reject"])
#guard (attempt ["reject", "fault", "late"]) matches (.error "unavailable", ["reject", "fault"])
#guard (attempt ["ok", "other", "ok"]) matches (.error _, [])
#guard (attempt []) matches (.ok "Standard", [])

-- Reads of one shared key are legal. Reusing that same key for a write
-- in another iteration must fail preflight, before the first point read.
private def sharedRead : Workflow DemandFilter Review :=
  workflow "test/shared" 1 fun input => do
    let rows ← fetch demand { orderId := input.orderId, minimum := input.minimum }
    parallel for item in rows limit 2 do
      require exists pickSummary(input.orderId) else .absent
      require call assign(item.sku) { orderId := input.orderId, units := item.units } else .bulk
    return .standard

private def readAndAssign (keys : List String) : Except String String × List String :=
  let step : Workflow.Step → Attempts Bool := fun command => do
    match command with
    | .existsRow _ key => modify (key.id :: ·); return true
    | other => attempted other
  let (outcome, log) := (sharedRead.run "west" ("X", 0, ()) step (sampleRows keys)).run.run []
  (outcome.map (·.outcome.wire), log.reverse)

#guard (readAndAssign ["Y", "Z"]) matches (.ok "Standard", ["X", "Y", "X", "Z"])
#guard (readAndAssign ["Y", "X"]) matches (.error _, [])

-- Emit actual Lean workflow observations for the HTTP differential test.
#eval do
  unless (← runRead scan ("C", 0, ())) == "Absent" &&
      (← runRead scan ("A", 0, ())) == "Present" do
    throw (IO.userError "unexpected unguarded iteration result")
  for id in ["A", "B", "C", "D"] do
    for minimum in List.range 11 do
      let args := (id, Int.ofNat minimum, ())
      let outcomes := [← runRead checkDemand args, ← runRead checkOrder args, ← runRead review args]
      IO.println (Lean.Json.mkObj [("args", encode DemandFilter args),
        ("outcomes", Lean.toJson outcomes), ("picks", ← tracePicks id (Int.ofNat minimum))]).compress
