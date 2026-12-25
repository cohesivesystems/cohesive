using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Cohesive.Adapters.Mcp.Development;
using ModelContextProtocol;

namespace Cohesive.Semantics.Tests;

public sealed class SdkLookupTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    const string Lock = "packages.lock.json";
    const string Bundle = "workspace.json";

    string Export(string version, bool corrupt = false, bool processes = false)
    {
        var assembly = processes ? typeof(Cohesive.Processes.Authoring.ProcessContext).Assembly : typeof(SemanticWorkspace).Assembly;
        var package = assembly.GetName().Name!;
        var file = $"{package}.{version}.nupkg";
        var path = Path.Combine(root, file);
        var dll = assembly.Location;
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(dll, $"lib/net10.0/{package}.dll");
            archive.CreateEntryFromFile(Path.ChangeExtension(dll, ".xml"), $"lib/net10.0/{package}.xml");
        }
        var hash = Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(path)));
        var packages = new Dictionary<string, object>
        {
            [package] = new { resolved = version, contentHash = corrupt ? "bad" : hash }
        };
        File.WriteAllText(Path.Combine(root, Lock), JsonSerializer.Serialize(new { dependencies = new { net10 = packages } }));
        SemanticWorkspaceExport.Write(root, Bundle, [Lock, file], "tests", _ => []);
        return path;
    }

    [Fact]
    public void RollbackGuidanceRequiresProcessMetadataAndPreservesSymbolCounts()
    {
        Export("1.0.0");
        Assert.Null(Tools().Lookup("Abort").Result.Guidance);
        Export("1.0.0", processes: true);
        var tools = Tools();
        var abort = tools.Lookup("Abort").Result;
        var batch = tools.LookupMany(["Abort", "TryTransition", "Transition"]).Result;
        // The service hint can vary by symbol. The batch must preserve each single lookup.
        Assert.Equal(2, batch.Guidance.Length);
        Assert.All(batch.Symbols, page =>
            Assert.Equal(tools.Lookup(page.Symbol).Result.Guidance, batch.Guidance[page.GuidanceIndex!.Value]));
        Assert.Equal("TransitionRejection.Abort", Assert.Single(abort.Items).Signature);
        Assert.Equal(1, abort.Total);
        var concept = tools.Lookup("AbortAtomic").Result;
        Assert.Empty(concept.Items);
        Assert.Equal(0, concept.Total);
        Assert.Contains("process.Transition(Confirm", abort.Guidance);
        foreach (var name in new[] { "AbortAtomic", "rollback", "TryTransition", "Transition", "ProcessContext.Transition" })
            Assert.EndsWith(abort.Guidance!, tools.Lookup(name).Result.Guidance);
        Assert.Contains("atomic-service", tools.Lookup("TryTransition").Result.Guidance);
        Assert.Null(tools.Lookup("Other.Abort").Result.Guidance);
        Assert.Null(tools.Lookup("Transition", offset: 1).Result.Guidance);
    }

    DevelopmentTools Tools() => new(new SemanticWorkspace(root, Bundle), new("example", "guide"));

    [Fact]
    public void BatchPreservesSnapshotSignaturesAndMissingSymbols()
    {
        Export("1.0.0");
        var tools = Tools();
        var single = tools.Lookup("SemanticWorkspace", limit: 10);
        var batch = tools.LookupMany(["SemanticWorkspace", "SemanticWorkspace.Describe", "MissingSymbol"], single.SnapshotId);
        Assert.Equal(single.SnapshotId, batch.SnapshotId);
        var first = batch.Result.Symbols[0];
        Assert.Equal(single.Result.Total, first.Total);
        Assert.Equal(single.Result.NextOffset, first.NextOffset);
        Assert.Equal(single.Result.Items.Select(i => i.Signature), first.Groups.SelectMany(g => g.Signatures));
        Assert.NotEmpty(batch.Result.Symbols[1].Groups);
        Assert.Empty(batch.Result.Symbols[2].Groups);
        Assert.Throws<McpException>(() => tools.LookupMany(["X", "X"]));
        Assert.Throws<McpException>(() => tools.LookupMany([]));
        Assert.Throws<McpException>(() => tools.LookupMany(["SemanticWorkspace"], "stale"));
    }

    const string Manifest = "dependency-manifest.json";

    void ExportWithInventory(bool locked = false, bool badHash = false, bool duplicate = false,
        bool omitPackage = false, bool omitManifest = false, string version = "1.0.0")
    {
        var path = Export("1.0.0");
        if (!locked)
            File.WriteAllText(Path.Combine(root, Lock),
                """{"dependencies":{"net10":{"Cohesive":{"resolved":"1.0.0","contentHash":"other"}}}}""");
        var file = Path.GetFileName(path);
        var sha256 = badHash ? "bad" : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var packages = Enumerable.Repeat(new { file, sha256 }, duplicate ? 2 : 1);
        File.WriteAllText(Path.Combine(root, Manifest), JsonSerializer.Serialize(new { packageVersion = version, packages }));
        var inputs = new List<string> { Lock };
        if (!omitPackage) inputs.Add(file);
        if (!omitManifest) inputs.Add(Manifest);
        SemanticWorkspaceExport.Write(root, Bundle, inputs, "tests", _ => []);
    }

    [Fact]
    public void OptionalLibraryRequiresMatchingExportEvenOnCacheHit()
    {
        ExportWithInventory();
        var tools = Tools();
        var item = Assert.Single(tools.Lookup("SemanticWorkspace.Describe").Result.Items);
        Assert.True(item.Optional);
        Assert.Equal("Cohesive.Semantics", item.Package);
        File.WriteAllText(Path.Combine(root, Manifest), "{}");
        Assert.Throws<McpException>(() => tools.Lookup("Describe"));
    }

    [Fact]
    public void LockedPackageRetainsNuGetHashAndStatus()
    {
        ExportWithInventory(locked: true, badHash: true);
        Assert.False(Assert.Single(Tools().Lookup("SemanticWorkspace.Describe").Result.Items).Optional);
    }

    [Theory]
    [InlineData(true, false, false, false, "1.0.0")]
    [InlineData(false, true, false, false, "1.0.0")]
    [InlineData(false, false, true, false, "1.0.0")]
    [InlineData(false, false, false, true, "1.0.0")]
    [InlineData(false, false, false, false, "2.0.0")]
    public void CannotIndexUnverifiedLibrary(bool badHash, bool duplicate, bool omitPackage, bool omitManifest, string version)
    {
        ExportWithInventory(false, badHash, duplicate, omitPackage, omitManifest, version);
        var error = Assert.Throws<McpException>(() => Tools().Lookup("Describe"));
        Assert.Contains(badHash ? "does not match" : duplicate ? "Duplicate optional" : "Export packages.lock", error.Message);
    }

    [Fact]
    public void UsesLockedMetadataAndReplacesCachedIndexOnRefresh()
    {
        Export("1.0.0");
        var tools = Tools();
        var compact = tools.Lookup("SemanticWorkspace.Describe").Result;
        Assert.Null(Assert.Single(compact.Items).Summary);
        Assert.Empty(compact.Related);
        var page = tools.Lookup("SemanticWorkspace.Describe", detailed: true);
        Assert.Equal(page.Result.Items.Single().Signature, compact.Items.Single().Signature);
        var item = Assert.Single(page.Result.Items);
        Assert.Equal("1.0.0", item.Version);
        Assert.False(item.Optional);
        Assert.Contains("Describe(int offset = 0", item.Signature);
        Assert.Contains("current exported subjects", item.Summary);
        Assert.Empty(tools.Lookup("SemanticWorkspace.NotInThisVersion").Result.Items);
        var first = tools.Lookup("SemanticWorkspace", limit: 1).Result;
        Assert.Equal(1, first.NextOffset);
        Assert.NotEqual(first.Items.Single(), tools.Lookup("SemanticWorkspace", offset: 1, limit: 1).Result.Items.Single());
        Export("2.0.0");
        Assert.Throws<McpException>(() => tools.Lookup("Describe", page.SnapshotId));
        Assert.Equal("2.0.0", tools.Lookup("SemanticWorkspace.Describe").Result.Items.Single().Version);
    }

    [Fact]
    public void RelatedMethodsAreVersionedAndDoNotConsumeExactResults()
    {
        Export("1.0.0");
        var tools = Tools();
        var result = tools.Lookup("SemanticWorkspace.Describe", limit: 1, detailed: true).Result;
        Assert.Equal(1, result.Total);
        Assert.Single(result.Items);
        Assert.Null(result.NextOffset);
        var sibling = Assert.Single(result.Related);
        Assert.Contains("SemanticWorkspace.DescribeInventory(", sibling.Signature);
        Assert.Equal("1.0.0", sibling.Version);
        Assert.Contains("SemanticWorkspace.Describe(", tools.Lookup("DescribeInventory", detailed: true).Result.Related.Single().Signature);
        Assert.Empty(tools.Lookup("SemanticWorkspace.Describe", offset: 1).Result.Related);
        Assert.Empty(tools.Lookup("SemanticWorkspace.Descri").Result.Related);
        Assert.Empty(tools.Lookup("SemanticWorkspace").Result.Related);
        Export("2.0.0");
        Assert.Equal("2.0.0", tools.Lookup("SemanticWorkspace.Describe", detailed: true).Result.Related.Single().Version);
    }

    [Fact]
    public void SourceDriftIsReportedWithoutInvalidatingTheLockedSdk()
    {
        var package = Path.GetFileName(Export("1.0.0"));
        var source = Path.Combine(root, "App.cs");
        File.WriteAllText(source, "before");
        void Refresh() => SemanticWorkspaceExport.Write(root, Bundle, [Lock, package, "App.cs"], "tests", _ => []);
        Refresh();
        var tools = Tools();
        File.WriteAllText(source, "after");
        var cold = tools.Lookup("Describe");
        Assert.Equal("App.cs", Assert.Single(cold.ChangedInputs));
        Assert.Equal("1.0.0", Assert.Single(cold.Result.Items).Version);
        File.Delete(source);
        var warm = tools.Lookup("Describe", cold.SnapshotId);
        Assert.Equal("App.cs", Assert.Single(warm.ChangedInputs));
        Assert.Equal("App.cs", Assert.Single(tools.Workspace().ChangedInputs));
        File.WriteAllText(source, "new");
        Refresh();
        Assert.Throws<McpException>(() => tools.Lookup("Describe", cold.SnapshotId));
        var refreshed = tools.Lookup("Describe");
        Assert.Empty(refreshed.ChangedInputs);
        Assert.NotEqual(cold.InputRevision, refreshed.InputRevision);
        Assert.Equal(cold.Result.Items.Single(), refreshed.Result.Items.Single());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WarmIndexRejectsLockOrPackageDriftEvenWithSourceChanges(bool changeLock)
    {
        var package = Export("1.0.0");
        var source = Path.Combine(root, "App.cs");
        File.WriteAllText(source, "before");
        SemanticWorkspaceExport.Write(root, Bundle, [Lock, Path.GetFileName(package), "App.cs"], "tests", _ => []);
        var tools = Tools();
        Assert.NotEmpty(tools.Lookup("Describe").Result.Items);
        File.WriteAllText(source, "after");
        var input = changeLock ? Path.Combine(root, Lock) : package;
        File.AppendAllText(input, " ");
        Assert.Throws<McpException>(() => tools.Lookup("Describe"));
        File.Delete(input);
        Assert.Throws<McpException>(() => tools.Lookup("Describe"));
    }

    [Fact]
    public void RejectsUntrustedOrStalePackagesAndInvalidLookups()
    {
        var path = Export("1.0.0");
        var tools = Tools();
        Assert.Throws<McpException>(() => tools.Lookup("../other"));
        Assert.Throws<McpException>(() => tools.Lookup("Describe", offset: -1));
        Assert.Throws<McpException>(() => tools.Lookup("Describe", limit: 0));
        Assert.Throws<McpException>(() => tools.Lookup("Describe", limit: 11));
        Assert.NotEmpty(tools.Lookup("Describe", limit: 10).Result.Items);
        Assert.NotEmpty(tools.Lookup("Describe").Result.Items);
        File.AppendAllText(path, "changed");
        Assert.Throws<McpException>(() => tools.Lookup("Describe"));
        Export("2.0.0", corrupt: true);
        Assert.Contains("lock", Assert.Throws<McpException>(() => tools.Lookup("Describe")).Message);
    }

    [Fact]
    public void ConflictingLocksDoNotSilentlySelectAProject()
    {
        var file = Export("1.0.0");
        var second = Path.Combine(root, "other");
        Directory.CreateDirectory(second);
        var changed = File.ReadAllText(Path.Combine(root, Lock)).Replace("1.0.0", "2.0.0");
        File.WriteAllText(Path.Combine(second, Lock), changed);
        SemanticWorkspaceExport.Write(root, Bundle, [Lock, "other/packages.lock.json", Path.GetFileName(file)], "tests", _ => []);
        Assert.Contains("Conflicting locks", Assert.Throws<McpException>(() => Tools().Lookup("Describe")).Message);
    }

    [Fact]
    public void MissingPackagesDoNotFallBackToTheHostSdk()
    {
        File.WriteAllText(Path.Combine(root, "source.cs"), "fixture");
        SemanticWorkspaceExport.Write(root, Bundle, ["source.cs"], "tests", _ => []);
        Assert.Contains("packages.lock.json", Assert.Throws<McpException>(() => Tools().Lookup("Describe")).Message);
    }

    public void Dispose() => Directory.Delete(root, true);
}
