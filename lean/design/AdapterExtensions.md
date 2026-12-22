# Extending the runtime with adapters

[Issue #1236](https://github.com/cohesivesystems/cohesive/issues/1236)
introduces one way to select a versioned adapter and check its claims.
[Change feeds](NativeCdc.md) are the first family to use this contract.
The common contract also builds with the Rust host feature alone.

## What an application pins

A family defines an operation and its evidence language. A provider implements
one revision of that family. An instance supplies settings. The common
[Lean declaration](../Cohesive/Portable/Adapter.lean) uses
`Adapter Settings Evidence`. Each adapter package supplies both types.

| Field | Meaning | Example |
| --- | --- | --- |
| `family` | Exact semantic port and revision | `cohesive/change-feed@2` |
| `provider` | Implementation contract and revision | `postgres/pgoutput@1` |
| `schema` | Exact configuration codec and revision | `postgres/logical-replication@1` |
| `capabilities` | Evidence typed by the family | Resource, feedback, delivery guarantees and limits |
| `settings` | Provider-specific configuration object | Publication and slot names |

The first four fields form the profile. A schema reference identifies the codec in the adapter package. The artifact carries no inline schema definition. The selection embeds that profile
alongside settings. Resource names come from the family mapping. The host
resolves URLs and credentials separately. Keep secrets out of settings.
An application artifact contains data only. Lean checks and lowers the
authoring declaration before serializing it.

The [host catalog](../../rust/src/plan/adapters.rs) starts from trusted
registrations. A deployment can select an installed adapter. It cannot
install code, grant itself a capability or request a fallback version.
Register each provider revision once per family. The catalog checks the
family revision, resolves the exact provider revision, then compares the
configuration reference and all typed evidence. The family still checks
that the evidence satisfies this use. The selected factory must strictly
decode settings and perform offline validation before any resource I/O.

A profile is a claim by the adapter author. Live checks such as replication
slot health and collection identity remain the provider's responsibility.
The subscription fingerprint covers the entire selection, including
settings. Changing the provider revision, schema, evidence or settings
invalidates the prior deployment pin. A revision identifies an immutable
contract by convention. The catalog does not hash or authenticate installed
executables. Hosts must control which implementations they register.

## Add a change feed provider

The [Lean test package](../Tests/FeedExtension.lean) and
[external Rust reader](../../rust/tests/change_feed.rs) make up a working
extension. The package declares its own typed configuration.

```lean
structure FixtureSettings where
  reference : String
  deriving Lean.ToJson

def fixture : Adapter FixtureSettings FeedCapabilities :=
  ⟨⟨changeFeedFamily, ⟨"example/fixture", 1⟩, ⟨"example/reference", 1⟩,
    ⟨"fixture", false, {
      guarantees := [.afterImage, .beforeImage, .checkpointReplay, .deletes, .everyMutation, .inputOrder]
      maxChanges := 1
      retentionMs? := some 60000 }⟩⟩⟩

def fixtureFeed (t : Portable.Wire.Placement.RootedTable) :=
  changeFeed (ChangeFeedProvider.define t fixture ⟨"from extension"⟩ fun _ => pure [])
```

The last function checks the input mapping and returns any exclusive
resource names. This fixture needs none. The
[built-in adapters](../Cohesive/Adapters/ChangeFeed.lean) check column
mappings and declare PostgreSQL publication and slot claims. A conflict
on the same resource fails before provisioning. A shared resource must
have a single compatible resource kind.

Export the profile from trusted Lean source with
`(Lean.toJson fixture.profile).compress`. In an embedding host, pair that
profile with a typed factory. Do not read the trusted profile from the
incoming deployment.

```rust
let mut catalog = ChangeFeedCatalog::builtins()?;
catalog.register(profile, prepare)?;
let subscription = SubscriptionWorker::load_with(bytes, &catalog)?;
```

Start with `ChangeFeedCatalog::empty()` to restrict the available providers.
The default CLI includes PostgreSQL and optionally MongoDB. Additional
providers are compiled into an embedding host. There is no dynamic library
loading. The built-in PostgreSQL settings codec and both built-in profiles
are generated from Lean. A downstream package supplies its own matching
settings decoder. Use a named Serde record with `deny_unknown_fields`.

The factory receives a `FeedMapping` and decoded settings. Check the key,
physical mapping and provider constraints. Reserve exclusive names using
`claim`. Return a `ChangeFeedReader` that can start from a durable cursor
in a fresh process. The worker calls the prepared reader once per operation.
It makes no catalog lookup per change. Reader futures are boxed at the I/O
boundary. No performance claim is made for this change.

List only supported guarantees in the declaration order of `FeedGuarantee`.
Registration checks this order, unique guarantees, resource kind and valid
limits before reserving the provider revision. A rejected registration
leaves the revision available for a corrected profile. A structurally valid
reader may still lack a guarantee needed by a particular subscription.
The [subscription matcher](NativeCdc.md#match-subscription-requirements-to-delivery-evidence)
checks the selected plan against this evidence. Supply a positive
`maxChanges` within the interpreter limit and omit `retentionMs?` unless
a minimum replay duration is known. The fixture assumes a 60-second window.
The current family requires a fenced baseline. Reject lost history. Validate the scope before interpreting a token. A provider
requiring explicit settlement must implement idempotent feedback after
publication. The default settlement implementation fails closed. The worker
checks returned input names and progress and owns the atomic publication.
A push-only feed or a provider without before images needs a separate
realization that establishes those guarantees.

## Add a publication provider

Use `publicationStore resource adapter settings` to select an
`Adapter Settings PublicationCapabilities`. A provider advertises the
guarantees of one exact configuration in declaration order. The
[Lean example](../Tests/SubscriptionPublication.lean) checks weaker
profiles across cursor and explicit settlement for one and two destinations.
The [Rust counterpart](../../rust/tests/publication.rs) verifies the same
decisions through a downstream registration without opening a connection.

Register a strict settings decoder and factory in `PublicationCatalog`.
Pass the feed and publication catalogs to
`SubscriptionWorker::load_with_catalogs`. A factory prepares a
[PublicationStore](../../rust/src/host/publication.rs). The store inspects a
committed record and acquires a turn that pairs the prior record with a
single-use writer. Preserve the opaque binding, state and digest together.
Dropping the writer must release ownership without publishing. An ambiguous
commit requires a fresh read. The worker alone evaluates changes, checks
receipt identity and confirms provider feedback.

The [PostgreSQL and SQLite implementations](Subscriptions.md#choose-a-publication-authority)
illustrate two visibility strategies. The Lean-generated rule table and
20 omission cases run offline. The live subscription suite checks both
stores against the same OrderSplit rebuilds, including a suppressed
switch, lost receipt confirmation and concurrent workers.

## Scope and conformance

The C# [durable operation catalog](../../src/Cohesive/Execution/DurableOperationAdapterCatalog.cs)
and [source catalog](../../src/Cohesive.Storage/EntityRelationQuerySourceCatalog.cs)
reject ambiguous registrations. The C# [capability matcher](../../src/Cohesive.Storage/Materialization/MaterializationCapabilities.cs)
distinguishes requested properties from supplied evidence and limits.
The [SQL extensibility tests](../../src/Cohesive.Tests/Sql/SqlAdapterExtensibilityTests.cs)
exercise an external adapter through public contracts. Those rules inform
the standalone catalog and downstream reader tests here.

The shared model leaves family-specific operations, capability matching,
live assurance and negotiated limits to the owning compiler. To extend it
to storage, channels, integrations, durable execution or API transports,
define the family's port, evidence, admission checks and runtime handler
before registering providers. Existing interpreters for those blocks have
not been migrated. Keep a distinct realization for the retained PostgreSQL
catalog with one global ordinal across inputs.

Run `cargo test --locked --test adapter_catalog` from `rust/` for the
driver-independent catalog. Run `cargo test --locked --features databases
--test change_feed` for offline registration and subscription admission.
CI regenerates [the vectors](../../rust/tests/feed_vectors.jsonl) with
`lake env lean -DwarningAsError=true --run Tests/FeedExtension.lean` from
`lean/` and compares them before Rust runs. The [live CDC suite](NativeCdc.md)
uses the same fixture for cold-worker recovery and oversized-page rejection
against a disposable warehouse.
