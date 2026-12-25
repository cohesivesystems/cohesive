import Cohesive.Relations.Pagination
import Cohesive.Relations.Enrichment

namespace Cohesive.Catalog

/-- Query failures identify the output label that could not be produced. -/
inductive QueryError where
  /-- An exact integer result cannot be represented as a signed 64-bit value. -/
  | overflow : String → QueryError
  /-- An extremum or floor average was requested over no values. -/
  | empty : String → QueryError
  /-- A scalar subquery returned zero or multiple rows. -/
  | cardinality : String → Nat → QueryError
  /-- Invalid page declaration or non-unique order. -/
  | invalidPage : String → QueryError
  /-- The ordered prefix is ambiguous or the key list is invalid. -/
  | invalidWindow : String → QueryError
  deriving Repr, DecidableEq

/-- Group keys are scalar expressions. Composite keys use several named fields. -/
inductive KeyField (row params : Shape) : Contract → Type where
  /-- Use the selected scalar's equality, including its enum identity. -/
  | scalar : Expr row params (.scalar k) → KeyField row params (.scalar k)

private def keyValue (x : Record r) (p : Record a) : KeyField r a k → Value k
  | .scalar e => e.eval x p

private def sameKey : Projection (KeyField r a) k → Record k → Record k → Bool
  | .nil, _, _ => true
  | .cons (.scalar _) rest, (x, xs), (y, ys) => Scalar.equal _ x y && sameKey rest xs ys

/-- A group exposes only key columns and reductions over its input rows.
The reference and portable interpreters share these operations. Each supplies
its own scalar expressions and group-key selectors. -/
inductive Reduction (term : Scalar → Type) (key : Contract → Type) : Contract → Type where
  /-- Select an already evaluated key component. -/
  | keyField : key k → Reduction term key k
  /-- Count occurrences, including repeated rows. -/
  | count : Reduction term key integer
  /-- Count unequal scalar values using the selector's exact scalar contract. -/
  | countDistinct : term k → Reduction term key integer
  /-- Exact sum with one range check on the final total. -/
  | sum : term .integer → Reduction term key integer
  /-- Smallest integer, undefined for an empty input. -/
  | min : term .integer → Reduction term key integer
  /-- Largest integer, undefined for an empty input. -/
  | max : term .integer → Reduction term key integer
  /-- Divide the exact total by the positive count, rounding toward negative infinity. -/
  | avgFloor : term .integer → Reduction term key integer
  /-- Existential quantification, false on an empty input. -/
  | any : term .flag → Reduction term key flag
  /-- Universal quantification, true on an empty input. -/
  | all : term .flag → Reduction term key flag
  /-- Restrict just this measure, keeping the group and its other measures intact. -/
  | filter : term .flag → Reduction term key k → Reduction term key k

/-- Reference measures use typed paths and the full Lean expression language. -/
abbrev Measure (row params key : Shape) :=
  Reduction (fun k => Expr row params (.scalar k)) (Path key)

namespace Measure
export Reduction (keyField count countDistinct sum min max avgFloor any all filter)
end Measure

private def checked (name : String) (n : Int) : Except QueryError Int :=
  if Int64.minValue.toInt ≤ n && n ≤ Int64.maxValue.toInt then .ok n else .error (.overflow name)

private def Measure.eval (name : String) (args : Record a) (group : Record g)
    (rows : List (Record r)) : Measure r a g k → Except QueryError (Value k)
  | .keyField path => .ok (path.read group)
  | .count => checked name rows.length
  | .countDistinct (k := k) e =>
    let values := rows.map fun row => e.eval row args
    checked name (values.eraseDupsBy (Scalar.equal k)).length
  | .sum e => checked name (rows.foldl (fun n row => n + (e.eval row args : Int)) 0)
  | .min e => match rows with
    | [] => .error (.empty name)
    | x :: xs => checked name (xs.foldl (fun n y => Min.min n (e.eval y args : Int)) (e.eval x args))
  | .max e => match rows with
    | [] => .error (.empty name)
    | x :: xs => checked name (xs.foldl (fun n y => Max.max n (e.eval y args : Int)) (e.eval x args))
  | .avgFloor e =>
    if rows.isEmpty then .error (.empty name)
    else checked name (rows.foldl (fun n row => n + (e.eval row args : Int)) 0 / (rows.length : Int))
  | .any e => .ok (rows.any fun row => e.eval row args)
  | .all e => .ok (rows.all fun row => e.eval row args)
  | .filter pred m => Measure.eval name args group (rows.filter fun row => pred.eval row args) m

private def summarize (args : Record a) (group : Record g) (rows : List (Record r)) :
    Projection (Measure r a g) out → Except QueryError (Record out)
  | .nil => .ok ()
  | .cons (name := name) m rest => do
    return (← Measure.eval name args group rows m, ← summarize args group rows rest)

-- Preserve first occurrence of each key and source order within the group.
-- The empty key denotes global aggregation, even over an empty input.
private def groups (args : Record a) (rows : List (Record r)) :
    Projection (KeyField r a) g → List (Record g × List (Record r))
  | .nil => [((), rows)]
  | keys@(.cons _ _) =>
    let keyed := rows.map fun x => (keys.build (keyValue x args), x)
    let unique := (keyed.map Prod.fst).eraseDupsBy (sameKey keys)
    unique.map fun k => (k, keyed.filterMap fun (key, x) =>
      if sameKey keys k key then some x else none)

/-- How a subquery's rows become one field of the outer row. -/
inductive Observe (result : Shape) : Contract → Type where
  /-- Exactly one record, with a cardinality error on zero or many. -/
  | scalar : Observe result (.object result)
  /-- All records, including duplicates, in child order. -/
  | collect : Observe result (.collection result)
  /-- Whether at least one record exists. -/
  | existsRow : Observe result flag

private def Observe.apply (name : String) (rows : List (Record s)) :
    Observe s k → Except QueryError (Value k)
  | .scalar => match rows with
    | [row] => .ok row
    | _ => .error (.cardinality name rows.length)
  | .collect => .ok rows
  | .existsRow => .ok (!rows.isEmpty)

/-- The partition is an equality key. Order keys name a strict prefix.
A missing order computes the total over the entire partition. -/
def checkWindow (byKey order : List (PageKey r .nil)) : Except String Unit := do
  let keys := orderColumns (byKey ++ order)
  let fields := keys.map (·.field)
  if fields.eraseDups != fields || keys.any (·.boundary?.isSome) ||
      byKey.any (fun k => match k with | .number _ d _ | .string _ d _ => d == .desc) then
    throw "expected distinct window fields without cursor boundaries"

private def sumRows (name : String) (rows : List (Record r)) (value : Path r integer)
    (byKey order : List (PageKey r .nil)) :
    Except QueryError (List (Record (.field name integer r))) := do
  (checkWindow byKey order).mapError QueryError.invalidWindow
  rows.mapM fun x => do
    let peers := rows.filter fun y => compareKeys x (.inl y) byKey == .eq
    if !order.isEmpty && (peers.filter fun y => compareKeys x (.inl y) order == .eq).length != 1 then
      throw (.invalidWindow name)
    let frame := if order.isEmpty then peers else
      peers.filter fun y => compareKeys y (.inl x) order == .lt
    return (← checked name (frame.foldl (fun n y => n + (value.read y : Int)) 0), x)

/-- Logical query over one catalog. Parameters and result rows have independent
shapes. Explicit argument projections close every correlated subquery. -/
inductive Plan (db : Catalog) : Shape → Shape → Type where
  /-- Read only rows in the invocation partition from an exact catalog entry. -/
  | scan (root : Entity s) (slot : Slot root db.entries := by resolveCatalogSlot) :
      Plan db params s.shape
  /-- Sort by a total key and select an offset or exclusive continuation window. -/
  | page : Plan db a r → Page (PageKey r a) → Plan db a r
  /-- Extend each row with a full-partition or strictly preceding sum in input order. -/
  | sumOver (name : String) (input : Plan db a r) (value : Path r integer)
      (byKey order : List (PageKey r .nil)) (fresh : name ∉ r.names := by decide) :
      Plan db a (.field name integer r)
  /-- Project each matching pair, optionally supplying a left-only projection on a miss. -/
  | join (left : Plan db a l) (right : Plan db a r) (test : Expr l r flag)
      (matched : Project l r out) (fallback : Option (Project l .nil out)) : Plan db a out
  /-- Retain matching rows, preserving order and multiplicity. -/
  | filter : Plan db a r → Expr r a flag → Plan db a r
  /-- Compute named result fields from the current row and parameters. -/
  | project : Plan db a r → Project r a out → Plan db a out
  /-- Join two plans in the same invocation. Every left occurrence contributes
  its required columns. Only a matching pair can supply the named optional record. -/
  | leftJoin (name : String) (left : Plan db a l) (right : Plan db a r)
      (onRow : Expr l r flag) (required : Mapping l fields) (matched : Project l r item)
      (fresh : name ∉ fields.names := by decide) :
      Plan db a (.field name (.optional item) fields)
  /-- Evaluate one projection per group before any downstream filter. -/
  | group : Plan db a r → Projection (KeyField r a) g →
      Projection (Measure r a g) out → Plan db a out
  /-- Bind a child result under a fresh field. Only explicit arguments cross the scope. -/
  | bind (name : String) (outer : Plan db a r) (child : Plan db b s)
      (args : Project r a b) (mode : Observe s k) (fresh : name ∉ r.names := by decide) :
      Plan db a (.field name k r)

/-- Shape available to a projection before naming or publishing a query. -/
abbrev Plan.output (_ : Plan db params result) := result

/-- Evaluate against one snapshot and trusted partition. Each child inherits
both. The first failure aborts the complete result, including before HAVING. -/
def Plan.eval {db : Catalog} (q : Plan db params result) (snapshot : db.Snapshot)
    (partition : String) (args : Record params) : Except QueryError (List (Record result)) :=
  match q with
  | .scan root slot => .ok <| (slot.path.read snapshot.rows).filter fun x =>
      root.partition.read x == partition
  | .page input p => do
    (p.apply (← input.eval snapshot partition args) args).mapError QueryError.invalidPage
  | .sumOver name input value byKey order _ => do
    sumRows name (← input.eval snapshot partition args) value byKey order
  | .join left right test matched fallback => do
    let xs ← left.eval snapshot partition args
    let ys ← right.eval snapshot partition args
    return xs.flatMap fun x =>
      match test.matchingRows ys x with
      | [] => fallback.toList.map fun f => f.eval x ()
      | hits => hits.map fun y => matched.eval x y
  | .filter input pred => do
    return (← input.eval snapshot partition args).filter fun x => pred.eval x args
  | .project input proj => do
    return (← input.eval snapshot partition args).map fun x => proj.eval x args
  | .leftJoin _ left right onRow required matched _ => do
    -- Evaluate each input once, left first. A failed right plan is never a miss.
    let xs ← left.eval snapshot partition args
    let ys ← right.eval snapshot partition args
    return xs.flatMap fun x =>
      let fields := required.apply x
      match onRow.matchingRows ys x with
      | [] => [(none, fields)]
      | hits => hits.map fun y => (some (matched.eval x y), fields)
  | .group input keys measures => do
    let rows ← input.eval snapshot partition args
    (groups args rows keys).mapM fun (k, xs) => summarize args k xs measures
  | .bind name outer child arguments mode _ => do
    let rows ← outer.eval snapshot partition args
    rows.mapM fun x => do
      let inner ← child.eval snapshot partition (arguments.eval x args)
      return (← mode.apply name inner, x)

/-- Recover the inferred row contract for inspection and JSON projection. -/
abbrev Plan.resultShape (_ : Plan db params result) := result

/-- Materialize the invocation's closed argument projection in declaration order. -/
def Plan.run {db : Catalog} (q : Plan db params result) (snapshot : db.Snapshot)
    (partition : String) (args : Mapping .nil params) :=
  q.eval snapshot partition (args.eval () ())

/-- A typed entity key supplies the invocation partition and a single ID argument.
The underlying plan remains available as a source for other queries. -/
structure Keyed (db : Catalog) {s : Schema} (target : Entity s) (result : Shape) where
  /-- The reference target fixes the allowed key, even for identical ID layouts. -/
  plan : Plan db (.field "id" text .nil) result

/-- Run the ordinary plan with both parts of the caller's key. -/
def Keyed.eval {db : Catalog} {target : Entity s} (q : Keyed db target result)
    (snapshot : db.Snapshot) (key : EntityKey target) :=
  q.plan.eval snapshot key.partition (key.id, ())

/-- Lower the reference shorthand to scans, a filter and the same left join
used for derived inputs. Both scans already enforce the key's partition. -/
def byReference (db : Catalog) (root : Entity s) (restrictBy link : Reference root)
    (name : String) (required : Mapping s.shape fields)
    (matched : Project s.shape link.targetSchema.shape item)
    (left : Slot root db.entries := by resolveCatalogSlot)
    (right : Slot link.target db.entries := by resolveCatalogSlot)
    (fresh : name ∉ fields.names := by decide) :
    Keyed db restrictBy.target (.field name (.optional item) fields) :=
  ⟨.leftJoin name
    (.filter (.scan root left) (.eq (.left restrictBy.field) (.right .here)))
    (.scan link.target right) (.eq (.left link.field) (.right link.target.identity))
    required matched fresh⟩

end Cohesive.Catalog
