# One relational language, multiple interpretations

[Tracking issue #1130](https://github.com/cohesivesystems/cohesive/issues/1130)
covers the first implementation. This document records the direction beyond it.

A developer should declare how to derive a result once. A caller can evaluate
it, publish it, use it as input to a write, or inspect its dependencies.
A storage binding supplies a way to execute the declaration. An assurance
decision records what follows from the evidence available to that execution.

## Two requirements for the design

* **Load Search** returns one document for each existing Load. Stops and line
  items are independent ordered collections. Pagination counts Loads. A Stop
  move can affect two owners. A missing Facility can become present later.
  The runtime needs both the projected values and a way to find affected
  owners without scanning every document.
* **Infrastructure qualification** asks whether one coherent realization
  satisfies a requirement. Atomic publication needs several premises at once.
  Serialization might be supplied by transaction locks, a configured actor or
  fenced leases. A decision must identify the exact construction, evidence,
  scope, operating assumptions and unresolved obligations. Combining parts
  of two alternative deployments could approve an unsafe configuration.

Both cases need typed inputs, lexical bindings, joins, projection, explicit
cardinality and provenance. They need different rules for duplicates, order,
absence, time and admissibility. Keep those distinctions in the IR.

## First implementation

[Rooted.Relation](../Cohesive/Relations/RootedProjection.lean) adds a driver
and key to an existing [typed projection](../Cohesive/Relations/MultiEnrichment.lean).
The [relation syntax](../Cohesive/Syntax/Relation.lean) uses the same lexical
resolver and field checker as catalog queries. The result can be inferred or
checked against an ordered output shape. For example, the [test](../Tests/Relational.lean)
declares a snapshot containing loads, stops and lines.

```lean
def summaries := relation Inputs {
  from l in loads key l.id
  select {
    Id := l.id,
    Stops := collect {
      from s in stops key s.id
      where s.loadId == l.id
      orderBy s.sequence asc
      select { Id := s.id, Sequence := s.sequence }
    }
  }
}
```

Plain `collect` retains every occurrence in input order. Keyed `collect`
requires a nonempty text identity unique among the matches for that owner.
It sorts first by signed integer sequence and then by the identity in UTF-16
ordinal order, reusing the page comparator. A tie in sequence is legal.
No match produces an empty collection. A field sees its driver and its
own child. A sibling cannot contribute rows to that field.

The Lean interpreter evaluates a snapshot. The indexed interpreter can
recognize equality in either orientation and use a hash bucket. The existing
equivalence theorem for batched evaluation now covers ordered groups too.
[Rooted lowering](../Cohesive/Relations/Rooted.lean) recognizes direct owner
equality and direct column selections and derives the existing mapping for
Rust snapshot reads, SQLite acquisition or PostgreSQL backfill. An unsupported
predicate or computed output produces a diagnostic. The compiler cannot drop
the expression to obtain a cheaper plan. Deployment still checks complete
input coverage, identity, physical columns and budgets.

The [capability example](../Examples/Proofs/CapabilityEvidence.lean) runs
a richer correlation in Lean. It selects witnesses by variant, revision,
valid time and recording time and supplies those observations to the existing
[PostgreSQL assessor](../Cohesive/Infra.lean). It exercises a correction
that changes a retrospective answer. It does not change host admission.
[Datalog membership](../Cohesive/Relations/Datalog.lean) now distinguishes a
witnessed fact, a completed derivation without the fact and an unfinished
search. Lean proves every definitive answer agrees with the least fixed point.

## One relation in two roles

[Issue #1134](https://github.com/cohesivesystems/cohesive/issues/1134) unifies
standalone and nested selections. In [the executable example](../Tests/Nested.lean),
the Stop relation knows how to find a Facility. A caller chooses which Stops
to collect. Use `relation` and `Rooted.Relation` in both roles. The previous
separate child declaration is retired.

```lean
def Item := shape { Id : text, Sequence : integer, FacilityName : .nullable .text }
def Document := shape { Id : text, Reference : text, Stops : .collection Item }

def visits : Rooted.Relation Inputs Item := relation Inputs {
  from s in stops key s.id
  select {
    Id := s.id,
    Sequence := s.sequence,
    FacilityName := lookup optional f in facilities key f.id via s.facilityId select f.name
  }
}

def search : Rooted.Relation Inputs Document := relation Inputs {
  from l in loads key l.id
  select {
    Id := l.id,
    Reference := l.reference,
    Stops := collect {
      from s of visits
      where s.loadId == l.id
      orderBy s.sequence asc
    }
  }
}
```

* **Standalone** — `visits.eval snapshot` returns Items in Stop input order.
  Every Stop ID must be unique across that input. It can also be published
  by binding just Stops and Facilities.
* **Collected** — `from s of visits` binds the original Stop. The caller can
  use `loadId` without exposing it in Item. Correlate first, then check IDs
  within each Load and order its Stops. Two Loads may reuse a Stop ID.
  Running the standalone query and joining its output would lose both
  the hidden owner key and this distinction in identity scope.

This follows [C# rooted traversal](../../src/Cohesive.Relations/Authoring/RootedBranch.cs),
which retains the source binding independently of the projection. In Lean,
one field language handles both roles. A named relation is closed. An inline
selection may read the immediate parent. Both become the same keyed operator.
`MultiEnrichment.attach_eval` proves that adding the parent binding preserves
the per-row result, including failure. The example also proves that the named
and inline Load Search definitions are equal by reflexivity.

An optional lookup accepts a text or nullable text reference through
the same typed path. A null reference skips the probe. Present references
compare nonempty text keys exactly. A unique match
contributes its selected scalar, including an empty string if stored. Zero
matches contribute an explicit JSON null. Duplicate matches fail even when
their values agree. Omission of an input bag or a required field fails
admission. The existing required lookup still requires every
present foreign key to resolve. Rooted inputs may declare nullable text directly.
Ordinary entity layouts still reject it.

A keyed collection uses ordinal identity order when you omit `orderBy`.
With an integer order column, identity breaks ties. Each collection groups
its own matches by owner, so two Shipments and two Stops yield two of each.

An optional selection may continue from a matched row. For example, given
a Load `l`, the Equipment row supplies the Type key.

```lean
EquipmentType := lookup optional e in equipment key e.id via l.equipmentId select
  lookup optional t in equipmentTypes key t.id via e.typeId select t.name
```

Every hop binds its own row. Missing Equipment ends the path with null.
[LookupPaths.lean](../Tests/LookupPaths.lean) checks shared prefixes,
absent intermediates and children without sequence numbers. The prepared
Lean interpreter proves that hash probes agree with the reference scan.
See [placement and refresh](Storage.md#follow-optional-paths-across-stores)
for the PostgreSQL and MongoDB interpretation.

Lean can compose relations recursively. Rust supports one collection level
and optional scalar lookups on both driver and child rows. A second collection
level produces a diagnostic with its field path during specialization. Multiple columns selected through the same edge share one
input. Give distinct edges distinct input names. Optional records and
arbitrary computed projections remain open for this profile. See [the placement contract](Storage.md#enrich-a-child-collection-from-mongodb)
for cross-store builds.

### Current limits

The rooted Rust format remains a specialized physical contract. Snapshot
admission there validates every supplied row, including orphan keys. The Lean
projection checks the groups it actually selects. Compare the interpreters on
admitted snapshots. PostgreSQL acquires only children of the current page.
Its stable-input assumption and publication protocol are described in
[Storage](Storage.md#publish-a-rooted-projection-in-postgresql).
For [incremental refresh](Storage.md#refresh-a-published-rooted-projection),
`Rooted.Mapping.impact` interprets the identity and owner paths over before
and after images. A direct child change names its owners. A change to an
optional target yields [input-scoped keys](Storage.md#reverse-lookup-changes).
The published generation resolves those keys to roots, including references
to previously missing targets.

Catalog scans carry entity revisions and trusted partition filters. Snapshot
bags carry no such authority. Keep this boundary explicit. The rooted profile
does not yet compile general catalog plans. Existing point materializations,
nullable lookup mappings and HTTP views continue to use their respective
entry points. This change introduces no universal rule engine or temporal
database dependency.

## What to preserve from C#

| Source | Constraint on the Lean and Rust design |
| --- | --- |
| [RootedRelation](../../src/Cohesive.Relations/Authoring/RootedRelation.cs) and [IndependentCollections](../../src/Cohesive.Relations/Authoring/IndependentCollections.cs) | Retain one compiled definition. Split acquisition only when all selected fields have independent owners. |
| [Rooted page cases](../../src/Cohesive.Relations.Tests/RootedPageTests.cs) and [Load Search cases](../../src/Cohesive.Relations.Tests/LoadSearchPageTests.cs) | Cover missing dependencies, repeated visits, empty branches, distinct budgets and multiple collections. |
| [Temporal joins](../../src/Cohesive.Relations/IR/TemporalQueryJoins.cs) and [execution](../../src/Cohesive.Relations/Execution/RelationQueryTemporalSemantics.cs) | Preserve endpoint inclusion, null-bound behavior, unbounded intervals and target precision. Never silently round a boundary. |
| [Impact compiler](../../src/Cohesive.Storage/Materialization/MaterializationImpactPlanCompiler.cs) and [rebuild](../../src/Cohesive.Storage/Materialization/MaterializationRebuildExecution.cs) | Derive inverse routes from traversal direction and retained images. Keep hydration, checkpoint and publication obligations inspectable. |
| [Capability compiler](../../src/Cohesive.Infra/Realization/InfrastructureCapabilityCompiler.cs) and [tests](../../src/Cohesive.Infra.Tests/InfrastructureCapabilityCompilerTests.cs) | Preserve coherent variants, conjunctions and alternative derivations, ambiguity, evidence and composition cycles, explicit boundary acceptance and exact source references. |

## Next increments and acceptance criteria

1. **Unify relational composition.** Bring named and inline subqueries,
   required and optional lookups, ordered collections and nested records onto
   the same typed field operators. Require identical normalized plans for
   equivalent authoring forms. Project the intended result shape into API
   responses and imports. Preserve missing versus null, duplicate matches,
   empty collections and error order in differential tests. [Facility enrichment](../Tests/Nested.lean)
   exercises the first named collection and optional scalar case.
2. **Generalize materialization.** A declaration refers to a query revision,
   stable result identity and maintenance policy. Derive owner and reverse
   dependencies from its expressions, including missing lookup targets.
   Keep storage, API routes and freshness policy independently selectable.
   Reject unmaintainable shapes or require explicit rebuild-only operation.
   Test moves, deletions, fan-out, interrupted replay and replacement against
   a fresh evaluation. Verify both SQL pushdown and bounded local plans.
3. **Extend temporal relations.** [Temporal flows](Interactions.md#temporal-relations-and-flow-destinations)
   already separate effective and recorded coordinates, select half-open
   windows and query complete snapshots as of the original occurrence in
   Lean. Next, qualify retained history and corrections across authorities.
   Define precision, open ends, overlap, revocation and conflict policies.
   A point observation cannot attest to a whole interval. Continuous
   obligations need evidence for every segment, including gaps and handoffs.
4. **Extend positive Datalog.** Use typed, finite, range-restricted predicates,
   set membership at recursive boundaries and explicit bag semantics for
   ordinary queries. Require fixed-point equivalence for optimized evaluation.
   Permit negation only over a completed lower stratum with a declared closed
   input scope. Capture rule IDs, source spans and witness IDs for derivations.
   A cycle without supporting evidence cannot discharge a requirement.
   Keep distinct supports even if they derive the same fact.
5. **Qualify infrastructure.** Derive demands from the application and
   observations from versioned adapter profiles and probes. Select within
   a single variant, resource authority, partition, protocol and time scope.
   Track assumptions separately from measurements and kernel-checked results.
   Require an explicit policy when multiple constructions qualify. A waiver
   is a scoped, expiring policy decision about an outstanding obligation.
   It cannot derive a capability. Test conflicting evidence, expired waivers,
   lost sessions, stale lease writers and actors during failover.
6. **Solve and reconcile.** Use relational closure to enumerate supported
   constructions. Use SMT for joint numeric and placement constraints and
   optimize only among feasible alternatives. Record the selected assignment,
   rejected alternatives and solver status. A timeout stays unknown. Verify
   returned witnesses against the original demands. Bind every decision to
   the application, catalog, rule, policy and evidence revisions. Incrementally
   re-evaluate affected decisions when observations or assumptions change.

For a concrete serialization obligation, a lock service advertising leases
is insufficient. One realization needs every writer to use the protocol,
a monotonically increasing fence and a repository that atomically rejects
stale fences on every publication path. The derivation reports these premises.
A separate Lean theorem can establish which guarantee follows from them.
Neither rule saturation nor an accepted operating risk proves those premises.

The design takes inspiration from [Soufflé derivation trees](https://souffle-lang.github.io/provenance)
and [Datomic historical views](https://docs.datomic.com/reference/filters.html).
Valid time is a separate Cohesive modeling choice. Keep query-time inputs
explicit so the same decision can be reproduced without an ambient clock.
