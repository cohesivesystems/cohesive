using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Model.Serialization;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;
using Cohesive.Relations.Serialization;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Cohesive.Sdk.Discovery")]

namespace Cohesive.Relations.Authoring;

// Export evidence alongside the canonical relation. Neither placement nor display names
// participate in the definition fingerprint used by execution.
internal sealed record RootedMaintenance(string View, string Relation, string Algorithm, string Canonicalization,
    string Fingerprint, string Root, string Key, ImmutableArray<RootedDependencyRoute> Dependencies,
    ImmutableArray<RootedPublication> Publications)
{
    internal const string Schema = "cohesive.postgres-rooted-maintenance/v1";
    static readonly JsonSerializerOptions Options = StrictDocumentJson.CreateOptions();

    internal sealed record Document(string SchemaVersion, RootedMaintenance Payload, string Fingerprint);

    string Hash() => Convert.ToHexStringLower(StrictDocumentJson.ComputeCanonicalSha256(this, Options));

    internal JsonElement Export() => JsonSerializer.SerializeToElement(new Document(Schema, this, Hash()), Options);

    internal static Document Read(JsonElement json)
    {
        var doc = json.Deserialize<Document>(Options);
        if (doc?.SchemaVersion != Schema || doc.Payload is not { } data || doc.Fingerprint != data.Hash()
            || string.IsNullOrWhiteSpace(data.View) || string.IsNullOrWhiteSpace(data.Root)
            || string.IsNullOrWhiteSpace(data.Key) || data.Dependencies.IsDefault
            || data.Publications.IsDefaultOrEmpty || data.Dependencies.Any(d => d is null)
            || data.Publications.Any(p => p is null))
            throw new JsonException("Invalid rooted maintenance evidence or content hash.");
        return doc;
    }
}

internal sealed record RootedDependencyRoute(string Parent, string Child, string Reference, string Lookup,
    bool Inverse, bool SourceLookup);

internal sealed record RootedPublication(string Operation, string TransactionOwner, string Isolation,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? OrderedCacheRoots = null);

public sealed partial class RootedRelation<TResult>
{
    internal JsonElement[] ExportMaintenance(string view, Func<string, bool> sourceLookup,
        ImmutableArray<RootedPublication> publications)
    {
        var document = Definition.DefinitionDocument;
        var fingerprint = document.DefinitionFingerprint;
        var contract = Plan.InputContract;
        var root = contract.Sources.Single().Shape;
        var types = sourceTypes.ToDictionary(pair => pair.Value, pair => pair.Key);
        var names = types.Values.GroupBy(t => t.Name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        string Name(QualifiedShapeId shape) => names.Contains(types[shape].Name)
            ? shape.ToString() : types[shape].Name;

        var dependencies = contract.Traversals.Select(edge =>
        {
            // Exactly the same route resolution as ChangeKeys. Ambiguous shapes cannot be summarized.
            var route = ChangeRoute(types[edge.ResultShape]);
            return new RootedDependencyRoute(Name(edge.FromShape), Name(edge.ResultShape),
                edge.Definition.SourceReference.ToString(), route.Key.ToString(),
                route.Direction == RelationshipTraversalDirection.Inverse, sourceLookup(route.Input.Value));
        }).OrderBy(d => d.Child, StringComparer.Ordinal).ToImmutableArray();

        var payload = new RootedMaintenance(view, ((RelationDefinition)document.Definition).Id.Value,
            fingerprint.Algorithm, fingerprint.Canonicalization, fingerprint.Value,
            Name(root), ChangeRoute(types[root]).Key.ToString(), dependencies, publications);
        return [JsonSerializer.Deserialize<JsonElement>(RelationQueryJsonSerializer.Serialize(document)), payload.Export()];
    }
}
