using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Physical;
using Cohesive.Relations.Serialization;

namespace Cohesive.Storage.Materialization;

/// <summary>One independent checkpoint stream and the proof for its change delivery contract.</summary>
/// <param name="Route">Relation-derived lookup for each before and after image.</param>
/// <param name="Feed">Stable logical feed identity within the view.</param>
/// <param name="Source">Physical source named by the provider.</param>
/// <param name="Domain">Execution domain that owns the source position.</param>
/// <param name="Profile">Provider evidence snapshot identity.</param>
/// <param name="Decisions">Matched delivery bounds and guarantees, including explicit settlement when advertised.</param>
public sealed record RootedSynchronizationInput(RootedChangeRoute Route, MaterializationChangeFeedId Feed,
    RelationQuerySourceInstanceId Source, RelationQueryExecutionDomainId Domain,
    MaterializationCapabilityProfileId Profile, ImmutableArray<MaterializationCapabilityDecision> Decisions)
{
    internal static MaterializationCapabilityMatch Match(RelationQueryInputId input,
        MaterializationCapabilityRequirement delivery, MaterializationCapabilityProfile profile) =>
        MaterializationCapabilityMatcher.Match(
            profile.Evidence.Any(e => e.Capability == MaterializationCapabilityKind.SourceSettlement
                && e.Guarantees.Contains(MaterializationGuaranteeKind.ExplicitSettlement))
                ? [delivery, new(new($"{input.Value}/settlement"), MaterializationCapabilityKind.SourceSettlement,
                    [MaterializationGuaranteeKind.ExplicitSettlement])]
                : [delivery], profile);
}

/// <summary>Portable, immutable change acquisition plan for one exact rooted relation revision.</summary>
public sealed class RootedSynchronizationPlan
{
    internal RootedSynchronizationPlan(MaterializationId id, RelationQueryPlanComponentFingerprint revision,
        ImmutableArray<RootedSynchronizationInput> inputs)
    {
        Id = id;
        Revision = revision;
        Inputs = inputs;
        Fingerprint = new("sha256", "cohesive-rooted-synchronization/v1-c14n/v1",
            Convert.ToHexStringLower(SHA256.HashData(CanonicalBytes())));
    }

    /// <summary>Version of the persisted change acquisition contract.</summary>
    public int SchemaVersion => 1;

    /// <summary>Logical identity retained across projection changes.</summary>
    public MaterializationId Id { get; }

    /// <summary>Exact compiled relation reference fingerprint used by the rooted view.</summary>
    public RelationQueryPlanComponentFingerprint Revision { get; }

    /// <summary>Complete input coverage sorted by ordinal acquisition identity.</summary>
    public ImmutableArray<RootedSynchronizationInput> Inputs { get; }

    /// <summary>Content fence over the versioned plan including selected evidence and bounds.</summary>
    [JsonIgnore]
    public ExecutionDefinitionFingerprint Fingerprint { get; }

    /// <summary>Exports the exact plan content hashed by <see cref="Fingerprint"/>.</summary>
    /// <returns>Fresh canonical UTF-8 JSON bytes suitable for persistence and inspection.</returns>
    public byte[] CanonicalBytes() => StrictDocumentJson.GetCanonicalBytes(this, RelationQueryJsonSerializer.CreateOptions());
}

/// <summary>Typed feed authoring for a single-root projection with distinct source shapes.</summary>
/// <typeparam name="TResult">Nested result type of the rooted relation.</typeparam>
public sealed class RootedSynchronizationBuilder<TResult> where TResult : class
{
    readonly Dictionary<MaterializationChangeFeedId, IRootedChangeFeed> feeds = [];

    /// <summary>Borrowed runtime sources registered alongside descriptors. Excluded from the compiled plan.</summary>
    public IReadOnlyDictionary<MaterializationChangeFeedId, IRootedChangeFeed> Feeds => feeds.AsReadOnly();

    readonly MaterializationId id;
    readonly RootedRelation<TResult> relation;
    readonly Dictionary<RelationQueryInputId, (RootedSynchronizationInput Input, DocumentValidationResult Validation)> inputs = [];

    internal RootedSynchronizationBuilder(MaterializationId id, RootedRelation<TResult> relation)
    {
        MaterializationContract.RequireDefinedIdentity(id.Value, nameof(id));
        ArgumentNullException.ThrowIfNull(relation);
        var contract = relation.Plan.InputContract;
        if (contract.Sources is not [{ Role: RelationQuerySourceInputRole.RelationRoot }]
            || !contract.Expansions.IsEmpty || !contract.TemporalCapabilities.IsEmpty || !contract.Parameters.IsEmpty)
            throw new NotSupportedException("Rooted synchronization requires one root and unparameterized traversal inputs.");
        this.id = id;
        this.relation = relation;
    }

    /// <summary>Assigns a distinct runtime feed and its provider capability snapshot to a relation input.</summary>
    /// <typeparam name="T">Root or traversed image type declared by the relation.</typeparam>
    /// <param name="feed">Stable identity unique within this materialization.</param>
    /// <param name="source">Borrowed feed. Only its descriptor contributes to the compiled plan.</param>
    /// <param name="maximumItems">Positive requested change count per page.</param>
    /// <param name="maximumBytes">Positive requested encoded page size in bytes. Transaction limits remain separate.</param>
    /// <returns>This builder for additional bindings.</returns>
    /// <exception cref="ArgumentException">Unknown or ambiguous type, duplicate input or feed, invalid identity, or null source.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A requested page bound is outside the supported positive range.</exception>
    /// <exception cref="InvalidOperationException">The input has no unambiguous string identity.</exception>
    public RootedSynchronizationBuilder<TResult> From<T>(MaterializationChangeFeedId feed,
        IRootedChangeFeed source, int maximumItems, long maximumBytes) where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Scope.Shape != relation.ChangeRoute<T>().Shape)
            throw new ArgumentException("The feed shape must match the relation input.", nameof(source));
        From<T>(feed, source.Descriptor, maximumItems, maximumBytes);
        feeds.Add(feed, source);
        return this;
    }

    /// <summary>Assigns a distinct logical feed and its provider capability snapshot to a relation input.</summary>
    /// <typeparam name="T">Root or traversed image type declared by the relation.</typeparam>
    /// <param name="feed">Stable identity unique within this materialization.</param>
    /// <param name="source">Provider descriptor for this feed. Only its identities and selected evidence survive.</param>
    /// <param name="maximumItems">Positive requested change count per page.</param>
    /// <param name="maximumBytes">Positive requested encoded page size in bytes. Transaction limits remain separate.</param>
    /// <returns>This builder for additional bindings.</returns>
    /// <exception cref="ArgumentException">Unknown or ambiguous type, duplicate input or feed, invalid identity, or null source.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A requested page bound is outside the supported positive range.</exception>
    /// <exception cref="InvalidOperationException">The input has no unambiguous string identity.</exception>
    public RootedSynchronizationBuilder<TResult> From<T>(MaterializationChangeFeedId feed,
        MaterializationSourceDescriptor source, int maximumItems, long maximumBytes) where T : class
    {
        MaterializationContract.RequireUnicodeIdentity(feed.Value, nameof(feed));
        ArgumentNullException.ThrowIfNull(source);
        var profile = source.CapabilityProfile;
        var route = relation.ChangeRoute<T>();
        if (inputs.ContainsKey(route.Input))
            throw new ArgumentException($"Input '{route.Input.Value}' is already bound.", nameof(feed));
        if (inputs.Values.Any(value => value.Input.Feed == feed))
            throw new ArgumentException($"Feed '{feed.Value}' is already bound.", nameof(feed));

        MaterializationCapabilityRequirement delivery = new(new($"{route.Input.Value}/changes"),
            MaterializationCapabilityKind.SourceChangeDelivery,
            [MaterializationGuaranteeKind.BaselinePlusCatchUp,
             MaterializationGuaranteeKind.AtLeastOnceDelivery, MaterializationGuaranteeKind.CompleteMutationDelivery,
             MaterializationGuaranteeKind.BeforeImage],
            [new(MaterializationLimitKind.ChangeItems, maximumItems), new(MaterializationLimitKind.ReadBytes, maximumBytes)]);
        var match = RootedSynchronizationInput.Match(route.Input, delivery, profile);
        inputs.Add(route.Input, (new(route, feed, source.Source, source.ExecutionDomain, profile.Id, match.Decisions), match.Validation));
        return this;
    }

    /// <summary>Checks exact input coverage and capability evidence without opening provider sessions.</summary>
    /// <returns>A complete deterministic plan, or structured per-input errors with no partial plan.</returns>
    public MaterializationRebuildPlanningResult<RootedSynchronizationPlan> Compile()
    {
        var required = MaterializationSourceAcquisitionCatalog.GetInputs(relation.Plan);
        var ordered = ImmutableArray.CreateBuilder<RootedSynchronizationInput>(required.Length);
        var diagnostics = ImmutableArray.CreateBuilder<DocumentValidationDiagnostic>();
        foreach (var input in required)
        {
            if (!inputs.TryGetValue(input, out var binding))
            {
                diagnostics.Add(MaterializationContract.CreateDiagnostic(
                    "materialization.rooted.missingFeed", DiagnosticSeverity.Error,
                    $"Bind a change feed for input '{input.Value}'.", input.Value,
                    stage: "rooted-synchronization", subject: input.Value, sourceReferences: [id.Value],
                    expected: "one change feed", observed: "unbound"));
                continue;
            }
            diagnostics.AddRange(binding.Validation.Diagnostics);
            ordered.Add(binding.Input);
        }
        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return new(null, diagnostics.ToImmutable());
        var revision = RelationQueryCompiledPlanReferenceFingerprinter.Compute(
            RelationQueryCompiledPlanReference.From(relation.Plan));
        return new(new(id, revision, ordered.MoveToImmutable()), diagnostics.ToImmutable());
    }
}
