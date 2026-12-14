# Cohesive implementation roadmap

[Issue #700](https://github.com/cohesivesystems/cohesive/issues/700) tracks the Lean
authoring path and Rust runtime. [Orders](Examples/Orders.lean) and
[Stock](Examples/Stock.lean) are small independent examples. [Fulfillment](Examples/Fulfillment.lean) adds partitioned identity and typed
references, a typed release command, a record event and a closed result.
[Inventory](Examples/Inventory.lean) executes reserve and release on the same stock row.
The integration target is the [Aspire-first fulfillment scenario](../eng/examples/aspire-first/FULFILLMENT.md).
The existing C# implementation provides observable behaviors for comparisons.

## Portable application boundary

[Model](Cohesive/Model) defines contracts, paths, refinements and codecs.
[Syntax](Cohesive/Syntax) resolves names into typed expressions.
[Transitions](Cohesive/Transitions) interprets decisions and computes weakest
preconditions. [Lowering](Cohesive/Portable/Lower.lean) selects a versioned
wire representation and [export](Cohesive/Portable/Export.lean) checks
the verification obligations.

The next interpreter will prepare those artifacts in Rust, run an HTTP host
and project the same decisions into browser clients. Compare each target
against the deterministic fixtures in [Examples](Examples). Keep
[relations](Cohesive/Relations) and [processes](Cohesive/Processes) in the
Lean reference interpreter until their portable contracts are qualified.

## Separate C# bridge pilot

The [activation pilot](Cohesive/Bridge/Import.lean) starts from C# builder
source and interprets its derived canonical IR in Lean. Its direction and
verification scope are independent of the Rust export path.

1. Compile Driver reactivation with the C# builder. Supply the validated definition
   payload, exact definition reference and a named policy to the Lean tool.
2. Resolve the supported wire subset into typed paths and a transition. Reject
   unsupported effects, expressions, types, and guards. Never silently drop an
   invariant or narrow an integer at the boundary.
3. Compute a predicate for the *body*. Check whether the authored admission
   implies it. Preserve policy restrictions and ordered rejection outcomes
   independently of the derived safety condition.
4. Return a reified condition linked to the input revision. Exercise it against
   the reference interpreter. This is a conformance check, not a production
   commit receipt or a proof that the wire decoder preserves all C# semantics.

## Longer-term verification and compiler work

| Stage | Work | Evidence required to advance |
| --- | --- | --- |
| Contracts | Exact shape graph references, optionality, collections, numeric ranges, binding scopes, source maps | Round trips, typed resolution and negative tests for unsupported documents |
| Transition assurance | Extend checked arithmetic to input and state predicates, emission and outcome predicates, machine movement and broader C# imports | Extend the existing WP equivalence proof and C# witness replay. Validate SMT lowering and check unsat certificates |
| Relations and logic | Catalog-indexed queries, bag and ordered observations, mutually recursive predicates, stratified negation | Prove query rewrites under declared multiplicity. Extend the positive least-model proof to predicate catalogs. Require completeness for negation |
| Process execution | Tokens, scoped effects, waits, fork/join, cancellation and durable operations | Compare logical and crash/recovery traces under explicit atomicity, fencing and reconciliation assumptions. Prove progress separately |
| Coordination | Compose automata, hide internal actions, choose declared information orders | Establish projection and confluence results for the supported processes. Retain counterexample histories and hidden commitments |
| Planning | Scoped Horn capability derivations, global resource constraints, storage, interaction and placement | Check derivation and feasibility certificates against one coherent variant. Keep optimality separate. Distinguish advertised, qualified and observed capabilities |
| Realization | Lower checked plans to C#, native kernels, SQL or WASM | Prove plan transformations. Differentially test emitters, codecs and adapters. Bind evidence to compiler, profile and artifact fingerprints |
| Evolution | Schema and continuation migration, compatibility, rollback and replanning | Check commuting diagrams or declared refinements. Compare migration, overlap and recovery costs against staying put |
| Numerical workloads | Typed tensor graphs, inference, training and checkpoint policies | Verify dimensions, resource bounds and numerical assumptions. Separate formal error bounds from empirical quality |

Keep the Driver example as a small regression for the bridge and live reload.
Use fulfillment to test the interactions between the planned language areas.
Prefer independently checked evidence when expanding the trusted base.
