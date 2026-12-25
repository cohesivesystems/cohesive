# Realizing application guarantees in Lean

**Design study for [#908](https://github.com/cohesivesystems/cohesive/issues/908).** The [executable model](Realization.lean) covers two safety properties at one entity key and a sample release policy. The compiler, provider catalog and production observation pipeline described below are proposed work.

Suppose fulfillment requires one transition at a time for a particular inventory item. A developer should be able to state that requirement once. An operator can then ask whether a keyed lock around the entity runtime, or a particular actor configuration, preserves it during failover. The useful answer identifies the rule, what has to be true for that rule to apply, and how to respond when it fails.

## Two languages connected by a construction

An application describes what an observer can distinguish. An infrastructure profile describes operations, configuration and failure behavior. A construction selects actual facility instances and explains how to implement the required behavior with them. Many requirements can depend on one instance. A single requirement can need several cooperating instances.

| Application obligation | Candidate construction | What still needs evidence |
| --- | --- | --- |
| No overlapping turns per item | Keyed lock around the entire turn, with confirmed termination before reassignment | Every writer uses the same key and wrapper. A paused holder cannot resume after termination is acknowledged. |
| Same obligation | Actor per item with serialized delivery and drained migration | Stable routing across hosts, reentrancy disabled, no second activation during failover, no detached work beyond the turn |
| Only the current owner publishes | Lease authority plus an atomic generation check at each publication sink | Ownership changes invalidate old tokens immediately, even before the successor writes. The check and write share a linearization point. |
| Record an order only once per key and recover its outcome | Conditional creation plus a step receipt in one storage transaction | Same partition and transaction, stable invocation identity, matching input digest and adequate receipt retention |

A profile advertising both conditional writes and receipts is insufficient when the selected tables sit in different transaction domains. Check the *joint binding*. Pin application revision, operation, tenant, partition/key projection and codec, authority, interfering writers, time horizon, observer and failure envelope. Bind each operation to its executor and show that all facilities can be hosted together. Include the mapping from concrete commits and failures to observable application events. A declaration attaching an observer to the model also needs a runtime path that actually delivers those events.

The general Lean proof goal is **for every execution satisfying the recorded premises, its projected observations obey the application specification**. Store the theorem against its exact rule revision and dependency set. A proof about a protocol leaves an adapter conformance obligation and any external assumptions visible.

## What the model checks

Run `lake env lean -DwarningAsError=true -Dlinter.missingDocs=true design/Realization.lean` from `lean/`. The same check runs in CI. `Binding.protocol` interprets two configurations as admission, transfer and publication rules. `gaps` returns missing premises. The two theorems quantify over every finite input schedule for bindings that pass the corresponding check.

| Configuration | Exclusive turns | Current writer |
| --- | --- | --- |
| Lease, timeout takeover, no fence | Transfer can overlap | Retired writer can publish |
| Lease, timeout takeover, atomic fence | Transfer can overlap | Established in model |
| Lease with confirmed quiescence | Established in model | Established in model |
| Reentrant actor, drained move | Admission can overlap | Established in model |
| Serialized actor, drained move | Established in model | Established in model |

The counterexample starts a turn in generation 0, transfers to generation 1, then starts a second turn. Both are live. When generation 0 finishes, the unfenced store publishes its write. The fenced store discards it and allows generation 1 to publish. Checking a token in the lock service and *then* writing to another store leaves a race. Comparing only the last generation that happened to write can also accept the stale write.

The machine assumes fresh generations, a single authoritative owner per key and atomic events. A lease here includes local serialization within a generation. A finish represents one actual turn completing. A blocked request makes no progress and may be retried. Waiting forever for a paused holder can preserve safety while violating a recovery deadline. Check availability separately. Neither theorem covers FIFO, serial equivalence of state updates, durability, duplicate effects, key routing or external calls. An operation that only needs serial committed effects may admit optimistic concurrency with version validation and re-evaluation. Require an independent rule for that contract.

## Compiler output and release decisions

1. Derive obligations from the linked application, retaining source locations and stable identifiers. Keep [interpreter feature support](../Cohesive/Portable/Requirements.lean), [repository requirements](../Cohesive/Portable/Application.lean) and [query placement](../Cohesive/Portable/PlacementWire.lean) distinct. Reuse their facts in the realization.
2. Enumerate compatible constructions under explicit placement policy. Unify scope and parameters, reject cycles without supporting evidence and retain rejected alternatives. Report ambiguity if policy cannot choose. Canonically order rule applications and fingerprint the selected plan and dependencies.
3. Emit an explanation for each obligation, including successful ones. Record subject, rule and bindings, required premises, available evidence, residual gaps, possible repairs and eligibility for risk acceptance. Recheck the selected configuration at startup. A changed instance or policy invalidates its dependent assessments.
4. Assess evidence independently of release permission. Keep proven, conditional, disproven and unknown distinct. An applicable counterexample takes precedence and conflicting evidence stays available for review. A policy can explicitly accept a supported set of assumptions. The executable example uses a stricter proof threshold plus one eligible exception.

For example, the inventory requirement above applied to a fenced lease with timeout takeover would yield the following **illustrative** report.

```text
Inventory.reserve / tenant + sku / lease-wrapper
  currentWriter    conditional   atomic fence at the repository, premise P17
  exclusiveTurns   blocked       undrainedTransfer
  repair           confirm termination before reassignment or use a drained serialized actor
```

A risk owner can clear a deployment blocker only when the policy allows it. For an executable ephemeral development store, an explicit acceptance of restart data loss can yield **disproven, waived**. Keep the failure, the decision and the actual storage behavior visible. The study checks exact environment, plan and claim, and an exclusive expiry using an explicit clock. The production record must also bind policy revision, dependency closure, approving authority, rationale, approval time, audit trail and revocation. Re-evaluate on expiry or drift. A revised requirement is a new claim.

A waiver cannot provide an unavailable operation. For example, the current `durableAtomicEntity` contract still requires a compatible host. A development variant must first have a valid execution path, then expose any additional durability objective to the risk policy. Block missing codecs, incompatible transaction scope and other unexecutable bindings before evaluating exceptions.

## Assumptions and opt-in reconciliation

Start with a small versioned ledger. Each premise records its predicate, provider and offering, version range, configuration, relevant operations, exclusions, fault model, evidence source and retrieval date, responsible owner, review deadline and supersession history. A deployment pins an immutable revision. A future shared vendor catalog can supply the same records.

For Cosmos DB, an input could be a configured consistency level together with request/session context and partition topology. For PostgreSQL, record the selected isolation level, transaction boundaries, constraints and retry behavior. Make the exact property being relied upon explicit for each profile. A vendor label alone cannot discharge the application claim. Unmatched versions and missing evidence leave an open obligation.

Production reconciliation is off by default. With operator consent, project the minimum necessary observations, scoped to the deployment. For handoff, correlate a pseudonymous key, generations, authoritative transfer and commit order, outcome and plan fingerprint. Avoid payloads. Apply retention and access limits. Wall-clock timestamps from independent hosts rarely suffice to establish order.

- A confirmed old-generation commit after handoff contradicts the current-writer claim. If a premise fails, quarantine that premise for the affected scope and reassess dependent plans. If the premises hold, investigate implementation conformance and the observation mapping.
- A missing event, sampling gap or uncertain ordering is inconclusive. Healthy observations provide bounded corroboration. Neither establishes a universal guarantee.
- Preserve the observation, provenance and decision history through review. Changing a catalog entry or accepting a risk must never overwrite a counterexample.

## Implementation path from the existing blocks

- Reuse the distinctions in C# [binding elaboration](../../src/Cohesive.Infra/Realization/InfrastructureBindingElaboration.cs), [capability closure](../../src/Cohesive.Infra/Realization/InfrastructureCapabilityCompiler.cs), [concrete witnesses](../../src/Cohesive.Infra/Realization/InfrastructureCapabilityWitnesses.cs) and [boundary acceptance](../../src/Cohesive.Infra/Realization/InfrastructureBoundaryAcceptancePolicy.cs). Keep [claim assessment and disposition](../../src/Cohesive.Assurance/ClaimAssessment.cs) separate. Lean adds executable reference semantics and proofs of the construction rules.
- Start [#826](https://github.com/cohesivesystems/cohesive/issues/826) at the [fulfillment host](../../rust/examples/fulfillment/main.rs). Replace its handwritten `("record", "initial")` pair with Lean-declared creation intent. Carry present, absent and expected-version conditions through the portable contract. Match the [storage intent](../../src/Cohesive.Storage/Commits/StorageCommitIntent.cs) and [transition commit protocol](../../src/Cohesive.Storage/EntityTransitionCommitProtocol.cs). Require atomic state and receipt publication. Resolve ambiguous outcomes using matching retained evidence and surface unresolved outcomes safely.
- Have Rust verify and execute the chosen PostgreSQL binding. Test concurrent creation, stale versions, duplicate invocation with changed input, interrupted commits, restart, missing receipts, wrong transaction scope and configuration drift. Compare outcomes and diagnostics with Lean and rerun the fulfillment benchmark.
- Qualify an independent [Cosmos binding](https://github.com/cohesivesystems/cohesive/issues/706) against the same obligations. Exercise the lease and actor alternatives under delayed holders and migration before admitting either. Keep credentials, concrete resource identities and telemetry consent in deployment configuration.
