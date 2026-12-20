using System.Security.Cryptography;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Serialization;

namespace Cohesive.Relations.Benchmarks;

/// <summary>Isolates cold wire metadata and canonical byte materialization for durable request checks.</summary>
[MemoryDiagnoser]
public class InteractionFingerprintBenchmarks
{
    readonly JsonSerializerOptions shared = InteractionEnvelopeJsonSerializer.CreateOptions();
    InteractionEnvelope envelope = null!;

    /// <summary>Request payload shape, including a bounded large collection.</summary>
    [Params("flat", "nested", "collection", "large")]
    public string Workload { get; set; } = "flat";

    /// <summary>Prime the shared contract and require identical fingerprints before timing.</summary>
    [GlobalSetup]
    public void Setup()
    {
        var payload = ObservationValue.FromObject(new Dictionary<string, ObservationValue>
        {
            ["sku"] = ObservationValue.FromString("café <priority> 🚚"),
            ["quantity"] = ObservationValue.FromInt64(12)
        });
        if (Workload == "nested")
        {
            for (var i = 0; i < 16; i++)
                payload = ObservationValue.FromObject(new Dictionary<string, ObservationValue> { ["item"] = payload });
        }
        if (Workload is "collection" or "large")
        {
            var items = ObservationValue.FromImmutableArray([.. Enumerable.Repeat(payload, Workload == "large" ? 4096 : 128)]);
            payload = ObservationValue.FromObject(new Dictionary<string, ObservationValue> { ["items"] = items });
        }

        ProcessContinuationIdentity identity = new(new("order/1"), new("attempt/1"));
        envelope = new RequestEnvelope(
            InteractionEnvelope.CurrentSchemaVersion,
            new(new("reserve/1"),
                new ProcessInteractionOrigin(Reference("shipping"), new("reserve"), identity, new("activation/1"), new("token/1")),
                new("order/1"), null, new("warehouse"), new("reserve/order/1"), null,
                new(InteractionDurabilityDemand.Durable, InteractionVisibilityDemand.AfterOriginCommit),
                new(new("benchmark", "1"), new("shipping"), DocumentOrigin.Generated)),
            new(Reference("reserve")),
            PortableValue.Concrete(new(new JsonTypeRef(JsonTypeKind.Object)), payload),
            new ProcessTokenInteractionTarget(identity, new("token/1")));
        var expected = FreshOptions();
        if (SharedOptions() != expected || Fingerprint() != expected)
            throw new InvalidOperationException("Request wire fingerprint mismatch.");
    }

    static ExecutionDefinitionReference Reference(string id) => new(
        new(id), new("revision/1"), new(ExecutionDefinitionFingerprinter.Algorithm,
            ExecutionDefinitionFingerprinter.Canonicalization, new string('a', 64)));

    InteractionEnvelopeContentFingerprint Materialize(JsonSerializerOptions options)
    {
        var bytes = StrictDocumentJson.GetCanonicalBytes<InteractionEnvelope>(envelope, options);
        return new($"sha256-v1:{Convert.ToHexStringLower(SHA256.HashData(bytes))}");
    }

    /// <summary>Former per-call options and canonical byte array.</summary>
    [Benchmark(Baseline = true)]
    public InteractionEnvelopeContentFingerprint FreshOptions() =>
        Materialize(InteractionEnvelopeJsonSerializer.CreateOptions());

    /// <summary>Measure serializer setup in isolation by retaining the byte array path.</summary>
    [Benchmark]
    public InteractionEnvelopeContentFingerprint SharedOptions() => Materialize(shared);

    /// <summary>Measure the public fingerprint-only operation on the same input.</summary>
    [Benchmark]
    public InteractionEnvelopeContentFingerprint Fingerprint() =>
        InteractionEnvelopeJsonSerializer.ComputeContentFingerprint(envelope);
}
