using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Execution;
using Cohesive.Adapters.AspNet.Services;
using Cohesive.Processes.Authoring;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Cohesive.Api;
using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;

namespace Cohesive.Tests.Api;

public sealed class ServiceEphemeralProcessTests
{
    static readonly ExecutionProvenance Provenance = new(new("tests"), new("tests/services/ephemeral"), DocumentOrigin.Generated);
    static readonly ValueContract Text = new(new ScalarTypeRef(ScalarTypeKind.String));

    [JsonConverter(typeof(JsonStringEnumConverter<Status>))]
    public enum Status { Submitted, Cancelled }
    public sealed record Response(Status Status);

    [Fact]
    public async Task Typed_execution_preserves_wire_output_repeated_identity_and_denial_evidence()
    {
        var process = ProcessAuthoring.Create<Response, Response>(
            new(new("enum-echo"), new("1"), new("return"), ProcessRecoveryPolicy.ContinueAttempt, Provenance),
            builder => builder.Return(new("return"), builder.Input.Value));
        var hosted = Service.Define(new("notes"), new("1"), Provenance)
            .Require(new("notes.read")).Operation("echo").Run(process, _ => { })
            .Build("notes", TimeSpan.FromSeconds(2), new IdentityServiceInvocationAuthorization("tenant", new("Tenant")));
        var identity = new ProcessContinuationIdentity(new("instance/echo"), new("attempt/1"));
        var input = new Response(Status.Cancelled);
        var raw = await hosted.Runtime.ExecuteProcessAsync(Context(), "echo", identity, ObservationValue.FromObject(input));
        var payload = Assert.IsType<ObservationValue>(raw.Outcome!.Decision.State.Terminal.Detail!.Value!.Value);
        Assert.Equal("Cancelled", payload.GetProperty("Status").GetRequiredString());
        Assert.Throws<JsonException>(() => raw.Outcome.Decision.State.Terminal.RequireOutput<int>());
        var typed = await hosted.ExecuteAsync(Context(), identity, input);
        Assert.Equal(raw.Kind, typed.Response.Kind);
        Assert.Equal(raw.Outcome.Decision.State.Terminal.Detail, typed.Response.Outcome!.Decision.State.Terminal.Detail);
        Assert.Equal(input, typed.RequireResult());
        Assert.Equal(input, (await hosted.ExecuteAsync(Context(), identity, input)).RequireResult());
        var denied = await hosted.ExecuteAsync(OperationContext.Create(), identity, input);
        Assert.Equal(ApiResultKind.Forbidden, denied.Response.Kind);
        Assert.NotEmpty(denied.Response.Diagnostics);
        Assert.Throws<InvalidOperationException>(() => denied.RequireResult());
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await hosted.ExecuteAsync(Context().WithCancellationToken(source.Token), identity, input));
    }

    [Fact]
    public void Missing_nonterminal_cancelled_and_incompatible_results_never_become_default_success()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Throws<InvalidOperationException>(() => ExecutionTerminalOutcome.None.RequireOutput<int>());
        Assert.Throws<OperationCanceledException>(() => new ExecutionTerminalOutcome(ExecutionTerminalOutcomeKind.Cancelled, now).RequireOutput<int>());
        Assert.Throws<InvalidOperationException>(() => new ExecutionTerminalOutcome(ExecutionTerminalOutcomeKind.Completed, now).RequireOutput<int>());
        Assert.Throws<InvalidOperationException>(() => new ExecutionTerminalOutcome(ExecutionTerminalOutcomeKind.Completed, now,
            ExecutionStatusValue.Redacted(Text)).RequireOutput<string>());
        var malformed = new ExecutionTerminalOutcome(ExecutionTerminalOutcomeKind.Completed, now,
            ExecutionStatusValue.Disclose(PortableValue.Concrete(Text, ObservationValue.FromString("unexpected"))));
        Assert.Throws<JsonException>(() => malformed.RequireOutput<Response>());
        Assert.Throws<JsonException>(() => malformed.RequireOutput<Status>());
    }

    [Fact]
    public async Task Prepared_typed_host_maps_its_exact_process_and_operation()
    {
        var process = ProcessAuthoring.Create<string, string>(
            new(new("typed-echo"), new("1"), new("return"), ProcessRecoveryPolicy.ContinueAttempt, Provenance),
            builder => builder.Return(new("return"), builder.Input.Value));
        var hosted = Service.Define(new("notes"), new("1"), Provenance)
            .Require(new("notes.read")).Operation("echo").Run(process, _ => { })
            .Build("notes", TimeSpan.FromSeconds(2), new IdentityServiceInvocationAuthorization("tenant", new("Tenant")));
        Assert.Same(process, hosted.Process);
        Assert.Equal("echo", hosted.OperationId);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(Context());
        await using var app = builder.Build();
        app.MapServiceEphemeralProcess(hosted, route: "/echo",
            authorizationPolicyResolver: (_, requirement) => requirement.Id);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().Single();
        var http = new DefaultHttpContext { RequestServices = app.Services, TraceIdentifier = "typed/1" };
        var body = Encoding.UTF8.GetBytes("\"hello\"");
        http.Request.Method = "POST";
        http.Request.ContentType = "application/json";
        http.Request.ContentLength = body.Length;
        http.Request.Body = new MemoryStream(body);
        http.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(http);
        Assert.Equal(200, http.Response.StatusCode);
        http.Response.Body.Position = 0;
        Assert.Equal("\"hello\"", await new StreamReader(http.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public void FluentPolicyIsByteEquivalentToDirectIrAndRoundTrips()
    {
        var plan = Plan();
        var document = Declare(plan);
        var direct = ServiceDefinitionDocuments.Create(new("notes"), new("1"),
            new([new ServiceProcessOperation("echo", plan.DefinitionReference, [new("notes.read")],
                new(ProcessExecutionLifetime.Ephemeral, ServiceProcessCompletion.Terminal, TimeSpan.FromSeconds(2)))]), Provenance);
        Assert.Equal(ExecutionDefinitionFingerprinter.GetNormalizedSemanticBytes(direct),
            ExecutionDefinitionFingerprinter.GetNormalizedSemanticBytes(document));
        Assert.Equal(direct.Metadata.Fingerprint, document.Metadata.Fingerprint);
        Assert.True(ExecutionDefinitionJsonSerializer.TryDeserialize(ExecutionDefinitionJsonSerializer.Serialize(document), out var restored).IsValid);
        Assert.True(ServiceDefinitionDocuments.ValidateAndProject(restored!, out var definition).IsValid);
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.IsType<ServiceProcessOperation>(Assert.Single(definition!.Operations)).Execution!.Timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FluentResultReadDerivesProcessIdentityWithoutInheritingWritePermission(bool classified)
    {
        var process = ProcessAuthoring.Project<string, string>(Plan().Document);
        var classifier = classified ? HostedQuery<string, ServiceResultClassification>.Create(new("classify"), new("1"),
            new("tests.classify", "1"), "v1", Provenance,
            evaluationSemantics: HostedQueryEvaluationSemantics.DeterministicComputation) : null;
        var document = Service.Define(new("notes"), new("1"), Provenance)
            .Operation("write").Require(new("notes.write")).Run(process).ReturnAfterDurableAdmission()
            .Operation("result").Require(new("notes.read")).ReadResultOf(process, classifier).Build();
        var direct = ServiceDefinitionDocuments.Create(new("notes"), new("1"), new([
            new ServiceProcessOperation("write", process.Reference, [new("notes.write")],
                new(ProcessExecutionLifetime.Durable, ServiceProcessCompletion.Admission)),
            new ServiceProcessResultOperation("result", process.Reference, [new("notes.read")], classifier?.Reference)]), Provenance);
        Assert.Equal(ExecutionDefinitionFingerprinter.GetNormalizedSemanticBytes(direct),
            ExecutionDefinitionFingerprinter.GetNormalizedSemanticBytes(document));
        Assert.Equal(direct.Metadata.Fingerprint, document.Metadata.Fingerprint);
        if (classifier is not null)
        {
            var fromDocument = Service.Define(new("notes"), new("1"), Provenance)
                .Operation("write").Require(new("notes.write")).Run(process.Document).ReturnAfterDurableAdmission()
                .Operation("result").Require(new("notes.read")).ReadResultOf(process.Document, classifier).Build();
            Assert.Equal(document.Metadata.Fingerprint, fromDocument.Metadata.Fingerprint);
        }
        Assert.Throws<InvalidOperationException>(() => Service.Define(new("notes"), new("1"), Provenance)
            .Operation("ambiguous").Run(process).ReadResultOf(process));
    }

    [Fact]
    public async Task AdmissionAndExactInputPrecedeHostResolutionAndOutputIsInferred()
    {
        var plan = Plan();
        var resolutions = 0;
        var runtime = new ServiceRuntime(Declare(plan), [new ServiceEphemeralProcessBinding("echo", plan, "notes", (_, invocation) =>
        {
            resolutions++;
            Assert.Equal("alice", invocation.Authorization.Actor);
            Assert.Equal("tenant-a", invocation.Authorization.AuthorityScope.Tenant);
            return new NoOperationsHost();
        })], new IdentityServiceInvocationAuthorization("tenant", new("Tenant")));
        var identity = new ProcessContinuationIdentity(new("instance/echo"), new("attempt/1"));
        var denied = await runtime.ExecuteProcessAsync(OperationContext.Create(), "echo", identity, ObservationValue.FromString("private"));
        Assert.Equal(ApiResultKind.Forbidden, denied.Kind);
        Assert.Equal(0, resolutions);
        var invalid = await runtime.ExecuteProcessAsync(Context(), "echo", identity, ObservationValue.FromBool(true));
        Assert.Equal(ApiResultKind.ValidationFailed, invalid.Kind);
        Assert.Equal(0, resolutions);
        var success = await runtime.ExecuteProcessAsync(Context(), "echo", identity, ObservationValue.FromString("private"));
        Assert.Equal(ApiResultKind.Success, success.Kind);
        Assert.Equal(1, resolutions);
        Assert.Equal(PortableValue.Concrete(Text, ObservationValue.FromString("private")), success.Outcome!.Decision.State.Terminal.Detail?.Value);
        Assert.DoesNotContain("private", ExecutionTraceJsonSerializer.Serialize(success.Trace));
    }

    [Theory]
    [InlineData(ApiResultKind.Success)]
    [InlineData(ApiResultKind.ValidationFailed)]
    [InlineData(ApiResultKind.NotFound)]
    [InlineData(ApiResultKind.PreconditionFailed)]
    [InlineData(ApiResultKind.Conflict)]
    [InlineData(ApiResultKind.DomainError)]
    public async Task DeclaredClassifierUsesOnlyAuthorizedSuccessfulPublicOutput(ApiResultKind kind)
    {
        var plan = Plan();
        var classifier = HostedQuery<string, ServiceResultClassification>.Create(new("classify"), new("1"),
            new("tests.classify", "1"), "v1", Provenance,
            evaluationSemantics: HostedQueryEvaluationSemantics.DeterministicComputation);
        var document = Service.Define(new("notes"), new("1"), Provenance)
            .Operation("echo").Run(plan).Require(new("notes.read"))
            .ExecuteEphemerally(TimeSpan.FromSeconds(2), classifier).Build();
        var direct = ServiceDefinitionDocuments.Create(new("notes"), new("1"), new([
            new ServiceProcessOperation("echo", plan.DefinitionReference, [new("notes.read")],
                new(ProcessExecutionLifetime.Ephemeral, ServiceProcessCompletion.Terminal, TimeSpan.FromSeconds(2)),
                classifier.Reference)]), Provenance);
        Assert.Equal(ExecutionDefinitionFingerprinter.GetNormalizedSemanticBytes(direct),
            ExecutionDefinitionFingerprinter.GetNormalizedSemanticBytes(document));
        Assert.True(ExecutionDefinitionJsonSerializer.TryDeserialize(ExecutionDefinitionJsonSerializer.Serialize(document), out var restored).IsValid);
        Assert.True(ServiceDefinitionDocuments.ValidateAndProject(restored!, out var definition).IsValid);
        Assert.Equal(classifier.Reference, Assert.IsType<ServiceProcessOperation>(Assert.Single(definition!.Operations)).ResultClassifier);
        var typed = ProcessAuthoring.Project<string, string>(plan.Document);
        var fromTyped = Service.Define(new("notes"), new("1"), Provenance)
            .Operation("echo").Run(typed).Require(new("notes.read"))
            .ExecuteEphemerally(TimeSpan.FromSeconds(2), classifier).Build();
        var fromDocument = Service.Define(new("notes"), new("1"), Provenance)
            .Operation("echo").Run(plan.Document).Require(new("notes.read"))
            .ExecuteEphemerally(TimeSpan.FromSeconds(2), classifier).Build();
        Assert.Equal(document.Metadata.Fingerprint, fromTyped.Metadata.Fingerprint);
        Assert.Equal(document.Metadata.Fingerprint, fromDocument.Metadata.Fingerprint);
        var calls = 0;
        var binding = DeterministicHostedQueryBinding.Create(classifier, classifier.Implementation, (value, _, _) =>
        {
            calls++;
            Assert.Equal("public-output", value);
            return new ServiceResultClassification(kind, kind == ApiResultKind.Success ? []
                : [new("notes.rejected", DiagnosticSeverity.Error, "Selected public rejection.")]);
        });
        var runtime = new ServiceRuntime(document,
            [new ServiceEphemeralProcessBinding("echo", plan, "notes", (_, _) => new NoOperationsHost(), binding)],
            new IdentityServiceInvocationAuthorization("tenant", new("Tenant")));
        var identity = new ProcessContinuationIdentity(new("instance/classify"), new("attempt/1"));
        Assert.Equal(ApiResultKind.Forbidden, (await runtime.ExecuteProcessAsync(OperationContext.Create(), "echo", identity,
            ObservationValue.FromString("public-output"))).Kind);
        Assert.Equal(ApiResultKind.ValidationFailed, (await runtime.ExecuteProcessAsync(Context(), "echo", identity,
            ObservationValue.FromBool(true))).Kind);
        Assert.Equal(0, calls);
        var result = await runtime.ExecuteProcessAsync(Context(), "echo", identity, ObservationValue.FromString("public-output"));
        Assert.Equal(kind, result.Kind);
        Assert.Equal(1, calls);
        if (kind == ApiResultKind.Success) Assert.NotNull(result.Outcome);
        else
        {
            Assert.Null(result.Outcome);
            Assert.Equal("notes.rejected", Assert.Single(result.Diagnostics).Code);
        }
        Assert.Throws<ServiceBindingValidationException>(() => new ServiceRuntime(document,
            [new ServiceEphemeralProcessBinding("echo", plan, "notes", (_, _) => new NoOperationsHost())],
            new IdentityServiceInvocationAuthorization("tenant", new("Tenant"))));
        Assert.Throws<ArgumentException>(() => new ServiceProcessOperation("echo", plan.DefinitionReference,
            execution: new(ProcessExecutionLifetime.Durable, ServiceProcessCompletion.Admission), resultClassifier: classifier.Reference));
        var otherInput = HostedQuery<bool, ServiceResultClassification>.Create(new("classify-other"), new("1"),
            new("tests.classify-other", "1"), "v1", Provenance,
            evaluationSemantics: HostedQueryEvaluationSemantics.DeterministicComputation);
        Assert.Throws<ArgumentException>(() => Service.Define(new("notes"), new("1"), Provenance)
            .Operation("echo").Run(plan).ExecuteEphemerally(TimeSpan.FromSeconds(2), otherInput));
    }

    [Fact]
    public void BindingsAndNativeStartProjectionRejectIncompatibleCompletion()
    {
        var plan = Plan();
        var ephemeral = Declare(plan);
        var authorization = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"));
        var mismatch = Assert.Throws<ServiceBindingValidationException>(() => new ServiceRuntime(ephemeral,
            [new ServiceProcessBinding("echo", plan, "notes", (_, _, _) => throw new InvalidOperationException())], authorization));
        Assert.Equal("services.binding.executionUnsupported", Assert.Single(mismatch.Validation.Diagnostics).Code);
        Assert.Throws<ServiceBindingValidationException>(() => ServiceApiProjection.ProjectProcessInput<string>(ephemeral, "echo"));
        var durable = Service.Define(new("notes"), new("1"), Provenance).Operation("echo").Run(plan).ReturnAfterDurableAdmission().Build();
        Assert.Throws<ServiceBindingValidationException>(() => new ServiceRuntime(durable,
            [new ServiceEphemeralProcessBinding("echo", plan, "notes", (_, _) => new NoOperationsHost())], authorization));
    }

    [Fact]
    public void InvalidBudgetsAndEphemeralAdmissionCannotBeDeclared()
    {
        Assert.Throws<ArgumentException>(() => new ServiceProcessExecution(ProcessExecutionLifetime.Ephemeral, ServiceProcessCompletion.Admission));
        Assert.Throws<ArgumentException>(() => new ServiceProcessExecution(ProcessExecutionLifetime.Ephemeral, ServiceProcessCompletion.Terminal));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceProcessExecution(ProcessExecutionLifetime.Ephemeral, ServiceProcessCompletion.Terminal, TimeSpan.Zero));
        Assert.Throws<InvalidOperationException>(() => Service.Define(new("notes"), new("1"), Provenance).Operation("echo").ExecuteEphemerally(TimeSpan.FromSeconds(1)));
    }

    [Theory]
    [InlineData(false, 200, false, true)]
    [InlineData(true, 500, false, true)]
    [InlineData(false, 200, true, true)]
    [InlineData(true, 500, true, true)]
    [InlineData(false, 403, false, false)]
    [InlineData(false, 403, true, false)]
    [InlineData(false, 404, true, true, ApiResultKind.NotFound)]
    [InlineData(false, 412, true, true, ApiResultKind.PreconditionFailed)]
    [InlineData(false, 422, true, true, ApiResultKind.DomainError)]
    [InlineData(true, 500, true, true, ApiResultKind.NotFound)]
    [InlineData(false, 403, true, false, ApiResultKind.NotFound)]
    public async Task HttpTerminalProjectionIsDeferredAndNeverExposesInternalFailure(bool failHost, int expectedStatus,
        bool mapped, bool authorized, ApiResultKind? classification = null)
    {
        var query = new ExecutionDefinitionReference(new("query"), new("1"),
            new(ExecutionDefinitionFingerprinter.Algorithm, ExecutionDefinitionFingerprinter.Canonicalization, new string('a', 64)));
        var process = ProcessAuthoring.Create<string, string>(
            new(new("http-echo"), new("1"), new("query"), ProcessRecoveryPolicy.ContinueAttempt,
                new(new("process-importer"), new("tests/processes/http-echo"), DocumentOrigin.Generated)), builder =>
            {
                var output = builder.Output<string>(new("output"), Text);
                builder.EvaluateRelation(new("query"), query, builder.Input.Value,
                    builder.Continuation(builder.Edge(new("next"), new("return")), output));
                builder.Return(new("return"), output.Value);
            });
        var plan = process.Compile(new(definitions: [new(query, ProcessDefinitionLinkKind.RelationQuery, Text, Text)])).Plan!;
        var classifier = classification is null ? null : HostedQuery<string, ServiceResultClassification>.Create(
            new("http/classify"), new("1"), new("tests.http-classify", "1"), "v1", Provenance,
            evaluationSemantics: HostedQueryEvaluationSemantics.DeterministicComputation);
        var classifications = 0;
        var classifierBinding = classifier is null ? null : DeterministicHostedQueryBinding.Create(classifier,
            classifier.Implementation, (_, _, _) =>
            {
                classifications++;
                return new ServiceResultClassification(classification!.Value,
                    [new("notes.public-rejection", DiagnosticSeverity.Error, "Public business rejection.")]);
            });
        var document = classifier is null ? Declare(plan) : Service.Define(new("notes"), new("1"), Provenance)
            .Require(new("notes.read")).Operation("echo").Run(plan)
            .ExecuteEphemerally(TimeSpan.FromSeconds(2), classifier).Build();
        var resolutions = 0;
        var host = new EchoHost(failHost);
        var runtime = new ServiceRuntime(document,
            [new ServiceEphemeralProcessBinding("echo", plan, "notes", (_, _) => host, classifierBinding)],
            new IdentityServiceInvocationAuthorization("tenant", new("Tenant")));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(authorized ? Context() : OperationContext.Create());
        await using var app = builder.Build();
        var projections = 0;
        if (mapped)
            app.MapServiceEphemeralProcess<EchoRequest, EchoResponse, string, string>(document,
                _ => { resolutions++; return runtime; }, "echo", process,
                new("POST", "/echo/{prefix}", [], new(typeof(EchoRequest))),
                (http, body) => $"{http.Request.RouteValues["prefix"]}{body.Text}",
                output => { projections++; return new(output); }, (_, requirement) => requirement.Id);
        else
            app.MapServiceEphemeralProcess(document, _ => { resolutions++; return runtime; }, "echo", process,
                new("POST", "/echo", [], new(typeof(string))), (_, requirement) => requirement.Id);
        Assert.Equal(0, resolutions);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().Single();
        var http = new DefaultHttpContext { RequestServices = app.Services, TraceIdentifier = "invocation/1" };
        var bytes = Encoding.UTF8.GetBytes(mapped ? "{\"text\":\"hello\"}" : "\"hello\"");
        http.Request.RouteValues["prefix"] = "route/";
        http.Request.Method = "POST";
        http.Request.ContentType = "application/json";
        http.Request.ContentLength = bytes.Length;
        http.Request.Body = new MemoryStream(bytes);
        http.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(http);
        Assert.Equal(expectedStatus, http.Response.StatusCode);
        Assert.Equal(1, resolutions);
        Assert.Equal(authorized ? 1 : 0, host.Calls);
        var body = Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        Assert.DoesNotContain("private-backend", body);
        if (!authorized) Assert.Contains("services.authorization.denied", body);
        else if (failHost) Assert.Contains("services.process.incomplete", body);
        else if (classification is not null) Assert.Contains("notes.public-rejection", body);
        else Assert.Equal(mapped ? "{\"text\":\"route/hello\"}" : "\"hello\"", body);
        Assert.Equal(classification is not null && authorized && !failHost ? 1 : 0, classifications);
        Assert.Equal(mapped && authorized && !failHost && classification is null ? 1 : 0, projections);
    }

    public sealed record EchoRequest(string Text);
    public sealed record EchoResponse(string Text);

    [Fact]
    public void MediumProjectionRetainsDeclaredIdentityAndRejectsMismatchedBodyOrProcess()
    {
        var process = ProcessAuthoring.Project<string, string>(Plan().Document);
        var declaration = Declare(Plan());
        var direct = ServiceApiProjection.ProjectEphemeralProcess(declaration, "echo", process);
        var mapped = ServiceApiProjection.ProjectEphemeralProcess<EchoRequest, EchoResponse, string, string>(
            declaration, "echo", process, new("POST", "/echo", [], new(typeof(EchoRequest))));
        Assert.Equal(direct.Operation.Id, mapped.Operation.Id);
        Assert.Equal(typeof(EchoResponse), mapped.Operation.Results.Single(result => result.IsPrimary).BodyType);
        Assert.Throws<ArgumentException>(() =>
            ServiceApiProjection.ProjectEphemeralProcess<EchoRequest, EchoResponse, string, string>(
                declaration, "echo", process, new("POST", "/echo", [], new(typeof(string)))));
        var durable = Service.Define(new("notes"), new("1"), Provenance)
            .Operation("echo").Run(process).ReturnAfterDurableAdmission().Build();
        Assert.Throws<ArgumentException>(() =>
            ServiceApiProjection.ProjectEphemeralProcess<EchoRequest, EchoResponse, string, string>(durable, "echo", process));
    }

    sealed class EchoHost(bool fail) : IAsyncProcessReferenceHost
    {
        public int Calls { get; private set; }
        public ValueTask<ProcessOperationResult> EvaluateRelationAsync(OperationContext context, ProcessRelationEvaluation evaluation)
        {
            Calls++;
            Assert.Equal("alice", evaluation.StartContext?.Authorization.Actor);
            Assert.Equal("tenant-a", evaluation.StartContext?.Authorization.AuthorityScope.Tenant);
            Assert.Equal(evaluation.Continuation.ProcessInstanceId, evaluation.StartContext!.ProcessInstanceId);
            Assert.Equal(Provenance, evaluation.StartContext.Provenance);
            if (fail) throw new IOException("private-backend");
            return ValueTask.FromResult(ProcessOperationResult.Completed(evaluation.Input));
        }
        public ValueTask<ProcessOperationResult> InvokeTransitionAsync(OperationContext context, ProcessTransitionInvocation invocation) => throw new InvalidOperationException();
        public ValueTask<ProcessSignalTargetResult> ResolveSignalTargetAsync(OperationContext context, ProcessSignalTargetResolution resolution) => throw new InvalidOperationException();
    }

    static ExecutionDefinitionDocument Declare(CompiledProcessPlan plan) => Service.Define(new("notes"), new("1"), Provenance)
        .Require(new("notes.read"))
        .Operation("echo").Run(plan).ExecuteEphemerally(TimeSpan.FromSeconds(2))
        .Build();

    static CompiledProcessPlan Plan()
    {
        var document = ProcessDefinitionDocuments.Create(new("echo"), new("1"),
            new(Text, Text, new("return"), [new ReturnProcessNode(new("return"), Expr.BoundValue(ProcessBindingIds.Input))],
                ProcessRecoveryPolicy.ContinueAttempt), Provenance);
        return ProcessStaticCompiler.Compile(document, new()).Plan!;
    }

    static OperationContext Context()
    {
        var actor = new PrincipalRef("alice", PrincipalKind.User);
        var scope = new ScopeRef("tenant-a", "tenant", PartitionKey: "shared");
        return OperationContext.Create().WithIdentityContext(new IdentityContext(actor,
            EffectiveScope: new([scope], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: [new(actor, scope, ["notes.read"], "tests")]));
    }

    sealed class NoOperationsHost : IAsyncProcessReferenceHost
    {
        public ValueTask<ProcessOperationResult> InvokeTransitionAsync(OperationContext context, ProcessTransitionInvocation invocation) => throw new InvalidOperationException();
        public ValueTask<ProcessOperationResult> EvaluateRelationAsync(OperationContext context, ProcessRelationEvaluation evaluation) => throw new InvalidOperationException();
        public ValueTask<ProcessSignalTargetResult> ResolveSignalTargetAsync(OperationContext context, ProcessSignalTargetResolution resolution) => throw new InvalidOperationException();
    }
}
