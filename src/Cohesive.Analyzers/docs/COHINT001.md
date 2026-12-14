# COHINT001 — Use the request effect handle

A bare call to `entity.RequestEffect(...)` constructs and validates a definition. It has no scheduling side effect.

Keep the handle and bind it to a provider transport inside a delivery registration, or use its definition for inspection. See `cohesive learn entity-delivery` for the complete example. If you deliberately validate a declaration without using it, write `_ = entity.RequestEffect(...)`.

The diagnostic only checks a discarded invocation statement. Assigning the result to a variable does not prove the application registered a worker or ever delivered a request.
