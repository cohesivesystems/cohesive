# Cohesive implementation roadmap

[Issue #700](https://github.com/cohesivesystems/cohesive/issues/700) tracks the Lean
authoring path and Rust runtime. [Orders](Examples/Orders.lean) and
[Stock](Examples/Stock.lean) are small independent examples. [Fulfillment](Examples/Fulfillment.lean) adds partitioned identity and typed
references, a typed release command, a record event and a closed result.
[Inventory](Examples/Inventory.lean) executes reserve and release on the same stock row.
The integration target is the [Aspire-first fulfillment scenario](../eng/examples/aspire-first/FULFILLMENT.md).
The existing C# implementation provides observable behaviors for comparisons.

## Where a feature goes

| Area | Lean authority | Rust support today |
| --- | --- | --- |
| Contracts and values | [Model](Cohesive/Model) holds shapes, paths, expressions, enums, refinements and codecs | [Model](../rust/src/plan/model.rs) and [validation](../rust/src/plan/validation.rs) support flat state, scalar command fields and one level of command arrays |
| Authoring | [Syntax](Cohesive/Syntax) resolves names and builds typed terms | The runtime consumes the derived artifact |
| Entities | [Entity](Cohesive/Model/Entity.lean) defines typed identity and partition selectors and same-partition references | [Entity preparation](../rust/src/plan/entities.rs) resolves a root and its targets and projects typed keys |
| Decisions | [Transitions](Cohesive/Transitions) defines guards, snapshot reads, writes, emissions and weakest preconditions | [Transitions](../rust/src/plan/transitions.rs) executes one operation with typed record emissions and closed outcomes or legacy text outputs |
| Queries | [Relations](Cohesive/Relations) defines projections, joins, enrichments and Datalog | Lean reference execution only |
| Workflows | [Processes](Cohesive/Processes) interprets finite control flow over one entity and an immutable relation snapshot | Lean reference execution only |
| Assurance | [Verification](Cohesive/Verification) contains solver translation and compatibility analysis | Rust checks the declared evidence marker, model digest, typed plan and runtime invariants. It trusts the build producer |
| Transport and adapters | [Application](Cohesive/Portable/Application.lean) declares the operation, POST mapping and repository requirement | [Host](../rust/src/host) currently provides one route, one in-memory repository and atomic single-key updates |

Keep the Lean definition executable as a reference. Add syntax only after
the semantic operation is clear. Extend [lowering](Cohesive/Portable/Lower.lean)
with a versioned encoding and explicit unsupported cases. Keep publication
checks in [export](Cohesive/Portable/Export.lean). Resolve IDs and capabilities
once during [plan preparation](../rust/src/plan/mod.rs). Model-specific Rust,
TypeScript or HTTP handlers would create an additional source of behavior.

## Next executable slices

1. **Entity catalog** ([#711](https://github.com/cohesivesystems/cohesive/issues/711)).
   The first slice binds one operation to Reservation and resolves Order
   and InventoryItem as reference targets. Native and browser tests exercise
   two partitions sharing a local ID. Further work will bind several operations
   to the same catalog and execute reads across entities.
2. **Typed operations and arithmetic** ([#712](https://github.com/cohesivesystems/cohesive/issues/712),
   [#713](https://github.com/cohesivesystems/cohesive/issues/713)).
   MarkReleased exercises schema-indexed commands, events and outcomes with
   exhaustive HTTP mappings in native Rust and Wasm. Inventory checks signed
   64-bit intermediates at export and execution. Its [Lean proofs](Examples/Proofs/Inventory.lean)
   cover stock bounds and immediate compensation. The next step is to bind
   the inventory operation to the fulfillment process and its reservation facts.
3. **Relations and processes** ([#707](https://github.com/cohesivesystems/cohesive/issues/707)).
   Begin with a stock lookup, then project reservation availability.
   Compare ordering, duplicates, missing rows and join multiplicity to
   `Query.eval`. Extend the process model with typed entity references
   before sequencing reserve, submit and reservation creation. A failed
   submission must take the release edge. The guarded write checks current
   stock even after a successful advisory lookup.
4. **Persistence and recovery** ([#706](https://github.com/cohesivesystems/cohesive/issues/706),
   [#715](https://github.com/cohesivesystems/cohesive/issues/715)).
   Match repository capabilities to the required transaction boundary.
   Require durable receipts where replay is promised. Restart after each
   step, replay the same occurrence, and reject changed input under the
   same occurrence ID. Compare the full trace with Aspire-first, including
   the case where reserving two of five leaves three and creates one reservation.
5. **Client and deployment projections** ([#714](https://github.com/cohesivesystems/cohesive/issues/714),
   [#717](https://github.com/cohesivesystems/cohesive/issues/717)).
   Carry exact revisions into API contracts, TypeScript, forms and browser
   previews. Expose only operations the local target supports. Recheck
   contextual validation, authorization and concurrency at the native commit.

For each slice, add an example under [Examples](Examples) and use Lean to
generate expected results. Extend [native tests](Tests/Runtime.py) and
[browser tests](../rust/browser/test.mjs) where supported. Include invalid
artifacts and unsupported capabilities. Demonstrate deterministic regeneration
and explain any deliberate change to the wire version or fingerprint.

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
