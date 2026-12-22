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

## Reconciliation with C#

| Existing evidence | Application here |
| --- | --- |
| [Request obligations](../../src/Cohesive/Execution/InteractionContracts.cs) and [wait registration](../../src/Cohesive.Processes/Execution/ProcessContinuationState.cs) | Exact attempt, stable occurrence and authored terminal branches. An absent deadline in this profile requires open-ended custody. C# also models cancellation, ambiguous outcomes and finite retention policies. |
| [Request/reply crash cuts](../../src/Cohesive.Tests/ExecutionKernel/ChannelAtomicAndRequestReplyCutConformanceTests.cs) and [provider conformance](../../src/Cohesive.Tests/ExecutionKernel/ChannelProviderProtocolConformanceTests.cs) | Separate transport acknowledgement, participant admission and application settlement. Preserve duplicates and reject conflicting replay. |
| [Channel compiler](../../src/Cohesive/Execution/ChannelRealization.cs) | Keep requirements independent of a coherent variant and its evidence. Lean currently checks explicit selections. |
| [PostgreSQL outbox](../../src/adapters/Cohesive.Adapters.Postgres/PostgresEntityOutbox.cs) and [Cosmos inbox](../../src/adapters/Cohesive.Adapters.Cosmos/CosmosDomainEventInbox.cs) | Atomic source publication and retained target identity are distinct premises. Expiring target evidence too early breaks deduplication. |
| [Trace monitor tests](../../src/Cohesive.Assurance.Tests/TraceMonitorTests.cs) | Check replay before lateness. A timer is an explicit control input. Inferring absence from event history would additionally require completeness evidence across every contributing partition. |

## Next boundaries

1. Project local role obligations and check information availability before
   distributing a choreography. A single serial history currently mediates
   all choices. Parallel obligations, compensation and independent journals
   require additional semantics.
2. Generalize exact forwarding to typed projections and predicates where
   the next message needs a different shape. Approval alone cannot assign
   a load. A business transaction must also declare its
   acceptable intermediate states, success conditions and failure remedies.
3. Generate the Rust interpreter contract and connect it to existing
   workflow waits, inboxes and storage authorities. Test interruption before
   and after publishing each effect, including external and human actions.
4. Qualify reusable request/reply and retained-log constructions. Prove
   safety by projecting implementation histories onto the visible contract.
   State progress separately under assumptions about delivery, scheduling,
   recovery and human response. Keep trusted assumptions visible alongside
   proofs, conformance tests and operational observations.
