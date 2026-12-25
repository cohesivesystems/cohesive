import Cohesive.Portable.ApplicationWire

/-!
# Single-request transition profile

The embedded application contains the verified admission and handler commands.
Only this profile may route their inputs and decide when the first commit occurs.
-/
namespace Cohesive.Portable.Wire

/-- This first profile has one guarded request and two settlement edges.
The three private bindings follow the same order in the nested application. -/
def requestProfile := "transition-request/1"

/-- Guard-only admission or the first commit. -/
def startMethod := "start"
/-- The handler selected by a successful reply. -/
def successMethod := "success"
/-- The handler selected by a domain failure. -/
def failureMethod := "failure"

/-- One exact request and both terminal payload layouts. -/
structure RequestSchema where
  /-- Receiver capability to bind. -/
  target : IR.Ref
  /-- Outbound record. -/
  input : Layout
  /-- Successful response record. -/
  output : Layout
  /-- Domain failure record. -/
  errors : Layout
  /-- Exact enum schemas used by these three layouts. -/
  enums : List EnumSchema
  deriving Lean.ToJson

/-- A reply cannot specify a target. These mappings and the referenced
commands are fixed by the producer. Only the nested application uses JSON
as a type parameter to preserve the original bytes of its verification frame. -/
structure InteractionSpec (M : Type) where
  /-- Exact capabilities of this bounded local profile. -/
  profile : String
  /-- Pinned request contract. -/
  contract : RequestSchema
  /-- Whether to publish the initiating decision before dispatch. -/
  settlement : Settlement
  /-- Original observation and command to outbound payload. -/
  payload : List (String × Expr String)
  /-- Captured command and result to the success command. -/
  success : List (String × Expr String)
  /-- Captured command and error to the failure command. -/
  failure : List (String × Expr String)
  /-- Application payload with exactly the three private method bindings. -/
  program : M
  deriving Lean.ToJson

end Cohesive.Portable.Wire
