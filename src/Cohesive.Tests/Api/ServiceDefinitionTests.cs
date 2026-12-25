using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Serialization;

namespace Cohesive.Tests.Api;

public sealed class ServiceDefinitionTests
{
    static ExecutionDefinitionReference Reference(string id) => new(new(id), new("v1"),
        new("sha256", "test/v1", new string('a', 64)));

    [Fact]
    public void AtomicPostRoundTripsAndFingerprintsItsResponsePolicy()
    {
        ServiceAtomicPostOperation Post(string code, params string[] projected) =>
            new("cancel", Reference("cancel-order"),
                new(ProcessExecutionLifetime.Ephemeral, ServiceProcessCompletion.Terminal, TimeSpan.FromSeconds(5)),
                "/orders/{id}", "Missing", "Conflict", code, "balance", [.. projected], [409, 200], [new("write")]);
        ExecutionDefinitionDocument Document(ServiceOperation post) =>
            ServiceDefinitionDocuments.Create(new("orders"), new("1"), new([post]),
                new(new("tests"), new("tests/services"), DocumentOrigin.Generated));
        var post = Post("Refused", "Replay", "Done");
        var document = Document(post);
        Assert.Equal(document.Reference, Document(Post("Refused", "Done", "Replay")).Reference);
        Assert.NotEqual(document.Reference, Document(Post("Locked", "Done", "Replay")).Reference);
        Assert.Throws<ArgumentException>(() => Post("Refused", "Missing"));
        var json = ExecutionDefinitionJsonSerializer.Serialize(document);
        Assert.True(ExecutionDefinitionJsonSerializer.TryDeserialize(json, out var restored).IsValid);
        var validation = ServiceDefinitionDocuments.ValidateAndProject(restored!, out var service);
        Assert.True(validation.IsValid, string.Join(", ", validation.Diagnostics.Select(d => d.Message)));
        Assert.Equal(post, Assert.Single(service!.Operations));
        Assert.Equal(post.Process, Assert.Single(service.GetDefinitionDependencies()));
    }

    [Fact]
    public void OneServiceRoundTripsExactTransitionQueryAndProcessAuthorities()
    {
        var transition = new ServiceTransitionOperation("revise", new(new("notes"), new("note")),
            Reference("note/revise"), [new("notes.write")]);
        var query = new ServiceQueryOperation("search", Reference("notes/by-owner"), new("tenant"), [new("notes.read")]);
        var process = new ServiceProcessOperation("publish", Reference("notes/publish"), [new("notes.publish")]);
        var control = new ServiceProcessControlOperation("stop", process.Process, ExecutionControlWireNames.Cancel, [new("notes.cancel")]);
        var definition = new ServiceDefinition([transition, query, process, control]);
        var document = ServiceDefinitionDocuments.Create(new("notes"), new("v1"), definition,
            new(new("tests"), new("tests/services"), DocumentOrigin.Generated));

        var read = ExecutionDefinitionJsonSerializer.TryDeserialize(
            ExecutionDefinitionJsonSerializer.Serialize(document), out var restored);
        Assert.True(read.IsValid);
        var projected = ServiceDefinitionDocuments.ValidateAndProject(restored!, out var actual);
        Assert.True(projected.IsValid, string.Join("; ", projected.Diagnostics.Select(d => d.Message)));
        Assert.Equal(definition, actual);
        Assert.Equal(new[] { "publish", "revise", "search", "stop" }, actual!.Operations.Select(o => o.Id));
        Assert.Equal(process.Process, Assert.IsType<ServiceProcessOperation>(actual.Operations[0]).Process);
        Assert.Equal(transition.Transition, Assert.IsType<ServiceTransitionOperation>(actual.Operations[1]).Transition);
        Assert.Equal(query.Query, Assert.IsType<ServiceQueryOperation>(actual.Operations[2]).Query);
        Assert.Equal(control, Assert.IsType<ServiceProcessControlOperation>(actual.Operations[3]));
        Assert.Equal(document.Metadata.Fingerprint, restored!.Metadata.Fingerprint);
        Assert.Equal(new[] { transition.Transition, query.Query, process.Process }, actual.GetDefinitionDependencies());
    }

    [Fact]
    public void EntityReadWireKindPreservesCanonicalOrderDependenciesAndIdentity()
    {
        var status = new ServiceEntityReadOperation("status", Reference("notes/by-id"), [new("read"), new("browse")]);
        var preview = new ServiceEntityReadOperation("preview", status.Query, [new("preview")]);
        static ExecutionDefinitionDocument Document(params ServiceOperation[] operations) =>
            ServiceDefinitionDocuments.Create(new("notes"), new("v1"), new([.. operations]),
                new(new("tests"), new("tests/services"), DocumentOrigin.Generated));

        var document = Document(status, preview);
        var wire = ExecutionDefinitionJsonSerializer.Serialize(document);
        Assert.Contains("\"entityRead\"", wire);
        Assert.True(ExecutionDefinitionJsonSerializer.TryDeserialize(wire, out var restored).IsValid);
        Assert.True(ServiceDefinitionDocuments.ValidateAndProject(restored!, out var definition).IsValid);
        Assert.Equal(new ServiceOperation[] { preview, status }, definition!.Operations);
        Assert.Equal(status.Query, Assert.Single(definition.GetDefinitionDependencies()));
        Assert.Equal(document.Metadata.Fingerprint, restored!.Metadata.Fingerprint);

        var reordered = Document(preview, new ServiceEntityReadOperation("status", status.Query, [new("browse"), new("read")]));
        Assert.Equal(document.Metadata.Fingerprint, reordered.Metadata.Fingerprint);
        Assert.Equal(wire, ExecutionDefinitionJsonSerializer.Serialize(reordered));
        var differentRead = new ServiceEntityReadOperation("status", Reference("notes/other"), status.AuthorizationRequirements);
        var differentGrant = new ServiceEntityReadOperation("status", status.Query, [new("admin")]);
        Assert.NotEqual(document.Metadata.Fingerprint, Document(preview, differentRead).Metadata.Fingerprint);
        Assert.NotEqual(document.Metadata.Fingerprint, Document(preview, differentGrant).Metadata.Fingerprint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProcessEntityResultRoundTripsExactCommitSourceAndIndependentRequirements(bool classified)
    {
        var operation = new ServiceProcessEntityResultOperation("result", Reference("notes/publish"),
            new("commit"), new(new("notes"), new("note")), [new("notes.result.read")],
            resultClassifier: classified ? Reference("notes/classify") : null);
        var document = ServiceDefinitionDocuments.Create(new("notes"), new("v1"), new([operation]),
            new(new("tests"), new("tests/services"), DocumentOrigin.Generated));
        Assert.True(ExecutionDefinitionJsonSerializer.TryDeserialize(
            ExecutionDefinitionJsonSerializer.Serialize(document), out var restored).IsValid);
        Assert.True(ServiceDefinitionDocuments.ValidateAndProject(restored!, out var definition).IsValid);
        Assert.Equal(operation, Assert.Single(definition!.Operations));
        Assert.Equal(classified ? new[] { operation.ResultClassifier!, operation.Process } : new[] { operation.Process },
            definition.GetDefinitionDependencies());
        Assert.NotEqual(operation, new ServiceProcessEntityResultOperation("result", operation.Process,
            new("other-commit"), operation.Entity, operation.AuthorizationRequirements));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TerminalResultRoundTripsExactProcessAndIndependentRequirements(bool classified)
    {
        var operation = new ServiceProcessResultOperation("result", Reference("compile/spec"), [new("spec.result.read")],
            classified ? Reference("compile/classify") : null);
        var document = ServiceDefinitionDocuments.Create(new("compiler"), new("1"), new([operation]),
            new(new("tests"), new("tests/services"), DocumentOrigin.Generated));
        Assert.True(ExecutionDefinitionJsonSerializer.TryDeserialize(
            ExecutionDefinitionJsonSerializer.Serialize(document), out var restored).IsValid);
        Assert.True(ServiceDefinitionDocuments.ValidateAndProject(restored!, out var definition).IsValid);
        Assert.Equal(operation, Assert.Single(definition!.Operations));
        Assert.Equal(classified ? new[] { operation.ResultClassifier!, operation.Process } : new[] { operation.Process },
            definition.GetDefinitionDependencies());
        Assert.NotEqual(operation, new ServiceProcessResultOperation("result", Reference("other/process"), operation.AuthorizationRequirements));
    }

    [Fact]
    public void OperationIdentityIsUniqueAcrossSemanticFamilies()
    {
        Assert.Throws<ArgumentException>(() => new ServiceDefinition([
            new ServiceQueryOperation("run", Reference("read"), new("tenant")),
            new ServiceProcessOperation("run", Reference("write"))]));
    }

    [Fact]
    public void ValueEqualityRetainsFamilyAndExactReferenceWhileNormalizingRequirements()
    {
        var first = new ServiceQueryOperation("run", Reference("query"), new("tenant"), [new("b"), new("a")]);
        var reordered = new ServiceQueryOperation("run", Reference("query"), new("tenant"), [new("a"), new("b")]);
        Assert.Equal(first, reordered);
        Assert.Equal(first.GetHashCode(), reordered.GetHashCode());
        Assert.NotEqual<ServiceOperation>(first, new ServiceProcessOperation("run", Reference("query"), [new("a"), new("b")]));
        Assert.NotEqual(first, new ServiceQueryOperation("run", Reference("other"), new("tenant"), [new("a"), new("b")]));
    }
}
