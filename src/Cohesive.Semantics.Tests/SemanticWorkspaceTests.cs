using Cohesive.Api.Services;
using Cohesive.Adapters.AspNet.Services;
using Cohesive.Model;
using Cohesive.Processes.IR;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cohesive.Execution;
using Cohesive.Sdk.Discovery;
using Cohesive.Model.Serialization;
using Cohesive.Relations.Authoring;
using Cohesive.Transitions.IR;
using DevelopmentMcp.Example;
using ModelContextProtocol.Client;
using Cohesive.Adapters.Mcp.Development;

namespace Cohesive.Semantics.Tests;

public sealed class SemanticWorkspaceTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "cohesive-workspace-tests-" + Guid.NewGuid().ToString("N"));
    const string Bundle = "workspace.json";

    public SemanticWorkspaceTests()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "source.cs"), "authoring input");
    }

    [Fact]
    public void AtomicTraceRequiresOneRouteAndItsExactProcessInOneSnapshot()
    {
        const string route = "/items/{id}";
        ValueContract contract = new(new ScalarTypeRef(ScalarTypeKind.String));
        ExecutionProvenance source = new(new("tests", "1"), new("tests/atomic"), DocumentOrigin.Generated);
        ExecutionDefinitionDocument Process(string revision) => ProcessDefinitionDocuments.Create(new("change"), new(revision),
            new(contract, contract, new("return"), [new ReturnProcessNode(new("return"), Expr.Const("Done"))],
                ProcessRecoveryPolicy.ContinueAttempt, ProcessIsolation.ReadCommitted), source);
        var process = Process("1");
        ExecutionDefinitionDocument Service(string id) => ServiceDefinitionDocuments.Create(new(id), new("1"),
            new([new ServiceAtomicPostOperation("post", process.Reference,
                new(ProcessExecutionLifetime.Ephemeral, ServiceProcessCompletion.Terminal, TimeSpan.FromSeconds(3)),
                route, null, "Conflict", "Blocked", "read", ["Done"], [200], [new("write")])]), source);
        var service = Service("orders");
        Export(SemanticWorkspaceExport.ExecutionCatalog(new object(), [], [new AtomicPostDocuments(service, process)]));
        var workspace = DevelopmentMcpServer.CreateDefaultWorkspace(root, Bundle);
        var tools = new DevelopmentTools(workspace, new("test", "test"));
        var snapshot = workspace.Describe().SnapshotId;
        var trace = tools.TracePost(route, snapshot);
        Assert.Equal("ReadCommitted", trace.Result.GetProperty("isolation").GetString());
        Assert.Equal(0, trace.Result.GetProperty("entry").GetInt32());
        Assert.Throws<InvalidOperationException>(() => AtomicPostTrace.Read(workspace, "/other", null));
        Export([service, process, Service("duplicate")]);
        Assert.Throws<InvalidOperationException>(() => AtomicPostTrace.Read(workspace, route, snapshot));
        Assert.Throws<InvalidOperationException>(() => AtomicPostTrace.Read(workspace, route, null));
        Export([service, Process("2")]);
        Assert.Throws<InvalidOperationException>(() => AtomicPostTrace.Read(workspace, route, null));
        Export([service]);
        Assert.Throws<InvalidOperationException>(() => AtomicPostTrace.Read(workspace, route, null));
    }

    sealed record Declaration(ExecutionDefinitionDocument Document) : IExecutionDefinitionModel;
    sealed class Declarations(Declaration a, Declaration b)
    {
        public Declaration Second => b;
        public Declaration First => a;
        public IExecutionDefinitionModel FirstAlias => a;
        public object Unrelated => throw new Exception("Unrelated getter ran");
        public Declaration this[int i] => throw new Exception("Indexer ran");
        public static Declaration Static => throw new Exception("Static getter ran");
    }

    sealed record Domain(Declarations Group, Declaration Direct)
    {
        public string Unrelated => throw new Exception("Unrelated getter ran");
    }

    sealed record Source(IReadOnlyList<ExecutionDefinitionDocument> ExecutionDocuments) : IExecutionDocumentSource;

    [Fact]
    public void CatalogCombinesDirectGroupedAndSuppliedDocumentsAndRejectsConflicts()
    {
        var a = Document("a", "first");
        var b = Document("b", "second");
        var c = Document("c", "third");
        var domain = new Domain(new Declarations(new(b), new(a)), new(c));
        var process = new Declaration(Document("d", "process"));
        var service = Document("e", "service");
        var catalog = SemanticWorkspaceExport.ExecutionCatalog(domain, [process], [new Source([service, a])]);
        Assert.Equal(new[] { a, b, c, process.Document, service }, catalog);
        Assert.Throws<InvalidOperationException>(() =>
            SemanticWorkspaceExport.ExecutionCatalog(domain, [], [new Source([Document("c", "other")])]));
        Assert.Throws<InvalidOperationException>(() =>
            SemanticWorkspaceExport.ExecutionCatalog(domain with { Group = null! }, [], []));
    }

    [Fact]
    public void SelectedGroupExportsEveryTypedMemberOnce()
    {
        var a = Document("a", "first");
        var b = Document("b", "second");
        Assert.Equal(new[] { a, b }, SemanticWorkspaceExport.ExecutionMembers(new Declarations(new(a), new(b))));
        Assert.Contains("Declarations.Second", Assert.Throws<InvalidOperationException>(() =>
            SemanticWorkspaceExport.ExecutionMembers(new Declarations(new(a), null!))).Message);
    }

    [Fact]
    public void ExportIgnoresDictionaryEnumerationOrderAndRetainsSequencesAndNumberTokens()
    {
        string Export(string json) => SemanticWorkspaceExport.CreateDocuments(root, ["source.cs"], "sdk",
            _ => [JsonSerializer.Deserialize<JsonElement>(json)]);
        var a = Export("""{"id":"line","data":{"b":1.00,"a":[2,1]}}""");
        var b = Export("""{"data":{"a":[2,1],"b":1.00},"id":"line"}""");
        Assert.Equal(a, b);
        using var bundle = JsonDocument.Parse(a);
        var data = bundle.RootElement.GetProperty("documents")[0].GetProperty("data");
        Assert.Equal("1.00", data.GetProperty("b").GetRawText());
        Assert.Equal(2, data.GetProperty("a")[0].GetInt32());
        Assert.NotEqual(a, Export("""{"id":"line","data":{"b":1.00,"a":[1,2]}}"""));
    }

    [Fact]
    public void UnmappedCompilerLocationsDoNotAllocatePerConstruct()
    {
        _ = ExecutionSourceLocation.FromCompiler("/build/source.cs", 2);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            _ = ExecutionSourceLocation.FromCompiler("/build/source.cs", 2);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void ReferencesRetainMissingAndStaleTargetsAndExplicitCoverage()
    {
        var target = Document("target", "before");
        var consumer = Document("consumer", "uses-target");
        var workspace = new SemanticWorkspace(root, Bundle, referenceReaders:
            new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, IReadOnlyList<ExecutionDefinitionReference>>>
            { [consumer.Kind] = document => document.Metadata.DefinitionId == consumer.Metadata.DefinitionId ? [target.Reference] : [] });
        Export([consumer, target]);
        var current = workspace.Describe();
        var exact = workspace.References("target", current.SnapshotId);
        Assert.True(Assert.Single(exact.Result.References.Items).IsExactMatch);
        Assert.Empty(exact.Result.IncompleteDefinitions);
        Export([consumer, ExecutionDefinitionDocument.Create(target.Kind, target.Metadata.DefinitionId, new("new-revision"),
            new { Value = "before" }, Provenance())]);
        var stale = Assert.Single(workspace.References("target", workspace.Describe().SnapshotId).Result.References.Items);
        Assert.False(stale.IsExactMatch);
        Assert.NotNull(stale.Available);
        Assert.Equal(WorkspaceDocumentReference.FromExecution(target.Reference), stale.Expected);
        Assert.Equal(target.Reference.Fingerprint, stale.Available!.Fingerprint);
        Export([consumer, ExecutionDefinitionDocument.Create(target.Kind, target.Metadata.DefinitionId, target.Metadata.RevisionId,
            new { Value = "after" }, Provenance())]);
        var changedContent = Assert.Single(workspace.References("target", workspace.Describe().SnapshotId).Result.References.Items);
        Assert.Equal(target.Reference.RevisionId, changedContent.Available!.RevisionId);
        Assert.False(changedContent.IsExactMatch);
        Export([consumer]);
        var missing = Assert.Single(workspace.References("target", workspace.Describe().SnapshotId).Result.References.Items);
        Assert.Null(missing.Available);
        Assert.False(missing.IsExactMatch);
        var unknown = new SemanticWorkspace(root, Bundle);
        Assert.Equal("consumer", Assert.Single(unknown.References("target", unknown.Describe().SnapshotId).Result.IncompleteDefinitions));
        Assert.Throws<InvalidOperationException>(() => workspace.References("target", current.SnapshotId));
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../source.cs")]
    [InlineData("a/../source.cs")]
    [InlineData("C:/source.cs")]
    [InlineData("a//source.cs")]
    public void SourceLocationsRequirePortableNormalizedPaths(string path) =>
        Assert.Throws<ArgumentException>(() => new ExecutionSourceLocation(path, 1, 1));

    [Fact]
    public void StructuredLocationsRoundTripAndDoNotAlterSemanticFingerprints()
    {
        Assert.Null(ExecutionSourceLocation.FromCompiler("/private/build/source.cs", 5));
        var location = ExecutionSourceLocation.FromCompiler("/_/source.cs", 5)!;
        Assert.Equal("source.cs", location.Path);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExecutionSourceLocation("source.cs", 5, 4));
        var original = Document("mapped", "body");
        var mapped = ExecutionDefinitionDocument.Create(original.Kind, original.Metadata.DefinitionId, original.Metadata.RevisionId,
            new { Value = "body" }, Provenance(), sourceMap: new([
                new("source#body", new(["value"]), location: location),
                new("source#body", new(["value"]), location: new("source.cs", 2, 3))]));
        Assert.Equal(original.Metadata.Fingerprint, mapped.Metadata.Fingerprint);
        var wire = ExecutionDefinitionJsonSerializer.Serialize(mapped);
        var validation = ExecutionDefinitionJsonSerializer.TryDeserialize(wire, out var restored);
        Assert.True(validation.IsValid);
        Assert.Equal(mapped.Metadata.SourceMap, restored!.Metadata.SourceMap);
        Assert.Equal(2, restored.Metadata.SourceMap.Entries[0].Location!.StartLine);
        Export([mapped]);
        var workspace = Open();
        var view = workspace.Inspect("mapped", workspace.Describe().SnapshotId);
        Assert.Equal(2, view.Result.SourceMappings.Total);
        Assert.All(view.Result.SourceMappings.Items, entry => Assert.Equal("source.cs", entry.Location!.Path));
    }

    [Fact]
    public void ChildAndSourcePagesAreIndependent()
    {
        Export();
        var workspace = Open();
        var snapshot = workspace.Describe().SnapshotId;
        var page = workspace.Inspect("orders/cancel", snapshot, "/definition", offset: 1, limit: 1);
        Assert.Single(page.Result.Children.Items);
        Assert.NotEmpty(page.Result.SourceReferences.Items);
        var sourcePage = workspace.Inspect("orders/cancel", snapshot, "/definition", sourceOffset: 100);
        Assert.Empty(sourcePage.Result.SourceReferences.Items);
        Assert.NotEmpty(sourcePage.Result.Children.Items);
        Assert.Throws<ArgumentOutOfRangeException>(() => workspace.Inspect("orders/cancel", snapshot, sourceOffset: -1));
    }

    [Fact]
    public void SameSizeEditWithRestoredTimestampStillInvalidatesInputs()
    {
        Export();
        var workspace = Open();
        workspace.Describe();
        var path = Path.Combine(root, "source.cs");
        var timestamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, new string('x', File.ReadAllText(path).Length));
        File.SetLastWriteTimeUtc(path, timestamp);
        Assert.Equal("source.cs", Assert.Single(workspace.Describe().ChangedInputs));
    }

    [Fact]
    public void InputHashAllocationDoesNotScaleWithFileLength()
    {
        File.WriteAllText(Path.Combine(root, "source.cs"), new string('x', 8 * 1024 * 1024));
        Export();
        var workspace = Open();
        workspace.Describe();
        workspace.Describe();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = workspace.Describe();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Empty(result.ChangedInputs);
        // Two freshness passes must not allocate a buffer proportional to the 8 MiB source file.
        Assert.True(allocated < 256 * 1024, $"Allocated {allocated} bytes.");
    }

    [Fact]
    public void InputRevisionRetainsExistingCanonicalDigestContract()
    {
        Export();
        var inputs = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["source.cs"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(root, "source.cs"))))
        };
        var canonical = StrictDocumentJson.GetCanonicalBytes(new
        {
            Schema = "cohesive-workspace/v1", ProducerVersion = "tests/v1", Inputs = inputs
        }, StrictDocumentJson.CreateOptions());
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(canonical));
        Assert.Equal(expected, Open().Describe().InputRevision);
    }

    [Fact]
    public void ExportIsDeterministicAndInspectionRetainsAuthoringSource()
    {
        var first = Export();
        Assert.Equal(first, Export());
        var workspace = Open();
        var discovery = workspace.Describe();
        var subject = Assert.Single(discovery.Result.Items);
        Assert.Equal("orders/cancel", subject.Id);
        Assert.Equal(OrderModel.Source, subject.Source);
        Assert.Empty(discovery.ChangedInputs);
        Assert.NotNull(discovery.SemanticFingerprint);
        var inspection = workspace.Inspect(subject.Id, discovery.SnapshotId, "/definition");
        Assert.NotNull(inspection.Result.Value);
        Assert.NotEmpty(inspection.Result.SourceReferences.Items);
        var check = Assert.Single(workspace.Check(discovery.SnapshotId).Result.Items);
        Assert.True(check.DomainValidationAvailable);
        Assert.True(check.IsValid, string.Join("\n", check.Diagnostics.Items));
    }

    [Fact]
    public void SourceEditAndDeletionAreReportedEvenWithoutANewExport()
    {
        Export();
        var workspace = Open();
        var baseline = workspace.Describe();
        File.AppendAllText(Path.Combine(root, "source.cs"), " // changed");
        var stale = workspace.Check(baseline.SnapshotId);
        Assert.Equal(baseline.SnapshotId, stale.SnapshotId);
        Assert.Equal("source.cs", Assert.Single(stale.ChangedInputs));
        File.Delete(Path.Combine(root, "source.cs"));
        Assert.Equal("source.cs", Assert.Single(workspace.Describe().ChangedInputs));
    }

    [Fact]
    public void FailedRefreshNeverFallsBackToPreviousValidGraph()
    {
        Export();
        var workspace = Open();
        workspace.Describe();
        File.WriteAllText(Path.Combine(root, Bundle), "{");
        Assert.ThrowsAny<JsonException>(() => workspace.Describe());
    }

    [Fact]
    public void CompareIgnoresSourceOnlyChangesAndRejectsStaleContext()
    {
        Export();
        var workspace = Open();
        var baseline = workspace.Describe();
        File.AppendAllText(Path.Combine(root, "source.cs"), " // comment");
        Export();
        Assert.Throws<InvalidOperationException>(() => workspace.Resolve("cancel", baseline.SnapshotId));
        var current = workspace.Describe();
        Assert.NotEqual(baseline.InputRevision, current.InputRevision);
        Assert.Equal(baseline.SemanticFingerprint, current.SemanticFingerprint);
        Assert.Empty(workspace.Compare(baseline.SnapshotId, current.SnapshotId).Result.Changes.Items);
    }

    [Fact]
    public void CompareReportsAddedRemovedAndChangedDefinitions()
    {
        Export([Document("a", "one"), Document("removed", "one")]);
        var workspace = Open();
        var baseline = workspace.Describe();
        Export([Document("a", "two"), Document("added", "one")]);
        var current = workspace.Describe();
        var page = workspace.Compare(baseline.SnapshotId, current.SnapshotId, limit: 2).Result.Changes;
        Assert.Equal(3, page.Total);
        Assert.Equal(2, page.NextOffset);
        Assert.Equal(["a", "added"], page.Items.Select(x => x.Id));
        var removed = Assert.Single(workspace.Compare(baseline.SnapshotId, current.SnapshotId, offset: 2).Result.Changes.Items);
        Assert.Equal("removed", removed.Id);
        Assert.Null(removed.After);
    }

    [Fact]
    public void AmbiguousNamesRemainCandidatesAndUnknownKindsDoNotClaimDomainValidation()
    {
        Export([Document("a", "one"), Document("b", "two")]);
        var workspace = Open();
        var current = workspace.Describe();
        Assert.Equal(2, workspace.Resolve("same name", current.SnapshotId).Result.Total);
        Assert.All(workspace.Check(current.SnapshotId).Result.Items, c => Assert.False(c.DomainValidationAvailable));
    }

    [Fact]
    public void InvalidFingerprintRemainsDiagnosableButCannotBeCompared()
    {
        Export();
        var workspace = Open();
        var baseline = workspace.Describe();
        var bundle = JsonNode.Parse(File.ReadAllText(Path.Combine(root, Bundle)))!;
        bundle["documents"]![0]!["metadata"]!["fingerprint"]!["value"] = new string('0', 64);
        File.WriteAllText(Path.Combine(root, Bundle), bundle.ToJsonString());
        var invalid = workspace.Describe();
        Assert.Null(invalid.SemanticFingerprint);
        Assert.Contains(workspace.Check(invalid.SnapshotId).Result.Items[0].Diagnostics.Items,
            d => d.Code == ExecutionDefinitionDiagnosticCodes.FingerprintMismatch);
        Assert.Throws<InvalidOperationException>(() => workspace.Compare(baseline.SnapshotId, invalid.SnapshotId));
        Assert.Throws<InvalidOperationException>(() => workspace.References("orders/cancel", invalid.SnapshotId));
    }

    [Fact]
    public void ExportRejectsConcurrentSourceChangeAndDuplicateIdentity()
    {
        Assert.Throws<IOException>(() => SemanticWorkspaceExport.Create(root, ["source.cs"], "test", _ =>
        {
            File.AppendAllText(Path.Combine(root, "source.cs"), " changed");
            return [OrderModel.Create()];
        }));
        Assert.Throws<InvalidOperationException>(() => Export([OrderModel.Create(), OrderModel.Create()]));
    }

    [Fact]
    public void InputBoundaryRejectsTraversalAndSymbolicLinks()
    {
        Assert.Throws<ArgumentException>(() => SemanticWorkspaceExport.Create(root, ["../outside.cs"], "test", _ => []));
        File.CreateSymbolicLink(Path.Combine(root, "link.cs"), Path.Combine(root, "source.cs"));
        Assert.Throws<ArgumentException>(() => SemanticWorkspaceExport.Create(root, ["link.cs"], "test", _ => []));
    }

    [Fact]
    public void InspectionBoundsLargeObjectsAndDecodesPointers()
    {
        var payload = new Dictionary<string, string> { ["a/b~c"] = "value" };
        for (var i = 0; i < 100; i++) payload["key" + i] = new string('x', 500);
        Export([ExecutionDefinitionDocument.Create(new("test"), new("large"), new("one"), new { Payload = payload }, Provenance())]);
        var workspace = Open();
        var current = workspace.Describe();
        var large = workspace.Inspect("large", current.SnapshotId, "/definition/payload", limit: 5).Result;
        Assert.Null(large.Value);
        Assert.Equal(101, large.Children.Total);
        Assert.Equal(5, large.Children.NextOffset);
        Assert.Equal("value", workspace.Inspect("large", current.SnapshotId, "/definition/payload/a~1b~0c").Result.Value!.Value.GetString());
        Assert.Throws<ArgumentException>(() => workspace.Inspect("large", current.SnapshotId, "/definition/a~2"));
        Assert.Throws<ArgumentOutOfRangeException>(() => workspace.Describe(limit: 101));
    }

    [Fact]
    public void RetentionIsBoundedAndEvictedBaselinesAreExplicit()
    {
        Export();
        var workspace = Open();
        var first = workspace.Describe();
        for (var i = 0; i < 4; i++)
        {
            Export([Document("a", i.ToString())]);
            workspace.Describe();
        }
        Assert.Throws<KeyNotFoundException>(() => workspace.Compare(first.SnapshotId, workspace.Describe().SnapshotId));
    }

    [Fact]
    public void DuplicateBundlePropertiesAndUnsupportedVersionsAreRejected()
    {
        var json = Export();
        File.WriteAllText(Path.Combine(root, Bundle), json.Insert(1, "\"schemaVersion\":\"cohesive-workspace/v1\","));
        Assert.Throws<JsonException>(() => Open().Describe());
        File.WriteAllText(Path.Combine(root, Bundle), json.Replace("cohesive-workspace/v1", "cohesive-workspace/v999"));
        Assert.Throws<JsonException>(() => Open().Describe());
    }

    [Fact]
    public void DiagnosticsArePagedWithoutHidingOverallFailure()
    {
        Export();
        var workspace = new SemanticWorkspace(root, Bundle,
            new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, DocumentValidationResult>>
            {
                [TransitionDefinitionDocuments.Kind] = _ => DocumentValidationResult.FromDiagnostics(
                    [.. Enumerable.Range(0, 25).Select(i => new DocumentValidationDiagnostic(
                        "test." + i, Cohesive.Model.DiagnosticSeverity.Error, "Failure " + i))])
            });
        var snapshot = workspace.Describe().SnapshotId;
        var first = Assert.Single(workspace.Check(snapshot).Result.Items);
        Assert.False(first.IsValid);
        Assert.Equal(20, first.Diagnostics.Items.Length);
        Assert.Equal(25, first.Diagnostics.Total);
        Assert.Equal(20, first.Diagnostics.NextOffset);
        var last = Assert.Single(workspace.Check(snapshot, diagnosticOffset: 20).Result.Items);
        Assert.Equal(5, last.Diagnostics.Items.Length);
        Assert.Null(last.Diagnostics.NextOffset);
    }

    [Fact]
    public void DomainValidatorCannotEraseSharedIntegrityFailures()
    {
        Export();
        var bundle = JsonNode.Parse(File.ReadAllText(Path.Combine(root, Bundle)))!;
        bundle["documents"]![0]!["metadata"]!["fingerprint"]!["value"] = new string('0', 64);
        File.WriteAllText(Path.Combine(root, Bundle), bundle.ToJsonString());
        var workspace = WithValidator(_ => DocumentValidationResult.Valid);
        var check = Assert.Single(workspace.Check(workspace.Describe().SnapshotId).Result.Items);
        Assert.False(check.IsValid);
        Assert.Contains(check.Diagnostics.Items, d => d.Code == ExecutionDefinitionDiagnosticCodes.FingerprintMismatch);

        var normal = Open();
        var normalCheck = Assert.Single(normal.Check(normal.Describe().SnapshotId).Result.Items);
        // Domain validation may attach additional source evidence to the same finding. Retain that evidence.
        Assert.Contains(normalCheck.Diagnostics.Items, d => d.Code == ExecutionDefinitionDiagnosticCodes.FingerprintMismatch && d.Evidence is not null);
        Assert.Equal(normalCheck.Diagnostics.Items.Length, normalCheck.Diagnostics.Items.Distinct().Count());
    }

    [Fact]
    public void CheckOnlyInvokesValidatorsForRequestedPage()
    {
        Export([Document("a", "one"), Document("b", "two")]);
        var calls = new List<string>();
        var workspace = new SemanticWorkspace(root, Bundle,
            new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, DocumentValidationResult>>
            {
                [new("test")] = d =>
                {
                    calls.Add(d.Metadata.DefinitionId.Value);
                    return DocumentValidationResult.Valid;
                }
            });
        var snapshot = workspace.Describe().SnapshotId;
        var page = workspace.Check(snapshot, offset: 1, limit: 1).Result;
        Assert.Equal("b", Assert.Single(calls));
        Assert.Equal(2, page.Total);
        calls.Clear();
        var exact = workspace.Check(snapshot, id: "b").Result;
        Assert.Equal(1, exact.Total);
        Assert.Equal("b", Assert.Single(calls));
        calls.Clear();
        Assert.Empty(workspace.Check(snapshot, id: "b", offset: 1).Result.Items);
        Assert.Throws<KeyNotFoundException>(() => workspace.Check(snapshot, id: "B"));
        Assert.Throws<ArgumentOutOfRangeException>(() => workspace.Check(snapshot, diagnosticOffset: -1));
        Assert.Empty(calls);
    }

    [Fact]
    public void SourceChangesDuringValidationAreReported()
    {
        Export();
        var workspace = WithValidator(_ =>
        {
            File.AppendAllText(Path.Combine(root, "source.cs"), " changed during validation");
            return DocumentValidationResult.Valid;
        });
        var check = workspace.Check(workspace.Describe().SnapshotId);
        Assert.Equal("source.cs", Assert.Single(check.ChangedInputs));
    }

    [Fact]
    public void BundleReplacementDuringValidationRejectsTheResult()
    {
        Export();
        var workspace = WithValidator(_ =>
        {
            Export([Document("replacement", "one")]);
            return DocumentValidationResult.Valid;
        });
        var error = Assert.Throws<InvalidOperationException>(() => workspace.Check(workspace.Describe().SnapshotId));
        Assert.Contains("changed during inspection", error.Message);
    }

    [Fact]
    public void OversizedScalarIsAnExplicitUnsupportedRead()
    {
        Export([Document("large", new string('x', 17000))]);
        var workspace = Open();
        var error = Assert.Throws<InvalidOperationException>(() => workspace.Inspect("large", workspace.Describe().SnapshotId, "/definition/value"));
        Assert.Contains("local exported artifact", error.Message);
    }

    [Fact]
    public void NullValidatorsAndNullLoweringResultsAreRejectedAtTheirBoundary()
    {
        Assert.Throws<ArgumentException>(() => WithValidator(null!));
        Assert.Throws<InvalidOperationException>(() => SemanticWorkspaceExport.Create(root, ["source.cs"], "test", _ => null!));
        Assert.Throws<InvalidOperationException>(() => Export([null!]));
    }

    [Fact]
    public void EquivalentSeparatelyAllocatedDiagnosticEvidenceIsDeduplicated()
    {
        Export();
        DocumentValidationDiagnostic Diagnostic() => new("test.evidence", Cohesive.Model.DiagnosticSeverity.Error, "same finding",
            Evidence: new(sourceReferences: ["source.cs"], relatedLocations: ["/definition"], resolutionOptions: ["edit source"]));
        var first = Diagnostic();
        var second = Diagnostic();
        Assert.NotSame(first.Evidence, second.Evidence);
        var workspace = WithValidator(_ => DocumentValidationResult.FromDiagnostics([first, second]));
        Assert.Single(workspace.Check(workspace.Describe().SnapshotId).Result.Items[0].Diagnostics.Items);
    }

    [Fact]
    public void ExportDiscoveryAndAtomicPublicationOwnTheCommonFileWorkflow()
    {
        Directory.CreateDirectory(Path.Combine(root, "model", "bin"));
        Directory.CreateDirectory(Path.Combine(root, "model", "obj"));
        File.WriteAllText(Path.Combine(root, "model", "Model.cs"), "source");
        File.WriteAllText(Path.Combine(root, "model", "bin", "Generated.cs"), "ignored");
        File.WriteAllText(Path.Combine(root, "model", "obj", "assets.json"), "ignored");
        File.WriteAllText(Path.Combine(root, "model", "README.md"), "ignored");
        var inputs = SemanticWorkspaceExport.DiscoverInputs(root, ["model"], ["source.cs"]);
        Assert.Equal(new[] { "model/Model.cs", "source.cs" }, inputs.ToArray());
        SemanticWorkspaceExport.Write(root, Bundle, inputs, "test", revision => [OrderModel.Create(revision)]);
        var previous = File.ReadAllText(Path.Combine(root, Bundle));
        Assert.Throws<InvalidOperationException>(() => SemanticWorkspaceExport.Write(root, Bundle, inputs, "test", _ => throw new InvalidOperationException("failed lowering")));
        Assert.Equal(previous, File.ReadAllText(Path.Combine(root, Bundle)));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        Assert.Throws<ArgumentException>(() => SemanticWorkspaceExport.Write(root, "source.cs", inputs, "test", _ => []));
        Assert.Equal("source", File.ReadAllText(Path.Combine(root, "model", "Model.cs")));
        Assert.Empty(Open().Describe().ChangedInputs);
    }

    [Fact]
    public void HostCanSupplyCustomValidatorsAndSnapshotIndependentGuidance()
    {
        var guide = new DevelopmentGuide("custom/v1", "Custom authoring guidance");
        var workspace = WithValidator(_ => DocumentValidationResult.FromDiagnostics(
            [new("custom.failure", Cohesive.Model.DiagnosticSeverity.Error, "Custom semantics")]));
        var tools = new DevelopmentTools(workspace, guide);
        // No export exists yet; the static guide is still available.
        Assert.Same(guide, tools.Learn());
        Assert.NotEqual(guide.Version, tools.Learn("machine-replay").Version);
        Assert.Throws<ModelContextProtocol.McpException>(() => tools.Learn("../AuthoringGuide.md"));
        var provider = tools.Learn("provider-requests", full: true);
        Assert.Contains("BindIdempotentJson<RenderError>", provider.Content);
        Assert.Contains(".Failure<RenderError>", provider.Content);
        Assert.Contains("entity-delivery", provider.Content);
        var delivery = tools.Learn("entity-delivery", full: true);
        Assert.Contains("jobs.RequestEffect", delivery.Content);
        Assert.Contains("storage.DeliverFrom", delivery.Content);
        Assert.Contains("api.Publish.BindIdempotentJson", delivery.Content);
        Assert.Contains("provider-requests", Assert.Throws<ModelContextProtocol.McpException>(() => tools.Learn("typo")).Message);
        var example = tools.Learn("external-postgres", full: true);
        Assert.Contains("db.ReadTable<Reading>", example.Content);
        Assert.Contains("CREATE TABLE reading", example.Content);
        Assert.Contains("PRIMARY KEY (site, channel)", example.Content);
        Assert.Contains("Identity(r => new { r.Site, r.Channel })", example.Content);
        Assert.Contains("rule == null ? -1m : rule.Maximum", example.Content);
        Assert.Contains("external-postgres", Assert.Throws<ModelContextProtocol.McpException>(() => tools.Learn("typo")).Message);
        Assert.Equal(13, DevelopmentMcpServer.CreateOptions(workspace, guide).ToolCollection!.Count);
        Export();
        var result = tools.Check(workspace.Describe().SnapshotId).Result.Items[0];
        Assert.False(result.GetProperty("isValid").GetBoolean());
        Assert.Contains("custom.failure", result.GetRawText());
    }

    [Fact]
    public void CompactEntryRetainsOnlyDistinctDisplayNames()
    {
        var subject = new WorkspaceSubject("shape/long-id", "shape", "shape/long-id", "hash", "source");
        Assert.Null(WorkspaceEntry.From(subject, full: false).DisplayName);
        Assert.Equal(subject.Id, WorkspaceEntry.From(subject, full: true).DisplayName);
        Assert.Equal("Account", WorkspaceEntry.From(subject with { DisplayName = "Account" }, full: false).DisplayName);
    }

    [Fact]
    public void InventoryFiltersBeforePagingAndKeepsGlobalCountsAndFreshness()
    {
        var transition = OrderModel.Create();
        Export([Document("a", "first"), transition, Document("z", "last")]);
        var tools = new DevelopmentTools(Open(), new("custom", "help"));
        var all = tools.Workspace(full: true);
        var first = tools.Workspace(limit: 1, kind: "test");
        var last = tools.Workspace(first.Result.NextOffset!.Value, 1, full: true, kind: "test");
        Assert.Equal(2, first.Result.Total);
        Assert.Equal(1, first.Result.NextOffset);
        Assert.Null(last.Result.NextOffset);
        Assert.Equal(all.SnapshotId, first.SnapshotId);
        Assert.Equal(all.InputRevision, last.InputRevision);
        Assert.Equal(all.Result.AuthoringCapabilities.ToArray(), first.Result.AuthoringCapabilities.ToArray());
        Assert.Equal(all.Result.Items.Where(x => x.Kind == "test").Select(x => x.Id),
            new[] { Assert.Single(first.Result.Items).Id, Assert.Single(last.Result.Items).Id });
        Assert.Equal(transition.Kind.Value, Assert.Single(tools.Workspace(limit: 1, kind: transition.Kind.Value).Result.Items).Kind);
        Assert.Empty(tools.Workspace(offset: 2, kind: "test").Result.Items);
        var missing = tools.Workspace(kind: "TEST").Result;
        Assert.Equal(0, missing.Total);
        Assert.Null(missing.NextOffset);
        Assert.Empty(missing.Items);
        Assert.Throws<ModelContextProtocol.McpException>(() => tools.Workspace(kind: " "));
        Assert.Throws<ModelContextProtocol.McpException>(() => tools.Workspace(limit: 0, kind: "test"));
        File.AppendAllText(Path.Combine(root, "source.cs"), "// changed");
        Assert.Equal("source.cs", Assert.Single(tools.Workspace(kind: "test").ChangedInputs));
    }

    [Fact]
    public void AuthoringIndexCountsTheEntireSnapshotAndPreservesPageAndFreshness()
    {
        var transition = OrderModel.Create();
        Export([Document("a", "first"), transition]);
        var workspace = Open();
        var tools = new DevelopmentTools(workspace, new("custom", "help"));
        var page = workspace.Describe(limit: 1);
        var first = tools.Workspace(limit: 1);
        Assert.Equal(page.SnapshotId, first.SnapshotId);
        Assert.Equal(page.SemanticFingerprint, first.SemanticFingerprint);
        var subject = Assert.Single(page.Result.Items);
        Assert.Equal(new WorkspaceEntry(subject.Id, subject.Kind, subject.DisplayName), Assert.Single(first.Result.Items));
        var detailed = tools.Workspace(limit: 1, full: true);
        Assert.Equal(first.Result.NextOffset, detailed.Result.NextOffset);
        Assert.Equal(subject.Source, Assert.Single(detailed.Result.Items).Source);
        Assert.Equal(subject.Fingerprint, Assert.Single(detailed.Result.Items).Fingerprint);
        Assert.Equal("test", first.Result.Items.Single().Kind);
        Assert.Equal(2, first.Result.Total);
        Assert.Equal(1, first.Result.NextOffset);
        var index = first.Result.AuthoringCapabilities;
        Assert.Contains("rooted-view", index.Single(c => c.Kind == "relation-query").Guidance);
        Assert.Equal("transition-admission", index.Single(c => c.Kind == transition.Kind.Value).LearnTopic);
        Assert.Equal("durable-execution", index.Single(c => c.Kind == Cohesive.Processes.IR.ProcessDefinitionDocuments.Kind.Value).LearnTopic);
        Assert.Equal(1, index.Single(c => c.Kind == transition.Kind.Value).ExportedCount);
        Assert.Equal(0, index.Single(c => c.Kind == "relation-query").ExportedCount);
        Assert.Equal(index.ToArray(), tools.Workspace(1, 1).Result.AuthoringCapabilities.ToArray());
        Assert.Throws<ModelContextProtocol.McpException>(() => tools.Workspace(limit: 101));

        File.AppendAllText(Path.Combine(root, "source.cs"), "// changed");
        Assert.Equal("source.cs", tools.Workspace().ChangedInputs.Single());
        Export([Document("a", "first")]);
        var next = tools.Workspace();
        Assert.NotEqual(first.SnapshotId, next.SnapshotId);
        Assert.All(next.Result.AuthoringCapabilities, c => Assert.Equal(0, c.ExportedCount));
    }

    [Fact]
    public void ExplanationIsBoundedPagedAndSnapshotPinned()
    {
        var original = Document("mapped", "body");
        var locations = Enumerable.Range(1, 70).Select(line => new ExecutionSourceProvenance(
            $"source#{line}", new(["value"]), location: new($"lib/説明-{line}.cs", line, line)));
        Export([ExecutionDefinitionDocument.Create(original.Kind, original.Metadata.DefinitionId, original.Metadata.RevisionId,
            new { Value = "body" }, Provenance(), sourceMap: new([.. locations]))]);
        var workspace = Open();
        var snapshot = workspace.Describe().SnapshotId;
        var facts = new List<string>();
        ExplanationPage page;
        do
        {
            page = WorkspaceExplanation.Explain(workspace, "mapped", snapshot, facts.Count, 1024);
            Assert.True(JsonSerializer.SerializeToUtf8Bytes(page, JsonSerializerOptions.Web).Length < 1024);
            Assert.Equal("declared inputs match", page.Freshness);
            facts.AddRange(page.Facts);
            if (page.NextOffset is null) break;
            Assert.Equal(facts.Count, page.NextOffset);
        } while (facts.Count < 100);
        Assert.Equal(page.Total, facts.Count);
        Assert.Equal(70, facts.Distinct().Count(f => f.Contains("説明")));
        Assert.Throws<ArgumentException>(() => WorkspaceExplanation.Explain(workspace, "mapped", null, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkspaceExplanation.Explain(workspace, "mapped", null, bytes: 1023));
        Assert.Throws<KeyNotFoundException>(() => WorkspaceExplanation.Explain(workspace, "absent", snapshot));
        File.AppendAllText(Path.Combine(root, "source.cs"), " // changed");
        var stale = WorkspaceExplanation.Explain(workspace, "mapped", snapshot);
        Assert.Equal("stale", stale.Freshness);
        Assert.Equal(1, stale.ChangedInputs);
        Export([Document("changed", "other")]);
        Assert.Throws<InvalidOperationException>(() => WorkspaceExplanation.Explain(workspace, "mapped", snapshot));
    }

    [Fact]
    public async Task OfficialSdkClientCanDiscoverInspectCheckAndLearnOverStdio()
    {
        Export();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var basePath = AppContext.BaseDirectory;
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Command = "dotnet",
            Arguments = ["exec", "--runtimeconfig", Path.Combine(basePath, "Cohesive.Semantics.Tests.runtimeconfig.json"),
                "--depsfile", Path.Combine(basePath, "Cohesive.Semantics.Tests.deps.json"),
                Path.Combine(basePath, "Cohesive.Adapters.Mcp.Development.dll"), root, Bundle]
        }), cancellationToken: timeout.Token);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Equal(["check", "compare", "compatibility", "explain", "impact", "inspect", "learn", "lookup", "lookup_many", "references", "resolve", "trace_post", "workspace"], tools.Select(t => t.Name).Order());
        void ValidateOutput(string name, JsonElement output)
        {
            var schema = tools.Single(tool => tool.Name == name).ProtocolTool.OutputSchema!.Value;
            var validation = Json.Schema.JsonSchema.FromText(schema.GetRawText()).Evaluate(output);
            Assert.True(validation.IsValid, $"Response for {name} does not match tools/list: {output}");
        }

        var lookup = tools.Single(tool => tool.Name == "lookup").JsonSchema.GetProperty("properties");
        Assert.Equal(1, lookup.GetProperty("limit").GetProperty("minimum").GetInt32());
        Assert.Equal(10, lookup.GetProperty("limit").GetProperty("maximum").GetInt32());
        Assert.Equal(6, lookup.GetProperty("limit").GetProperty("default").GetInt32());
        Assert.Equal(0, lookup.GetProperty("offset").GetProperty("minimum").GetInt32());
        Assert.Equal(180, lookup.GetProperty("symbol").GetProperty("maxLength").GetInt32());
        Assert.Contains(Cohesive.Api.ApiContractCompatibility.Policy, tools.Single(tool => tool.Name == "compatibility").Description);
        var focused = await client.CallToolAsync("learn", new Dictionary<string, object?> { ["example"] = "DeliverFrom" },
            cancellationToken: timeout.Token);
        ValidateOutput("learn", focused.StructuredContent!.Value);
        var worker = focused.StructuredContent.Value.GetProperty("content").GetString();
        Assert.Contains("routes.Bind(rendering", worker);
        Assert.DoesNotContain("CREATE TABLE", worker);
        var preview = await client.CallToolAsync("learn", new Dictionary<string, object?> { ["topic"] = "entity-delivery" },
            cancellationToken: timeout.Token);
        ValidateOutput("learn", preview.StructuredContent!.Value);
        var summary = preview.StructuredContent.Value.GetProperty("content").GetString();
        Assert.Contains("DeliverFrom", summary);
        Assert.Contains("atomic-service", summary);
        Assert.Contains("full: true", summary);
        Assert.DoesNotContain("```", summary);
        var example = await client.CallToolAsync("learn", new Dictionary<string, object?> { ["topic"] = "external-postgres", ["full"] = true }, cancellationToken: timeout.Token);
        Assert.False(example.IsError ?? false);
        Assert.Contains("reader.ReadAsync", example.StructuredContent!.Value.GetProperty("content").GetString());
        var discovery = await client.CallToolAsync("workspace", cancellationToken: timeout.Token);
        Assert.False(discovery.IsError ?? false);
        var snapshot = discovery.StructuredContent!.Value.GetProperty("snapshotId").GetString()!;
        ValidateOutput("workspace", discovery.StructuredContent.Value);
        var compact = discovery.StructuredContent.Value.GetProperty("result").GetProperty("items")[0];
        Assert.False(compact.TryGetProperty("source", out _));
        Assert.False(compact.TryGetProperty("fingerprint", out _));
        var expanded = await client.CallToolAsync("workspace", new Dictionary<string, object?> { ["full"] = true },
            cancellationToken: timeout.Token);
        ValidateOutput("workspace", expanded.StructuredContent!.Value);
        var detailed = expanded.StructuredContent.Value.GetProperty("result").GetProperty("items")[0];
        Assert.Equal(compact.GetProperty("id").GetString(), detailed.GetProperty("id").GetString());
        Assert.True(detailed.TryGetProperty("source", out _));
        Assert.True(detailed.TryGetProperty("fingerprint", out _));
        var filtered = await client.CallToolAsync("workspace", new Dictionary<string, object?>
            { ["kind"] = "transition", ["limit"] = 1 }, cancellationToken: timeout.Token);
        ValidateOutput("workspace", filtered.StructuredContent!.Value);
        var matches = filtered.StructuredContent.Value.GetProperty("result");
        Assert.Equal(1, matches.GetProperty("total").GetInt32());
        Assert.Equal("transition", matches.GetProperty("items")[0].GetProperty("kind").GetString());
        var index = discovery.StructuredContent.Value.GetProperty("result").GetProperty("authoringCapabilities");
        Assert.InRange(index.GetRawText().Length, 1, 900);
        var serviceEntry = index.EnumerateArray().Single(c => c.GetProperty("kind").GetString() == "service");
        Assert.Equal("atomic-service", serviceEntry.GetProperty("learnTopic").GetString());
        var integration = index.EnumerateArray().Single(c => c.GetProperty("kind").GetString() == "interaction");
        Assert.Equal(0, integration.GetProperty("exportedCount").GetInt32());
        var topic = integration.GetProperty("learnTopic").GetString();
        Assert.Equal("provider-requests", topic);
        var provider = await client.CallToolAsync("learn", new Dictionary<string, object?> { ["topic"] = topic, ["full"] = true }, cancellationToken: timeout.Token);
        Assert.Contains("Bindings.BindAtomic(", provider.StructuredContent!.Value.GetProperty("content").GetString());
        Assert.Contains("Decision.Rejected", provider.StructuredContent!.Value.GetProperty("content").GetString());
        var relation = index.EnumerateArray().Single(c => c.GetProperty("kind").GetString() == "relation-query");
        Assert.Equal("external-postgres", relation.GetProperty("learnTopic").GetString());
        Assert.Contains("GroupBy", relation.GetProperty("guidance").GetString());
        Assert.Equal(1, index.EnumerateArray().Single(c => c.GetProperty("kind").GetString() == "transition")
            .GetProperty("exportedCount").GetInt32());
        foreach (var (guideTopic, fragment) in new[]
        {
            ("postgres-transactions", "TransitionDecisionKind.Applied"),
            ("machine-replay", "TransitionOutcomeDisposition.NoChange"),
            ("query-export", "queries.Definition")
        })
        {
            var lesson = await client.CallToolAsync("learn", new Dictionary<string, object?> { ["topic"] = guideTopic, ["full"] = true },
                cancellationToken: timeout.Token);
            Assert.False(lesson.IsError ?? false);
            var text = lesson.StructuredContent!.Value.GetProperty("content").GetString()!;
            Assert.Contains(fragment, text);
            Assert.Equal(SdkCatalog.Learn(guideTopic), text);
            if (guideTopic == "postgres-transactions")
            {
                // The full guide includes the runnable receipt-backed host. Bound its preview separately.
                Assert.Contains("COHESIVE_POSTGRES_TEST_CONNECTION_STRING", text);
                var shortGuide = await client.CallToolAsync("learn", new Dictionary<string, object?>
                    { ["topic"] = guideTopic }, cancellationToken: timeout.Token);
                text = shortGuide.StructuredContent!.Value.GetProperty("content").GetString()!;
            }
            Assert.InRange(text.Length, 1, 2400);
        }
        var search = await client.CallToolAsync("learn", new Dictionary<string, object?>
            { ["query"] = "durable external HTTP requests" }, cancellationToken: timeout.Token);
        Assert.False(search.IsError ?? false);
        Assert.StartsWith("entity-delivery ", search.StructuredContent!.Value.GetProperty("content").GetString());
        var service = await client.CallToolAsync("learn", new Dictionary<string, object?>
            { ["topic"] = "atomic-service", ["full"] = true }, cancellationToken: timeout.Token);
        Assert.False(service.IsError ?? false);
        var atomicGuide = service.StructuredContent!.Value.GetProperty("content").GetString()!;
        Assert.Contains(".CreatesFrom(", atomicGuide);
        Assert.Contains("Storage.Postgres(", atomicGuide);
        Assert.Contains("--existing-host", atomicGuide);
        Assert.Contains(".ForServices()", atomicGuide);
        Assert.Contains("MapServicesAsync<CardApi>()", atomicGuide);
        Assert.Contains(".Subjects<Admission>", atomicGuide);
        Assert.Contains("process.TryTransition(Suspend, input)", atomicGuide);
        Assert.Contains(".GetMany(\"suspended\"", atomicGuide);
        Assert.Contains("Library checks passed.", atomicGuide);
        var targeted = await client.CallToolAsync("check", new Dictionary<string, object?>
            { ["expectedSnapshot"] = snapshot, ["id"] = "orders/cancel" }, cancellationToken: timeout.Token);
        Assert.False(targeted.IsError ?? false);
        var resultPage = targeted.StructuredContent!.Value.GetProperty("result");
        Assert.Equal(1, resultPage.GetProperty("total").GetInt32());
        Assert.Equal("orders/cancel", resultPage.GetProperty("items")[0].GetProperty("id").GetString());
        foreach (var tool in new[] { "resolve", "inspect", "check", "learn", "compare", "references", "impact" })
        {
            var arguments = new Dictionary<string, object?>();
            if (tool != "learn") arguments["expectedSnapshot"] = snapshot;
            if (tool == "resolve") arguments["query"] = "cancel";
            if (tool is "inspect" or "references" or "impact") arguments["id"] = "orders/cancel";
            if (tool == "compare") arguments["baselineSnapshot"] = snapshot;
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: timeout.Token);
            Assert.False(result.IsError ?? false, JsonSerializer.Serialize(result.Content));
            Assert.NotNull(result.StructuredContent);
            ValidateOutput(tool, result.StructuredContent.Value);
        }
        var explanation = await client.CallToolAsync("explain", new Dictionary<string, object?>
        {
            ["id"] = "orders/cancel", ["expectedSnapshot"] = snapshot
        }, cancellationToken: timeout.Token);
        Assert.False(explanation.IsError ?? false, JsonSerializer.Serialize(explanation.Content));
        var report = explanation.StructuredContent!.Value;
        ValidateOutput("explain", report);
        var found = await DiscoveryCommandTests.Run("resolve", "cancel", "--root", root, "--bundle", Bundle);
        Assert.Equal(0, found.Exit);
        Assert.Contains("orders/cancel", found.Output);
        var cli = await DiscoveryCommandTests.Run("explain", "orders/cancel", "--root", root, "--bundle", Bundle);
        Assert.Equal(0, cli.Exit);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(cli.Output) < 2048);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(cli.Output), report), report.GetRawText());
        var empty = await client.CallToolAsync("resolve", new Dictionary<string, object?>
        {
            ["query"] = "no-such-order", ["expectedSnapshot"] = snapshot
        }, cancellationToken: timeout.Token);
        ValidateOutput("resolve", empty.StructuredContent!.Value);
        Assert.Equal(0, empty.StructuredContent.Value.GetProperty("result").GetProperty("total").GetInt32());
        File.AppendAllText(Path.Combine(root, "source.cs"), " // edited through the agent's normal editor");
        var stale = await client.CallToolAsync("workspace", cancellationToken: timeout.Token);
        Assert.Equal("source.cs", stale.StructuredContent!.Value.GetProperty("changedInputs")[0].GetString());
        Export([Document("added", "one")]);
        var rejected = await client.CallToolAsync("check", new Dictionary<string, object?> { ["expectedSnapshot"] = snapshot }, cancellationToken: timeout.Token);
        Assert.True(rejected.IsError);
        Assert.Contains("snapshot changed", JsonSerializer.Serialize(rejected.Content), StringComparison.OrdinalIgnoreCase);
        var refreshed = await client.CallToolAsync("workspace", cancellationToken: timeout.Token);
        var comparison = await client.CallToolAsync("compare", new Dictionary<string, object?>
        {
            ["baselineSnapshot"] = snapshot,
            ["expectedSnapshot"] = refreshed.StructuredContent!.Value.GetProperty("snapshotId").GetString()
        }, cancellationToken: timeout.Token);
        Assert.False(comparison.IsError ?? false);
        ValidateOutput("compare", comparison.StructuredContent!.Value);
        Assert.Equal(2, comparison.StructuredContent!.Value.GetProperty("result").GetProperty("changes").GetProperty("total").GetInt32());

        Export([Document("a", "first"), OrderModel.Create()]);
        for (var offset = 0; offset < 2; offset++)
        {
            var page = await client.CallToolAsync("workspace", new Dictionary<string, object?>
            {
                ["offset"] = offset, ["limit"] = 1
            }, cancellationToken: timeout.Token);
            ValidateOutput("workspace", page.StructuredContent!.Value);
            var next = page.StructuredContent.Value.GetProperty("result").GetProperty("nextOffset");
            if (offset == 0)
                Assert.Equal(1, next.GetInt32());
            else
                Assert.Equal(JsonValueKind.Null, next.ValueKind);
        }
    }

    [Fact]
    public void ImpactIsCycleSafeDeterministicAndBoundedAcrossDiamonds()
    {
        var docs = new[] { "a", "b", "c", "d", "e" }.Select(id => Document(id, "1")).ToDictionary(d => d.Metadata.DefinitionId.Value);
        var dependencies = new Dictionary<string, string[]> { ["a"] = ["d"], ["b"] = ["a"], ["c"] = ["a"], ["d"] = ["b", "c"], ["e"] = ["d"] };
        Export(docs.Values.Reverse().ToArray());
        var workspace = new SemanticWorkspace(root, Bundle, referenceReaders:
            new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, IReadOnlyList<ExecutionDefinitionReference>>>
            { [new("test")] = d => dependencies[d.Metadata.DefinitionId.Value].Select(id => docs[id].Reference).ToArray() });
        var snapshot = workspace.Describe().SnapshotId;
        var all = workspace.Impact("a", snapshot, maxDepth: 16).Result;
        Assert.Equal(["b", "c", "d", "e"], all.Items.Select(i => i.Consumer.DefinitionId.Value));
        Assert.Equal(["b", "d"], all.Items[2].Path.Select(e => e.Source.DefinitionId.Value));
        Assert.All(all.Items.SelectMany(i => i.Path), edge => Assert.True(edge.IsExactMatch));
        Assert.False(all.DepthLimitReached);
        Assert.False(all.ResultLimitReached);
        Assert.True(workspace.Impact("a", snapshot, maxDepth: 1).Result.DepthLimitReached);
        Assert.False(workspace.Impact("a", snapshot, maxDepth: 3).Result.DepthLimitReached);
        var limited = workspace.Impact("a", snapshot, limit: 2).Result;
        Assert.Equal(2, limited.Items.Length);
        Assert.True(limited.ResultLimitReached);
        Assert.False(limited.DepthLimitReached);
        Assert.Equal(JsonSerializer.Serialize(all), JsonSerializer.Serialize(workspace.Impact("a", snapshot, maxDepth: 16).Result));
        Assert.Throws<ArgumentOutOfRangeException>(() => workspace.Impact("a", snapshot, maxDepth: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => workspace.Impact("a", snapshot, maxDepth: 17));
        Assert.Throws<ArgumentOutOfRangeException>(() => workspace.Impact("a", snapshot, limit: 101));
        Export([docs["a"]]);
        Assert.Throws<InvalidOperationException>(() => workspace.Impact("a", snapshot));
    }

    [Fact]
    public void ImpactRetainsMissingEvidenceAndUnknownCoverage()
    {
        var missing = Document("missing", "1");
        var consumer = Document("consumer", "1");
        var unknown = ExecutionDefinitionDocument.Create(new("unknown"), new("unknown"), new("1"), new { }, Provenance());
        Export([consumer, unknown]);
        var workspace = new SemanticWorkspace(root, Bundle, referenceReaders:
            new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, IReadOnlyList<ExecutionDefinitionReference>>>
            { [consumer.Kind] = _ => [missing.Reference] });
        var result = workspace.Impact("missing", workspace.Describe().SnapshotId).Result;
        Assert.Null(Assert.Single(Assert.Single(result.Items).Path).Available);
        Assert.Equal("unknown", Assert.Single(result.IncompleteDefinitions));
        Assert.False(result.DepthLimitReached);
    }

    [Fact]
    public void NativeRelationAndEndpointRoundTripPreserveContentWithoutInventingRevision()
    {
        var author = RelationQuery.Structural();
        var source = author.Source(new(new("graph"), new("shape")), nodeId: new("source"), bindingId: new("row"));
        var query = author.BuildQuery(new("query"), new("Query"),
            [author.Rows(source.Node, id: new("rows"))]).CreateDocument();
        var fingerprint = query.DefinitionFingerprint;
        var reference = new ExecutionDefinitionReference(new("query"), new("authored-1"), new(fingerprint.Algorithm, fingerprint.Canonicalization, fingerprint.Value));
        var endpoint = Cohesive.Application.ApplicationEndpointDocument.Create(new(new("query-endpoint"), Cohesive.Api.ApiOperationKind.Query,
            new("GET", "/query"), null, Cohesive.Api.ApiResultKind.Success, reference, null, [], null));
        var queryJson = JsonSerializer.Deserialize<JsonElement>(Cohesive.Relations.Serialization.RelationQueryJsonSerializer.Serialize(query));
        File.WriteAllText(Path.Combine(root, Bundle), SemanticWorkspaceExport.CreateDocuments(root, ["source.cs"], "tests/v1", _ => [queryJson, endpoint.ToJson()]));
        var workspace = DevelopmentMcpServer.CreateDefaultWorkspace(root, Bundle);
        var snapshot = workspace.Describe();
        Assert.Equal(2, snapshot.Result.Total);
        var candidate = Assert.Single(workspace.Resolve("query", snapshot.SnapshotId).Result.Items, x => x.Id == "query");
        var selected = Assert.Single(workspace.Check(snapshot.SnapshotId, id: candidate.Id).Result.Items);
        Assert.True(selected.IsValid && selected.DomainValidationAvailable);
        var edge = Assert.Single(workspace.References("query", snapshot.SnapshotId).Result.References.Items);
        Assert.True(edge.IsContentMatch);
        Assert.False(edge.IsExactMatch);
        Assert.Null(edge.Available!.RevisionId);
        Assert.Equal("api:query-endpoint", Assert.Single(workspace.Impact("query", snapshot.SnapshotId).Result.Items).Consumer.DefinitionId.Value);
        var checks = workspace.Check(snapshot.SnapshotId).Result.Items;
        Assert.All(checks, check => Assert.True(check.IsValid));
        Assert.False(checks.Single(c => c.Id == "api:query-endpoint").DomainValidationAvailable);
        var tampered = JsonNode.Parse(endpoint.ToJson().GetRawText())!;
        tampered["endpoint"]!["http"]!["route"] = "/changed";
        Assert.Throws<JsonException>(() => Cohesive.Application.ApplicationEndpointDocument.Read(JsonSerializer.SerializeToElement(tampered)));
        var corruptQuery = JsonNode.Parse(queryJson.GetRawText())!;
        corruptQuery["definitionFingerprint"]!["value"] = new string('0', 64);
        File.WriteAllText(Path.Combine(root, Bundle), SemanticWorkspaceExport.CreateDocuments(root, ["source.cs"], "tests/v1", _ => [JsonSerializer.SerializeToElement(corruptQuery)]));
        var corrupt = workspace.Describe();
        Assert.Null(corrupt.SemanticFingerprint);
        Assert.False(Assert.Single(workspace.Check(corrupt.SnapshotId).Result.Items).IsValid);
        Assert.Throws<InvalidOperationException>(() => workspace.Impact("query", corrupt.SnapshotId));
    }

    [Fact]
    public void ReferenceGraphRejectsAnOversizedReaderAndUnregisteredSchemas()
    {
        var target = Document("target", "1");
        Export([target]);
        var workspace = new SemanticWorkspace(root, Bundle, referenceReaders:
            new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, IReadOnlyList<ExecutionDefinitionReference>>>
            { [target.Kind] = _ => Enumerable.Repeat(target.Reference, 4097).ToArray() });
        var snapshot = workspace.Describe().SnapshotId;
        Assert.Throws<InvalidOperationException>(() => workspace.Impact("target", snapshot));
        File.WriteAllText(Path.Combine(root, Bundle), SemanticWorkspaceExport.CreateDocuments(root, ["source.cs"], "tests/v1",
            _ => [JsonSerializer.SerializeToElement(new { schemaVersion = "unknown/v1" })]));
        Assert.Throws<JsonException>(() => workspace.Describe());
    }

    [Fact]
    public void IdentityOnlyReferencesNeverClaimContentEquality()
    {
        var identity = new WorkspaceDocumentReference(new("api:result"), null, null);
        var edge = new WorkspaceReference(identity, identity, identity);
        Assert.False(edge.IsContentMatch);
        Assert.False(edge.IsExactMatch);
    }

    string Export(IReadOnlyList<ExecutionDefinitionDocument>? documents = null)
    {
        var json = SemanticWorkspaceExport.Create(root, ["source.cs"], "tests/v1", revision => documents ?? [OrderModel.Create(revision)]);
        File.WriteAllText(Path.Combine(root, Bundle), json);
        return json;
    }

    SemanticWorkspace Open() => new(root, Bundle, new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, DocumentValidationResult>>
    {
        [TransitionDefinitionDocuments.Kind] = TransitionDefinitionDocuments.Validate
    });

    SemanticWorkspace WithValidator(Func<ExecutionDefinitionDocument, DocumentValidationResult> validate) =>
        new(root, Bundle, new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, DocumentValidationResult>>
        {
            [TransitionDefinitionDocuments.Kind] = validate
        });

    static ExecutionProvenance Provenance() => new(new("tests", "1"), new("source.cs"), DocumentOrigin.User);
    static ExecutionDefinitionDocument Document(string id, string value) =>
        ExecutionDefinitionDocument.Create(new("test"), new(id), new(value), new { Value = value }, Provenance(), displayName: "same name");

    public void Dispose() => Directory.Delete(root, recursive: true);
}
