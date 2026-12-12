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

    string Export(string version, bool corrupt = false)
    {
        var file = $"Cohesive.Semantics.{version}.nupkg";
        var path = Path.Combine(root, file);
        var dll = typeof(SemanticWorkspace).Assembly.Location;
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(dll, "lib/net10.0/Cohesive.Semantics.dll");
            archive.CreateEntryFromFile(Path.ChangeExtension(dll, ".xml"), "lib/net10.0/Cohesive.Semantics.xml");
        }
        var hash = Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(path)));
        var packages = new Dictionary<string, object>
        {
            ["Cohesive.Semantics"] = new { resolved = version, contentHash = corrupt ? "bad" : hash }
        };
        File.WriteAllText(Path.Combine(root, Lock), JsonSerializer.Serialize(new { dependencies = new { net10 = packages } }));
        SemanticWorkspaceExport.Write(root, Bundle, [Lock, file], "tests", _ => []);
        return path;
    }

    DevelopmentTools Tools() => new(new SemanticWorkspace(root, Bundle), new("example", "guide"));

    [Fact]
    public void UsesLockedMetadataAndReplacesCachedIndexOnRefresh()
    {
        Export("1.0.0");
        var tools = Tools();
        var page = tools.Lookup("SemanticWorkspace.Describe");
        var item = Assert.Single(page.Result.Items);
        Assert.Equal("1.0.0", item.Version);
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
        var result = tools.Lookup("SemanticWorkspace.Describe", limit: 1).Result;
        Assert.Equal(1, result.Total);
        Assert.Single(result.Items);
        Assert.Null(result.NextOffset);
        var sibling = Assert.Single(result.Related);
        Assert.Contains("SemanticWorkspace.DescribeInventory(", sibling.Signature);
        Assert.Equal("1.0.0", sibling.Version);
        Assert.Contains("SemanticWorkspace.Describe(", tools.Lookup("DescribeInventory").Result.Related.Single().Signature);
        Assert.Empty(tools.Lookup("SemanticWorkspace.Describe", offset: 1).Result.Related);
        Assert.Empty(tools.Lookup("SemanticWorkspace.Descri").Result.Related);
        Assert.Empty(tools.Lookup("SemanticWorkspace").Result.Related);
        Export("2.0.0");
        Assert.Equal("2.0.0", tools.Lookup("SemanticWorkspace.Describe").Result.Related.Single().Version);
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
