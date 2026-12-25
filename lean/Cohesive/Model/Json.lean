import Cohesive.Model.Core
import Lean.Data.Json

namespace Cohesive
open Lean (Json)

private abbrev Fields := Std.TreeMap.Raw String Json

/-- Scalar wire format shared by required and nullable values. -/
def encodeScalar : (k : Scalar) → k.Val → Json
  | .integer, v => .num ⟨v, 0⟩
  | .flag, v => .bool v
  | .text, v => .str v
  | (.enumeration _), v => .str v.wire

private def decodeScalar : (k : Scalar) → Json → Except String k.Val
  | .integer, j => j.getInt?
  | .flag, j => j.getBool?
  | .text, j => j.getStr?
  | (.enumeration e), j => j.getStr?.bind e.decode

mutual
  /-- Encode a value under its exact contract, including enum wire tokens. -/
  def encodeValue : (k : Contract) → Value k → Json
    | .scalar k, v => encodeScalar k v
    | .nullable k, v => (v.map (encodeScalar k)).getD .null
    | .object s, r => .obj (encodeFields s r)
    | .optional _, none => .null
    | .optional s, some r => .obj (encodeFields s r)
    | .collection s, rs => .arr (rs.map (fun r => Json.obj (encodeFields s r))).toArray

  private def encodeFields : (s : Shape) → Record s → Fields
    | .nil, _ => .empty
    | .field n k tail, (v, rest) => (encodeFields tail rest).insert n (encodeValue k v)
end

/-- Encode a record as a JSON object. Lossless for recursively unique field names. -/
def encode (s : Shape) (r : Record s) : Json := .obj (encodeFields s r)

private def decodeItems (dec : Json → Except String α) (i : Nat) :
    List Json → Except String (List α)
  | [] => .ok []
  | j :: js => do
    let x ← (dec j).mapError fun err => s!"[{i}]: {err}"
    return x :: (← decodeItems dec (i + 1) js)

mutual
  private def decodeValue : (k : Contract) → Json → Except String (Value k)
    | .scalar k, j => decodeScalar k j
    | .nullable _, .null => .ok none
    | .nullable k, j => (decodeScalar k j).map some
    | .object s, j => j.getObj?.bind (decodeFields s)
    | .optional _, .null => .ok none
    | .optional s, j => (j.getObj?.bind (decodeFields s)).map some
    | .collection s, j => do
      decodeItems (fun item => item.getObj?.bind (decodeFields s)) 0 (← j.getArr?).toList

  private def decodeFields : (s : Shape) → Fields → Except String (Record s)
    | .nil, _ => .ok ()
    | .field n k tail, fields => do
      let some j := fields[n]? | throw s!"missing field '{n}'"
      let v ← (decodeValue k j).mapError fun err => s!"{n}: {err}"
      return (v, ← decodeFields tail fields)
end

/-- Every field name is required. Absent optional records use JSON null. Unknown keys are ignored at each object boundary. -/
def decode (s : Shape) (j : Json) : Except String (Record s) :=
  j.getObj?.bind (decodeFields s)

private theorem fields_wf : ∀ (s : Shape) (r : Record s), (encodeFields s r).WF
  | .nil, _ => .empty
  | .field _ _ tail, (_, rest) => (fields_wf tail rest).insert

private theorem decode_list {α : Type} (enc : α → Json) (dec : Json → Except String α)
    (h : ∀ x, dec (enc x) = .ok x) (xs : List α) :
    ∀ i, decodeItems dec i (xs.map enc) = .ok xs := by
  induction xs with
  | nil => intro i; rfl
  | cons x xs ih =>
    intro i
    simp only [List.map_cons, decodeItems, h, ih, Except.mapError]
    rfl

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
      | scalar a =>
        cases a with
        | enumeration e => exact e.decode_wire v
        | _ => rfl
      | nullable a =>
        cases v with
        | none => rfl
        | some v =>
          cases a with
          | enumeration e =>
            change (e.decode v.wire).map some = .ok (some v)
            rw [e.decode_wire]
            rfl
          | _ => rfl
      | object child =>
        exact decode_agree child v childWF (encodeFields child v) (fun _ _ => rfl)
      | optional child =>
        cases v with
        | none => rfl
        | some row =>
          change (decodeFields child (encodeFields child row)).map some = .ok (some row)
          rw [decode_agree child row childWF _ (fun _ _ => rfl)]
          rfl
      | collection child =>
        simp only [encodeValue, decodeValue, Json.getArr?, bind, Except.bind]
        exact decode_list (fun r => Json.obj (encodeFields child r))
          (fun j => j.getObj?.bind (decodeFields child))
          (fun r => decode_agree child r childWF (encodeFields child r) (fun _ _ => rfl)) v 0
    simp [decodeFields, head, valueOk, restOk, Except.mapError, bind, Except.bind]
    rfl
termination_by sizeOf s

/-- Round trip at the JSON value boundary, for every depth and field order. -/
theorem decode_encode (s : Shape) (r : Record s) (wf : s.WellFormed) :
    decode s (encode s r) = .ok r :=
  decode_agree s r wf (encodeFields s r) (fun _ _ => rfl)

end Cohesive
