using System.Collections.Immutable;
using Cohesive.Model.Serialization;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Diagnostics;
using Cohesive.Relations.Execution;
using Cohesive.Relations.Serialization;

namespace Cohesive.Relations.Migrations;

/// <summary>A required relationship that failed to resolve for an order or other migration root.</summary>
/// <param name="Root">Logical root identity.</param>
/// <param name="Relationship">First absent relationship on this path.</param>
/// <param name="Reference">Requested observation identity when visible to the reader.</param>
public sealed record MigrationGap(string Root, Model.RelationshipId Relationship, string? Reference);

/// <summary>Reference evaluation of a finite, completely enumerated mapping scope.</summary>
/// <param name="Rows">Complete canonical outputs keyed by root identity.</param>
/// <param name="Gaps">Failed required lookups. Any gap invalidates the scope.</param>
public sealed record MigrationReference(ImmutableDictionary<string, ObservationValue> Rows, ImmutableArray<MigrationGap> Gaps)
{
    /// <summary>Default root ceiling for offline reference and transfer qualification.</summary>
    public const int DefaultMaximumRoots = 1000;

    /// <summary>Evaluates the lowered relation against a bounded root set and complete related extents.</summary>
    /// <param name="mapping">Pinned single-extent mapping.</param>
    /// <param name="roots">Complete roots for the scope.</param>
    /// <param name="related">Complete keyed related observations at the same cut.</param>
    /// <param name="maximumRoots">Inclusive bound on enumerated roots.</param>
    /// <returns>Resolved rows and first missing hop per affected path.</returns>
    /// <exception cref="InvalidOperationException">Compilation, coverage, identity or evaluation failed.</exception>
    /// <exception cref="ArgumentException">An observation is invalid or the root bound is invalid.</exception>
    public static MigrationReference Evaluate(SchemaMappingDocument mapping, IEnumerable<ObservationValue> roots,
        IReadOnlyDictionary<QualifiedShapeId, IReadOnlyDictionary<string, ObservationValue>> related, int maximumRoots = DefaultMaximumRoots)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(related);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRoots);
        var plan = mapping.Compile();
        var root = plan.InputContract.Sources[0];
        var rows = ImmutableDictionary.CreateBuilder<string, ObservationValue>(StringComparer.Ordinal);
        var gaps = ImmutableArray.CreateBuilder<MigrationGap>();
        HashSet<string> seen = new(StringComparer.Ordinal);
        var edges = plan.InputContract.Traversals.ToLookup(edge => edge.From);
        var capabilities = plan.RequirementGraph.Inputs.OfType<RelationQueryCapabilityInput>()
            .Select(input => new RelationQueryCapabilityEvidence(input.Id, RelationQueryCapabilityEvidenceState.Available,
                SchemaMappingDocument.CurrentVersion)).ToImmutableArray();

        foreach (var value in roots)
        {
            if (seen.Count == maximumRoots)
                throw new InvalidOperationException("Migration root limit exceeded.");
            var key = value.GetProperty(mapping.SourceIdentity.Value).String;
            if (string.IsNullOrWhiteSpace(key) || !seen.Add(key))
                throw new InvalidOperationException($"Invalid or duplicate root '{key}'.");
            var fields = ImmutableArray.CreateBuilder<RelationQueryFieldEvidence>();
            var traversals = ImmutableArray.CreateBuilder<RelationQueryTraversalEvidence>();
            var occurrenceOrdinal = 0;
            var prior = gaps.Count;
            var occurrence = Visit(root.Binding, root.Shape, key, value, root.Fields);
            if (prior != gaps.Count) continue;
            var evidence = new RelationQueryRuntimeEvidence(new(key), plan,
                sources: [new(root.Input.Id, RelationQuerySourceEvidenceState.Provided, [occurrence])],
                fields: fields.ToImmutable(), traversals: traversals.ToImmutable(), capabilities: capabilities);
            var result = RelationQueryInMemoryInterpreter.Default.Execute(new(plan, evidence));
            if (!result.IsSuccessful || result.Relation is not { Rows.Length: 1 } output
                || !output.Rows[0].IsComplete)
                throw new InvalidOperationException($"Pullback failed for '{key}': {string.Join(", ", result.Diagnostics)}");
            var summary = Observation.Create(mapping.Domain, output.Rows[0].Value).Value;
            var targetKey = summary.GetProperty(mapping.TargetIdentity.Value).String;
            if (targetKey != key || output.Rows[0].Identity?.String != targetKey)
                throw new InvalidOperationException($"Output identity '{mapping.TargetIdentity}' must preserve root '{key}'.");
            rows.Add(targetKey, summary);

            RelationQueryObservationOccurrence Visit(ValueBindingId binding, QualifiedShapeId shape, string identity,
                ObservationValue row, ImmutableArray<RelationQueryFieldInputContract> inputs)
            {
                var graph = mapping.Codomain.Graph;
                // Report malformed required keys before shape admission can obscure the affected hop.
                foreach (var edge in edges[binding])
                    if (!row.TryGetField(edge.Definition.SourceReference, out var referenceValue)
                        || referenceValue.Kind != ObservationValueKind.String || string.IsNullOrWhiteSpace(referenceValue.String))
                        throw new InvalidOperationException(
                            $"Root '{key}' requires a nonempty reference for relationship '{edge.Definition.Id}' at '{edge.Definition.SourceReference}'.");
                var admitted = Observation.Create(new(graph, shape.ShapeId), row).Value;
                foreach (var field in graph.GetShape(shape).Fields)
                    if (field.Role == FieldRole.Identity && admitted.GetProperty(field.Name.Value).String != identity)
                        throw new InvalidOperationException($"Identity mismatch for '{shape}' at '{identity}'.");
                var item = new RelationQueryObservationOccurrence(new((++occurrenceOrdinal).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    binding, shape, identity);
                foreach (var input in inputs)
                {
                    if (!admitted.TryGetField(input.Input.Field.Path, out var fieldValue))
                        throw new InvalidOperationException($"Root '{key}' lacks required field '{input.Input.Field.Path}'.");
                    fields.Add(new(input.Input.Id, item.Id, RelationQueryFieldEvidenceState.Value, fieldValue));
                }
                foreach (var edge in edges[binding])
                {
                    admitted.TryGetField(edge.Definition.SourceReference, out var referenceValue);
                    var reference = referenceValue.String!;
                    if (!related.TryGetValue(edge.ResultShape, out var extent))
                        throw new InvalidOperationException($"Missing extent '{edge.ResultShape}' for root '{key}', relationship '{edge.Definition.Id}'.");
                    if (!extent.TryGetValue(reference, out var target))
                    {
                        gaps.Add(new(key, edge.Definition.Id, reference));
                        continue;
                    }
                    var child = Visit(edge.Result, edge.ResultShape, reference, target, edge.Fields);
                    traversals.Add(new(edge.Input.Id, item.Id, RelationQueryTraversalEvidenceState.Completed, [child], RelationQueryEvidenceCompleteness.Complete));
                }
                return item;
            }
        }
        return new(rows.ToImmutable(), gaps.ToImmutable());
    }

    /// <summary>Requires an exact bijection between expected and independently read candidate rows.</summary>
    /// <param name="candidate">Complete destination scan with decoded logical identities.</param>
    /// <exception cref="InvalidOperationException">A lookup failed or a row is missing, extra, duplicated or changed.</exception>
    public void Verify(IEnumerable<KeyValuePair<string, ObservationValue>> candidate)
    {
        if (!Gaps.IsEmpty) throw new InvalidOperationException($"Unresolved relationship: {Gaps[0]}");
        var remaining = Rows.ToBuilder();
        foreach (var (key, value) in candidate)
        {
            if (!remaining.TryGetValue(key, out var expected))
                throw new InvalidOperationException($"Extra or duplicate identity '{key}'.");
            if (!expected.Equals(value)) throw new InvalidOperationException($"Changed value for '{key}'.");
            remaining.Remove(key);
        }
        if (remaining.Count != 0) throw new InvalidOperationException($"Missing identity '{remaining.Keys.First()}'.");
    }
}
