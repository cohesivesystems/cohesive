## Correct committed effects

If a worker crashed, first recover the original instance (see `durable-execution`).
For a business failure, use `process.Scope` and pair each `scope.Effect` with a
correction built from its confirmed receipt. With `CompensateOnFailure()`, a failed
payment can release a previously confirmed inventory reservation. Refund only a
confirmed charge. Independent requests may settle after a failure.

For a shipment, use `CompensateOnCancellation("cancelled")` on the root scope.
Reconcile outstanding requests before unwinding confirmed receipts in reverse order.
A missing reply leaves the process cancelling until the outcome is known.
Corrections are observable effects and can themselves need recovery.

Follow the typed examples in the Cohesive.Processes README for
[committed requests](https://github.com/cohesivesystems/cohesive/blob/main/src/Cohesive.Processes/README.md#compensate-committed-requests)
and [shipment cancellation](https://github.com/cohesivesystems/cohesive/blob/main/src/Cohesive.Processes/README.md#cancel-a-shipment-with-confirmed-receipts).
