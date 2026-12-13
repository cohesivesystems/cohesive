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

end Cohesive.Examples.Fleet
