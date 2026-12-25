import Cohesive.Portable

/-! Executable codec vectors, including wire widths and inferred query layouts.
The Rust tests consume this output without a Lean runtime dependency. -/
open Cohesive Cohesive.Portable
open Lean (Json toJson)

private def phase := enum "example/phase" 18446744073709551615 {
  openCase => "Ouvert", closedCase => "Fermé"
}

private def limits : Refinement where
  id := "a/limits"
  revision := 18446744073709551615
  bounds := .range (-9223372036854775808) 9223372036854775807
  code := "quantity.range"
  message := "Outside the signed range."

private def note : Refinement where
  id := "b/note"
  revision := 2
  bounds := .length 0 4294967295
  code := "note.length"
  message := "Limit in UTF-16 units."

def main : IO Unit := do
  let line := shape { sku : text, phase : enumeration phase }
  let (item, enums) ← IO.ofExcept ((Wire.fields false line).run {})
  let command : Wire.Layout := [("quantity", .integer), ("note", .text),
    ("enabled", .flag), ("lines", .collection item)]
  let inferred : Wire.Layout := [("joined", .optional item), ("selected", .object item)]
  let checks : Wire.Refinements := ⟨[limits, note], [], [("quantity", limits.id), ("note", note.id)]⟩
  let root : Wire.Entity := ⟨"order", 3, [("id", .text), ("scope", .text), ("sku", .text)], "id", "scope"⟩
  let target : Wire.Entity := ⟨"stock", 7, ("scope", .text) :: item, "sku", "scope"⟩
  let domain : Wire.Domain := ⟨[root, target], [⟨"sku", target.id, target.revision⟩]⟩
  let read : Wire.Read := ⟨"order/item", 4, root.id, root.revision, [("item", "sku")], none⟩
  IO.println (Json.mkObj [("enums", Wire.enumCatalog enums), ("command", toJson command),
    ("inferred", toJson inferred), ("checks", toJson checks), ("domain", toJson domain),
    ("read", toJson read)]).compress
