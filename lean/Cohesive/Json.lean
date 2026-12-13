import Cohesive.Core
import Lean.Data.Json

namespace Cohesive
open Lean (Json)

private abbrev Fields := Std.TreeMap.Raw String Json

mutual
  private def encodeValue : (k : Contract) → Value k → Json
    | .scalar .integer, v => .num ⟨v, 0⟩
    | .scalar .flag, v => .bool v
    | .scalar .text, v => .str v
    | .object s, r => .obj (encodeFields s r)

  private def encodeFields : (s : Shape) → Record s → Fields
    | .nil, _ => .empty
    | .field n k tail, (v, rest) => (encodeFields tail rest).insert n (encodeValue k v)
end

/-- Encode a record as a JSON object. Lossless for recursively unique field names. -/
def encode (s : Shape) (r : Record s) : Json := .obj (encodeFields s r)

mutual
  private def decodeValue : (k : Contract) → Json → Except String (Value k)
    | .scalar .integer, j => j.getInt?
    | .scalar .flag, j => j.getBool?
    | .scalar .text, j => j.getStr?
    | .object s, j => j.getObj?.bind (decodeFields s)

  private def decodeFields : (s : Shape) → Fields → Except String (Record s)
    | .nil, _ => .ok ()
    | .field n k tail, fields => do
      let some j := fields[n]? | throw s!"missing field '{n}'"
      let v ← (decodeValue k j).mapError fun err => s!"{n}: {err}"
      return (v, ← decodeFields tail fields)
end

/-- All fields are required. Unknown keys are ignored at each object boundary. -/
def decode (s : Shape) (j : Json) : Except String (Record s) :=
  j.getObj?.bind (decodeFields s)

private theorem fields_wf : ∀ (s : Shape) (r : Record s), (encodeFields s r).WF
  | .nil, _ => .empty
  | .field _ _ tail, (_, rest) => (fields_wf tail rest).insert

-- A tail is decoded from the entire object, including earlier sibling keys.
-- Only agreement on the tail's own keys is needed.
private theorem decode_agree (s : Shape) (r : Record s) (wf : s.WellFormed)
    (fields : Fields) (agree : ∀ n ∈ s.names, fields[n]? = (encodeFields s r)[n]?) :
    decodeFields s fields = .ok r := by
  match s, r with
  | .nil, () => rfl
  | .field n k tail, (v, rest) =>
    rw [Shape.WellFormed.eq_def] at wf
    obtain ⟨fresh, tailWF, childWF⟩ := wf
    have head := agree n (by simp [Shape.names])
    rw [encodeFields, Std.TreeMap.Raw.getElem?_insert (fields_wf tail rest), ite_eq_left (by simp)] at head
    have restOk := decode_agree tail rest tailWF fields (by
      intro m hm
      have ne : compare n m ≠ .eq := fun h =>
        fresh ((Std.LawfulEqCmp.eq_of_compare h).symm ▸ hm)
      rw [agree m (by simp [Shape.names, hm]), encodeFields,
        Std.TreeMap.Raw.getElem?_insert (fields_wf tail rest), ite_eq_right ne])
    have valueOk : decodeValue k (encodeValue k v) = .ok v := by
      cases k with
      | scalar a => cases a <;> rfl
      | object child =>
        exact decode_agree child v childWF (encodeFields child v) (fun _ _ => rfl)
    simp [decodeFields, head, valueOk, restOk, Except.mapError, bind, Except.bind]
    rfl
termination_by sizeOf s

/-- Round trip at the JSON value boundary, for every depth and field order. -/
theorem decode_encode (s : Shape) (r : Record s) (wf : s.WellFormed) :
    decode s (encode s r) = .ok r :=
  decode_agree s r wf (encodeFields s r) (fun _ _ => rfl)

end Cohesive
