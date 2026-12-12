using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cohesive.Adapters.Mcp.Development;

internal sealed record SdkMember(string Package, string Version, string Namespace, string Signature, string? Summary);
internal sealed record SdkSearch(ImmutableArray<SdkMember> Items, int Total, int? NextOffset, int IndexedPackages,
    ImmutableArray<SdkMember> Related);

// Metadata only. Never probe the global cache, resolve caller paths or run code from the workspace.
internal sealed class SdkLookup
{
    internal const int MaxLimit = 10;
    internal const int MaxSymbolLength = 180;
    const int MaxRelated = 3;

    sealed record Pin(string Id, string Version, string Hash);
    sealed record Library(Pin Pin, PortableExecutableReference Metadata, byte[]? Docs);
    sealed record Catalog(string Revision, CSharpCompilation Compilation, List<Library> Libraries);
    Catalog? current;

    static readonly SymbolDisplayFormat Signature = SymbolDisplayFormat.MinimallyQualifiedFormat
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters |
            SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeModifiers)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName |
            SymbolDisplayParameterOptions.IncludeDefaultValue | SymbolDisplayParameterOptions.IncludeParamsRefOut)
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    internal static bool IsPackageInput(string path)
    {
        var file = Path.GetFileName(path);
        return file == "packages.lock.json" ||
            (file.StartsWith("Cohesive.", StringComparison.OrdinalIgnoreCase)
             && file.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase));
    }

    // The workspace serializes access. Retain just the last verified input revision.
    internal SdkSearch Find(string revision, IEnumerable<string> paths, Func<string, byte[]> open,
        string symbol, int offset, int limit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        if (symbol.Length > MaxSymbolLength || symbol.Split('.').Any(part => !SyntaxFacts.IsValidIdentifier(part)))
            throw new ArgumentException("Use a name such as ReadTable or PostgresPersistenceBindings.ReadTables.");
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (limit is < 1 or > MaxLimit)
            throw new ArgumentOutOfRangeException(nameof(limit), $"Use limit 1–{MaxLimit}.");
        if (current?.Revision != revision)
            current = Build(revision, paths, open);
        // Show types and callable members before similarly named fields in the IR.
        var split = symbol.LastIndexOf('.');
        var owner = split < 0 ? null : symbol[..split];
        var name = symbol[(split + 1)..];
        var matches = Search(current, owner, name)
            .OrderBy(m => m.Member switch { INamedTypeSymbol => 0, IMethodSymbol => 1, _ => 2 })
            .ToArray();
        var page = matches.Skip(offset).Take(limit).ToArray();
        return new([.. page.Select(Describe)], matches.Length,
            offset < matches.Length - page.Length ? offset + page.Length : null, current.Libraries.Count,
            [.. Related(page, name).Select(Describe)]);
    }

    static SdkMember Describe((Library Library, ISymbol Member) match)
    {
        var (library, member) = match;
        return new(library.Pin.Id, library.Pin.Version, member.ContainingNamespace.ToDisplayString(),
            member.ToDisplayString(Signature), Summary(library.Docs, member.GetDocumentationCommentId()));
    }

    // Suggest sibling methods only for exact method hits. Whole-type pages already list their members.
    static IEnumerable<(Library Library, ISymbol Member)> Related((Library Library, ISymbol Member)[] page, string name)
    {
        return page.Where(hit => hit.Member is IMethodSymbol { MethodKind: MethodKind.Ordinary } method
                                 && method.Name == name)
            .DistinctBy(hit => hit.Member.ContainingType, SymbolEqualityComparer.Default)
            .SelectMany(hit => hit.Member.ContainingType.GetMembers().OfType<IMethodSymbol>()
                .Where(m => m is { DeclaredAccessibility: Accessibility.Public, MethodKind: MethodKind.Ordinary }
                            && !m.IsImplicitlyDeclared && Sibling(name, m.Name))
                .Select(m => (hit.Library, Member: (ISymbol)m)))
            .OrderBy(hit => Math.Abs(hit.Member.Name.Length - name.Length))
            .ThenBy(hit => hit.Member.ToDisplayString(), StringComparer.Ordinal)
            .DistinctBy(hit => (hit.Library.Pin, hit.Member.ContainingType.ToDisplayString(), hit.Member.Name))
            .Take(MaxRelated);
    }

    static bool Sibling(string left, string right)
    {
        var (stem, longer) = left.Length <= right.Length ? (left, right) : (right, left);
        if (stem.Length == longer.Length || !longer.StartsWith(stem, StringComparison.Ordinal))
            return false;
        return char.IsUpper(longer[stem.Length]) || longer.AsSpan(stem.Length).SequenceEqual("s");
    }

    static IEnumerable<(Library Library, ISymbol Member)> Search(Catalog catalog, string? owner, string name)
    {
        foreach (var library in catalog.Libraries)
        {
            var assembly = (IAssemblySymbol)catalog.Compilation.GetAssemblyOrModuleSymbol(library.Metadata)!;
            foreach (var type in PublicTypes(assembly.GlobalNamespace))
            {
                if (owner != null && owner != type.Name && owner != type.ContainingNamespace + "." + type.Name)
                    continue;
                // A type lookup includes its callable surface. A qualified lookup narrows to one member.
                var wholeType = owner is null && type.Name == name;
                if (wholeType) yield return (library, type);
                foreach (var member in wholeType ? type.GetMembers() : type.GetMembers(name))
                {
                    if (member.DeclaredAccessibility != Accessibility.Public || member.IsImplicitlyDeclared) continue;
                    if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.Constructor }
                        or IPropertySymbol or IFieldSymbol)
                        yield return (library, member);
                }
            }
        }
    }

    static IEnumerable<INamedTypeSymbol> PublicTypes(INamespaceSymbol scope)
    {
        foreach (var type in scope.GetTypeMembers())
            if (type.DeclaredAccessibility == Accessibility.Public) yield return type;
        foreach (var child in scope.GetNamespaceMembers())
            foreach (var type in PublicTypes(child)) yield return type;
    }

    static Catalog Build(string revision, IEnumerable<string> paths, Func<string, byte[]> open)
    {
        var files = paths.Order(StringComparer.Ordinal).ToArray();
        var pins = new Dictionary<string, Pin>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Where(p => Path.GetFileName(p) == "packages.lock.json"))
        {
            using var json = JsonDocument.Parse(open(file));
            foreach (var target in json.RootElement.GetProperty("dependencies").EnumerateObject())
            foreach (var package in target.Value.EnumerateObject())
            {
                if (!(package.Name == "Cohesive" || package.Name.StartsWith("Cohesive.", StringComparison.Ordinal))
                    || !package.Value.TryGetProperty("resolved", out var version)) continue;
                var pin = new Pin(package.Name, version.GetString()!, package.Value.GetProperty("contentHash").GetString()!);
                if (!pins.TryAdd(pin.Id, pin) && pins[pin.Id] != pin)
                    throw new InvalidOperationException($"Conflicting locks for {pin.Id}. Export a single SDK version.");
            }
        }
        var libraries = new List<Library>();
        long remaining = 64 * 1024 * 1024;
        foreach (var pin in pins.Values.OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            var file = files.SingleOrDefault(path => string.Equals(Path.GetFileName(path),
                $"{pin.Id}.{pin.Version}.nupkg", StringComparison.OrdinalIgnoreCase));
            if (file is null) continue;
            if (libraries.Count >= 64)
                throw new InvalidDataException("Too many SDK assemblies for lookup.");
            var package = open(file);
            if (Convert.ToBase64String(SHA512.HashData(package)) != pin.Hash)
                throw new InvalidOperationException($"Package content does not match the lock for {pin.Id} {pin.Version}.");
            using var zip = new ZipArchive(new MemoryStream(package, writable: false));
            var asset = "lib/net10.0/" + pin.Id;
            if (zip.GetEntry(asset + ".dll") is not { } dll) continue;
            var metadata = MetadataReference.CreateFromImage(Read(dll, ref remaining));
            var docs = zip.GetEntry(asset + ".xml") is { } xml ? Read(xml, ref remaining) : null;
            libraries.Add(new(pin, metadata, docs));
        }
        if (libraries.Count == 0)
            throw new InvalidOperationException("Export packages.lock.json and matching Cohesive .nupkg inputs with net10.0 libraries.");
        var runtime = new[] { typeof(object).Assembly,
            typeof(System.Linq.Expressions.Expression).Assembly }.Distinct()
            .Select(a => MetadataReference.CreateFromFile(a.Location));
        var facade = Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "System.Runtime.dll");
        var compilation = CSharpCompilation.Create("ApiLookup",
            references: runtime.Append(MetadataReference.CreateFromFile(facade)).Concat(libraries.Select(l => l.Metadata)));
        return new(revision, compilation, libraries);
    }

    static byte[] Read(ZipArchiveEntry entry, ref long remaining)
    {
        if (entry.Length > 16 * 1024 * 1024 || (remaining -= entry.Length) < 0)
            throw new InvalidDataException("SDK metadata exceeds the lookup budget.");
        using var stream = entry.Open();
        var bytes = new byte[checked((int)entry.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    static string? Summary(byte[]? xml, string? id)
    {
        if (xml is null || id is null) return null;
        using var reader = XmlReader.Create(new MemoryStream(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        while (reader.ReadToFollowing("member"))
        {
            if (reader.GetAttribute("name") != id) continue;
            var summary = ((XElement)XNode.ReadFrom(reader)).Element("summary");
            if (summary is null) return null;
            foreach (var link in summary.Descendants().Where(e => e.Name.LocalName is "see" or "paramref").ToArray())
                link.ReplaceWith(link.Attribute("langword")?.Value ?? link.Attribute("name")?.Value
                    ?? link.Attribute("cref")?.Value.Split(':').Last() ?? link.Value);
            var text = string.Join(" ", summary.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length > 320 ? text[..320] + "…" : text;
        }
        return null;
    }
}
