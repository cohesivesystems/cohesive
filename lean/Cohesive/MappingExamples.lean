import Cohesive.Json
import Cohesive.RelationSyntax
import Cohesive.ShapeSyntax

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

-- Specialize the general independence proof to trips with arbitrary permit snapshots.
open scoped ExpressionSyntax in
theorem trips_independent (trips : List (Record Run)) (a b : List (Record Permit))
    (drivers : List (Record Driver)) :
    let dst : Path Profile (collection RunDto) := path% Runs
    (profiles.applyAll (trips, a, ()) drivers).map dst.read =
      (profiles.applyAll (trips, b, ()) drivers).map dst.read := by
  intro dst
  exact profiles.batch_independent (dst := dst) (rel := (path% Trips : Path Catalog (collection Run)))
    (trips, a, ()) rfl (trips, b, ()) rfl drivers

private def permits : List (Record Permit) := [(7, 6, ()), (9, 3, ()), (7, 2, ())]
private def adaProfile : Record Profile :=
  (7, [(6, ()), (2, ())], [("Z", 10, ()), ("A", 10, ()), ("Z", 10, ())], ())

-- Two permits and three trips remain independent. Repeated sources remain repeated.
example : profiles.applyAll (runs, permits, ()) [ada, maxDriver, ada] =
    [adaProfile, (9, [(3, ())], [], ()), adaProfile] := rfl

example : profiles.apply (runs, [], ()) ada = (7, [], adaProfile.2.2.1, ()) := rfl
example : profiles.apply ([], [], ()) ada = (7, [], [], ()) := rfl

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

end Cohesive.Examples.Fleet
