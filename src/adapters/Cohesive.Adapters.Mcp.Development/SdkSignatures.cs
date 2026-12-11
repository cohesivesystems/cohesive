using System.Collections.Immutable;
using Cohesive.Semantics;

namespace Cohesive.Adapters.Mcp.Development;

internal sealed record SdkSignature(string DeclaringType, string Signature);
internal sealed record SdkMatches(string ServerVersion, WorkspacePage<SdkSignature> Result);

// Search only the compiler's fixed catalog. No paths, user assemblies or runtime invocation.
internal static class SdkSignatures
{
    public static SdkMatches Find(string query, int offset, int limit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (query.Length > 160) throw new ArgumentException("Use a type, member or Type.Member up to 160 characters.", nameof(query));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (limit is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(limit), "Use a limit from 1 to 20.");

        var name = query.Trim().AsSpan();
        var items = ImmutableArray.CreateBuilder<SdkSignature>(limit);
        var total = 0;
        // Scan spans over the generated literal. Allocate strings only for the requested page.
        foreach (var row in SdkDeclarations.Data.AsSpan().EnumerateLines())
        {
            var split = row.IndexOf('\t');
            var owner = row[..split];
            var rest = row[(split + 1)..];
            var member = rest[..rest.IndexOf('\t')];
            var type = owner[(owner.LastIndexOf('.') + 1)..];
            var generic = type.IndexOf('<');
            if (generic >= 0) type = type[..generic];
            var dot = name.LastIndexOf('.');
            const StringComparison match = StringComparison.OrdinalIgnoreCase;
            var matches = dot < 0
                ? type.Equals(name, match) || member.Equals(name, match)
                : type.Equals(name[..dot], match) && member.Equals(name[(dot + 1)..], match);
            if (!matches) continue;
            if (total++ < offset || items.Count == limit) continue;
            items.Add(new(owner.ToString(), rest[(member.Length + 1)..].ToString()));
        }
        return new(DevelopmentMcpServer.Version, new(items.ToImmutable(), total,
            offset < total - items.Count ? offset + items.Count : null));
    }
}
