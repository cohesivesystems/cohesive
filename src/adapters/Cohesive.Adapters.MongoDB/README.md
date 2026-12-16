# Cohesive.Adapters.MongoDB

Use `tables.Bind(db.ById<Profile>("profiles"))` for a direct lookup or
`tables.Input<Site>("sites", db.ById<Site>("sites"))` for a derived input.
Import `Cohesive.Adapters.MongoDB`. The caller owns the MongoDB client.
Records must use string `_id` keys. The page reader supplies a positive limit
including one overflow row and checks completeness. This adapter does not watch
changes. Deliver both images of each committed change to the materialized view.
