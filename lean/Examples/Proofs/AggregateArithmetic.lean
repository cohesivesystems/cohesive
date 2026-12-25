import Std

/-!
Integer identities used in the PostgreSQL and SQLite aggregate renderers.
SQL signed integer division truncates toward zero. Lean's division by a
positive divisor rounds toward negative infinity. The SQL engines themselves
are checked separately with the differential fixtures.
-/
namespace AggregateArithmetic

private abbrev base : Int := 4294967296

private def corrected (x n : Int) := x.tdiv n - if x.tmod n < 0 then 1 else 0

/-- Subtracting one exactly for a negative remainder implements floor. -/
theorem corrected_eq (x n : Int) (pos : 0 < n) : corrected x n = x / n := by
  have lower := Int.emod_nonneg x (by omega : n ≠ 0)
  have upper := Int.emod_lt_of_pos x pos
  rw [Int.emod_eq_tmod] at lower upper
  rw [corrected, Int.ediv_eq_tdiv, Int.sign_eq_one_of_pos pos]
  by_cases hx : 0 ≤ x ∨ n ∣ x
  · simp only [ite_eq_left hx] at lower upper ⊢
    split <;> omega
  · simp only [ite_eq_right hx] at lower upper ⊢
    split <;> omega

/-- The two sums reconstruct the exact total, even if that total exceeds i64. -/
theorem limbs (xs : List Int) :
    (xs.map (·.tdiv base)).sum * base + (xs.map (·.tmod base)).sum = xs.sum := by
  induction xs with
  | nil => simp
  | cons x xs ih =>
    simp only [List.map_cons, List.sum_cons, Int.add_mul]
    have := Int.tdiv_mul_add_tmod x base
    omega

/-- Normalize the signed low part before the final range check. -/
theorem sum_contract (hi lo : Int) :
    let h := hi + corrected lo base
    let l := (lo.tmod base + base).tmod base
    h * base + l = hi * base + lo ∧
      ((-2147483648 ≤ h ∧ h ≤ 2147483647) ↔
        (-9223372036854775808 ≤ hi * base + lo ∧ hi * base + lo ≤ 9223372036854775807)) := by
  have a := Int.lt_tmod_of_pos lo (by decide : 0 < base)
  have b := Int.tmod_lt_of_pos lo (by decide : 0 < base)
  have c := Int.tdiv_mul_add_tmod lo base
  rw [Int.tmod_eq_emod_of_nonneg (by omega : 0 ≤ lo.tmod base + base)]
  simp only [corrected, base] at *
  split <;> omega

/-- Divide the high part before reconstructing the remaining numerator. -/
theorem mean_contract (hi lo n : Int) (pos : 0 < n) :
    hi.tdiv n * base + corrected (hi.tmod n * base + lo) n = (hi * base + lo) / n := by
  have decompose : hi * base + lo =
      hi.tdiv n * base * n + (hi.tmod n * base + lo) := by
    conv =>
      lhs
      lhs
      lhs
      rw [← Int.tdiv_mul_add_tmod hi n]
    rw [Int.add_mul]
    ac_rfl
  rw [corrected_eq _ _ pos, decompose, Int.mul_add_ediv_right _ _ (by omega : n ≠ 0)]

/-- The remainder numerator fits even at the conservative probe ceiling.
Each of the n low parts has magnitude strictly less than the base. -/
theorem remainder_fits (hi lo n : Int) (pos : 0 < n) (limit : n ≤ 1073741824)
    (bound : -n * base < lo ∧ lo < n * base) :
    -9223372036854775808 ≤ hi.tmod n * base + lo ∧
      hi.tmod n * base + lo ≤ 9223372036854775807 := by
  have := Int.lt_tmod_of_pos hi pos
  have := Int.tmod_lt_of_pos hi pos
  simp only [base] at *
  omega

end AggregateArithmetic
