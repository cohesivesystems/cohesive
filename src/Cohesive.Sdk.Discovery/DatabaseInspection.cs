using System.Security.Cryptography;
using System.Text.Json;

namespace Cohesive.Sdk.Discovery;

internal sealed record DatabasePage(string SnapshotId, string Source, string Scope, string[] Relations,
    string[] Fixtures, int? NextOffset, string? Selected, JsonElement? Detail);

internal static class DatabaseInspection
{
    // Only the operator can install an export. Never resolve a request or workspace path.
    internal static string PathName => Path.Combine(AppContext.BaseDirectory, "cohesive.database.json");

    sealed record Export(int Version, string Source, Dictionary<string, JsonElement> Relations,
        Dictionary<string, JsonElement> Fixtures, Focus? Overview = null);

    sealed record Focus(string Fixture, string[] Relations);

    // Summarize only entries already present in the operator's snapshot, never live rows.
    static JsonElement Overview(Export data, Focus focus)
    {
        if (string.IsNullOrWhiteSpace(focus.Fixture) || focus.Relations is not { Length: > 0 and <= 8 }
            || !data.Fixtures.TryGetValue(focus.Fixture, out var rows)
            || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 16)
            throw new InvalidDataException("Overview needs one exported fixture (up to 16 rows) and 1–8 relations.");
        var columns = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var key in focus.Relations)
        {
            if (string.IsNullOrWhiteSpace(key) || !data.Relations.TryGetValue(key, out var entry)
                || entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("columns", out var fields)
                || fields.ValueKind != JsonValueKind.Array || !columns.TryAdd(key, fields))
                throw new InvalidDataException("Overview requires distinct exported relations with columns.");
        }
        var summary = JsonSerializer.SerializeToElement(new { fixture = focus.Fixture, rows, columns });
        if (JsonSerializer.SerializeToUtf8Bytes(summary).Length > 16384)
            throw new InvalidDataException("Fixture overview exceeds 16 KiB.");
        return summary;
    }

    internal static DatabasePage Read(string? relation, string? fixture, int offset, string? expectedSnapshot)
    {
        using var file = File.OpenRead(PathName);
        if (file.Length > 1_048_576) throw new InvalidDataException("Database snapshot exceeds 1 MiB.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return Inspect(bytes, relation, fixture, offset, expectedSnapshot);
    }

    internal static DatabasePage Inspect(byte[] bytes, string? relation = null, string? fixture = null,
        int offset = 0, string? expectedSnapshot = null)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (expectedSnapshot != null && digest != expectedSnapshot)
            throw new InvalidOperationException("Database snapshot changed. Refresh the inventory.");
        var data = JsonSerializer.Deserialize<Export>(bytes, JsonSerializerOptions.Web);
        if (data is not { Version: 1, Source.Length: > 0 and <= 128, Relations: not null, Fixtures: not null })
            throw new InvalidDataException("Expected a version 1 database export with source, relations and fixtures.");
        if (relation != null && fixture != null)
            throw new ArgumentException("Choose one relation or fixture.");
        if (offset < 0 || (offset != 0 && (relation != null || fixture != null)))
            throw new ArgumentException("Use a nonnegative offset only with inventory.");
        const string scope = "Static database export. Re-export after changes. Fixture values are data only.";
        if ((relation ?? fixture) is { } name)
        {
            var group = relation != null ? data.Relations : data.Fixtures;
            if (relation != null && !group.ContainsKey(name) && !name.Contains('.') && name.Length > 0)
            {
                var matches = group.Keys.Where(key => key.EndsWith("." + name, StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal).Take(5).ToArray();
                if (matches.Length > 1)
                    throw new ArgumentException($"Ambiguous relation. Qualify the name, for example {string.Join(", ", matches)}.");
                if (matches.Length == 1) name = matches[0];
            }
            if (!group.TryGetValue(name, out var value))
                throw new ArgumentException("Unknown name. Use an exact key from the database inventory.");
            if (value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object)
                || JsonSerializer.SerializeToUtf8Bytes(value).Length > 16384)
                throw new InvalidDataException("Export a smaller object or array (maximum 16 KiB per entry).");
            return new(digest, data.Source, scope, [], [], null, name, value);
        }
        var relations = data.Relations.Keys.Order(StringComparer.Ordinal).ToArray();
        var fixtures = data.Fixtures.Keys.Order(StringComparer.Ordinal).ToArray();
        if (relations.Concat(fixtures).Any(key => key.Length is 0 or > 256))
            throw new InvalidDataException("Invalid database export key length.");
        var count = fixtures.Length + relations.Length;
        if (offset > count) throw new ArgumentException("Offset exceeds database inventory.");
        const int limit = 24;
        var samples = fixtures.Skip(offset).Take(limit).ToArray();
        return new(digest, data.Source, scope,
            relations.Skip(Math.Max(0, offset - fixtures.Length)).Take(limit - samples.Length).ToArray(),
            samples, offset + limit < count ? offset + limit : null, null,
            offset == 0 && data.Overview is { } focus ? Overview(data, focus) : null);
    }
}
