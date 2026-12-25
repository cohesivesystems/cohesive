import Cohesive.Portable.ApplicationJson
import Cohesive.Portable.InteractionWire

/-!
# Request and continuation bindings

An inline wait factors into guard-only admission and two private commands.
Deferred settlement runs a normal initiating transition and later calls one
of two named transitions. Both use the same typed request and reply projections.
-/
namespace Cohesive.Portable

variable {root : Entity s} {cmd : Schema} {result : EnumSchema} {publishes : Events}
  {r : RequestContract}

/-- Bind an existing handler on the same entity to captured fields and a reply. -/
def ResponseRoute.bind {arg : Schema} {response capture : Shape}
    (handler : Command (.declared root) arg publishes (enumeration result))
    (args : Transition.Binding capture capture response → Transition.Binding response capture response →
      Expr capture response (object arg.shape)) : ResponseRoute root capture response :=
  ⟨arg, result, publishes, handler, args (fun ⦃_⦄ p => .left p) (fun ⦃_⦄ p => .right p)⟩

namespace Interaction

/-- Evaluate a request against the initiating snapshot. References in the
response routes capture the original normalized command, not a later caller. -/
def deferred (contract : RequestContract)
    (start : Command (.declared root) cmd publishes (enumeration result))
    (payload : Transition.Binding s.shape s.shape cmd.shape → Transition.Binding cmd.shape s.shape cmd.shape →
      Expr s.shape cmd.shape (object contract.input))
    (success : ResponseRoute root cmd.shape contract.output)
    (failure : ResponseRoute root cmd.shape contract.errors) :
    Interaction root cmd result publishes contract :=
  ⟨start, payload (fun ⦃_⦄ p => .left p) (fun ⦃_⦄ p => .right p), .deferred, success, failure⟩

-- Flatten captured command and response into one private command. Prefixes
-- avoid collisions when a response echoes fields of the original command.
private def extend : Shape → Shape → Shape
  | .nil, rest => rest
  | .field n k tail, rest => .field ("arg." ++ n) k (extend tail rest)

private def captured {right : Shape} : {left : Shape} → Path left k → Path (extend left right) k
  | .field .., .here => .here
  | .field .., .next p => .next (captured p)
  | _, .down p q => .down (captured p) q

private def received (left : Shape) (p : Path right k) : Path (extend left right) k :=
  match left with
  | .nil => p
  | .field _ _ tail => .next (received tail p)

private def project (fields : Shape) (select : ∀ {k}, Path fields k → Expr a b k) :
    Expr a b (object fields) :=
  match fields with
  | .nil => .lit ()
  | .field _ _ tail => .cons (select .here) (project tail (fun p => select (.next p)))

private def combine (fields : Shape) (select : ∀ {k}, Path fields k → Expr a b k) :
    Expr a b (object (extend fields b)) :=
  match fields with
  | .nil => project b (fun p => .right p)
  | .field _ _ tail => .cons (select .here) (combine tail (fun p => select (.next p)))

/-- The entry decision is private and guard-only. A refusal rejects without
publishing anything. The successful continuation observes the original version. -/
def suspend (contract : RequestContract) (id : String) (rev : Nat) (source : String)
    (entry : Transition.Binding s.shape s.shape cmd.shape → Transition.Binding cmd.shape s.shape cmd.shape →
      Cohesive.Transition s.shape cmd.shape publishes (enumeration result) ×
      Expr s.shape cmd.shape (object contract.input))
    (resumeBody : Transition.Binding s.shape s.shape (extend cmd.shape contract.output) →
      Transition.Binding cmd.shape s.shape (extend cmd.shape contract.output) →
      Transition.Binding contract.output s.shape (extend cmd.shape contract.output) →
      Cohesive.Transition s.shape (extend cmd.shape contract.output) publishes (enumeration result))
    (refused : Case result) : Interaction root cmd result publishes contract :=
  let (action, payload) := entry (fun ⦃_⦄ p => .left p) (fun ⦃_⦄ p => .right p)
  let start : Command (.declared root) cmd publishes (enumeration result) :=
    { id, revision := rev, source, action }
  let success : ResponseRoute root cmd.shape contract.output :=
    ⟨⟨extend cmd.shape contract.output, []⟩, result, publishes,
      { id := id ++ "/reply", revision := rev, source
        action := resumeBody (fun ⦃_⦄ p => .left p)
          (fun ⦃_⦄ p => .right (captured p)) (fun ⦃_⦄ p => .right (received _ p)) },
      combine cmd.shape (fun p => .left p)⟩
  let failure : ResponseRoute root cmd.shape contract.errors :=
    ⟨⟨.nil, []⟩, result, .named [],
      { id := id ++ "/failure", revision := rev, source
        action := ⟨[(.lit false, .lit refused)], .ret (.lit refused)⟩ }, .lit ()⟩
  ⟨start, payload, .inlineReply, success, failure⟩

/-- Shared portable projection for request routes and event receivers. Arithmetic
belongs inside verified commands until projection overflow is proved too. -/
def projection {fields : Shape} (expr : Expr a b (object fields)) :
    IR.Lower (List (String × Wire.Expr String)) := do
  if (Arithmetic.expression expr).isSome then
    throw "interaction mappings require arithmetic in a verified command"
  return Wire.columns (← IR.Transition.recordFields expr)

/-- Lower the advertised operation independently of its client or provider. -/
def schema (r : RequestContract) : Except String Wire.RequestSchema := do
  let (contract, _) ← (lowerSchema r).run {}
  return contract
where
  lowerSchema (r : RequestContract) : IR.Lower Wire.RequestSchema := do
    for fields in [r.input, r.output, r.errors] do IR.admit false fields
    let input ← Wire.fields false r.input
    let output ← Wire.fields false r.output
    let errors ← Wire.fields false r.errors
    return ⟨⟨r.id, r.revision⟩, input, output, errors, (← get).toList.map Prod.snd⟩

private def link (plan : Interaction root cmd result publishes r) (program : α) :
    IR.Lower (Wire.InteractionSpec α) := do
  let contract ← liftM (schema r)
  let payload ← projection plan.payload
  let success ← projection plan.success.arguments
  let failure ← projection plan.failure.arguments
  return ⟨Wire.requestProfile, contract, plan.settlement,
    payload, success, failure, program⟩

/-- Shared private command catalog for linking, inspection and verified export. -/
private def program (plan : Interaction root cmd result publishes r) (partition : String)
    (invariant : Expr s.shape .nil flag) (seed : Record s.shape)
    (partitionValid : Get.validPartition partition = true := by decide) : Application :=
  let ok := plan.success.handler
  let failed := plan.failure.handler
  {
    id := plan.start.id, revision := plan.start.revision, partition, partitionValid
    repository := .atomicEntity
    entities := [{ «schema» := s, root := .declared root, invariant, seeds := [seed]
                   transitions := [.pack plan.start, .pack ok, .pack failed] }]
    apis := [{ endpoints := [.jsonLines Wire.startMethod plan.start, .jsonLines Wire.successMethod ok,
                  .jsonLines Wire.failureMethod failed] }] }

/-- Inspect the same request mappings and command links without running a solver. -/
def lower (plan : Interaction root cmd result publishes r) (partition : String)
    (invariant : Expr s.shape .nil flag) (seed : Record s.shape)
    (partitionValid : Get.validPartition partition = true := by decide) :
    Except String (Wire.InteractionSpec IR.Application.Definition) := do
  let app ← (plan.program partition invariant seed partitionValid).lower
  return (← (link plan app).run {}).1

/-- Compile the three verified commands and their immutable bindings together.
The local profile owns one seeded entity. It offers no recovery across restarts. -/
def verified (plan : Interaction root cmd result publishes r) (partition : String)
    (invariant : Expr s.shape .nil flag) (seed : Record s.shape)
    (partitionValid : Get.validPartition partition = true := by decide) : IO Lean.Json := do
  let app := plan.program partition invariant seed partitionValid
  let program ← app.verifiedPayload
  let (spec, _) ← IO.ofExcept ((link plan program).run {})
  return Lean.toJson spec

end Interaction

/-- Evaluate the exact handler arguments from a normalized command and a typed reply. -/
def ResponseRoute.resume (route : ResponseRoute root capture response)
    (current : Record s.shape) (original : Record capture) (reply : Record response) :
    Except String (Except (Case route.result) (Applied s.shape route.publishes (enumeration route.result))) := do
  let args := route.arguments.eval original reply
  if !(route.handler.input.violations args).isEmpty then throw "invalid continuation arguments"
  return route.handler.action.decide current args

end Cohesive.Portable
