# Lean examples

Each top-level Lean file here is an independent application. From the Lean
project directory, put the SDK binaries and Z3 on PATH, then run one example.

| Example | Run | What to inspect |
| --- | --- | --- |
| [Fleet](Fleet.lean) | `cohesive dev` | Guards, ordered emissions and compatible live reload |
| [Orders](Orders.lean) | `cohesive dev Examples/Orders.lean` | Order submission and enum wire tokens |
| [Fulfillment](Fulfillment.lean) | `cohesive dev Examples/Fulfillment.lean` | Typed release commands, events, outcomes and partitioned references |
| [Inventory](Inventory.lean) | `cohesive dev Examples/Inventory.lean` | Projected reads, reserve, release, stock bounds and compensation on the same row |
| [Stock](Stock.lean) | `cohesive dev Examples/Stock.lean` | Named refinements, validation and invariant preservation |

For a source checkout, first run `bash rust/package.sh` at the repository root,
then `cd lean` and `export PATH="$PWD/../rust/target/release:$PATH"`.
For an extracted SDK, run `export PATH="$PWD/bin:$PATH"` from its root.

```sh
cohesive verify Examples/Stock.lean
cohesive build --browser Examples/Stock.lean stock.cohesive
cohesive types stock.cohesive
cohesive-runtime run stock.cohesive
```

The service binds to loopback by default. From another terminal, try

```sh
curl -i -H 'Content-Type: application/json' \
  -d '{"low":2,"high":5,"notify":[{"name":"Jo"}]}' \
  http://127.0.0.1:8787/stock/ready/limits
```

Run `cohesive dev Examples/Fulfillment.lean` for the reservation example.
Each partition has its own `r1`. Try the same call twice, then change `west` to `east`.

```sh
curl -i -H 'Content-Type: application/json' \
  -d '{"reason":"OrderCancelled"}' \
  http://127.0.0.1:8787/partitions/west/reservations/r1/mark-released
```

The first call returns HTTP 200 with `Marked` and one event containing the
partition, reservation ID, order ID, SKU, quantity and reason. A repeat returns HTTP 409
with `AlreadyMarked` and no events. The other valid reason is `ReservationExpired`.
An absent or unknown reason returns HTTP 422 at `/reason`. The operation returns
the order and inventory keys without modifying those entities.

## Reserve and compensate

Run `cohesive dev Examples/Inventory.lean`. Both commands use the same in-memory
inventory row. The `west` seed starts with five units. The first request leaves
three and the second restores five.

```sh
for change in Reserve Release; do
  curl -i -H 'Content-Type: application/json' \
    -d "{\"change\":\"$change\",\"quantity\":2}" \
    http://127.0.0.1:8787/partitions/west/inventory/sku1/adjust
  curl -i http://127.0.0.1:8787/inventory/sku1
done
```

The GET projects only `sku` and `available` from the current west row.
Run `lake env lean --run Examples/Inventory.lean reads` for the initial
Lean results for a found and a missing key.

Try reserving six in `west` or releasing one in `east`, which starts at
capacity. Both requests return 409 without changing the row. See the
[proofs](Proofs/Inventory.lean) and run
`lake env lean --run Examples/Inventory.lean fixtures` for the full traces.
The host runs one transition per artifact, so this example uses a typed
`change` field to select reserve or release. It does not check reservation
ownership or prevent duplicate releases.

## Lean reference examples

Use `lake build Examples` and `import Examples` to explore [dispatch](Proofs/Dispatch.lean),
[nested objects](Proofs/Nested.lean), [mappings](Proofs/Mapping.lean) and
[Datalog](Proofs/Datalog.lean). These proofs cover a wider language than
the Rust interpreter currently accepts.

## Adding an application

Put a standalone `.lean` entry in this directory and keep proof-only modules
under `Proofs/`. Put shared declarations under `Shared/`, such as
[OrderStatus](Shared/OrderStatus.lean). The CLI builds imported modules
at startup. Restart the watcher after editing shared files. The package script builds each top-level entry using its
lowercase filename stem. Reserve stdout for the verified model. Supply a
`fixtures` mode with deterministic Lean results and exercise it against
the relevant native and browser interpreters. For example, run
`lake env lean --run Examples/Stock.lean fixtures`.
