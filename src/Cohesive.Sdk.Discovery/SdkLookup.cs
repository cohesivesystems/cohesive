using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cohesive.Sdk.Discovery;

internal sealed record SdkMember(string Package, string Version, string Namespace, string Signature,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Summary, bool Optional);
internal sealed record SdkSearch(ImmutableArray<SdkMember> Items, int Total, int? NextOffset, int IndexedPackages,
    ImmutableArray<SdkMember> Related,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Guidance);

// Metadata only. Never probe the global cache, resolve caller paths or run code from the workspace.
internal sealed record SignatureGroup(string Package, string Version, string Namespace, bool Optional, string[] Signatures);
internal sealed record SymbolPage(string Symbol, int Total, int? NextOffset, int? GuidanceIndex, SignatureGroup[] Groups);
internal sealed record SignatureBatch(SymbolPage[] Symbols, string[] Guidance);

internal sealed class SdkLookup
{
    internal const int MaxLimit = 10;
    internal const int MaxSymbolLength = 180;
    const int MaxRelated = 3;

    sealed record Pin(string Id, string Version, string Hash, bool Optional = false)
    {
        public void Verify(byte[] package)
        {
            if (Optional)
            {
                if (!Convert.ToHexString(SHA256.HashData(package)).Equals(Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Package content does not match the manifest for {Id} {Version}.");
            }
            else if (Convert.ToBase64String(SHA512.HashData(package)) != Hash)
                throw new InvalidOperationException($"Package content does not match the lock for {Id} {Version}.");
        }
    }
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
        return path == Manifest || file == "packages.lock.json" ||
            (file.StartsWith("Cohesive.", StringComparison.OrdinalIgnoreCase)
             && file.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase));
    }

    // The workspace serializes access. Retain just the last verified input revision.
    internal SdkSearch Find(string revision, IEnumerable<string> paths, Func<string, byte[]> open,
        string symbol, int offset, int limit, bool detailed = false)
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
            .OrderBy(m => m.Library.Pin.Optional)
            .ThenBy(m => m.Member switch { INamedTypeSymbol => 0, IMethodSymbol => 1, _ => 2 })
            .ToArray();
        var page = matches.Skip(offset).Take(limit).ToArray();
        return new([.. page.Select(hit => Describe(hit, detailed))], matches.Length,
            offset < matches.Length - page.Length ? offset + page.Length : null, current.Libraries.Count,
            detailed ? [.. Related(page, name).Select(hit => Describe(hit, true))] : [],
            offset == 0 ? Guidance(current, owner, name, page) : null);
    }

    internal SignatureBatch FindMany(string revision, IEnumerable<string> paths, Func<string, byte[]> open,
        string[] symbols, int offset)
    {
        if (symbols is not { Length: >= 1 and <= 8 } || symbols.Distinct(StringComparer.Ordinal).Count() != symbols.Length)
            throw new ArgumentException("Choose one to eight distinct symbols.");
        var guidance = new List<string>();
        var pages = new List<SymbolPage>();
        foreach (var symbol in symbols)
        {
            var page = Find(revision, paths, open, symbol, offset, MaxLimit);
            int? index = null;
            if (page.Guidance is { } text)
            {
                if (!guidance.Contains(text)) guidance.Add(text);
                index = guidance.IndexOf(text);
            }
            var groups = page.Items.GroupBy(i => (i.Package, i.Version, i.Namespace, i.Optional))
                .Select(g => new SignatureGroup(g.Key.Package, g.Key.Version, g.Key.Namespace, g.Key.Optional,
                    [.. g.Select(i => i.Signature)]));
            pages.Add(new(symbol, page.Total, page.NextOffset, index, [.. groups]));
        }
        var result = new SignatureBatch([.. pages], [.. guidance]);
        if (JsonSerializer.SerializeToUtf8Bytes(result, JsonSerializerOptions.Web).Length > 65536)
            throw new ArgumentException("Batch exceeds 64 KiB. Request fewer symbols or use lookup.");
        return result;
    }

    static readonly Lazy<string> Rollback = new(() =>
        "Atomic rollback: if Confirm refuses, Transition aborts both writes. Check IsTransitionRejected before RequireResult(). " +
        "TryTransition exposes refusal as data. Returning normally commits the earlier reservation. " +
        "See cohesive learn atomic-service for a TryTransition example. Runnable PostgreSQL test: AtomicRollbackTests.\n" +
        SdkCatalog.Excerpt(SdkCatalog.Read("AtomicRollback.cs"), "Rollback"));

    static string? Guidance(Catalog catalog, string? owner, string name, (Library Library, ISymbol Member)[] page)
    {
        const string source = "For q.Source(domainEntity), add using Cohesive.Transitions.Authoring; " +
            "to bring the DomainEntity<T> overload into scope.";
        if (page.Any(hit => hit.Library.Pin.Id == "Cohesive.Transitions" &&
            hit.Member is IMethodSymbol { Name: "Source", ContainingType.Name: "DomainModelDsl" }))
            return source;
        if (page.Any(hit => hit.Library.Pin.Id == "Cohesive.Adapters.Postgres" &&
            (hit.Member.ContainingType?.Name == "PublicationOutbox" || hit.Member.Name == "PublicationOutbox")))
            return "See cohesive learn typed-capture for at-least-once JSON export. " +
                SdkCatalog.FindExample("PublicationOutbox").Code;
        if (page.Any(hit => hit.Library.Pin.Id == "Cohesive.Adapters.Postgres" &&
            hit.Member.Name is "ExecuteTaggedAsync" or "PublicationTag" or "FromHeaders" or "TryParseTraceparent" or "IsSampled"))
            return "See cohesive learn typed-capture and snippet CaptureContext for source enrollment. " +
                SdkCatalog.FindExample("ExecuteTaggedAsync").Code;
        if (page.Any(hit => (hit.Library.Pin.Id, hit.Member.Name) is
            ("Cohesive.Adapters.Postgres", "PublicationScanMeter" or "ReadByTableAsync")
            or ("Cohesive.Adapters.Elastic", "WaitUntilReadyAsync" or "WaitForDeliveryAsync" or "AssertExportRetries" or "AssertDelivery" or "ElasticPublicationFixture")))
            return SdkCatalog.PublicationTemplate + "\nAdjust the project path relative to the generated directory and replace the sample sender. See cohesive snippet ElasticPublicationFixture or cohesive learn typed-capture.";
        if (page.Any(hit => (hit.Library.Pin.Id, hit.Member.Name) is
            ("Cohesive.Adapters.Postgres", "CaptureContext" or "PublicationContext" or "ObservePublication" or "PublishOnDemand" or "PublicationEdit" or "PublicationReceipt")
            or ("Cohesive.Adapters.Elastic", "ElasticPerInputDocuments")
            or ("Cohesive.Storage", "PrepareIndex")))
            return "ObservePublication reads edit context with the page and stages a receipt with lag and retries. " +
                "Use CaptureContext for transaction settings. Test with ElasticPublicationFixture. See cohesive learn typed-capture. " +
                SdkCatalog.FindExample("CaptureContext").Code;
        if (page.Any(hit => hit.Library.Pin.Id == "Cohesive.Adapters.Postgres" &&
            (hit.Member.Name == "PostgresPerInputIndex" || hit.Member.ContainingType?.Name == "PostgresPerInputIndex")))
            return "See cohesive learn typed-capture or MCP learn(topic: typed-capture, full: true). " +
                "WatchMapped binds a direct page key. WatchMappedThrough binds both the child and its mutable owner. " +
                "Use the same PostgreSQL reader and data source. For telemetry see snippets CaptureContext and ElasticPublicationFixture. " +
                SdkCatalog.FindExample(name.Equals("WatchMapped", StringComparison.OrdinalIgnoreCase)
                    ? "WatchMapped" : "WatchMappedThrough").Code;
        const string post = "Run cohesive learn atomic-post for a compact Process.Atomic example with " +
            "ProcessQuery.Match, PrepareAtomic and MapAtomicPost. " + source;
        if (page.Any(hit => (hit.Library.Pin.Id, hit.Member.Name) is
            ("Cohesive.Processes", "Atomic" or "Process" or "ProcessContext") or
            ("Cohesive.Adapters.Postgres.Services", "PrepareAtomic") or
            ("Cohesive.Adapters.AspNet", "MapAtomicPost" or "AtomicHttpResponses")))
            return post;

        if ((owner is null or "ProcessQuery" or "ProcessContext" or "Cohesive.Processes.Authoring.ProcessQuery"
                or "Cohesive.Processes.Authoring.ProcessContext") &&
            (name.ToLowerInvariant() is "processquery" or "query" or "exactlyone" or "match" or "cardinality") &&
            catalog.Libraries.Any(l => l.Pin.Id == "Cohesive.Processes" &&
                catalog.Compilation.GetAssemblyOrModuleSymbol(l.Metadata) is IAssemblySymbol assembly &&
                assembly.GetTypeByMetadataName("Cohesive.Processes.Authoring.ProcessQuery") is { } query &&
                HasMethod(query, "Match")))
            return post + " ProcessQuery.Match distinguishes missing and ambiguous rows. ExactlyOne aborts on either. " +
                "Use an unpaged filtered array query without OrderBy or Take. Check before writing. " +
                "Declare StockMatch = ProcessQuery.Match(matches, new(\"1\"), maximumBytes: 4096). " +
                "PostgreSQL example from AtomicLambdaTests:\n" +
                SdkCatalog.Excerpt(SdkCatalog.Read("AtomicMatch.cs"), "Match");

        var service = page.Select(hit => ServiceGuidance(hit.Library.Pin.Id, hit.Member)).FirstOrDefault(hint => hint is not null);
        // Concept searches can have zero hits. Keep the metadata counts exact and verify both APIs first.
        if ((owner is null or "ProcessContext" or "Cohesive.Processes.Authoring.ProcessContext") &&
            (name.ToLowerInvariant() is "abort" or "abortatomic" or "rollback" or "trytransition" or "transition") &&
            catalog.Libraries.Any(l => l.Pin.Id == "Cohesive.Processes" &&
                catalog.Compilation.GetAssemblyOrModuleSymbol(l.Metadata) is IAssemblySymbol assembly &&
                assembly.GetTypeByMetadataName("Cohesive.Processes.Authoring.ProcessContext") is { } context &&
                HasMethod(context, "Transition") && HasMethod(context, "TryTransition")))
            return service is null ? Rollback.Value : service + "\n" + Rollback.Value;

        return service;

        static bool HasMethod(INamedTypeSymbol type, string method) =>
            type.GetMembers(method).Any(m => m is IMethodSymbol { DeclaredAccessibility: Accessibility.Public });
    }

    // Suggest the service only on verified hits, never on arbitrary query text or later pages.
    static string? ServiceGuidance(string package, ISymbol member)
    {
        if ((package, member.Name) is
            ("Cohesive.Adapters.AspNet", "UseStartupReadiness" or "StartupReadPolicy" or "AllowDuringStartup") or
            ("Cohesive.Adapters.Postgres", "IsPostgresPartitionReady") or
            ("Cohesive.Adapters.Postgres.Integrations", "IsSchemaValidated" or "RetryTransientStartup"))
            return $"See cohesive snippet UseStartupReadiness. {SdkCatalog.FindExample("UseStartupReadiness").Guidance}";
        if (package == "Cohesive.Processes" && member.ContainingType?.Name == "ProcessContext"
            && member.Name is "Transition" or "TryTransition" or "PointRead")
            return $"{SdkCatalog.ServiceHint} {SdkCatalog.FindExample(member.Name).Guidance}";
        if ((package, member.ContainingType?.Name, member.Name) is
            ("Cohesive.Adapters.AspNet", "ServiceApiDependencyInjection", "AddCohesiveServices") or
            ("Cohesive.Adapters.Postgres", _, "PostgresPersistenceRegistration" or "PostgresPersistenceBindings") or
            ("Cohesive.Adapters.Postgres", "PostgresPersistenceBindings", "Bind" or "Entity") or
            ("Cohesive.Adapters.Postgres", "PostgresPartitionServiceExtensions", "AddPostgresPartition") or
            ("Cohesive.Adapters.Postgres", "PostgresPartitionInitialization", "Ensure") or
            ("Cohesive.Adapters.Postgres", "PostgresPersistenceRegistration", "InitializePartitionAsync" or "ValidatePartitionRowAsync") or
            ("Cohesive.Processes", "ProcessContext", "RequireValue"))
            return $"See cohesive snippet AddPostgresPartition (atomic-service). {SdkCatalog.FindExample("AddPostgresPartition").Guidance}";
        return SuggestService(package, member) ? SdkCatalog.ServiceHint : null;
    }

    static bool SuggestService(string package, ISymbol member) => (package, member.Name) switch
    {
        ("Cohesive.Integrations", "BindIdempotentJson" or "RequestEffect") => true,
        ("Cohesive.Adapters.Postgres.Integrations", "DeliverFrom") => true,
        ("Cohesive.Transitions", "Requires" or "CreatesFrom") => true,
        ("Cohesive.Adapters.Postgres.Services", "PostgresMembershipDirectory") => true,
        ("Cohesive.Api.Execution", "ParticipantGrant" or "IActorCommand" or "IdentityServiceInvocationAuthorization") => true,
        ("Cohesive.Api.Execution", "Get" or "GetMany" or "Post" or "PostAs") => member.ContainingType?.Name == "ServiceSubjectBuilder",
        ("Cohesive.Adapters.Postgres", "InTransactionAsync" or "PrepareTransition" or "PostgresLocalTransaction") => true,
        ("Cohesive.Adapters.Postgres", "ApplyAsync") => member.ContainingType?.Name == "PostgresLocalTransition",
        _ => false
    };

    static SdkMember Describe((Library Library, ISymbol Member) match, bool detailed)
    {
        var (library, member) = match;
        return new(library.Pin.Id, library.Pin.Version, member.ContainingNamespace.ToDisplayString(),
            member.ToDisplayString(Signature), detailed ? Summary(library.Docs, member.GetDocumentationCommentId()) : null, library.Pin.Optional);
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
        if (longer.StartsWith("Try", StringComparison.Ordinal) && longer.AsSpan(3).SequenceEqual(stem))
            return true;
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

    const string Manifest = "dependency-manifest.json";

    // Only the exported release inventory can supplement NuGet locks. A package
    // name in the manifest never becomes a path to open on the host.
    static void AddOptionalPackages(Dictionary<string, Pin> pins, string[] files, Func<string, byte[]> open)
    {
        if (!files.Contains(Manifest) || pins.Count == 0) return;
        using var json = JsonDocument.Parse(open(Manifest));
        var root = json.RootElement;
        if (!root.TryGetProperty("packageVersion", out var release) ||
            !root.TryGetProperty("packages", out var entries)) return;
        var version = release.GetString();
        if (string.IsNullOrWhiteSpace(version) || !pins.Values.All(p => p.Version == version)) return;

        var declared = files.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        var suffix = $".{version}.nupkg";
        foreach (var entry in entries.EnumerateArray())
        {
            var file = entry.GetProperty("file").GetString();
            if (file is null || !file.StartsWith("Cohesive.", StringComparison.Ordinal) ||
                !file.EndsWith(suffix, StringComparison.Ordinal) || !declared.Contains(file)) continue;
            var id = file[..^suffix.Length];
            if (pins.TryGetValue(id, out var existing))
            {
                if (existing.Optional) throw new InvalidDataException($"Duplicate optional package {id}.");
                continue; // Never replace a NuGet content hash.
            }
            var digest = entry.GetProperty("sha256").GetString();
            pins.Add(id, new(id, version, digest ?? throw new InvalidDataException($"Missing hash for {id}."), Optional: true));
        }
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
        AddOptionalPackages(pins, files, open);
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
            pin.Verify(package);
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
