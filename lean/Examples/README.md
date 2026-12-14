# Lean examples

From the Lean project directory, use the pinned Lean toolchain and put Z3 on PATH.
Build the shared modules once. Each application prints its verified model on stdout.
Use `fixtures` for reference results, or `check` for the bounded Fleet search.

```sh
lake build
lake env lean --run Examples/Inventory.lean
lake env lean --run Examples/Inventory.lean fixtures
lake env lean --run Examples/Fleet.lean check
```

| Application | What to inspect |
| --- | --- |
| [Fleet](Fleet.lean) | Guards, ordered emissions and bounded checking |
| [Orders](Orders.lean) | Order submission and enum wire tokens |
| [Fulfillment](Fulfillment.lean) | Typed release commands, events, outcomes and partitioned references |
| [Inventory](Inventory.lean) | Stock bounds and [compensation proofs](Proofs/Inventory.lean) |
| [Stock](Stock.lean) | Named refinements, validation and invariant preservation |

## Lean reference examples

Use `lake build Examples` and `import Examples` to explore [dispatch](Proofs/Dispatch.lean),
[nested objects](Proofs/Nested.lean), [mappings](Proofs/Mapping.lean) and
[Datalog](Proofs/Datalog.lean). These proofs cover a wider language than
the Rust interpreter currently accepts.

## Adding an application

Put a standalone `.lean` entry in this directory and keep proof-only modules
under `Proofs/`. Put shared declarations under `Shared/`, such as
[OrderStatus](Shared/OrderStatus.lean).
Reserve stdout for the verified model and supply a `fixtures` mode with
deterministic Lean results.
