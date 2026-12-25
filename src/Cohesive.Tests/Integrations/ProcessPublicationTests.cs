using System.Collections.Immutable;
using Cohesive.Api.Execution.Services;
using Cohesive.Execution;
using Cohesive.Host.Services;
using Cohesive.Identity;
using Cohesive.Integrations;
using Cohesive.Integrations.Authoring;
using Cohesive.Model;
using Cohesive.Model.Authoring;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Storage;

namespace Cohesive.Tests.Integrations;

public sealed partial class HttpCursorIngestionTests
{
    enum Status { Applied, Replay, Conflict }
    static readonly PrincipalRef Worker = new("importer", PrincipalKind.ServiceAccount);
    static readonly ScopeRef Local = new("one", "tenant", PartitionKey: "local");

    static IdentityContext Identity(string capability = "write", DateTimeOffset? expires = null) =>
        new(Worker, EffectiveScope: new([Local], ScopeSelectionMode.Single, ScopeSelectionSource.System),
            Grants: [new(Worker, Local, [capability], "tests", expires)]);

    // An in-process echo command gives each record an actual disclosed terminal result.
    sealed class Echo(string revision = "1") : IPreparedAtomicProcess<int, Status>, IProcessReferenceHost
    {
        static readonly ValueContract Number = new(new ScalarTypeRef(ScalarTypeKind.Int32));
        public ExecutionDefinitionDocument Document { get; } = ProcessDefinitionDocuments.Create(new("meter/echo"), new(revision),
            new(Number, Number, new("return"), [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))],
                ProcessRecoveryPolicy.ContinueAttempt), new(new("tests", "1"), new("tests/binding"), DocumentOrigin.Generated));
        public TimeSpan Timeout => TimeSpan.FromSeconds(5);
        public InteractionAuthorityScope Scope { get; } = new("usage", "local");
        public List<OperationContext> Calls { get; } = [];
        public List<string> Actors { get; } = [];

        public SourceCommand<int, Status> Bind(IdentityContext? identity = null) =>
            this.BindSource(identity ?? Identity(), "tenant", "write", "meter",
                (int row) => row == 0 ? "read" : "amend", (actor, row) => { Actors.Add(actor); return row; });

        public ValueTask<AtomicProcessExecution<Status>> ExecuteAsync(OperationContext context, int input)
        {
            Calls.Add(context);
            var plan = ProcessStaticCompiler.Compile(Document, new ProcessDefinitionValidationContext()).Plan!;
            var id = new ProcessContinuationIdentity(new("test"), new("run"));
            var initial = ProcessReferenceInterpreter.Create(plan, id, PortableValue.Concrete(Number, ObservationValue.FromObject(input)));
            var decision = ProcessReferenceInterpreter.Activate(plan, initial,
                new(new("activate"), ProcessActivationCause.Start, context.UtcNow,
                    new(Scope, new("trace"), new(InteractionDurabilityDemand.Durable,
                        InteractionVisibilityDemand.AfterOriginCommit), Document.Metadata.Provenance)), this);
            var evidence = new EphemeralProcessEvidence(Document.Reference, id,
                ImmutableDictionary<ExecutionNodeId, ProcessOperationResult>.Empty, null);
            return ValueTask.FromResult(new AtomicProcessExecution<Status>(new(decision, evidence)));
        }

        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation) => throw new NotSupportedException();
        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation) => throw new NotSupportedException();
        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution) => throw new NotSupportedException();
    }

    static IProcessPublication<int> Publication(Echo command) =>
        command.Bind().AsPublication([Status.Replay, Status.Applied], [Status.Conflict]);

    [Fact]
    public async Task StandaloneCommandUsesWorkerGrantAndTrustedActorWithNewAttributionPerInvocation()
    {
        var echo = new Echo();
        var command = echo.Bind();
        using var cancellation = new CancellationTokenSource();
        Assert.Equal(Status.Applied, (await command.ExecuteAsync("job", 0, cancellation.Token)).RequireResult());
        Assert.Equal(Status.Replay, (await command.ExecuteAsync("job", 1, cancellation.Token)).RequireResult());
        Assert.All(echo.Calls, c =>
        {
            Assert.Equal(Worker, c.GetIdentityContextOrDefault()!.Actor);
            Assert.Equal(cancellation.Token, c.CancellationToken);
        });
        var first = echo.Calls[0].GetAuditAttribution()!;
        Assert.Equal(("job", "meter", "read"), (first.Actor, first.Source, first.Operation));
        Assert.Equal("amend", echo.Calls[1].GetAuditAttribution()!.Operation);
        Assert.NotEqual(first.ChangeId, echo.Calls[1].GetAuditAttribution()!.ChangeId);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command.ExecuteAsync("job", 0, cancellation.Token).AsTask());
        Assert.Equal(2, echo.Calls.Count);
    }

    [Fact]
    public async Task AuditActorCannotLendAuthorityToTheWorker()
    {
        var echo = new Echo();
        var identity = Identity();
        foreach (var denied in new[] { Identity("read"), Identity(expires: DateTimeOffset.UnixEpoch),
            identity with { Actor = new("other", PrincipalKind.ServiceAccount) },
            identity with { Subject = Worker },
            identity with { Grants = [identity.Grants[0] with { Scope = Local with { PartitionKey = "other" } }] } })
        {
            var command = echo.Bind(denied);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => command.ExecuteAsync(Worker.Id, 0).AsTask());
        }
        Assert.Empty(echo.Actors);
        Assert.Empty(echo.Calls);
    }

    [Fact]
    public void OutcomeTableMustBeCompleteAndUnambiguous()
    {
        var command = new Echo().Bind();
        Assert.Throws<ArgumentException>(() => command.AsPublication([Status.Applied], [Status.Conflict]));
        Assert.Throws<ArgumentException>(() => command.AsPublication([Status.Applied, Status.Replay], [Status.Replay]));
        Assert.Throws<ArgumentException>(() => command.AsPublication([Status.Applied, Status.Replay], [(Status)42]));
        using var http = Client(new Source());
        Assert.Throws<ArgumentException>(() => new HttpCursorIngestion<Page, int>(Address with { Destination = "other" },
            http, "/samples", "v1", p => p.Rows, p => p.Next, Publication(new Echo()), new InMemoryIngestionLedger()));
    }

    [Fact]
    public async Task PublishedAndReplayedCommandsAdvanceButARejectedPageTakesTheFailureEdge()
    {
        var echo = new Echo();
        var ledger = new InMemoryIngestionLedger();
        using var http = Client(new Source(new Page([0, 1], "a"), new Page([1, 2, 0], "b")));
        var host = new HttpCursorIngestion<Page, int>(Address, http, "/samples", "v1",
            p => p.Rows, p => p.Next, Publication(echo), ledger);
        Assert.Equal(2, await host.PollAsync());
        var prior = await ledger.ReadAsync(Address, default);
        Assert.Equal(1, prior!.Revision);
        var refusal = await Assert.ThrowsAsync<IngestionRejectedException>(() => host.PollAsync());
        Assert.Equal(PublicationDecision.Rejected, refusal.Decision);
        Assert.Equal(prior, await ledger.ReadAsync(Address, default));
        Assert.Equal(["site", "site", "site", "site"], echo.Actors);
        Assert.All(echo.Calls, c => Assert.Equal("site", c.GetAuditAttribution()!.Actor));
    }

    [Fact]
    public void CompiledPublicationRoundTripsAndRequiresTheExactTargetDocument()
    {
        using var http = Client(new Source());
        var echo = new Echo();
        var command = echo.Bind();
        IntegrationCompilation Compile(IProcessPublication<int> publisher) =>
            new HttpCursorIngestion<Page, int>(Address, http, "/samples", "v1",
                p => p.Rows, p => p.Next, publisher, new InMemoryIngestionLedger()).Compile(null);
        var compilation = Compile(Publication(echo));
        var docs = compilation.Documents.Select(d => ExecutionDefinitionJsonSerializer.Deserialize(
            ExecutionDefinitionJsonSerializer.Serialize(d))).ToArray();
        var ingestion = docs.Single(d => d.Kind == IngestionDefinitionDocuments.SeparateLedgerKind);
        var target = ingestion.GetDefinition<IngestionDefinition>().PublicationTarget!;
        Assert.Equal(command.Document.Reference, target.Process);
        Assert.Equal<string>(["Applied", "Replay"], target.Accepted);
        Assert.Equal<string>(["Conflict"], target.Rejected);
        Assert.Equal(ingestion.Reference, Compile(command.AsPublication([Status.Applied, Status.Replay], [Status.Conflict]))
            .Documents.Single(d => d.Kind == ingestion.Kind).Reference);
        Assert.NotEqual(ingestion.Reference, Compile(command.AsPublication([Status.Applied], [Status.Replay, Status.Conflict]))
            .Documents.Single(d => d.Kind == ingestion.Kind).Reference);
        Assert.True(InteractionContractCatalog.TryCreate(docs.Where(d => d.Kind == InteractionContractDocuments.Kind),
            out var contracts).IsValid);
        Assert.True(ExecutionDefinitionDocumentCatalog.TryCreate(docs, out var catalog).IsValid);
        Assert.True(IngestionProviderBindingDocuments.Inspect(compilation.Binding!, catalog!, contracts!, out _).IsValid);
        Assert.True(ExecutionDefinitionDocumentCatalog.TryCreate(docs.Where(d => d.Reference != target.Process), out var missing).IsValid);
        Assert.False(IngestionProviderBindingDocuments.Inspect(compilation.Binding!, missing!, contracts!, out _).IsValid);
    }
}
