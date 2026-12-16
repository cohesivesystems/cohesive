import Examples.Inventory

open Cohesive

/-- Reserving a positive quantity no greater than stock decrements just this row. -/
theorem reserve_exact (sku part : String) (n q : Int) (pos : 1 ≤ q) (enough : q ≤ n) :
    inventory.action.decide (sku, part, n, ()) (reserve, q, ()) =
      .ok ⟨(sku, part, n - q, ()), [(part, sku, reserve, q, ())], StockOutcome.member "reserved"⟩ := by
  simp [inventory, Transition.decide, Expr.eval, Path.read, Scalar.equal, pos, enough,
    List.find?, Body.run, Path.write, reserve]

/-- Insufficient or nonpositive reserves cannot produce a candidate. -/
theorem reserve_preserves (sku part : String) (n q : Int) (initial : 0 ≤ n ∧ n ≤ maxStock) :
    match inventory.action.decide (sku, part, n, ()) (reserve, q, ()) with
    | .error _ => True
    | .ok result => 0 ≤ result.after.2.2.1 ∧ result.after.2.2.1 ≤ maxStock := by
  by_cases pos : 1 ≤ q
  · by_cases enough : q ≤ n
    · rw [reserve_exact sku part n q pos enough]
      change 0 ≤ n - q ∧ n - q ≤ maxStock
      omega
    · simp [inventory, Transition.decide, Expr.eval, Path.read, Scalar.equal, pos, enough,
        List.find?, reserve, show StockChange.member "reserve" ≠ StockChange.member "release" by decide]
  · simp [inventory, Transition.decide, Expr.eval, Path.read, pos]

/-- A positive release within capacity increments exactly once. -/
theorem release_exact (sku part : String) (n q : Int) (pos : 1 ≤ q) (room : q ≤ maxStock - n) :
    inventory.action.decide (sku, part, n, ()) (release, q, ()) =
      .ok ⟨(sku, part, n + q, ()), [(part, sku, release, q, ())], StockOutcome.member "released"⟩ := by
  simp [inventory, Transition.decide, Expr.eval, Path.read, Scalar.equal, pos, room,
    List.find?, Body.run, Path.write, release, show StockChange.member "release" ≠ StockChange.member "reserve" by decide]

/-- Every successful release preserves the bounds, including at capacity. -/
theorem release_preserves (sku part : String) (n q : Int) (initial : 0 ≤ n ∧ n ≤ maxStock) :
    match inventory.action.decide (sku, part, n, ()) (release, q, ()) with
    | .error _ => True
    | .ok result => 0 ≤ result.after.2.2.1 ∧ result.after.2.2.1 ≤ maxStock := by
  by_cases pos : 1 ≤ q
  · by_cases room : q ≤ maxStock - n
    · rw [release_exact sku part n q pos room]
      change 0 ≤ n + q ∧ n + q ≤ maxStock
      omega
    · simp [inventory, Transition.decide, Expr.eval, Path.read, Scalar.equal, pos, room,
        List.find?, release, show StockChange.member "release" ≠ StockChange.member "reserve" by decide]
  · simp [inventory, Transition.decide, Expr.eval, Path.read, pos]

/-- Immediate compensation on the same row with the same quantity restores the entire
snapshot. This assumes a single release and no intervening update. -/
theorem compensate (sku part : String) (n q : Int) (capacity : n ≤ maxStock)
    (pos : 1 ≤ q) (enough : q ≤ n) :
    (do
      let reserved ← inventory.action.decide (sku, part, n, ()) (reserve, q, ())
      let released ← inventory.action.decide reserved.after (release, q, ())
      pure released.after) = Except.ok (sku, part, n, ()) := by
  rw [reserve_exact sku part n q pos enough]
  simp only [bind, Except.bind, release_exact sku part (n - q) q pos (by omega), Int.sub_add_cancel]
  rfl

open Cohesive.Portable

-- Static failures belong at the declaration, before export or Rust admission.
example : True := by
  let _ : Get InventoryItem := { query := availableStock, partition := "a-1", path := "/stock/{id}" }
  fail_if_success
    let _ : Get InventoryItem := { query := availableStock, partition := "", path := "/stock/{id}" }
  fail_if_success
    let _ : Get InventoryItem := { query := availableStock, partition := "a/b", path := "/stock/{id}" }
  fail_if_success
    let _ : Get InventoryItem := { query := availableStock, partition := "a", path := "/stock" }
  fail_if_success
    let _ : Get InventoryItem := { query := availableStock, partition := "a", path := "/../{id}" }
  fail_if_success
    let _ : Get InventoryItem := { query := availableStock, partition := "a", path := "/{id}/{id}" }
  fail_if_success
    let _ : Get InventoryItem := { query := availableStock, partition := "a", path := "/{partition}/{id}" }
  fail_if_success
    let _ : IR.PointRead InventoryItem := { availableStock with id := "" }
  fail_if_success
    let _ : IR.PointRead InventoryItem := { availableStock with revision := 0 }
  trivial
