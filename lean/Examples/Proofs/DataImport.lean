import Examples.Shared.LocalInfra

/-! Import source names refer to document arrays. Row names only exist
inside one projection or one lookup, even when shapes happen to agree. -/
open Cohesive Cohesive.Storage Benchmark
open scoped Cohesive.RelationSyntax

namespace DataImportTests

private abbrev Sale := shape { number : text }
private abbrev Item := shape { code : text, count : integer }

-- Each dependency contributes one catalog slot, even when selected twice.
private def repeated := dataImport {
  sources {
    lines : collection ReservationInput
    items : collection Item
  }
  seed Reservation from lines as x {
    id := x.id, orderId := x.orderId,
    sku := lookup p in items where p.code == x.sku expect exactlyOne select p.code,
    quantity := lookup p in items where p.code == x.sku
      expect atMostOne select p.count otherwise x.quantity,
    released := false
  }
}

example : repeated.map Import.catalog = [shape { items : collection Item }] := rfl

/-- error: duplicate import source 'sales' -/
#guard_msgs in
example : List Import := dataImport {
  sources { sales : collection Sale, sales : collection Sale }
  seed Order from sales
}

/-- error: unknown import source 'missing' -/
#guard_msgs in
example : List Import := dataImport {
  sources { sales : collection Sale }
  seed Order from missing
}

/-- error: source already mapped 'sales' -/
#guard_msgs in
example : List Import := dataImport {
  sources { sales : collection (importShape Order) }
  seed Order from sales
  seed Order from sales
}

/-- error: unused import source 'extra' -/
#guard_msgs in
example : List Import := dataImport {
  sources { sales : collection (importShape Order), extra : collection Item }
  seed Order from sales
}

/-- error: unknown import source 'items' -/
#guard_msgs in
example : List Import := dataImport {
  sources { sales : collection Sale }
  seed Order from sales as s {
    id := s.number
    status := lookup i in items where i.code == s.number expect exactlyOne select .draft
  }
}

/-- error: duplicate row binding -/
#guard_msgs in
example : List Import := dataImport {
  sources { sales : collection Sale }
  seed Order from sales as s {
    id := s.number
    status := lookup s in sales where true expect exactlyOne select .draft
  }
}

/-- error: row 'i' is not in scope -/
#guard_msgs in
example : List Import := dataImport {
  sources { items : collection Item }
  seed InventoryItem from items as x {
    sku := x.code
    available := lookup i in items where i.code == x.code
      expect atMostOne select i.count otherwise i.count
  }
}

-- A copy requires the exact input shape. Bad paths and incomplete or
-- mistyped projections fail during elaboration, before deployment.
example : True := by
  fail_if_success
    let _ := dataImport { sources { sales : collection Sale } seed Order from sales }
  fail_if_success
    let _ := dataImport {
      sources { sales : collection Sale }
      seed Order from sales as s { id := s.bad, status := .draft }
    }
  fail_if_success
    let _ := dataImport {
      sources { sales : collection Sale }
      seed Order from sales as s { id := s.number }
    }
  fail_if_success
    let _ := dataImport {
      sources { sales : collection Sale, items : collection Item }
      seed Order from sales as s {
        id := s.number
        status := lookup i in items where s.number == i.count expect exactlyOne select .draft
      }
    }
  trivial

private def changes := dataImport {
  sources {
    sales : collection Sale
    items : collection Item
  }
  insert Order from sales as s { id := s.number, status := .draft }
  upsert InventoryItem from items as x {
    sku := x.code
    available := lookup i in items where i.code == x.code
      expect exactlyOne select i.count
  }
}

#guard (planImports service changes.reverse).toOption.any fun plans =>
  plans.map ImportPlan.mode == [.insert, .upsert]
#guard (planImports service (changes.take 1)).toOption.isSome
#guard (planImports service (changes ++ changes)).toOption.isNone
#guard (planImports service (changes ++ fulfillmentImport)).toOption.isNone

/-- error: expected seed, insert or upsert -/
#guard_msgs in
example : List Import := dataImport {
  sources { sales : collection (importShape Order) }
  update Order from sales
}

private def calls (op : Portable.Command (.declared InventoryItem) Adjustment
    [StockReserved, StockDepleted] (enumeration ReserveResult)) := dataImport {
  sources { lines : collection ReservationInput }
  invoke op from lines as line on line.sku occurrence line.id {
    quantity := line.quantity
  }
}

#guard (planImports service (calls takeStock)).toOption.any fun plans =>
  plans.map ImportPlan.mode == [.invoke ⟨⟨takeStock.id, takeStock.revision⟩, ["sku"], ["id"]⟩]
#guard (planImports service (calls { takeStock with revision := 99 })).toOption.isNone
#guard (planImports service (calls { takeStock with id := "missing" })).toOption.isNone
#guard (planImports service (calls takeStock ++ changes.take 1)).toOption.isNone

-- Reusing the ID and revision cannot substitute a different decision.
open scoped Cohesive.TransitionSyntax in
private def altered : Portable.Transition InventoryItem Adjustment ReserveResult
    [StockReserved, StockDepleted] :=
  transition "fulfillment/reserve" 2 fun _item _cmd => do
    return .insufficient

#guard (planImports service (calls altered)).toOption.isNone

example : True := by
  fail_if_success
    let _ := dataImport {
      sources { lines : collection ReservationInput }
      invoke takeStock from lines as x on x.quantity occurrence x.id { quantity := x.quantity }
    }
  fail_if_success
    let _ := dataImport {
      sources { lines : collection ReservationInput }
      invoke takeStock from lines as x on x.sku occurrence x.quantity { quantity := x.quantity }
    }
  fail_if_success
    let _ := dataImport {
      sources { lines : collection ReservationInput }
      invoke takeStock from lines as x on x.sku occurrence x.id { available := x.quantity }
    }
  trivial

end DataImportTests
