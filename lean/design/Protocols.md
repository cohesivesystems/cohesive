# Protocols from packet delivery to business transactions

[Issue #1269](https://github.com/cohesivesystems/cohesive/issues/1269)
extends [interaction graphs](Interactions.md) with multiparty histories.
An application can treat a channel as a contract between ports. A planner
can expand its realization into computations, flows, state and further
channels. The same distinction applies to a business agreement. A caller
can observe a tender outcome while the broker, carrier and pricing manager
each see only their own interactions.

## Two kinds of composition

**Compose behavior by outcome.** A protocol describes what participants can
observe and in what order. A process describes one participant's behavior
over time. Orchestration can put sequencing in one coordinator. Choreography
can distribute it across local processes. Either implementation owes evidence
that the visible histories are legal, including histories after interruption.

**Realize a direction through other channels.** A flow states what has to
cross a boundary. A channel offers behavior under a particular configuration.
The protocol that realizes the channel may have private roles and internal
routes. Retain those details for assurance and inspection. Only expose a
guarantee at the higher boundary when a rule or explicit assumption justifies it.

For example, expand an asynchronous log-backed flow as follows.

```mermaid
flowchart LR
    A[Orders] --> P[Producer]
    subgraph Channel realization
      P -->|Append| L[(Partition log)]
      L -->|Append response| P
      C[Consumer] -->|Fetch| L
      L -->|Records| C
      C -->|Membership and checkpoint| G[(Group coordinator)]
      G -->|Assignment and recovery| C
    end
    C --> F[Fulfillment]
    F -->|Settlement evidence| C
```

Here the consumer initiates the fetch even though records flow toward it.
A request and its reply can themselves use an ordered session over a lossy
carrier. Retention depends on the log. Recovery depends on who records which
position after which effect. If fulfillment commits and the consumer crashes
before recording progress, the record can return. An atomic destination
inbox or a transaction covering effect and position can discharge different
parts of that recovery obligation. An append acknowledgement alone establishes
neither fulfillment nor a safe checkpoint.

This diagram is a design case. Kafka, AMQP systems, Service Bus, HTTP and
gRPC are candidate realizations with distinct assumptions. The executable
Lean examples today are the [ordered session](../Examples/Multiplex.lean),
[durable inbox handoff](../Examples/Protocols.lean) and tender below.

## Run the tender

From `lean/`, run `lake build` and `lake env lean Tests/Tender.lean`.
The output shows the program, six routes, transitive channel dependencies
and a separate journal premise. Start with [the source](../Examples/Tender.lean).

```lean
def counter := exchange "tender/counter" 1 from carrier to broker
  carrying price requires retained

def tender := negotiation.followedBy "proposed" approval ⟨"freight/tender", 1⟩ (forward := some counter)
```

One declaration determines both ports, their nominal message identity,
the shape of a simulation input, source location and the direction checked by
`Flow.link`. Here `price` carries integer cents. The current profile accepts
flat text, integer and Boolean records, including the empty record.

| Active phase | Permitted observation | Next phase or outcome |
| --- | --- | --- |
| Offer | Broker sends offer to carrier | Decision |
| Decision | Carrier declines | Declined |
| Decision | One day elapses and a timer wins | Expired |
| Decision | Carrier counters | Request review |
| Request review | Broker sends the proposed rate to the manager | Review |
| Review | Manager approves or refuses | Approved or refused |

The negotiation alone ends in `proposed`, `declined` or `expired`.
`followedBy` redirects only `proposed` to the approval protocol under a
fresh revisioned identity. The optional forward requires the prior receiver
to send the same payload. Every entry path into review must carry a counteroffer.
A different amount fails admission. The compiler inlines the component phases,
preserves their origins and shares a single history. Roles shared by both components must
agree on revision. Use distinct phase names. Inlining does not create a
remote child, a second journal or a distributed commit.

[Compilation](../Cohesive/Protocol/Conversation.lean) rejects empty,
ambiguous, missing and unreachable states and cycles with no exit. A cycle
with an exit can revisit a phase with a fresh registration. Sorting phases,
choices, roles and flows by identity removes declaration-order dependence.
An exit path proves structural possibility only. No compiler check here
forces a carrier or manager to answer.

## What drives progress

The [reference interpreter](../Cohesive/Protocol/History.lean) accepts one
external observation for one open registration. It checks protocol revision,
instance, visit, message identity, sending role, enabled direction and exact
payload layout. The receiving role follows from that direction. Authentication
and delivery to the right physical recipient remain adapter obligations.

- The instance owner supplies a monotone millisecond clock. The decision
  deadline starts on admission of the offer. A response at the deadline and
  a timer at that same instant are both eligible. The first committed one
  wins. A later response cannot choose another edge. A rejected late message
  does not synthesize a timeout. The scheduler must supply a timer.
- Review has no deadline. A transport timeout can prompt a retry or
  reconciliation. It cannot establish what the human decided. A human task
  realization must retain the task and return address while pending, preserve
  evidence across retries and enforce authorization when a person acts.
- The ticket names a specific wait visit. The message ID is unique within
  an instance. A duplicate with the same ticket and input reuses the outcome
  even after time has advanced. Another payload under that ID is a conflict.
  A different observation for a completed registration is stale.
- Saving retains the entire normalized program including provenance,
  instance ID, start and accepted prefix. Restoring replays every observation.
  Changing the program, even under the same revision, fails this comparison.
  Moving source locations also changes this conservative pin. An authentic,
  latest prefix is a storage obligation. A valid shorter prefix alone cannot
  reveal truncation. The reference keeps all evidence and scans for duplicate
  IDs. A durable runtime will need indexed receipts and a retention policy.

Lean proves `Instance.terminal_stable` for arbitrary observations. After a
terminal decision, any further accepted observation leaves the instance
unchanged. The [executable checks](../Examples/Proofs/Tender.lean) also
cover both deadline winners, an approval a year after suspension, replay,
wrong attempts, loops, malformed evidence and changed contracts.

## What the channel compiler establishes

The offer uses a composed ordered session over datagrams. The other five
directions use a shared mailbox profile that assumes retry, durable pending
work and independent progress. The journal separately assumes atomic
admission and recovery for outstanding waits and retry evidence. A bounded
message retention setting cannot justify indefinite task custody.

The [common route compiler](../Cohesive/Protocol/Composition.lean) resolves
each exact variant, checks the existing channel capability rules and retains
all lower pins. It rejects recursive supply, conflicting revisions or
evidence, insufficient facilities and incompatible payloads. The data and
feedback directions of a single session belong to one progress group.
Independent interactions need multiplexing evidence when they share a
carrier, including through distinct lower plans. A previously checked
construction can be passed as `.composed`. A native assumption is explicit.

The existing ordered and outbox rules project specific facilities to a
channel. A conversation produces an inspectable realization and legal
history. Satisfying its internal route checks alone grants no new public
channel facility. An invocation-only outbox cannot transport an arbitrary
direct message without a typed adapter.

## Participant projection

[Issue #1271](https://github.com/cohesivesystems/cohesive/issues/1271)
introduces a coordinated implementation. The [projection](../Cohesive/Protocol/Execution.lean)
derives a local action table from linked ports, so authors write each
exchange once. For example, given the [tender](../Examples/Tender.lean),
inspect the manager and choose the SQLite authority as follows.

```lean
import Examples.Tender
open Cohesive.Protocol.Conversation

def pricing : Except String Participant := do
  let program ← (Freight.tender.bind (·.compile)).mapError (Lean.toJson · |>.compress)
  program.project Freight.manager

def localTender : Except String Deployment := do
  let program ← (Freight.tender.bind (·.compile)).mapError (Lean.toJson · |>.compress)
  program.deploy (.sqlite "tenders")
```

The manager can receive a review request, then send approval or refusal.
A private carrier decision can end the tender without the manager ever
observing a message. Silence alone cannot tell the manager which action
is legal. The authority supplies current permissions and issues a ticket
only for an enabled send. The manager sees the forwarded price and their
own response. The carrier sees the offer and its own response. An explicit
notification exchange would be needed to inform the carrier of approval.
The broker sees the counteroffer and must forward the exact proposed price.

[Deployment](../Examples/TenderService.lean) chooses the journal itself
as a channel. All directions share a single checkpoint with coupled
progress. The separate composed routes above remain an illustrative
realization. The Rust profile runs only the shared-journal deployment.
It accepts flat scalar messages, delivery settlement and recovery through
settlement. Requests for historical seek or atomic effects across the coordinator
and participant fail admission. Time and deadlines must fit nonnegative signed 64-bit milliseconds.

The [Rust planner](../../rust/src/plan/conversation.rs) checks the generated
contract, graph, local tables and capabilities before opening the resource.
The [driver](../../rust/src/host/conversation.rs) uses the publication
catalog and common computation driver. On each turn the writer reads the
pinned prefix, replays it, and atomically publishes a new prefix only if
the decision changed. The receipt, mailbox entry and next registration
derive from that same history. SQLite switches the generation head under
a write transaction. PostgreSQL replaces the locked publication row.
The database is trusted. A digest detects corruption and binding drift,
and replay checks legality. Neither establishes provenance against an
attacker who can rewrite a valid history and its digest.

The [CLI walkthrough](../../rust/RECOVERY.md#run-a-durable-conversation)
covers host responsibilities. [Lean vectors](../Tests/ProtocolExecution.lean)
exercise the views and decisions on all four outcomes. The
[live harness](../../rust/examples/protocol.py) races a timer with a reply,
restarts between observations and interrupts publication on both providers.

## Independently hosted participants

[Issue #1277](https://github.com/cohesivesystems/cohesive/issues/1277)
moves the participant side of the conversation behind a request/reply
channel. The [Lean mailbox](../Cohesive/Protocol/Mailbox.lean) adds three
operations. A role can choose an enabled message while offline, the
authority can decide a poll or send, and the role can confirm the reply.
The [tender deployment](../Examples/TenderService.lean) binds each
participant to a separate resource. These bindings are optional, sorted
by role and part of the deployment pin. Existing deployments without
mailboxes keep their original encoding.

```lean
import Examples.Tender
open Cohesive Cohesive.Portable Cohesive.Protocol Cohesive.Protocol.Conversation
open scoped Cohesive.ExpressionSyntax

def participants (d : Deployment) := d.withMailboxes [
  (Freight.broker, .sqlite "broker"),
  (Freight.carrier, .postgres "carrier"),
  (Freight.manager, .sqlite "pricing")]

def propose (localState : Mailbox) :=
  localState.choose Freight.counter "reply" row{ cents := 21000 }
```

The carrier can save its choice when disconnected. The coordinator
timestamps arrival and resolves the race with the timer. Staging a
counteroffer before its deadline gives the carrier no reservation.
Only a committed decision chooses the next phase.

```mermaid
sequenceDiagram
    participant C as Carrier store
    participant A as Decision journal
    participant B as Broker store
    C->>C: Commit pending counteroffer
    C->>A: Poll with exact ticket and message
    A->>A: Commit one winner
    A--xC: Reply lost
    B->>A: Poll
    A-->>B: Price and exact forwarding obligation
    B->>B: Commit broker inbox
    C->>A: Retry same input
    A-->>C: Current carrier view with original receipt
    C->>C: Commit inbox and clear pending send
```

Three local commits can occur at different times. The receiver can see a
message while the sender is still waiting for confirmation. No role can
publish a successor. On the sender, a successful receipt must include the
exact input at its ticket. A stale ticket needs an advanced position. A
conflicting occurrence ID is final because the authority retains the
original history. A late arrival remains unresolved until an explicit
timer or another choice closes the registration. Replay precedes deadline
checks. Unchanged polls retain the most recent receipt.

The [Rust participant](../../rust/src/host/conversation/participant.rs)
stores one projected inbox and at most one pending intent per instance and
role. Each local turn uses the same fenced publication driver as the
decision journal. No lock spans an RPC. The [local validator](../../rust/src/plan/conversation/mailbox.rs)
checks scope, sender, layout, visible history prefix, active choices and
exact forwarding. The participant must trust the authority about invisible
events, including why a competing choice won. Authenticate replies before
confirmation. Even an authenticated participant learns that hidden progress
occurred from the position. The common deployment also exposes the static
protocol to all hosts.

[Lean cases](../Tests/Mailboxes.lean) exercise the settlement rules against
Rust. The [live test](../../rust/examples/participants.py) gives processes
only their own resource, interrupts a local commit, loses an HTTP reply,
races duplicate requests and resumes pricing a year later. See the
[host instructions](../../rust/RECOVERY.md#run-a-participant-over-http).

## External participant channels

The [carrier example](../Examples/TenderCarrier.lean) emits a separate artifact
for each role. The deployment describes one decision journal, the three
mailboxes and the application that owns carrier settlement. Each participant
then chooses how to reach the authority.

```lean
def participant (name : String) : Except String (Conversation.ExternalParticipant Lean.Json) := do
  let d ← protocol
  match name with
  | "broker" => d.participant Freight.broker "offers"
  | "carrier" => d.participant Freight.carrier "bids"
  | "manager" => d.participant Freight.manager "approvals" (timeoutMs := 10000)
  | _ => throw "unknown tender participant"
```

```mermaid
flowchart LR
    B[Broker · SQLite] <-->|offers| C[Coordinator · PostgreSQL]
    A[Carrier · PostgreSQL] <-->|bids| C
    M[Manager · SQLite] <-->|approvals| C
    A --> W[Local bid and workflow]
```

The [Lean contract](../Cohesive/Protocol/External.lean) selects a versioned
adapter using the existing adapter family model. A unary exchange must
carry the full bounded poll and reply. A smaller limit fails admission.
The [Rust catalog](../../rust/src/host/conversation/external.rs) matches
the entire profile to a trusted registration and decodes its settings
before opening a store or contacting an endpoint. The adapter implements
one asynchronous call over exact frames. The authority decides one step,
the sender retains its original intent, and each recipient commits its own
projection. The resulting durable interaction depends on all three.

The outer participant artifact binds one role, its endpoint alias, attempt
timeout and adapter. The nested deployment bytes pin every poll, journal
and application binding. Changing the transport or endpoint preserves that
pin, so the same mailbox can retry a staged send after a route change.
Changing the choreography, mailbox bindings or application owner changes
the inner pin. Each process still knows the complete static program and
logical storage aliases. Each receives only its own credentials and sees
only its role's projection at runtime. Do not distribute an operator's
database access with a participant artifact.

A participant reads its intent and releases the local transaction before
contacting the coordinator. It checks the exact echoed request, including
any pending send, before normal mailbox admission. The application path
checks the owner and pin before dispatch, then revalidates local state
under the normal confirmation lock. A timeout leaves the remote outcome
unknown. A failed local transaction can follow a successful HTTP response.
In both cases restart from the same mailbox. A transport timeout never
injects a conversation timeout or chooses a workflow successor.

The [four-process test](../../rust/examples/external_channels.py) uses separate
PostgreSQL servers for the authority and the carrier. It interrupts the
response after commit, rejects a token for a different instance or role,
faults local publication, races duplicate polls and restarts the authority.
A manager waiting on another process sees no negotiation payloads.
See [running the roles](../../rust/RECOVERY.md#deploy-the-tender-roles).

### C# reconciliation

The [unary and settlement ports](../../src/Cohesive/Execution/ChannelRuntimePorts.cs)
and [provider conformance cases](../../src/Cohesive.Tests/ExecutionKernel/ChannelProviderProtocolConformanceTests.cs)
separate logical identity, invocation failure and settlement. The Rust port
implements just the unary capability. The durable mailbox and coordinator
supply replay and exact admission. As in the
[atomic cut tests](../../src/Cohesive.Tests/ExecutionKernel/ChannelAtomicAndRequestReplyCutConformanceTests.cs),
the execution boundary determines which writes are atomic.
This profile has no leased broker receipts, consumer offsets, peer consensus
or cross-database commit. The built-in transport assumes trusted loopback
or a local security sidecar. Production identity, remote TLS and credential
rotation are deployment responsibilities.

## Transactional participant reactions

[The carrier](../Examples/TenderCarrier.lean) owns a bid per tender. On
receipt of an offer it records a price and schedules a review. Neither
operation needs a public command route.

```lean
def reactions : List Reaction := [
  onMessage Freight.offer as quote call recordOffer(quote.instanceId) { cents := quote.cents },
  onMessage Freight.offer as quote start reviewBid { bid := quote.instanceId, cents := quote.cents }]

def deployment : Except String Deployment := do
  return { realize app setup with participant? := some ⟨← protocol, Freight.carrier, reactions⟩ }
```

The protocol selects the mailbox owner with
`d.withApplication Freight.carrier app (.postgres database.connection)`.
The application deployment supplies the reactions. The typed input combines
the incoming exchange's payload with the ticket's reserved `instanceId`.
The compiler checks direction, role, schema and operation revision, and
reuses the relational flow destination for projections. A given message
and operation pair can occur only once. The installation binds the exact
protocol pin, role and ordered reaction plans.

For this profile one application deployment hosts one role. It needs
durable receipts, one synchronous PostgreSQL authority for its state and
mailbox, and a local process journal for workflow starts. The coordinator
may run elsewhere. SQLite mailboxes still support independent delivery.
The coordinator's decision and the participant's local commit happen at
different times. A pending local reaction cannot reverse a global decision.

1. Authenticate the coordinator's reply before passing it to the application.
   The local host checks the role, ticket, protocol pin and visible prefix.
   Standalone confirmation is disabled for an application-owned mailbox.
2. For each newly visible message, run its incoming handlers in declaration
   order. Outgoing echoes and messages without handlers get an empty result
   group. Each occurrence is identified by mailbox, ticket position and
   pinned handler slot. The same transaction retains the whole reply,
   clears any settled outgoing intent, records command decisions and
   enqueues workflow starts. No network exchange waits inside it.
3. A domain refusal is a final command decision. A mapped input that fails
   destination validation records an invalid result. Independent handlers
   still run. Put dependent steps inside a workflow if the second step
   requires the first to succeed. A missing subject, exhausted admission
   capacity or failed write rolls back the entire new prefix.
4. While idle, a retry of the latest confirmation returns retained results.
   After staging a new intent, the previous reply cannot clear it. Regressive replies cannot rewind the mailbox.
   A worker executes the admitted workflow after commit. The sender gets
   no implied business response. Model such a response as another exchange.

The implementation locks the deployment row before the mailbox and
business rows. This serializes local confirmations across instances and
protects the first insert and shared admission limit. Full projections,
receipt groups and workflow admissions are retained. This profile targets
bounded conversations. See the [host walkthrough](../../rust/RECOVERY.md#commit-an-offer-and-schedule-review)
and [failure tests](../../rust/examples/participant_application.py).

## Respond from the admitted workflow

The carrier adds ten dollars to an eligible quote. Prices are integer cents.
The bid command and the response are separate workflow steps. The workflow
can refuse the offer on either a business decision or a pricing rule.

```lean
def reviewBid : Workflow Review Decision :=
  let w : Workflow Review Decision := workflow "carrier/review" 2 fun input => do
    require call markReview(input.bid) {} else do
      send Freight.decline { reason := "Already reviewing" }
      return .declined
    ifBound 20000 <= input.cents && input.cents <= 100000000 then do
      send Freight.counter { cents := input.cents + 1000 }
      return .ok
    else do
      send Freight.decline { reason := "Outside pricing range" }
      return .declined
  { w with durability := .required }
```

`send` takes an exchange and a named scalar projection. The same expression
language as `forward` reads immutable input and recorded results. Lean
lowers the exchange to an exact target, sender, receiver and layout.
The interaction graph exposes a `stages` edge for each site. Lean and Rust
check all branches against every start, including the branches the sample
price never takes. An HTTP endpoint, JSON Lines method or independent flow
cannot start this workflow. The sender needs local durable admission.

A plain `send` ends the interaction for this workflow and must be followed
by an ordinary return. The response must be enabled by the phase directly
after the initiating exchange or the previous awaited reply. The carrier never supplies a mailbox key,
ticket or address. The runtime recovers the originating mailbox from
the admission, checks the workflow against the last settlement group,
requires the next ticket and copies a matching typed reply address.
The normal mailbox checks still enforce the role, shape and exact forwarding.
A workflow cannot spend a later occurrence of the same phase.

| Boundary | Durable evidence |
| --- | --- |
| Offer confirmation | The bid command and workflow admission are recorded with the inbox prefix. |
| Workflow command | The review flag and its command receipt survive a later send failure. |
| Send | One local PostgreSQL transaction inserts the workflow step and stages the outgoing intent. The receipt ID is the message ID. |
| Workflow return | Replay checks the history position, exact exchange and recomputed payload. It can finish before or after coordinator delivery. |
| Participant sync | The adapter retries the retained intent until authoritative acceptance or rejection. Only a matching response can clear it. |

If the local view already lost the turn, dispatch rolls back the send and
fails that workflow. If the authority advances while the participant is
offline, a local return can precede a stale rejection. Inspect the mailbox
for that disposition. A local return alone establishes no business approval.
An outstanding intent blocks another send, so run the sync worker alongside
the workflow dispatcher. The manual stage API remains an operator capability.
Avoid competing with the workflow for the same ticket.

The C# [process interpreter](../../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs)
resolves a signal target, evaluates the typed payload and assigns an emission
identity per occurrence. Here the admitting exchange supplies the target,
and the workflow journal assigns the identity at the atomic publication cut.
The [channel crash tests](../../src/Cohesive.Tests/ExecutionKernel/ChannelAtomicAndRequestReplyCutConformanceTests.cs)
motivate testing both failure of the final mailbox write and loss of the
remote acknowledgement. A protocol response does not discharge a workflow
`onRequest` obligation. A plain send still returns on local publication.

## Negotiate across multiple turns

[TenderRounds](../Examples/TenderRounds.lean) replaces the carrier's private
review with a negotiation. Only the initial offer starts the workflow.
The workflow keeps the original input and each typed response across
dispatches. Here is the decision after the first revision.

```lean
let first ← send ask { cents := 21000 } awaiting revised else .declined
ifBound 21000 <= first.cents then do
  send Freight.counter { cents := first.cents }
  return .ok
else do
  let finalOffer ← send ask { cents := 20500 } awaiting revised else .declined
  ifBound 20500 <= finalOffer.cents && first.cents <= finalOffer.cents &&
      input.cents <= finalOffer.cents then do
    send Freight.counter { cents := finalOffer.cents }
    return .ok
  else do
    send Freight.decline { reason := "Insufficient revision" }
    return .declined
```

The compiler derives the bound record from the response exchange.
Each `protocolTurn` contributes a `stages` edge and an `awaitsTurn` edge
to the interaction graph. The linker checks both directions, exact revisions,
payload schemas and phase transitions. The peer must be able to respond
on the very next ticket. A subsequent send must be enabled after that
reply. A second reaction for the same workflow and response is ambiguous.

The carrier publishes its intent and opens the wait in one local PostgreSQL
transaction. The emission ID doubles as the registration. The broker copies
the supplied `replyTo` into `inReplyTo`. Neither side needs a workflow ID.
The registered address changes on every turn, including repeated calls to
the same peer with the same price. Sending again after a lost HTTP response
retries the original intent with the original address.

| Confirmed observation | Effect on the workflow |
| --- | --- |
| No change or only the outgoing message | Keep waiting. |
| Matching response on the next ticket | Journal the observation and settle the inbox prefix together. The next dispatch binds the response. |
| Authority rejects the staged request or consumes the response ticket through another choice or timeout | Record the missed turn and return the declared `else` result. |
| Invalid address, role, payload or history | Reject the confirmation. Preserve the previous committed state. |

These rules also apply when one poll contains both the outgoing message and
its response. Replay reads the recorded answer without resending or contacting
the coordinator. The durable journal is trusted storage. Replay checks the
step, command prefix, recomputed request, registration, peer, reply address,
ticket and result shape. An operator with write access to the journal could
still change a well-typed payload. Separate host and coordinator deployments
retain their own commit boundaries.

The [C# repeated wait tests](../../src/Cohesive.Tests/ExecutionKernel/ProcessReferenceInterpreterPolicyTests.cs)
distinguish exact old targets from unscoped delivery to a newly active wait.
Protocol turns require an exact address throughout. The
[Durable Task adapter](../../src/adapters/Cohesive.Adapters.DurableTask/DurableTaskSequentialProcessSdk.cs)
also distinguishes an activation-local signal from delivery to an external
participant. Here the existing mailbox supplies durable delivery. A local
activation never waits on a network call.

The current profile admits finite serial workflows with one pending turn per
participant mailbox. A follow-up send must be in the response continuation,
possibly inside a branch. Unrelated suspension between a reply and the next
send, pipelined requests and unbounded loops need further linking rules.
The coordinator owns expiry. A supervisor must submit the timeout for the
current ticket. A transport timeout or an idle poll leaves the wait open.
If the local ticket is already gone before staging, dispatch fails as for
a plain send. Cancellation cannot retract a committed outgoing intent.

## Resume a registered workflow

[StockReview](../Examples/StockReview.lean) starts a review independently.
A workflow may receive a reply to its own request, an independently
published notification, or a message from an explicitly addressed sender.
The participant declares which rule applies to each incoming direction.

```lean
def reactions : List Reaction := [
  onMessage answer resume review via reply,
  onMessage released as msg resume review matching input => input.orderId == msg.order,
  onMessage decision as msg resume review(msg.workflowId, msg.registration),
  onMessage acknowledged as msg resume receipt(msg.workflowId, msg.registration)]
```

### Direct reply

Inventory obtains the current return address from its durable wait and
attaches it to the outgoing `ask` envelope as `replyTo`. The manager sees
the request in its role projection. Given that message, the current
conversation ticket and the observation time, its Lean adapter can write

```lean
let address ← request.replyAddress answer
address.reply ticket now "decision-42" row{ approved := true }
```

The type `ReplyAddress answer` fixes the response schema. The helper puts
the address in `inReplyTo`. The sender supplies a fresh emission ID and a
business value. It never needs to look up a workflow ID. The address holds
the exact protocol and response references and a journal-issued opaque
registration. A conversation ticket still addresses one visit to a phase.

The coordinator checks the reverse direction and that the next phase
offers the advertised response. For that response the immediately preceding
offer must be echoed exactly. Other authored choices and timers remain
available. A participant can also receive a direct reply with an address
issued outside the conversation. No implicit propagation crosses unrelated
phases. A reply direction has at most one workflow resumption target.
A delayed reply cannot fall back to a domain lookup.

### Independent notification

The `matching` clause joins the received record to the immutable input
of the named workflow, restricted to current waits for this exact exchange.
This profile supports one direct text field on each side. Empty keys fail.
Durable signal receivers may retain text inputs solely for external
correlation. The participant linker checks the selected fields independently
in Lean and Rust. The guard and deadline are checked after address selection.

Zero candidates produce `participant.inactiveWait`. Two or more produce
`participant.ambiguousWait`. Neither case consumes the local inbox prefix.
Before a successful commit, retrying may see a changed set of registrations.
After commit, replay reads the receipt and never repeats the join. Use an
occurrence-specific reply whenever a reused business key could misdirect
a delayed notification. Include the tenancy boundary in the key or scope
the deployment to a single tenant.

Explicit addressing still accepts two distinct text selectors. A ticket's
`instanceId` is also available when the protocol and workflow share an ID.
Authenticate the coordinator and authorize the sender to address this
workflow before confirming. Possession of an address alone grants no permission.

The workflow owns what happens next. The compiler derives incoming edges
from the linked interaction graph and checks the exact exchange revision
and operation. A one-way signal must match the full ordered payload layout
declared by `onSignal`. A simple `await` observes only the contract. Mixing
those roles for one exchange in one workflow is ambiguous. A request
carrying a reply obligation requires its own request handling.

| Wait | Local confirmation commits | Next activation |
| --- | --- | --- |
| `await acknowledged.target until input.dueAt …` | The workflow journal records an eligible notice as `received`. | Replay follows the declared success edge. |
| `awaitMatch` with `onSignal … decision.target decision.fields …` | The journal retains the typed record as a `buffered` candidate. | The workflow arbitrates among eligible signals and timers. Only the winning branch sees its record. |

The database clock governs admission and arbitration. In particular a
coordinator timestamp cannot revive an expired notice. Each emission is
derived from the local mailbox, ticket position and pinned handler slot.
The receiver locks the live invocation and registration, checks their
history position and resolves the stored method to the exact workflow.
Inactive, mismatched or ineligible delivery leaves the whole new prefix
unconfirmed. The application cannot skip a bad input by confirming the
mailbox separately. An operator must reconcile a permanently stale target.
An exact retry of the last committed reply returns its original local
receipt, including after the workflow finishes. See the
[recovery test](../../rust/src/host/postgres/participant/tests.rs).

## Reconciliation with C#

| Existing evidence | Application here |
| --- | --- |
| [Request obligations](../../src/Cohesive/Execution/InteractionContracts.cs) and [wait registration](../../src/Cohesive.Processes/Execution/ProcessContinuationState.cs) | Exact attempt, stable occurrence and authored terminal branches. An absent deadline in this profile requires open-ended custody. C# also models cancellation, ambiguous outcomes and finite retention policies. |
| [Request/reply crash cuts](../../src/Cohesive.Tests/ExecutionKernel/ChannelAtomicAndRequestReplyCutConformanceTests.cs) and [provider conformance](../../src/Cohesive.Tests/ExecutionKernel/ChannelProviderProtocolConformanceTests.cs) | Separate transport acknowledgement, participant admission and application settlement. Preserve duplicates and reject conflicting replay. |
| [Channel compiler](../../src/Cohesive/Execution/ChannelRealization.cs) | Keep requirements independent of a coherent variant and its evidence. Lean currently checks explicit selections. |
| [PostgreSQL outbox](../../src/adapters/Cohesive.Adapters.Postgres/PostgresEntityOutbox.cs) and [Cosmos inbox](../../src/adapters/Cohesive.Adapters.Cosmos/CosmosDomainEventInbox.cs) | Atomic source publication and retained target identity are distinct premises. Expiring target evidence too early breaks deduplication. |
| [Trace monitor tests](../../src/Cohesive.Assurance.Tests/TraceMonitorTests.cs) | Check replay before lateness. A timer is an explicit control input. Inferring absence from event history would additionally require completeness evidence across every contributing partition. |

The [C# durable executor](../../src/Cohesive/Execution/DurableOperationReferenceExecutor.cs)
checks the response target before consulting an existing receipt.
[Admission tests](../../src/Cohesive.Tests/ExecutionKernel/DurableOperationResultAdmissionTests.cs)
motivate checking the exact ticket and comparing the full input before
classifying a retry. [Continuation validation](../../src/Cohesive.Processes/Execution/ProcessContinuationValidator.cs)
keeps the winner attached to its registration. Rust re-derives that winner
from the serial prefix. The [PostgreSQL recovery profile](../../src/adapters/Cohesive.Adapters.Postgres/PostgresProcessRecoveryProfile.cs)
ties ownership to the store. The [Durable Task interpreter](../../src/adapters/Cohesive.Adapters.DurableTask/DurableTaskDurableOperationInterpreter.cs)
illustrates a different execution authority. One authority still decides each conversation.
Participant stores can now be deployed and recovered independently.

The [SQLite outbox](../../src/adapters/Cohesive.Adapters.SQLite/OUTBOX.md)
separates direct and process publication ownership. Similarly only the
authority admits a message. The participant outbox preserves intent across
attempts. The [Cosmos inbox](../../src/adapters/Cohesive.Adapters.Cosmos/CosmosDomainEventInbox.cs)
compares full canonical evidence before reusing a receipt. This motivates
the exact ticket and input comparison. The [channel delivery model](../../src/Cohesive/Execution/ChannelDeliverySemantics.cs)
also separates transport attempts, durable progress and settlement.
Here the coordinator retains all accepted evidence and a role polls a full
projection. There are no provider leases or independently advancing broker
offsets in this profile.

For local settlement, [PostgreSQL transition receipts](../../src/adapters/Cohesive.Adapters.Postgres/PostgresTransitionReceipts.cs)
and the [SQLite repository](../../src/adapters/Cohesive.Adapters.SQLite/SqliteEntityOutboxRepository.cs)
establish ownership before publication and retain domain refusals.
The Rust receiver borrows the application transaction and reuses flow
dispatch. It stores command outcomes and admission IDs alongside the local
prefix, so a lost reply needs no re-evaluation. As in the
[process control executor](../../src/Cohesive/Execution/ProcessControlReferenceExecutor.cs),
a retry must not advance work twice. The [C# process interpreter](../../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs)
classifies repeated emissions and verifies attempt, token and exact wait
identity. The [Durable Task adapter](../../src/adapters/Cohesive.Adapters.DurableTask/DurableTaskSequentialProcessSdk.cs)
delivers external signals to a resolved process target. This PostgreSQL
profile supports live serial registrations and reuses their existing
arbitration. It has no implicit correlation by contract, no delivery to
paused processes and no cross-database atomic resume.

The [C# interaction envelopes](../../src/Cohesive/Execution/InteractionEnvelopes.cs)
separate the process token target, correlation ID and causative emission.
The [interpreter policy tests](../../src/Cohesive.Tests/ExecutionKernel/ProcessReferenceInterpreterPolicyTests.cs)
exercise repeated waits and late targets. Here the direct return address
uses the unique registration as the request identity. The conversation
retains the request and reply emission IDs separately. Domain correlation
is an explicit current-wait query. This profile omits unscoped early buffering
and tombstone routing. The workflow's own inbound request and reply
obligations remain separate from protocol delivery of one-way signals.

## Next boundaries

1. Check whether each local role can decide from its own observations
   before removing the shared decision authority. A single serial history currently mediates
   all choices. Parallel obligations, compensation and independent journals
   require additional semantics.
2. Generalize exact forwarding to typed projections and predicates where
   the next message needs a different shape. Approval alone cannot assign
   a load. A business transaction must also declare its
   acceptable intermediate states, success conditions and failure remedies.
3. Connect role actions to inbound workflow requests with reply obligations and external inboxes.
   Test interruption before and after publishing each effect, including external and human actions.
4. Qualify reusable request/reply and retained-log constructions. Prove
   safety by projecting implementation histories onto the visible contract.
   State progress separately under assumptions about delivery, scheduling,
   recovery and human response. Keep trusted assumptions visible alongside
   proofs, conformance tests and operational observations.
