# Cohesive formal compiler roadmap

The typed authoring builders own source intent. Their versioned canonical IR is the
semantic authority for a definition. Lean gives supported fragments an executable
meaning. Keep proofs about that meaning distinct from claims about the importer,
generated code, provider guarantees and live execution.

## First vertical slice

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

## Dependency order and exit criteria

| Stage | Work | Evidence required to advance |
| --- | --- | --- |
| Contracts | Exact shape graph references, optionality, collections, numeric ranges, binding scopes, source maps | Round trips, typed resolution and negative tests for unsupported documents |
| Transition assurance | Extend symbolic state predicates to arithmetic failures, emission and outcome predicates, machine movement and broader C# imports | Extend the existing WP equivalence proof and C# witness replay. Validate SMT lowering and check unsat certificates |
| Relations and logic | Catalog-indexed queries, bag and ordered observations, mutually recursive predicates, stratified negation | Prove query rewrites under declared multiplicity. Extend the positive least-model proof to predicate catalogs. Require completeness for negation |
| Process execution | Tokens, scoped effects, waits, fork/join, cancellation and durable operations | Compare logical and crash/recovery traces under explicit atomicity, fencing and reconciliation assumptions. Prove progress separately |
| Coordination | Compose automata, hide internal actions, choose declared information orders | Establish projection and confluence results for the supported processes. Retain counterexample histories and hidden commitments |
| Planning | Scoped Horn capability derivations, global resource constraints, storage, interaction and placement | Check derivation and feasibility certificates against one coherent variant. Keep optimality separate. Distinguish advertised, qualified and observed capabilities |
| Realization | Lower checked plans to C#, native kernels, SQL or WASM | Prove plan transformations. Differentially test emitters, codecs and adapters. Bind evidence to compiler, profile and artifact fingerprints |
| Evolution | Schema and continuation migration, compatibility, rollback and replanning | Check commuting diagrams or declared refinements. Compare migration, overlap and recovery costs against staying put |
| Numerical workloads | Typed tensor graphs, inference, training and checkpoint policies | Verify dimensions, resource bounds and numerical assumptions. Separate formal error bounds from empirical quality |

Use one application across stages. Extend the Driver example toward fleet dispatch
with concurrent starts, qualification queries, durable requests and changing
schemas. Add a solver or runtime dependency only when a concrete obligation
needs it. Prefer an independently checked witness to expanding the trusted base.
