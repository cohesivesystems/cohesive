import Cohesive.Portable

/-! One middle stop keeps the example in the flat portable profile.
Both insertion policies use the same single-responder routing contract. -/
open Cohesive Cohesive.Portable
open scoped Cohesive.Entity Cohesive.TransitionSyntax Cohesive.ExpressionSyntax
namespace Freight

def Load := entitySchema "freight/load" 1 {
  id : text, partition : text, origin : text, destination : text, middle : text,
  routeRevision : integer, pending : flag, meters : integer, rateMills : integer, problem : text
} identifiedBy id partitionedBy partition

def Insert := shape { stop : text, routeRevision : integer }
def Outcome := enum "freight/result" 1 {
  inserted, applied, failed, superseded
}
def StopInserted := event "freight/stop-inserted" 1 { loadId : text, stop : text }

def CalculateDistance := request "routing/calculate-distance" 1 {
  input := shape { origin : text, middle : text, destination : text },
  output := shape { meters : integer },
  errors := shape { reason : text }
}

def Distance := shape { routeRevision : integer, meters : integer }
def Failure := shape { routeRevision : integer, reason : text }

-- Illustrative tariff in thousandths of a dollar. Add one mill per meter.
abbrev baseMills : Int := 150000
abbrev maxMeters : Int := 50000000

def invariant : Expr Load.schema.shape .nil flag :=
  transitionExpr% 0 <= entity.meters && 0 <= entity.rateMills

def applyDistance : Transition Load Distance Outcome :=
  transition "freight/apply" 1 fun load cmd => do
    require load.pending && load.routeRevision == cmd.routeRevision else .superseded
    set pending := false
    if 0 <= cmd.meters && cmd.meters <= maxMeters then {
      set meters := cmd.meters
      set rateMills := baseMills + cmd.meters
      return .applied
    } else {
      set problem := "invalid distance"
      return .failed
    }

def distanceFailed : Transition Load Failure Outcome :=
  transition "freight/failed" 1 fun load cmd => do
    require load.pending && load.routeRevision == cmd.routeRevision else .superseded
    set problem := cmd.reason
    set pending := false
    return .failed

-- Commit and publish now. Capture the route revision for BOTH reply paths.
def insertStop : Transition Load Insert Outcome
    (publishes := [StopInserted]) (requests := [CalculateDistance]) :=
  transition "freight/insert" 1 fun load cmd => do
    require (cmd.routeRevision <= load.routeRevision) == false else .superseded
    set middle := cmd.stop
    set routeRevision := cmd.routeRevision
    set pending := true
    set meters := 0
    set rateMills := 0
    set problem := ""
    publish StopInserted { loadId := load.id, stop := cmd.stop }
    request CalculateDistance {
      origin := load.origin, middle := cmd.stop, destination := load.destination
    } reply to applyDistance {
      routeRevision := cmd.routeRevision, meters := reply.meters
    } on failure distanceFailed {
      routeRevision := cmd.routeRevision, reason := error.reason
    }
    return .inserted

-- Suspend before committing. A failed calculation leaves the load untouched.
def insertMeasured : Transition Load Insert Outcome
    (publishes := [StopInserted]) (requests := [CalculateDistance]) :=
  transition "freight/insert-measured" 1 fun load cmd => do
    require (cmd.routeRevision <= load.routeRevision) == false else .superseded
    let distance ← request CalculateDistance {
      origin := load.origin, middle := cmd.stop, destination := load.destination
    } else .failed
    require 0 <= distance.meters && distance.meters <= maxMeters else .failed
    set middle := cmd.stop
    set routeRevision := cmd.routeRevision
    set meters := distance.meters
    set rateMills := baseMills + distance.meters
    set pending := false
    set problem := ""
    publish StopInserted { loadId := load.id, stop := cmd.stop }
    return .inserted

def seed : Record Load.schema.shape :=
  row{ id := "L1", partition := "west", origin := "SEA", destination := "PDX",
       middle := "", routeRevision := 0, pending := false, meters := 0, rateMills := 0, problem := "" }

end Freight
