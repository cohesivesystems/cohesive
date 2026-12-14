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
private def observe : Workflow.Step → Except String Bool
  | .someRows (db := db) q partition args => do
    let rows ← decode db.snapshotShape (encode sources.snapshotShape withItems.rows)
    let result ← (q.plan.eval ⟨rows⟩ partition args).mapError (fun e => reprStr e)
    return !result.isEmpty
  | _ => throw "unexpected local entity access"

-- Emit actual Lean workflow observations for the HTTP differential test.
#eval do
  for id in ["A", "B", "C", "D"] do
    for minimum in List.range 11 do
      let args := (id, Int.ofNat minimum, ())
      let outcomes ← [checkDemand, checkOrder].mapM fun (w : Workflow DemandFilter DemandStatus) => do
        let result ← IO.ofExcept (w.run reads.partition args observe)
        pure result.outcome.wire
      IO.println (Lean.Json.mkObj [("args", encode DemandFilter args),
        ("outcomes", Lean.toJson outcomes)]).compress
