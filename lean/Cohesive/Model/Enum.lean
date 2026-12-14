import Std

namespace Cohesive

/-- A closed set of stable case IDs with its canonical JSON text encoding.
List positions are local to this schema and never persisted as case identities. -/
structure EnumSchema where
  /-- Stable catalog key shared by all fields using this enum. -/
  id : String
  /-- Positive revision of the complete set of IDs and wire tokens. -/
  revision : Nat
  /-- Pairs of semantic ID and JSON token in declaration order. -/
  cases : List (String × String)
  /-- Require a name, a positive revision and a nonempty list of nonempty ID/token pairs. -/
  valid : id ≠ "" ∧ revision > 0 ∧ cases ≠ [] ∧
    cases.all (fun (key, wire) => !key.isEmpty && !wire.isEmpty) = true
  /-- Ensure each name used in Lean resolves to one case. -/
  uniqueIds : (cases.map Prod.fst).Nodup
  /-- Ensure a JSON token decodes unambiguously. -/
  uniqueTokens : (cases.map Prod.snd).Nodup
  deriving DecidableEq, Repr

/-- The schema parameter distinguishes even enums with identical member lists. -/
structure Case (e : EnumSchema) where
  /-- Position within this exact schema. Use `Case.wire` at the JSON boundary. -/
  index : Fin e.cases.length
  deriving DecidableEq, Hashable, Repr

/-- Semantic name used by declarations and portable outcome tables. -/
def Case.id {e : EnumSchema} (c : Case e) := (e.cases.get c.index).1
/-- Canonical string sent to clients. It may differ from the semantic name. -/
def Case.wire {e : EnumSchema} (c : Case e) := (e.cases.get c.index).2

/-- Resolve a semantic ID with compile-time evidence of membership. -/
def EnumSchema.member (e : EnumSchema) (key : String)
    (known : key ∈ e.cases.map Prod.fst := by decide) : Case e :=
  ⟨⟨(e.cases.map Prod.fst).idxOf key, by simpa using List.idxOf_lt_length_of_mem known⟩⟩

theorem EnumSchema.member_id (e : EnumSchema) (c : Case e) :
    e.member c.id (List.mem_map.mpr ⟨_, List.get_mem _ c.index, rfl⟩) = c := by
  obtain ⟨⟨i, hi⟩⟩ := c
  have h := e.uniqueIds.idxOf_getElem i (by simpa using hi)
  simp only [List.getElem_map] at h
  simp [member, Case.id, h]

/-- Unknown wire values never create an out-of-contract case. -/
def EnumSchema.decode (e : EnumSchema) (token : String) : Except String (Case e) :=
  let i := (e.cases.map Prod.snd).idxOf token
  if h : i < e.cases.length then .ok ⟨⟨i, h⟩⟩
  else .error s!"{e.id}@{e.revision}: unknown enum value '{token}'"

theorem EnumSchema.decode_wire (e : EnumSchema) (c : Case e) :
    e.decode c.wire = .ok c := by
  obtain ⟨⟨i, hi⟩⟩ := c
  have h := e.uniqueTokens.idxOf_getElem i (by simpa using hi)
  simp only [List.getElem_map] at h
  simp [decode, Case.wire, h, hi]

end Cohesive
