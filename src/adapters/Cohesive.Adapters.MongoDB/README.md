# Cohesive.Adapters.MongoDB

Import `Cohesive.Adapters.MongoDB` and register a single-key input with
`tables.Input<Site>("sites", db.Lookup)`. At Open the provider receives the
collection name and a typed key selector from the relation. The MongoDB driver
maps that property to its BSON field. Forward references normally use `_id`.
Inverse references use the owner property, including its BSON name override.

The caller owns the MongoDB client. Keys must be strings. The page reader
supplies a positive limit including one overflow row and checks completeness.
Composite keys and filtered inputs require a SQL source. The explicit
`db.ById<T>("collection")` reader remains available for fixed `_id` lookups.

Use `collection.ById()` to retain an existing typed collection and its serializer.

## MongoDB change streams for rooted views

`MongoChangeFeed<T>.OpenAsync(collection, row => row.Id, positionKey, ct)`
borrows a typed collection. Pass the resulting feed to
[`view.Synchronize().From<T>(…)`](../../Cohesive.Storage/README.md#rooted-subscriptions).
The rooted view reads the authoritative baseline through its existing bindings.
The adapter only reads changes. It makes no provider acknowledgement.

## Operating boundary

- The live fixture uses MongoDB 8 with a replica set. Enable collection pre/post
  images before provisioning and grant change stream, read and listCollections
  access. Retain the oplog and images through the longest expected outage.
- Use a flat string document with a string BSON `_id`, the default class map
  serializer and matching CLR and semantic member names. BSON element names
  come from the class map. Null and missing fields remain distinct.
- Supply a persistent authentication key of at least 32 bytes. The authenticated
  BSON position belongs to the namespace, collection UUID and mapped shape.
  Losing the key, replacing the collection or losing retained history requires
  a fresh partition and backfill. Provider errors propagate without advancing
  the saved position. A rename, drop or incomplete change stops delivery.
- Each read opens a cursor from the saved position, rechecks collection identity
  and consumes one batch. The client owns its connection pool. This prioritizes
  replay from durable progress and incurs a new watch and metadata read per poll.
  The driver may buffer a native batch before the canonical byte check.
- Requests are capped at 128 events and 16 MiB of canonical delivery data.
  Only complete events are admitted. A page ending mid-batch checkpoints the
  final admitted event. If the first event is too large, increase the requested
  byte limit within the cap and retry. Empty batches use the driver watermark.
  This feed has no multi-document transaction boundary guarantee.

Run `bash eng/examples/load-search/run.sh --adapter-tests` for the mixed-source
recovery and byte-boundary checks. The example drops its disposable collection
at the end to verify replacement detection.
