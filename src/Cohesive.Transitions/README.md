# Cohesive.Transitions

[Authorize callers at the host boundary](caller-authorization.md)

[Reject a command without changing state](transition-admission.md)

[Coordinate a transition with related state](relation-writes.md)

[Machine-bound transitions and retries](machine-replay.md)

## Instance composition

`DomainModel` offers optional instance authoring over `DomainModelBuilder`: declare entities in the derived constructor and use inherited `Definition`. First access freezes the builder and caches the exact immutable entity catalog; late additions fail. Explicit authoring uses no reflection discovery or virtual construction hook. Optional scoped discovery uses the same POCO shape projection.

`Cohesive.Transitions` models one entity change as portable, inspectable semantics: admission rules, branching,
sparse updates, invariants, interactions, machine movements, and typed outcomes.

Canonical execution IR declares `IImmutableExecutionDefinition`, so repeated typed reads share
document-owned immutable decoding. Integrity, canonical-wire, contextual semantics, and deployment
admission remain independently validated. See [immutable execution preparation](../../docs/performance/immutable-execution-preparation.md).

## Install

```bash
dotnet add package Cohesive.Transitions
```

## Start with an immutable record

In a .NET 10 console project with `Cohesive.Transitions` installed, replace `Program.cs` with
the following code and run `dotnet run`. It prints `True` for a valid definition. This
step checks authoring without executing a command or connecting to a database.
The transition reads ordinary record properties without requiring an `Entity<T>` base class.

```csharp
using System;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.IR;

var entity = ObjectEntityDefinition.For<RunControl>(new("run-control"));
var metadata = new TransitionAuthoringMetadata(
    new("run-control/approve"), new("revision/1"), new("body"),
    new(new(TransitionAuthoring.Producer), new("example/run-control"), DocumentOrigin.Generated));

var approve = TransitionAuthoring.Create<RunControl, ApproveRun, string>(
    entity.Shape,
    metadata,
    transition => transition
        .Invariant(new("valid-status"), state => state.Status != "invalid")
        .Requires(new("eligible"), (state, input) => state.Eligible && input.Approved,
            (state, input) => "rejected")
        .Set(new("approve"), state => state.Status, "approved")
        .Return(new("result"), TransitionOutcomeDisposition.Applied, "approved"));
Console.WriteLine(approve.IsValid);

public sealed record RunControl(bool Eligible, string Status);
public sealed record ApproveRun(bool Approved);
```

The shape and the restricted expressions produce the same canonical Transition IR as explicit entities and direct IR
authoring. Compile the document once and reuse its plan. Invocation expressions read the original observation;
ordered patches produce a candidate observation, and invariants check that candidate. Event payloads
can explicitly select the validated candidate with `After`. Neither authoring nor execution
mutates the record. [POCO authoring and execution](POCO_AUTHORING.md) covers materialization, names, value-object
contracts, and the supported subset.

## Entity field updates

For a declarative `Entity<T>` field, both `Set(entity => entity.Status, "ready")`
and `Set(entity => entity.Status, (_, input) => input.Status)` use the entity-field
selector overload. Their step identity is `set/Status`, independent of authoring
order. `SetNull(entity => entity.OptionalValue)` produces a Set patch containing
JSON null; it does not remove the field. Nullable value types are checked by the
method's generic constraints; reference fields must also permit null in their
semantic contract. Use `Remove` when absence is intended.

Updating the same field more than once, including in different branches, requires
explicit step IDs. Duplicate field-named IDs produce ordinary duplicate-node
validation diagnostics. Explicit-ID overloads remain available for every update.
For POCO properties, both `.Set(r => r.Active, false)` and `.Set(r => r.ApprovedBy, (_, input) => input.Actor)` use authoring-order identities.

## Candidate state and composition

`TransitionStateProjector.ApplyToEntity` prepares a validated entity candidate from a canonical
`TransitionDecision`. API, service, and process transition consumers share its version and
patch-before-value rules. Commit fences and emission ownership remain at their execution boundaries.
See [entity/transition/process composition](../../docs/decisions/entity-transition-process-composition.md)
for the implemented boundary and the remaining CRUD, history, and reconstitution work.

## Explicit entity declarations

The C# entity surface discovers fields and produces the canonical observation shape. Ordinary field declarations do
not require node IDs:

```csharp
public enum LoadStatus { Draft, Assigned }
```

<!-- docs-sync:transitions-entity:start -->
```csharp
public sealed class Load : Entity<Load>
{
    public Load()
    {
        Status = Field(nameof(Status), LoadStatus.Draft);
        CarrierId = Field<string?>(
            nameof(CarrierId),
            initialValue: null,
            configure: field => field.Optional());

        Invariant(
            "AssignedLoadsHaveACarrier",
            load => load.Status != LoadStatus.Assigned ||
                    load.CarrierId != null);
    }

    public Field<LoadStatus> Status { get; }

    public Field<string?> CarrierId { get; }
}
```
<!-- docs-sync:transitions-entity:end -->

Transition authoring then uses restricted typed expressions over the current entity observation and a typed input.
Those expressions lower immediately into canonical IR; arbitrary method calls, hidden I/O, captured runtime state,
loops, and mutation are rejected.

## What a Transition produces

- A canonical, persistable `ExecutionDefinitionDocument`.
- Exact input, entity-observation, and outcome contracts.
- Admission rules and deterministic branch structure.
- An algebraic sparse patch rather than in-place entity mutation.
- Interaction intents and machine movements when declared.
- Candidate-state invariant checks and typed outcome evidence.
- Structured source maps, validation diagnostics, and a semantic fingerprint.

The document is the semantic authority. The typed handle, static plan, reference interpreter decision, repository
commit, and emitted interaction envelopes are projections or interpretations of that exact document.

For top-level enum and nullable enum outcomes, offline execution, change previews,
local PostgreSQL transitions and the typed ASP.NET entity and service bindings
read the same case-sensitive wire name on acceptance and rejection.
Bare enums use the declared member name. With the standard
string enum converter, `JsonStringEnumMemberName` determines the wire name.
Undeclared values, numeric tokens and alternate spellings are invalid.
This rule leaves application JSON settings and nested record decoding unchanged.

## Current authoring boundary

Entity shape discovery and common field defaults are convention-driven. The current Transition builder keeps stable
identities explicit for durable rules, branches, updates, and outcomes; advanced examples and the canonical IR are
therefore documented separately. Additional identity conventions should be added to the authoring API before they are
presented as ordinary syntax.

## Use it when

- Entity invariants and legal changes should be explicit and reusable across hosts.
- A decision must be testable without a database, message broker, or HTTP endpoint.
- Storage needs a sparse patch and exact concurrency evidence rather than an opaque callback.
- Processes, APIs, presentation actions, and tooling should reference the same domain behavior.

## Continue

- [Internals](INTERNALS.md) contains the complete explicit authoring example, canonical IR, persistence, compilation,
  reference interpretation, and expression-site details.
- [Execution kernel guide](../../docs/EXECUTION_KERNEL_GUIDE.md) explains Transition linking and execution boundaries.
- [`Cohesive.Storage`](../Cohesive.Storage/README.md) attaches repository and commit interpretations.
- [`Cohesive.Processes`](../Cohesive.Processes/README.md) coordinates Transition invocations with other semantic work.

## Start a multi-entity domain

`DomainModelBuilder.Entity<T>(semanticName)` returns a typed `DomainEntity<T>` retaining the
exact definition in the built entity catalog. Declare it once, then attach downstream concerns:

```csharp
var domain = new DomainModelBuilder().Version("1");
var orders = domain.Entity<Order>("orders");
var reservations = domain.Entity<Reservation>("reservations");
var reservationOrder = reservations.References(reservation => reservation.OrderId, orders);
var definition = domain.Build();
```

`entity.Definition` supplies transition/storage authority. `entity.QueryShape(author)` imports that
exact graph into a Relations expression session, avoiding an independently inferred CLR query shape.
`author.Source(entity)` combines that import with source creation when a separate shape handle is unnecessary.
`References` uses an existing Relations relationship definition and names the target observation identity;
it does not create a foreign key, establish tenant scope or enforce authorization. The typed handle carries
both exact endpoint documents, imported automatically by forward and inverse traversal. Explicit imports
remain valid; conflicting session registrations fail closed. A traversal retains
the separately declared relationship in its authoring catalog. Entity handles contain no runtime state,
persistence or workflow. See the [runnable fulfillment example](../../eng/examples/aspire-first/README.md).

Domain entity handles expose `entity.Transition<TInput, TOutcome>(id, revision, configure)` and
`entity.Transition<TOutcome>(...)` for Unit-input operations. These delegate to `TransitionAuthoring.Create`
with the entity's exact declared shape and caller attribution; no parallel model or invocation-time
compilation is introduced. Instance methods retain the entity type without repeating it as a method
argument; generic extension receivers cannot partially infer explicit method type arguments here.

For direct commands without payloads use `entity.Command<TOutcome>(configure, id: "meters/reset")`.
The explicit `Command<Unit, TOutcome>` spelling produces the same contract. Both require
an ID and collect typed events for [prepared execution and bodyless POST binding](../Cohesive.Storage/README.md#direct-commands-with-postgresql).

## Optional transition node IDs

Import `Cohesive.Transitions.Authoring` to omit node IDs, including on nested choices,
matches, cases, fallbacks, locals, collection edits and invariants. For example, an order
can reject a shipment above its remaining quantity without naming the branch nodes.

```csharp
t.Choose(choice => choice
    .Case((o, c) => c.Quantity > o.Remaining,
        branch => branch.Return(TransitionOutcomeDisposition.DomainRejected, "too many"))
    .Fallback(branch => branch.Return("ok")));
```

The authoring builder assigns IDs before lowering. Order-based IDs use the body ID,
step kind and a shared ordinal across nested branches. Inserting an implicit step can
renumber later implicit nodes. Keep an explicit ID for any step referenced across edits.
Existing field-based conventions stay in effect. Definition IDs, revisions, event contracts
and referenced machine edges still identify the domain concepts the steps use.

## Declaring a CLR event and deriving its population and replay

Use a record when the event fields are part of the domain vocabulary. The record fixes the
payload before a command exists. The producer supplies the state transformation.

```csharp
using Cohesive.Transitions.Authoring;

var accounts = new DomainModelBuilder().Entity<Account>("accounts");
var applied = accounts.Event<PaymentApplied>();
var pay = accounts.Transition<ApplyPayment, bool>(new("pay"), new("1"), t => t
    .Requires((s, c) => c.Authorized, (_, _) => false)
    .Set(s => s.Balance, (s, c) => s.Balance - c.Amount * c.ExchangeRate)
    .Emit(applied)
    .Return(true));

record Account(decimal Balance);
record ApplyPayment(decimal Amount, decimal ExchangeRate, string Currency, bool Authorized);
record PaymentApplied(decimal Amount, decimal ExchangeRate, string Currency);
```

The event includes Currency because the record declares it. Authorized stays on the command.
The canonical identity is `shape.entity.accounts/events/payment-applied` at revision 1.
Use `accounts.Event<PaymentApplied>(new("billing/paid"), new("2"))` to pin both values.
Inspect `applied.Contract.Document` before authoring and `pay.DerivedEvent!.Evolution` afterward.

Matching uses ordinal serialized names, including JsonPropertyName, and requires the same
portable type, cardinality, presence, nullability and field annotations. To rename Amount to
OriginalAmount on the event, change the record and replace the emission with

```csharp
.Emit(applied, e => e.Map(f => f.OriginalAmount, c => c.Amount))
```

Map overrides the name convention for that target only. The reducer reads OriginalAmount
wherever the state update read Amount, including through locals.

### Sharing a calculation between an assignment and an event

Use `Let` when the event records a business quantity that also appears in an assignment.
Here the debit excludes a separate fee.

```csharp
using Cohesive.Transitions.Authoring;

var accounts = new DomainModelBuilder().Entity<Account>("accounts");
var posted = accounts.Event<PaymentPosted>();
var pay = accounts.Transition<Pay, bool>(new("post"), new("1"), t =>
{
    var debit = t.Let("debit", (s, c) => c.Payment.Amount * c.Payment.ExchangeRate);

    t.Set(s => s.Balance, (s, c) => s.Balance - debit.Value - c.Fee)
        .Emit(posted, e => e
            .Map(f => f.Debit, debit)
            .Map(f => f.Currency, c => c.Payment.Currency))
        .Return(true);
});

record Account(decimal Balance);
record Pay(Payment Payment, decimal Fee);
record Payment(decimal Amount, decimal ExchangeRate, string Currency);
record PaymentPosted(decimal Debit, decimal Fee, string Currency);
```

For a balance of 300, a payment of 100 EUR at 1.15 and a fee of 5, the event contains
`PaymentPosted(115, 5, "EUR")`. The balance falls by 120 to 180. Fee comes from the
matching command property. Replay sets the balance to `s.Balance - f.Debit - f.Fee`
without recomputing the conversion.

The transition evaluates the calculation once when it reaches Let. Use `debit.Value`
inside a translated expression or pass `debit` directly to Map. Reading Value as ordinary
CLR code throws. A handle belongs to its declaring transition and is visible only in
that sequence and descendant branches. Give each binding a unique name.

Replay keeps any locals still required after substituting event fields. A separate use of
the original amount or rate in another assignment still needs an event source.

### Storing a computed result

A typed event can retain a calculation instead of the inputs used to obtain it. Both selectors
can traverse nested properties. The target must be a property path and the source must lower
to a portable command expression.

```csharp
using Cohesive.Transitions.Authoring;

var accounts = new DomainModelBuilder().Entity<Account>("accounts");
var posted = accounts.Event<PaymentPosted>();
var pay = accounts.Transition<Pay, bool>(new("post"), new("1"), t => t
    .Set(s => s.Balance, (s, c) => s.Balance - c.Payment.Amount * c.Payment.ExchangeRate)
    .Emit(posted, e => e
        .Map(f => f.Details.Debit, c => c.Payment.Amount * c.Payment.ExchangeRate)
        .Map(f => f.Details.Currency, c => c.Payment.Currency))
    .Return(true));

record Account(decimal Balance);
record Pay(Payment Payment);
record Payment(decimal Amount, decimal ExchangeRate, string Currency, string PrivateNote);
record PaymentPosted(Posting Details);
record Posting(decimal Debit, string Currency);
```

For 100 EUR at 1.15 the event contains only Details.Debit (115) and Details.Currency (EUR).
The generated evolution reads `s.Balance - f.Details.Debit`. It never needs the original
rate or PrivateNote. Choose a contract that also retains the original terms if needed for audit.

Substitution uses the largest matching expression in the portable IR before descending into
its operands. Operand order and grouping matter. A separate use of Amount still needs a
mapping. Each mapped expression runs at emission, even when a conditional state update
would skip it. Include any necessary guards in the mapped expression itself.

Nested construction supports required single records. Matching paths use serialized member
names at every level. A compatible whole-record mapping retains all its members and supplies
descendant reads. Map individual leaves for a narrower contract. Mapping a parent and its
child simultaneously is ambiguous and rejected. Use explicit projections and reducers for
collection traversal, nullable intermediate records or algebraic transformations.

### Capturing the resulting balance

When the event should record the balance actually reached, declare that field on the event.
The conversion rule then appears only in the assignment.

```csharp
using Cohesive.Transitions.Authoring;

var accounts = new DomainModelBuilder().Entity<Account>("accounts");
var posted = accounts.Event<BalancePosted>();
var pay = accounts.Transition<Pay, bool>(new("post"), new("1"), t => t
    .Set(s => s.Balance, (s, c) => s.Balance - c.Payment.Amount * c.Payment.ExchangeRate)
    .Emit(posted, e => e
        .Before(f => f.PreviousBalance, s => s.Balance)
        .After(f => f.NewBalance, s => s.Balance)
        .Map(f => f.Debit, (before, after, c) => before.Balance - after.Balance)
        .Map(f => f.Currency, c => c.Payment.Currency))
    .Return(true));

record Account(decimal Balance);
record Pay(Payment Payment);
record Payment(decimal Amount, decimal ExchangeRate, string Currency);
record BalancePosted(decimal PreviousBalance, decimal NewBalance, decimal Debit, string Currency);
```

Starting at 300, a payment of 100 EUR at 1.15 produces `BalancePosted(300, 185, 115, "EUR")`.
Debit measures the net decrease. If the same transition also applies fees, that difference
includes the fees. Store the converted payment separately when the distinction matters.

`Before` reads the admitted observation. A payload that reads `After` waits for all assignments,
derived field recomputation, invariants and machine validation, even if Emit appears first.
A rejected transition skips that payload. Ordinary emissions keep their existing evaluation
timing. The resulting intents retain their declared order.

A direct final field mapping covers a Set or Increment at the exact same path. The generated
evolution sets Balance from NewBalance and drops locals used only by the original calculation.
PreviousBalance and Debit are additional context. Replay does not invert a computed difference
or infer a replacement from a parent or child path. Other assignments still need sufficient
event data.

### Mapping diagnostics

Authoring raises `EventMappingException` with `EventId`, `Field` and a stable `Code`.

- `EventMappingException.Population` identifies an event member without a compatible source.
  Select a compatible command property with Map or correct the declared type.
- `EventMappingException.Replay` identifies a command member missing from the event and
  names an affected state path. For example, removing ExchangeRate prevents replay of Balance.

Typed and inferred events share the straight-line transition restrictions described below.
Only the inferred form uses Include.

## Inferring the payload from a transition

Declare the business fact on the entity, then reference it from a producer.

```csharp
using Cohesive.Transitions.Authoring;

var accounts = new DomainModelBuilder().Entity<Account>("finance/accounts");
var paymentApplied = accounts.Event(new("PaymentApplied"), new("1"));
var pay = accounts.Transition<Payment, bool>(new("pay"), new("1"), t => t
    .Requires((s, c) => c.Authorized, (_, _) => false)
    .Set(s => s.Balance, (s, c) => s.Balance - c.Amount * c.ExchangeRate)
    .Emit(paymentApplied, e => e.Include(c => c.Currency))
    .Return(true));

record Account(decimal Balance);
record Payment(decimal Amount, decimal ExchangeRate, string Currency, bool Authorized);
```

The compiler follows the input dependencies of state updates, including referenced locals.
It retains Amount and ExchangeRate for replay and Currency for business context. Authorized
only gates admission. An accepted payment of 100 EUR at 1.15 reduces a 300 balance to 185.
Replaying the event performs that calculation without checking authorization or emitting again.

- `accounts.Event("PaymentApplied")` uses `shape.entity.finance/accounts/events/PaymentApplied` at revision 1.
  The two-argument overload above uses the exact supplied identity.
- Inspect `pay.DerivedEvent!.Contract` for the interaction document and `pay.DerivedEvent!.Evolution`
  for the generated pure transition. Preserve both alongside the command document. The payload
  is a portable object contract. No generated CLR record or assembly is required.
- Include accepts direct input members. Names are deduplicated and sorted ordinally. Review
  inferred fields before publishing. An entire selected object includes all its members.
  For nested command paths use a declared CLR event with Map. Whole-command replay needs an explicit reducer.
- One derived event can cover a straight-line body of updates, locals and emissions ending in
  an applied outcome. The declaration covers the whole body, including later updates. Use
  explicit contracts and evolutions for creation, branching bodies and machine transitions.
- `Command` collects the event in its interaction catalog. For standalone `Transition` add the
  contract to the host catalog when publishing. Private event sourcing uses
  `EntityRuntime.For(accounts).EventSourced().Record(pay)` from Cohesive.Storage.

## Explicitly projecting a typed domain event

An event with the same revision for its contract and payload needs two stable identifiers.
The shipment command and its event can have different payloads.

```csharp
using Cohesive.Execution;
using Cohesive.Transitions.Authoring;

var orders = new DomainModelBuilder().Version("1").Entity<Order>("orders");
var shipped = InteractionContractAuthoring.CreateDomainEvent<Shipped>(new("orders/shipped"), new("1"));
var ship = orders.Transition<Ship, string>(new("orders/ship"), new("1"), t => t
    .Requires((o, c) => c.Quantity > 0 && c.Quantity <= o.Remaining, (_, _) => "denied")
    .Set(o => o.Remaining, (o, c) => o.Remaining - c.Quantity)
    .Emit(shipped, (_, c) => new Shipped(c.Quantity, "each"))
    .Return("ok"));

record Order(string Id, long Remaining);
record Ship(long Quantity);
record Shipped(long Quantity, string Unit);
```

The event factory in `Cohesive.Execution` generates provenance from the definition ID.
Use its full overload for independent schema revisions or custom provenance.
Check `shipped.Validation` and include `shipped.Document` in the interaction catalog.
The typed emission lowers to the same exact contract reference and portable expression as
`Emit(new("shipped"), shipped.Document.Reference, (_, c) => new Shipped(c.Quantity, "each"))`, with an order-derived node ID.
Use an explicit ID when edits must preserve node identity. The host still owns authority,
durability, publication and subscriber delivery.

## Scoped entity discovery and explicit-model verification

Discovery is an opt-in authoring producer, not assembly-wide convention-based semantics:

```csharp
sealed class SalesModule;

[DomainEntity(typeof(SalesModule), "sales/order")]
public record Order(string Id, int Quantity);

var declarations = DomainDiscovery.For<SalesModule>();
var builder = new DomainModelBuilder().Version("1");
var order = builder.Discover(declarations, entities => entities.Entity<Order>());
var model = builder.Build();
```

Only attributed types belonging to the selected marker in **its own assembly** participate.
No unrelated loaded assemblies, constructors or property getters are evaluated. Stable entity
names are explicit; properties use the existing `ObjectEntityDefinition` projection, including
serialized member names. Reflection metadata and definitions are prepared once per module.
For trimmed/AOT applications, preserve the selected types and their public properties or use
explicit registration; reflection discovery is annotated as requiring unreferenced code.

An explicit model can verify discovery coverage at completion, regardless of registration order:

```csharp
var builder = new DomainModelBuilder().Version("1")
    .VerifyDiscovery(declarations, DomainDiscoveryCoverage.ExactMembership);
var order = builder.Entity<Order>("sales/order");
var model = builder.Build();
```

The default `DiscoveredEntities` mode requires all discovered entities but allows additional
explicit entities. `ExactMembership` also rejects extras. `declarations.Exclude<Order>("Owned by
another service")` returns a new catalog retaining the omission reason; unknown exclusions fail.
`DomainModel` subclasses expose the same protected `Discover` and `VerifyDiscovery` operations.
`declarations.Verify(model)` returns structured diagnostics without throwing; builder completion
raises `DomainDiscoveryException` with all failed coverage and state-shape checks.

Verification compares canonical state-shape identity, not CLR reference identity. It does **not**
infer or verify behavioral invariants, transitions, relationship semantics, identity policy,
storage or infrastructure. Those remain explicit declarations. Exclusion reasons and CLR module
membership are inspectable authoring metadata; only canonical entities enter the portable IR.
This check detects registration omissions and shape drift, not independent proof of domain correctness.

The running Aspire fulfillment domain uses discovery and typed handles for its order, inventory,
and reservation entities; existing transitions, relationships, queries and storage all consume
those same definitions. Discovery does not require re-registering an entity to attach behavior.
Model activation calls `IAuthoringModel.Complete`, which performs scheduled verification before
returning models to their consumers. For manual construction, request `Definition` during setup:
its first access can throw `DomainDiscoveryException` and caches that failure.

Discovered shapes are cached, but each domain owns distinct entity definitions. Prefer the
projection overload below for discovery. Keep `Entity<T>(name)` for explicit declarations;
matching named adoption remains supported for code shared between the two authoring modes.
Storage bindings still reject handles from a different domain instance.

For instance models, discovery and property assignment can be one expression:

```csharp
(Orders, Inventory, Reservations) = Discover(DomainDiscovery.For<FulfillmentDomain>(),
    entities => (entities.Entity<Order>(), entities.Entity<InventoryItem>(), entities.Entity<Reservation>()));
```

The builder exposes the same projection overload. Selection receives a read-only, domain-owned
scope containing only this catalog's included declarations. It cannot escape the model's freeze
rules by retaining a mutable builder. The callback selects from staged definitions before
registration. If it throws (including selection of an excluded type), discovery adds nothing,
and the builder can be corrected and reused. External side effects performed by callbacks are
not rolled back. Builder mutation and materialization through captured references are rejected
while selection runs; the guard is cleared even when selection throws. Escaped handles from a
failed selection are not registered and do not match a subsequent registration's storage authority.
Plain discovery delegates to the same staged registration path as projected discovery. There is
no separate allocation-optimized path or performance claim.

A retained handle from a failed selector is not revoked: it still describes a valid immutable
entity and can author transitions or relationships. It is not registered in the failed domain,
and does not become the authority of a later successful registration. Storage bindings for that
successful domain reject it, even if its canonical shape is identical. Discovery provides atomic
registration, not a capability sandbox for caller-owned authoring objects. A discovered CLR type cannot be re-registered under a different semantic
name: `Entity<Order>("different-name")` fails without changing the domain.
