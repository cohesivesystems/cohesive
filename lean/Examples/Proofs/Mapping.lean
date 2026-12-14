import Cohesive.Relations.Parallel
import Cohesive.Model.Json
import Cohesive.Syntax.Relation
import Cohesive.Syntax.Shape

namespace Cohesive.Examples.Fleet
open scoped Cohesive.RelationSyntax

abbrev Driver := shape { Id : integer, CarrierId : integer }
abbrev Carrier := shape { Id : integer, Name : text }
abbrev Label := shape { DriverId : integer, CarrierName : text }
abbrev Details := shape { Id : integer, Company : object Carrier }

abbrev Flat := shape { DriverId : integer, CarrierId : integer, CarrierName : text }

def toDetails : Mapping Flat Details := mapping {
  Id := source.DriverId,
  Company := { Id := source.CarrierId, Name := source.CarrierName }
}

def toLabel : Mapping Details Label := mapping {
  DriverId := source.Id,
  CarrierName := source.Company.Name
}

def withCarrier : Enrichment Driver Carrier Details := enrichment {
  on source.CarrierId == lookup.Id
  expect exactlyOne
  select { Id := source.Id, Company := { Id := lookup.Id, Name := lookup.Name } }
}

def withLabel : Enrichment Driver Carrier Label := enrichment {
  on source.CarrierId == lookup.Id
  expect atMostOne
  select { DriverId := source.Id, CarrierName := lookup.Name }
  otherwise { DriverId := source.Id, CarrierName := "unassigned" }
}

def ada : Record Driver := (7, 10, ())
def maxDriver : Record Driver := (9, 20, ())
def acme : Record Carrier := (10, "Acme", ())

example : (toDetails.compose toLabel).apply (7, 10, "Acme", ()) = (7, "Acme", ()) := rfl
example : (toLabel.over (toDetails.over (Query.scan (db := Flat)))).eval
    [(7, 10, "Acme", ()), (7, 20, "Acme", ())] =
    [(7, "Acme", ()), (7, "Acme", ())] := rfl
example : (Mapping.identity Details).apply (7, acme, ()) = (7, acme, ()) := rfl
example : (withCarrier.compose toLabel).applyAll [acme] [ada, ada] =
    .ok [(7, "Acme", ()), (7, "Acme", ())] := rfl
example : withCarrier.applyAll [acme] [ada, maxDriver] = .error (1, .missing) := rfl
example : withLabel.applyAll [acme] [maxDriver, ada] =
    .ok [(9, "unassigned", ()), (7, "Acme", ())] := rfl
example : withLabel.applyAll [acme, acme] [ada] = .error (0, .ambiguous) := rfl
example : withCarrier.applyAll [acme, acme] [ada] = .error (0, .ambiguous) := rfl
example : withCarrier.applyAll [] [] = .ok [] := rfl

/-- error: expected source.field -/
#guard_msgs in
example : Mapping Driver Label := mapping { DriverId := source.Id, CarrierName := lookup.Name }

/-- error: expected source.field -/
#guard_msgs in
example : Enrichment Driver Carrier Label := enrichment {
  on source.CarrierId == lookup.Id
  expect atMostOne
  select { DriverId := source.Id, CarrierName := lookup.Name }
  otherwise { DriverId := source.Id, CarrierName := lookup.Name }
}

abbrev Run := shape { DriverId : integer, Code : text }
abbrev RunDto := shape { Code : text, Carrier : integer }
abbrev Schedule := shape { DriverId : integer, Runs : collection RunDto, Assigned : flag }

def schedules : CollectionEnrichment Driver Run Schedule := enrichment {
  on source.Id == lookup.DriverId
  expect many
  select {
    DriverId := source.Id,
    Runs := collect { Code := lookup.Code, Carrier := source.CarrierId },
    Assigned := true
  }
}

private def runs : List (Record Run) :=
  [(7, "Z", ()), (3, "X", ()), (7, "A", ()), (7, "Z", ())]

private def schedule : Record Schedule :=
  (7, [("Z", 10, ()), ("A", 10, ()), ("Z", 10, ())], true, ())

example : schedules.applyAll runs [ada, maxDriver, ada] =
    [schedule, (9, [], true, ()), schedule] := rfl

example : schedules.applyAll [] [ada] = [(7, [], true, ())] := rfl
example : schedules.applyAll runs [] = [] := rfl

example (dto : Record Schedule) : decode Schedule (encode Schedule dto) = .ok dto :=
  decode_encode Schedule dto (by simp [Shape.WellFormed, Shape.names])

#guard match Lean.Json.parse (encode Schedule schedule).compress >>= decode Schedule with
  | .ok dto => dto == schedule
  | .error _ => false

#guard match decode Schedule ((encode Schedule schedule).setObjVal! "Runs"
    (.arr #[encode RunDto ("Z", 10, ()), .null])) with
  | .error err => err.startsWith "Runs: [1]:"
  | .ok _ => false

/-- error: expected source.field -/
#guard_msgs in
example : CollectionEnrichment Driver Run Schedule := enrichment {
  on source.Id == lookup.DriverId
  expect many
  select {
    DriverId := lookup.DriverId,
    Runs := collect { Code := lookup.Code, Carrier := source.CarrierId },
    Assigned := true
  }
}

/-- error: expected a collected field -/
#guard_msgs in
example : CollectionEnrichment Driver Run Label := enrichment {
  on source.Id == lookup.DriverId
  expect many
  select { DriverId := source.Id, CarrierName := "none" }
}

abbrev Permit := shape { Owner : integer, Zone : integer }
abbrev PermitDto := shape { Zone : integer }
abbrev Catalog := shape { Trips : collection Run, Permits : collection Permit }
abbrev Profile := shape {
  DriverId : integer, Zones : collection PermitDto, Runs : collection RunDto
}

-- The output field order deliberately differs from the catalog order.
def profiles : MultiEnrichment Driver Catalog Profile := enrichment {
  select {
    DriverId := source.Id,
    Zones := collect from Permits on source.Id == lookup.Owner
      select { Zone := lookup.Zone },
    Runs := collect from Trips on source.Id == lookup.DriverId
      select { Code := lookup.Code, Carrier := source.CarrierId }
  }
}

-- A collection-only definition always succeeds for arbitrary input lists.
theorem profiles_total (db : Record Catalog) (drivers : List (Record Driver)) :
    ∃ ys, profiles.applyAll db drivers = .ok ys := by
  rw [MultiEnrichment.total_iff]
  intro x _
  simp [profiles, MultiEnrichment.Valid, MultiEnrichment.fieldValid]

-- Specialize the general independence proof to trips with arbitrary permit snapshots.
open scoped ExpressionSyntax in
theorem trips_independent (trips : List (Record Run)) (a b : List (Record Permit))
    (drivers : List (Record Driver)) (left right : List (Record Profile))
    (ha : profiles.applyAll (trips, a, ()) drivers = .ok left)
    (hb : profiles.applyAll (trips, b, ()) drivers = .ok right) :
    let dst : Path Profile (collection RunDto) := path% Runs
    left.map dst.read = right.map dst.read := by
  intro dst
  exact profiles.batch_independent (trips, a, ()) (trips, b, ()) dst rfl ha hb

private def permits : List (Record Permit) := [(7, 6, ()), (9, 3, ()), (7, 2, ())]
private def adaProfile : Record Profile :=
  (7, [(6, ()), (2, ())], [("Z", 10, ()), ("A", 10, ()), ("Z", 10, ())], ())

-- Two permits and three trips remain independent. Repeated sources remain repeated.
example : profiles.applyAll (runs, permits, ()) [ada, maxDriver, ada] =
    .ok [adaProfile, (9, [(3, ())], [], ()), adaProfile] := rfl

example : profiles.apply (runs, [], ()) ada = .ok (7, [], adaProfile.2.2.1, ()) := rfl
example : profiles.apply ([], [], ()) ada = .ok (7, [], [], ()) := rfl

/-- error: unknown field 'Missing' -/
#guard_msgs in
example : MultiEnrichment Driver Catalog (shape { Zones : collection PermitDto }) :=
  enrichment { select {
    Zones := collect from Missing on true select { Zone := 0 }
  } }

/-- error: unknown field 'Zone' -/
#guard_msgs in
example : MultiEnrichment Driver Catalog (shape { Zones : collection PermitDto }) :=
  enrichment { select {
    Zones := collect from Trips on true select { Zone := lookup.Zone }
  } }

abbrev Directory := shape {
  Companies : collection Carrier, Permits : collection Permit, Trips : collection Run
}
abbrev Badge := shape {
  Id : integer, Company : object Carrier, Zone : integer, Runs : collection RunDto
}

def badges : MultiEnrichment Driver Directory Badge := enrichment {
  select {
    Id := source.Id,
    Company := lookup from Companies on source.CarrierId == lookup.Id
      expect exactlyOne select { Id := lookup.Id, Name := lookup.Name },
    Zone := lookup from Permits on source.Id == lookup.Owner
      expect atMostOne select lookup.Zone otherwise -1,
    Runs := lookup from Trips on source.Id == lookup.DriverId
      expect many select { Code := lookup.Code, Carrier := source.CarrierId }
  }
}

private def beta : Record Carrier := (20, "Beta", ())
private def directory : Record Directory := ([acme, beta], [(7, 6, ())], runs, ())
private def adaBadge : Record Badge := (7, acme, 6, schedule.2.1, ())

example : badges.applyAll directory [ada, maxDriver, ada] =
    .ok [adaBadge, (9, beta, -1, [], ()), adaBadge] := rfl
example : badges.applyAll directory [] = .ok [] := rfl
example : badges.applyAll ([acme], [], runs, ()) [ada, maxDriver] =
    .error (1, "Company", .missing) := rfl
-- Identical duplicate matches violate uniqueness. The earlier field wins.
example : badges.applyAll ([acme, acme], permits, runs, ()) [ada] =
    .error (0, "Company", .ambiguous) := rfl
example : badges.applyAll ([acme, beta], permits, runs, ()) [maxDriver, ada] =
    .error (1, "Zone", .ambiguous) := rfl

-- Optional fallback and collection order are both observable on the same DTO.
example : badges.apply ([acme], [], runs, ()) ada = .ok (7, acme, -1, schedule.2.1, ()) := rfl

open scoped ExpressionSyntax in
theorem company_name_independent (a b : Record Directory) (same : a.1 = b.1)
    (x : Record Driver) (y z : Record Badge)
    (ha : badges.apply a x = .ok y) (hb : badges.apply b x = .ok z) :
    y.2.1.2.1 = z.2.1.2.1 :=
  badges.independent a b (path% Company.Name : Path Badge text) same ha hb

/-- error: expected source.field -/
#guard_msgs in
example : MultiEnrichment Driver Directory PermitDto := enrichment {
  select {
    Zone := lookup from Permits on source.Id == lookup.Owner
      expect atMostOne select lookup.Zone otherwise lookup.Zone
  }
}

-- Execute the physical plan as well as checking its universal equivalence theorem.
private def indexedBadges := badges.prepare directory

#guard indexedBadges.access == [.hash .integer, .hash .integer, .hash .integer]
#guard match indexedBadges.runBatched [] 1 with
  | .ok [] => true
  | _ => false

-- Same trip key, different carrier. Share the bucket, never the projected result.
private def moved : Record Driver := (7, 20, ())
private def movedBadge : Record Badge :=
  (7, beta, 6, [("Z", 20, ()), ("A", 20, ()), ("Z", 20, ())], ())
#guard match indexedBadges.runBatched [ada, maxDriver, moved, ada, moved] 2 with
  | .ok ys => ys == [adaBadge, (9, beta, -1, [], ()), movedBadge, adaBadge, movedBadge]
  | _ => false

#guard match (badges.prepare ([acme], [], runs, ())).runBatched [ada, ada, maxDriver] 2 with
  | .error (2, "Company", .missing) => true
  | _ => false

-- A duplicate optional match at row 1 precedes a missing company at row 2.
#guard match (badges.prepare ([acme, beta], permits, runs, ())).runBatched
    [maxDriver, ada, (8, 99, ())] 1 with
  | .error (1, "Zone", .ambiguous) => true
  | _ => false

#guard match (badges.prepare ([acme, acme], permits, runs, ())).runBatched [ada] 9 with
  | .error (0, "Company", .ambiguous) => true
  | _ => false

#guard (schedules.prepare runs).mapBatched [ada, maxDriver, ada] 2 ==
  [schedule, (9, [], true, ()), schedule]
#guard match (withLabel.prepare [acme]).runBatched [maxDriver, ada] 1 with
  | .ok ys => ys == [(9, "unassigned", ()), (7, "Acme", ())]
  | _ => false

-- Nested parallelism with repeated sources, duplicate trips and a short final batch.
private def parallelBadges := badges.prepareParallel directory 3
#guard parallelBadges.access == indexedBadges.access
#guard match parallelBadges.runParallel [ada, maxDriver, moved, ada, moved] 2 3 with
  | .ok ys => ys == [adaBadge, (9, beta, -1, [], ()), movedBadge, adaBadge, movedBadge]
  | _ => false
#guard match parallelBadges.runParallel [] 1 4 with
  | .ok [] => true
  | _ => false

-- Both fields fail. Company precedes Zone even if the latter finishes first.
#guard match (badges.prepareParallel ([acme, acme], permits, runs, ()) 8).run ada with
  | .error ("Company", .ambiguous) => true
  | _ => false

-- An earlier row's Zone error outranks a later row's Company error.
private def competing := badges.prepareParallel ([acme, beta], permits, runs, ()) 2
#guard match competing.runParallel [maxDriver, ada, (8, 99, ())] 1 8 with
  | .error (1, "Zone", .ambiguous) => true
  | _ => false
#guard match (badges.prepareParallel ([acme], [], runs, ()) 1).runParallel
    [ada, ada, ada, ada, maxDriver] 2 2 with
  | .error (4, "Company", .missing) => true
  | _ => false

#guard (schedules.prepare runs).mapParallel [ada, maxDriver, ada] 1 2 ==
  [schedule, (9, [], true, ()), schedule]
#guard match (withLabel.prepare [acme]).runParallel [maxDriver, ada] 1 1 with
  | .ok ys => ys == [(9, "unassigned", ()), (7, "Acme", ())]
  | _ => false

-- The planner handles reversed nested text equality, Boolean keys and scan fallback.
private def nameProbe := Indexed.probe [acme, beta, acme]
  (s := Details) (.eq (.right (.next .here)) (.left (.down (.next .here) (.next .here))))
#guard nameProbe.access == [.hash .text]
#guard nameProbe.run (7, acme, ()) == [acme, acme]

private def flagProbe := Indexed.probe (l := Schedule) (s := Schedule)
  [schedule, (9, [], false, ())] (.eq (.left (.next (.next .here))) (.right (.next (.next .here))))
#guard flagProbe.access == [.hash .flag]
#guard flagProbe.run schedule == [schedule]

private def rangeProbe := Indexed.probe (s := Driver) [acme, beta]
  (.le (.left (.next .here)) (.right .here))
#guard rangeProbe.access == [.scan]
#guard rangeProbe.run maxDriver == [beta]

end Cohesive.Examples.Fleet
