# Rooted view test faults

Use only in disposable PostgreSQL databases. This package intentionally corrupts a generation cursor or removes reverse dependencies to test recovery assertions. It is built from the same source as the adapter's conformance tests and depends only on Npgsql. Keep it out of production deployments.

Bind `RootedViewTestFaults` to an open test connection and schema. `TruncateOwnersAsync` requires exactly one matching input and excess owners in the published view. `AdvanceCursorAsync` requires an unfinished generation at the expected cursor and a later replacement key. Treat any injection error as a fixture failure.
