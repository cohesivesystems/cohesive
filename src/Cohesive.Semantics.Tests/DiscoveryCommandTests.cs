using System.Text;
using Cohesive.Cli;
using Cohesive.Sdk.Discovery;
using Cohesive.Adapters.Mcp.Development;
using System.Text.Json;

namespace Cohesive.Semantics.Tests;

public sealed class DiscoveryCommandTests
{
    static async Task<(int Exit, string Output, string Error)> Run(params string[] args)
    {
        using var output = new MemoryStream();
        using var errors = new StringWriter();
        var io = new CommandIo(Stream.Null, output, errors);
        int code = await Sdk.Cli.Program.Create(io).RunAsync(args);
        return (code, Encoding.UTF8.GetString(output.ToArray()).TrimEnd(), errors.ToString());
    }

    [Fact]
    public async Task CliAndMcpProduceIdenticalGuidanceWithoutAnExport()
    {
        var tools = new DevelopmentTools(new SemanticWorkspace(Path.GetTempPath(), "absent.json"), new("host", "host guide"));
        var index = await Run("capabilities");
        Assert.Equal(0, index.Exit);
        Assert.Equal(tools.Learn("capabilities").Content, index.Output);
        Assert.Equal("host guide", tools.Learn().Content);
        foreach (var topic in SdkCatalog.Topics)
        {
            var guide = await Run("learn", topic.Topic);
            Assert.Equal(0, guide.Exit);
            Assert.Contains(topic.Package, guide.Output);
            var preview = tools.Learn(topic.Topic).Content;
            Assert.StartsWith(topic.Card, preview);
            Assert.Contains("full: true", preview);
            Assert.DoesNotContain("```", preview);
            Assert.InRange(preview.Length, 1, 1000);
            Assert.Equal(tools.Learn(topic.Topic, full: true).Content, guide.Output);
            if (topic.Source is null) continue;
            var sample = await Run("example", topic.Topic);
            Assert.Equal(0, sample.Exit);
            Assert.Contains(sample.Output, guide.Output);
            Assert.Contains("using ", sample.Output);
        }
    }

    [Fact]
    public async Task FocusedExamplesAreUniqueBoundedSlicesOfPublishedSources()
    {
        var tools = new DevelopmentTools(new SemanticWorkspace(Path.GetTempPath(), "absent.json"), new("host", "guide"));
        foreach (var entry in SdkCatalog.Topics.Where(t => t.Source is not null))
        {
            var names = SdkCatalog.Examples.Where(e => e.Topic == entry.Topic).Select(e => e.Name).ToArray();
            Assert.NotEmpty(names);
            var preview = tools.Learn(entry.Topic).Content;
            var source = SdkCatalog.Read(entry.Source!).ReplaceLineEndings("\n");
            foreach (var name in names)
            {
                Assert.Contains(name, preview);
                var snippet = tools.Learn(example: name).Content;
                Assert.Equal(snippet, tools.Learn(entry.Topic, example: name.ToLowerInvariant()).Content);
                var cli = await Run("snippet", name);
                Assert.Equal(0, cli.Exit);
                Assert.Equal(snippet, cli.Output);
                Assert.StartsWith(entry.Card, snippet);
                Assert.InRange(snippet.Length, 1, 1500);
                if (name == "ElasticPublicationFixture")
                    Assert.Contains("dotnet new cohesive-publication-test", snippet);
                var parts = snippet.Split("```");
                Assert.Equal(3, parts.Length);
                Assert.StartsWith("csharp\n", parts[1]);
                var body = parts[1]["csharp\n".Length..].Trim();
                Assert.Contains(name, body);
                Assert.Contains(body, source);
            }
        }
    }

    [Theory]
    [InlineData(null, "atomic", false, "Subjects")]
    [InlineData(null, null, true, "Subjects")]
    [InlineData(null, null, false, "../AtomicService.cs")]
    [InlineData("entity-delivery", null, false, "Subjects")]
    [InlineData("unknown", null, false, "Subjects")]
    [InlineData(null, null, false, "")]
    public void InvalidExampleRequestsNeverFallBackToAFullGuide(string? topic, string? query, bool full, string example)
    {
        var tools = new DevelopmentTools(new SemanticWorkspace(Path.GetTempPath(), "absent.json"), new("host", "guide"));
        Assert.Throws<ModelContextProtocol.McpException>(() => tools.Learn(topic, query, full, example));
    }

    [Fact]
    public void RegionNamesMustMatchExactlyOnceInOrder()
    {
        const string region = "#region Demo\nvar value = 1;\n#endregion Demo";
        Assert.Equal("```csharp\nvar value = 1;\n```", SdkCatalog.Excerpt(region, "Demo"));
        Assert.Throws<InvalidOperationException>(() => SdkCatalog.Excerpt(region, "Dem"));
        Assert.Throws<InvalidOperationException>(() => SdkCatalog.Excerpt(region + "\n" + region, "Demo"));
        Assert.Throws<InvalidOperationException>(() => SdkCatalog.Excerpt("#endregion Demo\ndata\n#region Demo", "Demo"));
    }

    [Theory]
    [InlineData("durable external HTTP requests", "entity-delivery")]
    [InlineData("TryTransition", "atomic-service")]
    [InlineData("GetMany", "atomic-service")]
    [InlineData("handle a rejected transition", "atomic-service")]
    [InlineData("return a collection with a GET endpoint", "atomic-service")]
    [InlineData("Process.Atomic", "atomic-post")]
    [InlineData("Elasticsearch publication cutover", "typed-capture")]
    [InlineData("mutable view dependencies", "typed-capture")]
    [InlineData("publication telemetry lag retries", "typed-capture")]
    [InlineData("PublicationOutbox", "typed-capture")]
    [InlineData("ReadByTableAsync", "typed-capture")]
    [InlineData("PublicationScanMeter", "typed-capture")]
    [InlineData("TryParseTraceparent", "typed-capture")]
    [InlineData("WaitUntilReadyAsync", "typed-capture")]
    [InlineData("ExecuteTaggedAsync", "typed-capture")]
    [InlineData("CaptureContext", "typed-capture")]
    [InlineData("ElasticPublicationFixture", "typed-capture")]
    [InlineData("WatchMappedThrough", "typed-capture")]
    [InlineData("MapAtomicPost", "atomic-post")]
    [InlineData("transactional entity creation", "atomic-service")]
    [InlineData("existing ASP.NET host", "atomic-service")]
    [InlineData("ForServices", "atomic-service")]
    [InlineData("service composition", "atomic-service")]
    [InlineData("atomic commands", "atomic-service")]
    [InlineData("protected entity reads", "atomic-service")]
    [InlineData("bind a repository to a service", "atomic-service")]
    [InlineData("atomic database transaction", "postgres-transactions")]
    [InlineData("grouping missing rows", "external-postgres")]
    [InlineData("state machine retry", "machine-replay")]
    [InlineData("test boundaries offline", "assurance")]
    [InlineData("maintain a nested document index", "rooted-view")]
    [InlineData("order children by sequence", "rooted-view")]
    [InlineData("materialized projection", "materialization")]
    [InlineData("async incremental projection", "materialization")]
    [InlineData("query external PostgreSQL tables", "external-postgres")]
    [InlineData("durable execution", "durable-execution")]
    [InlineData("resume a workflow after a crash", "durable-execution")]
    [InlineData("restart workflow", "durable-execution")]
    [InlineData("compensate a failed payment", "processes")]
    [InlineData("cancel a shipment", "processes")]
    [InlineData("transition admission", "transition-admission")]
    [InlineData("reject a command without changing state", "transition-admission")]
    [InlineData("authorize a caller", "caller-authorization")]
    [InlineData("ASP.NET permission policy", "caller-authorization")]
    [InlineData("test transitions offline", "assurance")]
    public async Task GoalsRankFocusedTopics(string goal, string first)
    {
        var result = await Run("find", goal);
        Assert.Equal(0, result.Exit);
        Assert.StartsWith(first + " ", result.Output);
        var tools = new DevelopmentTools(new SemanticWorkspace(Path.GetTempPath(), "absent.json"), new("host", "host guide"));
        Assert.Equal(tools.Learn(query: goal).Content, result.Output);
        Assert.InRange(result.Output.Split('\n').Length, 1, 5);
    }

    [Theory]
    [InlineData("transition-admission")]
    [InlineData("postgres-transactions")]
    [InlineData("provider-requests")]
    [InlineData("entity-delivery")]
    public async Task RelatedGuidesShowTheRunnableServiceBindingBeforeTheLongExample(string topic)
    {
        var guide = (await Run("learn", topic)).Output;
        var example = (await Run("example", "atomic-service")).Output;
        var snippet = guide.Split("```csharp\n")[1].Split("\n```")[0];
        Assert.Contains(snippet, example);
        if (topic is "entity-delivery" or "postgres-transactions")
            Assert.Contains("AddCohesiveServices(new CardApi()", snippet);
        else
        {
            Assert.Contains(".Subjects<Admission>", snippet);
            Assert.Contains(".Get(\"status\"", snippet);
            Assert.Contains("Bindings.BindAtomic(", snippet);
        }
        Assert.Contains("ForServices()", guide);
        Assert.Contains("--existing-host", guide);
        Assert.Equal(2, guide.Split(snippet).Length);
        if (SdkCatalog.Get(topic).Source is not null)
            Assert.DoesNotContain(snippet, (await Run("example", topic)).Output);
        Assert.DoesNotContain("atomic-service", (await Run("learn", "machine-replay")).Output);
    }

    [Fact]
    public async Task InvalidRequestsNeverResolveArbitraryFiles()
    {
        Assert.NotEqual(0, (await Run("learn", "../README.md")).Exit);
        Assert.NotEqual(0, (await Run("snippet", "../README.md")).Exit);
        Assert.NotEqual(0, (await Run("example", "machine-replay")).Exit);
        Assert.NotEqual(0, (await Run("find", new string('x', 181))).Exit);
        Assert.Contains("No topic matched", (await Run("find", "unrecognizedWord")).Output);
        Assert.Throws<ArgumentException>(() => SdkCatalog.Learn("machine-replay", "other"));
    }

    static Func<string, int, SdkSearch> PackageLookup(Type type)
    {
        var library = type.Assembly;
        var name = library.GetName().Name!;
        using var package = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(package, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(zip, library.Location,
                $"lib/net10.0/{name}.dll");
        var bytes = package.ToArray();
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA512.HashData(bytes));
        var inputs = new Dictionary<string, byte[]>
        {
            [$"packages/{name}.1.0.0.nupkg"] = bytes,
            ["packages.lock.json"] = Encoding.UTF8.GetBytes(
                $$"""{"dependencies":{"net10":{"{{name}}":{"resolved":"1.0.0","contentHash":"{{hash}}" } } } }""")
        };
        var lookup = new SdkLookup();
        return (symbol, offset) => lookup.Find("test", inputs.Keys, path => inputs[path], symbol, offset, 1, detailed: true);
    }

    [Theory]
    [InlineData(typeof(Cohesive.Processes.Authoring.ProcessContext), "ProcessContext.Transition", "TryTransition")]
    [InlineData(typeof(Cohesive.Api.Execution.Services.ServiceSubjectBuilder<>), "ServiceSubjectBuilder.Get", "GetMany")]
    public void ServiceLookupsSuggestRelatedMethods(Type type, string symbol, string related)
    {
        var lookup = PackageLookup(type);
        var result = lookup(symbol, 0);
        Assert.Single(result.Items);
        Assert.Contains(result.Related, hit => hit.Signature.Contains("." + related, StringComparison.Ordinal));
        Assert.Contains(related, result.Guidance);
        Assert.Contains("atomic-service", lookup(related, 0).Guidance);
    }

    [Fact]
    public void OnlyVerifiedServiceRelatedFirstPagesSuggestComposition()
    {
        var lookup = PackageLookup(typeof(Cohesive.Transitions.Authoring.DomainModelBuilder));
        SdkSearch Find(string symbol, int offset = 0) => lookup(symbol, offset);

        Assert.Contains("using Cohesive.Transitions.Authoring;", Find("DomainModelDsl.Source").Guidance);
        Assert.Null(Find("Unknown.Source").Guidance);
        Assert.Contains("q.Source(Passes) needs using Cohesive.Transitions.Authoring;", SdkCatalog.Read("AtomicPost.cs"));
        var first = Find("TransitionBuilder.Requires");
        Assert.Contains("atomic-service", first.Guidance);
        Assert.NotNull(first.NextOffset);
        Assert.Null(Find("TransitionBuilder.Requires", first.NextOffset.Value).Guidance);
        Assert.Null(Find("Unknown.Requires").Guidance);
        var unrelated = Find("DomainModelBuilder");
        Assert.NotEmpty(unrelated.Items);
        Assert.DoesNotContain("guidance", JsonSerializer.Serialize(unrelated, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task LookupRequiresMatchingLockOrManifest()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "Cohesive.Semantics.1.0.0.nupkg");
            using (var zip = System.IO.Compression.ZipFile.Open(file, System.IO.Compression.ZipArchiveMode.Create))
                System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(zip, typeof(SemanticWorkspace).Assembly.Location,
                    "lib/net10.0/Cohesive.Semantics.dll");
            var project = Path.Combine(root.FullName, "packages.lock.json");
            var manifest = Path.Combine(root.FullName, "dependency-manifest.json");
            File.WriteAllText(project, """{"dependencies":{"net10":{"Cohesive":{"resolved":"1.0.0","contentHash":"other"}}}}""");
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            File.WriteAllText(manifest, JsonSerializer.Serialize(new { packageVersion = "1.0.0",
                packages = new[] { new { file = Path.GetFileName(file), sha256 = hash } } }));
            string[] args = ["lookup", "SemanticWorkspace.Describe", "--feed", root.FullName, "--lockfile", project];
            Assert.NotEqual(0, (await Run(args)).Exit);
            string[] withManifest = [.. args, "--manifest", manifest];
            var response = await Run(withManifest);
            Assert.Equal(0, response.Exit);
            using var result = JsonDocument.Parse(response.Output);
            Assert.True(result.RootElement.GetProperty("items")[0].GetProperty("optional").GetBoolean());
            File.AppendAllText(file, "modified");
            var rejected = await Run(withManifest);
            Assert.NotEqual(0, rejected.Exit);
            Assert.Contains("manifest", rejected.Error);
        }
        finally { root.Delete(true); }
    }
}
