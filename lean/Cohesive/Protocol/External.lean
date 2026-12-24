import Cohesive.Protocol.Mailbox
import Cohesive.Portable.FrameWire

/-! A participant can deploy its own channel without changing the coordinator
or another role's deployment. Only the embedded conversation pins the journal.
The transport supplies one bounded unary exchange. Durability and retries
come from the two journals and their shared protocol. -/
namespace Cohesive.Protocol.Conversation
open Portable

/-- Minimum complete frame sizes for the mailbox protocol, in bytes. -/
structure ExchangeLimits where
  /-- Largest poll, including a staged send. -/
  requestBytes : Nat
  /-- Largest receipt, including the visible prefix and echoed request. -/
  replyBytes : Nat
  deriving BEq, Lean.ToJson

/-- Reserve room for the echo, participant view and envelope. -/
def exchangeLimits : ExchangeLimits := ⟨Wire.Frame.byteLimit / 4, Wire.Frame.byteLimit⟩

/-- One authenticated request, one correlated reply, ambiguous failure.
This port has no durable storage or settlement capability of its own. -/
def exchangeFamily : IR.Ref := ⟨"protocol/unary-exchange", 1⟩

/-- The host supplies a loopback endpoint and a scoped credential. -/
structure LoopbackHttp where
  deriving Lean.ToJson

/-- Direct local HTTP or a trusted sidecar that secures the external leg. -/
def httpExchange : Adapter LoopbackHttp ExchangeLimits :=
  ⟨⟨exchangeFamily, ⟨"http/loopback-exchange", 1⟩, ⟨"protocol/loopback", 1⟩, exchangeLimits⟩⟩

/-- Bound one transport attempt independently of any workflow or phase deadline. -/
def maxExchangeMs : Nat := 120000

/-- Deployable single-role entry point. Keep the embedded program byte-exact
so all hosts address the same protocol even when their channels differ. -/
structure ExternalParticipant (M : Type) where
  /-- Original journal deployment shared by all authorized participants. -/
  protocol : M
  /-- The only local role. Its mailbox and optional application are already bound. -/
  role : IR.Ref
  /-- Runtime alias. Addresses and credentials stay out of the artifact. -/
  endpoint : String
  /-- Time budget for one exchange including the entire response body. -/
  timeoutMs : Nat
  /-- Selected provider, versioned settings and capability evidence. -/
  channel : AdapterSelection ExchangeLimits
  deriving Lean.ToJson

/-- Select a physical channel per participant. A change of route can reuse a
pending intent. Changing the logical program still requires migration. -/
def Deployment.participant (d : Deployment) (role : IR.Ref) (endpoint : String)
    (timeoutMs : Nat := 5000)
    (channel : Except String (AdapterSelection ExchangeLimits) :=
      httpExchange.select exchangeFamily {}) : Except String (ExternalParticipant Lean.Json) := do
  unless (d.mailboxes?.getD []).any (·.role == role) do throw "protocol.unboundRole"
  unless !endpoint.isEmpty && endpoint.toList.all (fun c => c.isAlphanum || c == '_') do
    throw "protocol.invalidEndpoint"
  unless timeoutMs > 0 && timeoutMs ≤ maxExchangeMs do throw "protocol.invalidTimeout"
  let selection ← channel
  let evidence := selection.profile.capabilities
  unless selection.profile.family == exchangeFamily && evidence.requestBytes ≥ exchangeLimits.requestBytes &&
      evidence.replyBytes ≥ exchangeLimits.replyBytes do throw "protocol.insufficientChannel"
  return ⟨Lean.toJson d, role, endpoint, timeoutMs, selection⟩

end Cohesive.Protocol.Conversation
