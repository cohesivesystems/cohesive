import Cohesive.Infra
import Cohesive.Syntax.Relation
import Cohesive.Relations.Rooted

/-!
# Select capability observations for one deployment and two time coordinates

This is a reference case for the shared relational language. The PostgreSQL
profile still owns all conjunctive premises and residual assumptions.
The fixture supplies immutable positive observations. A correction closes
the previous transaction interval. Missing observations fail qualification.
-/
namespace Cohesive.Examples.CapabilityEvidence
open scoped Cohesive.RelationSyntax
open Cohesive.Infra

def Request := shape {
  id : text, variant : text, revision : text, validAt : integer, knownAt : integer
}

def Observation := shape {
  witness : text, variant : text, revision : text, token : text,
  validFrom : integer, validUntil : integer, recordedFrom : integer, recordedUntil : integer
}

def Snapshot := shape { requests : .collection Request, evidence : .collection Observation }
def Witness := shape { id : text, token : text }
def Support := shape { request : text, witnesses : .collection Witness }

-- Explicit discrete half-open intervals. No current clock or ambient deployment.
def supporting : Rooted.Relation Snapshot Support := relation Snapshot {
  from r in requests key r.id
  select {
    request := r.id,
    witnesses := collect {
      from e in evidence
      where e.variant == r.variant && e.revision == r.revision &&
            e.validFrom <= r.validAt && r.validAt + 1 <= e.validUntil &&
            e.recordedFrom <= r.knownAt && r.knownAt + 1 <= e.recordedUntil
      select { id := e.witness, token := e.token }
    }
  }
}

-- Reuse the exact profile vocabulary instead of defining new check spellings.
private def token (check : Check) := (Lean.toJson check).compress

private def observation (id : String) (check : Check) (variant := "primary") (revision := "v1")
    (start := 0) (stop := 100) (recorded := 0) (knownUntil := 100) : Record Observation :=
  (id, variant, revision, token check, start, stop, recorded, knownUntil, ())

private def history : List (Record Observation) := [
  observation "pinned" .deploymentPin,
  observation "writable" .writable,
  observation "other" .transactionLocks (variant := "replica"),
  observation "new" .transactionLocks (revision := "v2"),
  observation "original" .transactionLocks (knownUntil := 20),
  observation "correction" .transactionLocks (start := 4) (stop := 10) (recorded := 20)
]

private def checks (validAt knownAt : Int) : Except String (List Check) := do
  let request : Record Request := ("test", "primary", "v1", validAt, knownAt, ())
  let [(_, witnesses, ())] ← supporting.eval ([request], history, ()) | throw "missing request"
  let seen := fun check => witnesses.any fun witness => witness.2.1 == token check
  let some decision := assess seen .«serialized-commands» | throw "unsupported requirement"
  return decision.missing

-- The same valid time qualifies before the correction and fails afterwards.
#guard checks 10 19 matches .ok []
#guard checks 10 20 matches .ok [.transactionLocks]
#guard checks 3 20 matches .ok [.transactionLocks]
#guard checks 4 20 matches .ok []
#guard checks 9 20 matches .ok []
#guard checks 10 100 matches .ok [.deploymentPin, .writable, .transactionLocks]

-- The rooted Rust profile must reject this richer correlation.
#guard supporting.mapping "infra/observations" 1 "fixture" matches .error _

end Cohesive.Examples.CapabilityEvidence
