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

## Reusable nested relations and optional lookups

[Stage two](https://github.com/cohesivesystems/cohesive/issues/1132) extends
keyed collections with a projection that can be named independently of the
parent. In [the executable example](../Tests/Nested.lean), the Stop selection
knows how to find a Facility. Its caller chooses which Stops to collect.

```lean
def Item := shape { Id : text, Sequence : integer, FacilityName : .nullable .text }
def Document := shape { Id : text, Reference : text, Stops : .collection Item }

def visits : Rooted.Branch Inputs Item := nestedRelation Inputs {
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

The child binder in `from s of visits` denotes the original Stop. This lets
the caller use `loadId` without exposing it in the resulting Item. A named
branch has no free parent references. An inline selection can also reference
the parent in the Lean interpreter. Both lower to the same keyed collection
operator. The example proves equality for the two spellings by reflexivity.

An optional lookup compares nonempty text keys exactly. A unique match
contributes its selected scalar, including an empty string if stored. Zero
matches contribute an explicit JSON null. Duplicate matches fail even when
their values agree. Omission of an input bag or a required field fails
admission. This differs from the existing root lookup, which requires every
present foreign key to resolve. The nullable leaf is a projection result.
Ordinary entity layouts still reject it.

The portable execution profile supports one collection level with optional
scalar lookups. Multiple columns selected through the same edge share one
input. Give distinct edges distinct input names. Nested arrays of arrays,
optional records in this profile, and arbitrary computed projections remain
open. See [the placement contract](Storage.md#enrich-a-child-collection-from-mongodb)
for cross-store builds.

### Current limits

The rooted Rust format remains a specialized physical contract. Snapshot
admission there validates every supplied row, including orphan keys. The Lean
projection checks the groups it actually selects. Compare the interpreters on
admitted snapshots. PostgreSQL acquires only children of the current page.
Its stable-input assumption and publication protocol are described in
[Storage](Storage.md#publish-a-rooted-projection-in-postgresql).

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
3. **Add temporal relations.** Distinguish when a fact is valid from when
   it entered the authoritative record. Start with explicit half-open
   intervals and an exact transaction coordinate. Replay an old decision
   with the original snapshot, then recompute it with corrected information.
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
