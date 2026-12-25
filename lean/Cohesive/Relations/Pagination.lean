import Cohesive.Relations.Catalog

/-! Ordered relational windows. HTTP names and cursor bytes never enter the plan. -/
namespace Cohesive.Catalog

/-- Comparison direction of one component of the total order. -/
inductive Direction where
  /-- Smaller values precede larger ones. -/
  | asc
  /-- Larger values precede smaller ones. -/
  | desc
  deriving BEq, Lean.ToJson, Lean.FromJson

/-- Each optional continuation is a typed invocation argument, never a row expression. -/
inductive PageKey (row params : Shape) where
  /-- Signed integer order. -/
  | number (field : Path row integer) (direction : Direction := .asc)
      (boundary : Option (Path params integer) := none)
  /-- Ordinal UTF-16 order, independent of locale and database collation. -/
  | string (field : Path row text) (direction : Direction := .asc)
      (boundary : Option (Path params text) := none)

/-- Ordered window shared by the typed plan and its resolved representation.
A continuation on every key selects an exclusive keyset page. -/
structure Page (K : Type) where
  /-- Nonempty lexicographic order, including any tie breakers. -/
  orderBy : List K
  /-- Maximum returned rows. -/
  limit : Nat
  /-- Count of skipped rows, mutually exclusive with continuation arguments. -/
  offset : Nat := 0
  deriving BEq, Lean.ToJson

/-- Resolved row field and optional parameter in their independent scopes. -/
structure PageColumn (F : Type) where
  /-- Required integer or text field. -/
  field : F
  /-- Direction used for sorting and seeking. -/
  direction : Direction
  /-- Parameter of the same kind, present on all keys or none. -/
  boundary? : Option F := none
  deriving BEq, Lean.ToJson

/-- Resolve the same typed order witnesses for pages and sums. -/
def orderColumns (ks : List (PageKey r a)) : List (PageColumn (List String)) :=
  ks.map fun
    | .number f d b => ⟨f.segments, d, b.map (·.segments)⟩
    | .string f d b => ⟨f.segments, d, b.map (·.segments)⟩

/-- Replace typed field witnesses with their exact segments and check the window. -/
def Page.resolve (page : Page (PageKey r a)) : Except String (Page (PageColumn (List String))) := do
  let keys := orderColumns page.orderBy
  let fields := keys.map (·.field)
  if keys.isEmpty || fields.eraseDups != fields then throw "expected distinct page keys"
  if page.limit == 0 || page.limit >= 2^31 || page.offset >= 2^31 then throw "invalid page bounds"
  if keys.any (·.boundary?.isSome) && (page.offset != 0 || keys.any (·.boundary?.isNone)) then
    throw "expected one boundary per page key and no offset"
  return ⟨keys, page.limit, page.offset⟩

-- Supplementary code points sort between the BMP ranges on either side
-- of the surrogate block. Within each range scalar order is unchanged.
private def ordinal (s : String) : List Nat :=
  s.toList.map fun c =>
    let n := c.toNat
    if n >= 0xE000 && n < 0x10000 then 0x110000 + n else n

/-- Compare one row with another row or an exclusive parameter boundary. -/
def compareKeys (x : Record r) (right : Record r ⊕ Record a) :
    List (PageKey r a) → Ordering
  | [] => .eq
  | k :: ks =>
    let (direction, order) : Direction × Ordering := match k with
      | .number f d b =>
        let y := match right with
          | .inl row => f.read row
          | .inr args => match b with | some p => p.read args | none => f.read x
        (d, compare (f.read x : Int) y)
      | .string f d b =>
        let y := match right with
          | .inl row => f.read row
          | .inr args => match b with | some p => p.read args | none => f.read x
        (d, compare (ordinal (f.read x)) (ordinal y))
    if order == .eq then compareKeys x right ks
    else if direction == .desc then order.swap else order

/-- Stable relational ordering before any window is applied. Nested collections
and paged reads use the same integer and UTF-16 ordinal comparison. -/
def orderRows (keys : List (PageKey r a)) (rows : List (Record r)) : List (Record r) :=
  rows.mergeSort fun x y => compareKeys x (.inl y) keys != .gt

/-- Reference evaluator. A tie anywhere would make a later seek ambiguous. -/
def Page.apply (page : Page (PageKey r a)) (rows : List (Record r)) (args : Record a) :
    Except String (List (Record r)) := do
  let resolved ← page.resolve
  let cmp := fun x y => compareKeys x (.inl y) page.orderBy
  let sorted := orderRows page.orderBy rows
  if (sorted.zip (sorted.drop 1)).any (fun (x,y) => cmp x y == .eq) then
    throw "non-unique page order"
  let suffix := if resolved.orderBy.any (·.boundary?.isSome) then
      sorted.dropWhile fun x => compareKeys x (.inr args) page.orderBy != .gt
    else sorted.drop page.offset
  return suffix.take page.limit

end Cohesive.Catalog
