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
Deliver both images of committed moves to the view. This adapter does not
subscribe to a change stream.
