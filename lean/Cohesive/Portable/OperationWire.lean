import Cohesive.Portable.ApplicationIR
import Cohesive.Portable.TransitionWire

/-!
# State and operation envelopes

Keep shared entity fields separate from each command. Lean's derived JSON
writer flattens inherited fields. The generator uses the same projections
so verification and revision are mandatory on a published operation, while
an unverified standalone inspection can only emit the command fields.
-/
namespace Cohesive.Portable.Wire
open Lean (Json toJson)

/-- The semantic ID of each case and its external token are both required. -/
def enumSchema (e : EnumSchema) : Json :=
  Json.mkObj [("id", .str e.id), ("revision", toJson e.revision), ("cases", toJson e.cases)]

/-- All wire documents share this projection of enum cases and tokens. -/
scoped instance : Lean.ToJson EnumSchema := ⟨enumSchema⟩

/-- A seed or initializer retains its exact shape up to the JSON boundary.
Rust checks each supplied object against the owning entity layout. -/
structure RowValue where
  /-- Shape of the owning entity. -/
  shape : Shape
  /-- Complete row in declaration order. -/
  row : Record shape

instance : Lean.ToJson RowValue := ⟨fun r => encode r.shape r.row⟩

/-- Shared state supplies either a flat external layout or a declared domain. -/
structure SharedState where
  /-- Owning entity ID. -/
  entity : String
  /-- Required commit and recovery guarantees. -/
  repository : Repository
  /-- Externally keyed row. -/
  state? : Option Layout
  /-- Entity-owned selectors and references. -/
  domain? : Option Domain
  /-- Predicate on the original or candidate row. -/
  invariant : Expr String
  /-- Initial rows in authoring order, each with its local key. -/
  seeds : List (String × RowValue)
  deriving Lean.ToJson

/-- Command-owned members. The selected profile determines which extensions
must be present. Every closed outcome uses a semantic case ID. -/
structure CommandFields where
  /-- Stable operation ID. -/
  operation : String
  /-- Source location for diagnostics. -/
  source : String
  /-- Cumulative command profile selected during lowering. -/
  version : Nat
  /-- Enum closure in ID order, omitted when empty. -/
  enums? : Option (List EnumSchema)
  /-- Ordered input fields. -/
  command : Layout
  /-- Normalization and validation for profile 3 and later. -/
  validation? : Option Validation
  /-- State and command refinements when used. -/
  refinements? : Option Refinements
  /-- Typed events and closed outcomes. -/
  outputs? : Option Outputs
  /-- Literal outcomes for the text profile. -/
  textOutcomes? : Option (List String)
  /-- Ordered predicates and rejection IDs. -/
  guards : List (Expr String × String)
  /-- Executable transition. -/
  body : Body String
  deriving Lean.ToJson

/-- Producer assertion on one checked transition. -/
structure VerifiedOperation extends CommandFields where
  /-- Solver assertion attached by verified export. -/
  verification : String
  deriving Lean.ToJson

/-- A published command also carries its catalog revision. -/
structure OperationSpec extends VerifiedOperation where
  /-- Exact revision used by endpoints and workflow calls. -/
  revision : Nat
  /-- Required exactly for receipt profiles, including present-row updates. -/
  subject? : Option IR.Application.SubjectCondition
  deriving Lean.ToJson

end Cohesive.Portable.Wire
