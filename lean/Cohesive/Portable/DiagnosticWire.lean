import Lean.Data.Json.FromToJson.Extra

/-!
# Portable diagnostics

Classify a failure at its origin. A generic invocation problem, ordered
input issues, a rejected placement and a domain outcome have different
targets and recovery semantics. Never infer the class from English text.
-/

namespace Cohesive.Portable.Wire.Runtime
open Lean (ToJson FromJson)

/-- Public invocation failures. These are separate from operation-specific
outcomes, validation reports and query result errors. -/
inductive ProblemCode where
  /-- Invalid JSON, duplicate members or an invalid invocation envelope. -/
  | malformedRequest
  /-- The transport could not collect the request body. -/
  | unreadableBody
  /-- The body exceeds the host's configured limit. -/
  | bodyTooLarge
  /-- The revision header occurred more than once. -/
  | duplicateRevision
  /-- The caller pinned another application revision. -/
  | revisionMismatch
  /-- No JSON Lines endpoint with that name. -/
  | unknownMethod
  /-- No HTTP route matches the path. -/
  | unknownRoute
  /-- The path exists but does not accept the supplied verb. -/
  | methodNotAllowed
  /-- Missing, unexpected or malformed key. -/
  | invalidKey
  /-- A body was supplied to a bodyless operation. -/
  | unexpectedBody
  /-- Invalid operation arguments without a structured validation report. -/
  | invalidInput
  /-- The requested row does not exist in the selected scope. -/
  | unknownEntity
  /-- Named query arguments failed linked shape checks. -/
  | invalidQueryArguments
  /-- The workflow cannot bind a step's input. -/
  | workflowBinding
  /-- The operation could not evaluate a safe transition. -/
  | executionFailed
  /-- An external value is outside its declared range or the database rewrote a correction. -/
  | correctionMismatch
  /-- The current row could not be acquired or stored. -/
  | repositoryUnavailable
  /-- An adapter failed independently of the logical query result. -/
  | queryUnavailable
  /-- The stored result cannot satisfy its declared freshness bound. -/
  | materializationStale
  deriving ToJson, FromJson, DecidableEq

/-- HTTP and JSON Lines share the same status for each invocation problem.
Authored command response tables apply only to completed decisions. -/
def ProblemCode.status : ProblemCode → Nat
  | .malformedRequest | .unreadableBody | .duplicateRevision | .invalidKey
  | .unexpectedBody | .invalidInput => 400
  | .unknownMethod | .unknownRoute | .unknownEntity => 404
  | .methodNotAllowed => 405
  | .revisionMismatch => 412
  | .bodyTooLarge => 413
  | .invalidQueryArguments | .workflowBinding => 422
  | .executionFailed | .correctionMismatch => 500
  | .repositoryUnavailable | .queryUnavailable | .materializationStale => 503

/-- Safe default when the adapter has no more specific public explanation. -/
def ProblemCode.message : ProblemCode → String
  | .malformedRequest => "malformed request"
  | .unreadableBody => "cannot read request body"
  | .bodyTooLarge => "request body too large"
  | .duplicateRevision => "duplicate application revision"
  | .revisionMismatch => "application revision changed"
  | .unknownMethod => "unknown method"
  | .unknownRoute => "unknown route"
  | .methodNotAllowed => "method not allowed"
  | .invalidKey => "invalid key"
  | .unexpectedBody => "expected empty body"
  | .invalidInput => "invalid operation input"
  | .unknownEntity => "unknown entity"
  | .invalidQueryArguments => "invalid query arguments"
  | .workflowBinding => "invalid workflow binding"
  | .executionFailed => "execution failed"
  | .correctionMismatch => "stored value violates the correction contract"
  | .repositoryUnavailable => "repository unavailable"
  | .queryUnavailable => "database query unavailable"
  | .materializationStale => "materialized result exceeds the freshness bound"

/-- Public explanation of an invocation failure. Provider details stay private. -/
structure Problem where
  /-- Stable classification for clients. -/
  code : ProblemCode
  /-- Human-readable text, independent of the classification. -/
  error : String
  deriving ToJson, FromJson

/-- Structural checks have a closed vocabulary. The resulting issue also
accepts codes authored on a refinement or command rule. -/
inductive InputCode where
  /-- Missing required field without a default. -/
  | required
  /-- Null without a substitution. -/
  | null
  /-- Value does not match its declared kind. -/
  | «type»
  /-- Unknown token in a linked enumeration. -/
  | «enum»
  deriving ToJson, FromJson

/-- Structural checks and authored rules share a string representation.
On read, a token matching a built-in is canonicalized to that built-in. -/
inductive IssueCode where
  /-- Structural code selected by the decoder. -/
  | structural : InputCode → IssueCode
  /-- Open token from an admitted rule. -/
  | rule : String → IssueCode

instance : ToJson IssueCode := ⟨fun
  | .structural code => Lean.toJson code
  | .rule code => .str code⟩
instance : FromJson IssueCode := ⟨fun j => do
  if let .ok code := Lean.fromJson? (α := InputCode) j then return .structural code
  return .rule (← j.getStr?)⟩

/-- Ordered validation diagnostic. -/
structure Issue where
  /-- JSON Pointer into the submitted command. Empty denotes the root. -/
  path : String
  /-- Stable machine-readable code. -/
  code : IssueCode
  /-- Human-readable explanation. -/
  message : String
  deriving ToJson, FromJson

/-- Shared diagnostic budget for HTTP, JSON Lines and browser validation. -/
def issueLimit := 32

/-- Validation failure before domain execution. -/
structure Issues where
  /-- Issues in validation order. -/
  errors : List Issue
  /-- True only if at least one issue was omitted. -/
  truncated : Bool
  deriving ToJson, FromJson

end Cohesive.Portable.Wire.Runtime
