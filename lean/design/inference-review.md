# Cohesive Inference

**2027 exploration · December 2026**

This is a research direction. The [standalone fulfillment milestones](../ROADMAP.md#standalone-fulfillment) take priority. Run `lake env lean design/Inference.lean` from `lean/` to check the independent batching experiment.

A standalone inference service should be a useful Cohesive application even if it has no entities, database, HTTP server or durable process. Give it a model and a stream of requests, then ask the compiler to produce an executable plan and explain what it may optimize.

## The product question

Can we change how a model runs while preserving what a caller is entitled to observe? Consider three apparently routine choices.

- Combine requests from different callers. Does another example in the batch change my result?
- Switch a model to lower precision. Can a small score difference change an accepted decision?
- Reuse a cached prefix. Is it the same computation, and is this caller allowed to benefit from its existence?

The opportunity is to make those decisions explicit, executable and testable. A service can use an existing engine for every kernel and still own substantial semantics.

## A small result from Lean

The [companion file](Inference.lean) runs with Lean 4.36.0 and the standard library. Its graph type tracks input and output widths. A conservative compiler pass recognizes a subset of graphs that operate independently on each row. The kernel checks the following implication for any two lists of rows.

```text
canBatch(g) = true  ⇒  run(g, xs ++ ys) = run(g, xs) ++ run(g, ys)
```

| Exact integer graph | Requests [2] and [6] run separately | Requests combined | Pass result |
| --- | --- | --- | --- |
| Dense → ReLU → dense | [2, 6] | [2, 6] | Eligible |
| Same scorer → subtract the batch mean | [0, 0] | [-2, 2] | No certificate |

Both graphs are stateless, preserve row count and have identical input and output types. In the second graph the population being scored is part of the input meaning. A service must preserve that group. The pass is deliberately conservative. A negative result means the optimizer needs other justification or must keep the requests separate.

The proof covers exact reference evaluation and ordered concatenation. It does not establish memory safety, privacy, floating-point behavior, or that a particular engine computes the reference function. Qualification should separately test batch sizes, padding, masks, correlation IDs, cancellation, backend kernels and numerical boundaries. Model-level permission to combine requests is necessary but insufficient for cross-tenant scheduling.

## Three independently useful definitions

| Definition | Authoritative content | Changes independently |
| --- | --- | --- |
| Inference contract | Named inputs, axis meanings, allowed dimensions, feature order and units, preprocessing, output interpretation, missing values and failure behavior | A feature revision or class map |
| Computation | Typed tensor graph or exact external artifact, parameter digests, operator versions, numerical semantics and state transitions | New weights, new computation or a qualified approximation |
| Serving contract | Request or session identity, legal batching and cache reuse, isolation, cancellation, streaming order, resource constraints and service objectives | A revised deadline, residency rule or allowed fallback |

A deployment binds exact revisions of those definitions to target capabilities. Keep weight blobs outside the structural IR and refer to their verified contents. A model alias can be convenient at deployment time. A running request or stream must resolve to one exact revision. Opaque external models can be served with fewer optimizations. Their undocumented properties remain unknown.

This extends the repository's [language ownership rules](../../docs/architecture/language-family.md#ai-inference-and-numerical-computation). Reuse the common identity, reference, configuration, assurance and diagnostic machinery. Let the numerical language own tensor operations. Keep a batch dimension distinct from a token, feature, class or graph-node dimension, even when their lengths happen to match.

## First application — a standalone batch scorer

Use the existing [feature-vector interface](../../src/Cohesive.AI/Inference/IFeatureVectorScoringModel.cs) and [ONNX MLP implementation](../../src/adapters/Cohesive.Adapters.ONNX/OnnxMlpFeatureVectorScoringModel.cs) as comparison points. The [current score helper](../../src/adapters/Cohesive.Adapters.ONNX/OnnxScoreCalibration.cs) conditionally applies a sigmoid based on the value and uses the final class as positive. The new contract should name those choices.

```text
Features[B, F]  ── dense ──►  Hidden[B, H]  ── ReLU ──►  Hidden[B, H]
              ── dense ──►  Logits[B, 1]  ── sigmoid ──►  Scores[B, 1]
```

A scalar 0.2 declared as a probability remains 0.2. A logit of 0.2 maps to about 0.549834 by [sigmoid](https://onnx.ai/onnx/operators/onnx__Sigmoid.html). At a threshold of 0.5 these produce opposite decisions. Neither tensor shape nor numeric range resolves the ambiguity. A sigmoid alone also gives no empirical calibration guarantee.

Start with fixed feature and hidden widths, a bounded dynamic batch and one named weight set. Allow only finite inputs, define behavior on non-finite outputs, and require exact row alignment. Pin feature transformations including time of observation, normalization and handling of missing data. Use the same feature definition for offline evaluation and live inference. Test with an intentionally permuted feature order that has the correct width.

**Proposed compiler flow**

1. Lean checks graph composition and derives batching permissions. An importer resolves external graph and weight metadata against explicit contracts. Validate runtime dimensions and buffer sizes before use.
2. Rust links definitions and enumerates realizations. Establish an exact or high-precision oracle for small fixtures, a simple CPU implementation and an ONNX Runtime target. A supplied ONNX artifact and a generated ONNX graph require different equivalence evidence.
3. Prepare supported subgraphs, device placement, layouts, scratch buffers, conversions and an explicit copy plan. Expose all fallbacks. Reject a mandatory accelerator placement when an operator would run on the CPU.
4. The scheduler groups compatible work within deadlines and memory budgets, dispatches whole graph regions and scatters outputs by request identity. An opaque engine can own scheduling internally. Avoid independent batching queues at both layers.
5. Compare per-row results, score tolerances and decision stability. If the contract permits absolute error ε, a prediction within ε of a threshold may need a higher-precision path or an explicit indeterminate outcome. Compare each target to the reference. Pairwise tolerance is not transitive.

## Data movement and adapters

| Boundary | Candidate | Contract to inspect |
| --- | --- | --- |
| Columnar feature exchange in one process | [Arrow C Data](https://arrow.apache.org/docs/format/CDataInterface.html) | Schema, null bitmap, buffers, ownership and release |
| Tensor exchange between compatible runtimes | [DLPack](https://dmlc.github.io/dlpack/latest/python_spec.html) | Device, strides, stream synchronization, lifetime and permitted copies |
| Local execution | [ONNX Runtime C API](https://onnxruntime.ai/docs/get-started/with-c.html) | Supported regions, session configuration and [I/O binding](https://onnxruntime.ai/docs/performance/tune-performance/iobinding.html) |
| Compiler and device integration | [StableHLO](https://openxla.org/stablehlo) and [PJRT](https://openxla.org/xla/pjrt) | Portable operation semantics, then plugin-specific compilation and execution capabilities |
| Remote or isolated worker | [Arrow Flight](https://arrow.apache.org/docs/format/Flight.html) or a workload-specific RPC | Framing, identity, backpressure, cancellation, retry and partial results |

An array of feature columns may still require packing into the contiguous tensor layout an engine accepts. Make bytes moved, synchronization and ownership visible. No universal latency assumption or zero-copy guarantee belongs in the model. Use native calls for local engines, isolated workers for independently scheduled GPU jobs, and optional embedded Python for exploration. Select by capability and measurement.

## Second application — stateful generation

A language-model service adds ordered observations and state. Define prompt preparation, prefill, decode, per-sequence sampling state, stop conditions, stream offsets, cancellation and terminal outcomes. A scheduler may interleave sequences while preserving each sequence's order. An already delivered token is observable, so retry after partial output needs an explicit resume or restart contract.

Keep the logical attention history separate from physical KV pages. Admit prefix sharing only under an authorized reuse domain and compatible model, adapter, position, token and cache-format identities. [vLLM's cache isolation](https://docs.vllm.ai/en/latest/design/prefix_caching/) illustrates a concrete target capability. Model loading, promotion and reconciliation fit durable Processes. Keep the token loop inside the serving engine. A consuming business workflow can record a validated result as an observation and replay it without reinvoking the model.

## What to measure before expanding

- **Correctness** — Differential tests for empty, singleton, mixed and maximum batches. Reject unknown output semantics, swapped features and inadmissible rewrites. Report threshold disagreements separately from average error.
- **Serving** — Compare direct engine execution to the complete service on the same hardware, model and request trace. Separate queue, preprocessing, packing, transfer, computation and response times. Measure throughput subject to tail latency and peak-memory limits.
- **Explaining a plan** — For every region, show the selected target, evidence, required copies, alternative rejected and source location. Explain a deliberately forbidden merge of the two requests in the Lean example.
- **Evolution** — Keep in-flight requests pinned while swapping weights. Distinguish replaying recorded outputs from recomputing against a pinned model and from evaluating a proposed replacement.

A useful first success is one scoring service with two qualified implementations and an optimizer that can explain both a permitted and a forbidden transformation. Expand to a generation worker after that. Training can reuse feature, dataset, parameter, evaluation and promotion identities while adding its own gradient, optimizer and checkpoint semantics.
