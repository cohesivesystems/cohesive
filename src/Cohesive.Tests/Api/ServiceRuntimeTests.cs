using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Cohesive.Adapters.AspNet.Services;
using Cohesive.Api;
using Cohesive.Api.Services;
using Cohesive.Api.Execution.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.IR;

namespace Cohesive.Tests.Api;

[Collection(Cohesive.Tests.Observability.OperationTelemetryEmitterTestCollection.Name)]
public sealed class ServiceRuntimeTests
{
    [Fact]
    public async Task Transition_catalog_validation_precedes_route_registration()
    {
        var fixture = await Fixture.Create();
        var good = fixture.Runtime.Project<Note.ReviseInput, bool>("revise", new("POST", "/notes/{id}/revise",
            [new("id", HttpParameterSource.Route, typeof(string)),
             new("X-Expected-Concurrency-Token", HttpParameterSource.Header, typeof(string))], new(typeof(Note.ReviseInput))));
        Assert.Contains(good.Operation.Results, r => r.Kind == ApiResultKind.UnsupportedMediaType);
        var withoutBody = good.WithHttp(new("GET", "/notes/{id}", good.Operation.Http!.Parameters, null));
        Assert.DoesNotContain(withoutBody.Operation.Results, r => r.Kind == ApiResultKind.UnsupportedMediaType);
        var unknown = new ApiOperation("unknown", ApiOperationKind.Command, typeof(Note.ReviseInput), typeof(bool))
            .WithHttp(new("POST", "/notes/{id}/unknown", good.Operation.Http!.Parameters, new(typeof(Note.ReviseInput))));
        await using var app = WebApplication.CreateSlimBuilder().Build();
        Assert.Throws<ArgumentException>(() => app.MapServiceTransitions<Note.ReviseInput, bool>(fixture.Runtime,
            new ApiDefinition([good.Operation, unknown]), authorizationPolicyResolver: (_, requirement) => requirement.Id));
        Assert.Empty(((IEndpointRouteBuilder)app).DataSources);
        var unsupported = fixture.Runtime.Project<Note.ReviseInput, bool>("revise",
            new("POST", "/notes/{id}/revise", parameters: [], new(typeof(Note.ReviseInput))));
        Assert.Throws<ArgumentException>(() => app.MapServiceTransitions<Note.ReviseInput, bool>(fixture.Runtime,
            new ApiDefinition([unsupported.Operation]), authorizationPolicyResolver: (_, requirement) => requirement.Id));
        Assert.Empty(((IEndpointRouteBuilder)app).DataSources);
    }

    [Fact]
    public async Task Inspection_projection_validates_input_and_links_invocation_identity()
    {
        var fixture = await Fixture.Create();
        var entity = fixture.Repository.EntityDefinition.StateShape.QualifiedId;
        var binding = new HttpBinding("POST", "/notes/{id}/actions",
            [new("id", HttpParameterSource.Route, typeof(string))], new(typeof(ServiceTransitionInspection<Note.ReviseInput>)));
        var projection = fixture.Runtime.ProjectTransitionInspection<Note.ReviseInput>(entity, binding);
        Assert.Equal(typeof(ServiceTransitionAction[]), projection.Operation.ResponseType);
        Assert.Contains("/entity/", projection.Operation.Id.Value);
        Assert.DoesNotContain("/operation/", projection.Operation.Id.Value);
        Assert.Throws<ArgumentException>(() => fixture.Runtime.ProjectTransitionInspection<string>(entity, binding));
        Assert.Throws<ArgumentException>(() => fixture.Runtime.ProjectTransitionInspection<Note.ReviseInput>(entity,
            new HttpBinding("POST", "/notes/{id}/actions", binding.Parameters, new(typeof(Note.ReviseInput)))));
        var available = Assert.Single(await fixture.Runtime.InspectTransitionsAsync(OperationContext.Create(), entity, "note-1"));
        var action = fixture.Runtime.ProjectTransitionAction(available);
        Assert.Equal(fixture.Runtime.Project<Note.ReviseInput, bool>("revise").Operation.Id.Value, action.ApiOperationId);
        Assert.Equal(fixture.Initial.ConcurrencyToken.Value, action.ConcurrencyToken);
    }

    [Theory]
    [InlineData("{}", true, 200, "RequiresInput")]
    [InlineData("{\"Inputs\":{\"revise\":{\"Text\":\"after\"}}}", true, 200, "Permitted")]
    [InlineData("{\"Inputs\":{\"unknown\":{\"Text\":\"after\"}}}", true, 400, null)]
    [InlineData("{}", false, 200, null)]
    [InlineData("{", true, 400, "http.invalidJson")]
    [InlineData("plain", true, 415, "http.unsupportedMediaType")]
    public async Task Http_inspection_is_typed_authorized_and_never_writes(string body, bool authorized, int status, string? kind)
    {
        var fixture = await Fixture.Create();
        fixture.Authority.AllowAdmission = authorized;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(OperationContext.Create());
        await using var app = builder.Build();
        app.MapServiceTransitionInspection<Note.ReviseInput>(fixture.Runtime,
            fixture.Repository.EntityDefinition.StateShape.QualifiedId, "/notes/{id}/actions");
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).Single();
        var bytes = Encoding.UTF8.GetBytes(body);
        var http = new DefaultHttpContext { RequestServices = app.Services };
        http.Request.Method = "POST";
        http.Request.ContentType = body == "plain" ? "text/plain" : "application/json";
        http.Request.ContentLength = bytes.Length;
        http.Request.Body = new MemoryStream(bytes);
        http.Request.RouteValues["id"] = "note-1";
        http.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(http);
        Assert.Equal(status, http.Response.StatusCode);
        Assert.Equal(0, fixture.Repository.Writes);
        http.Response.Body.Position = 0;
        using var json = await System.Text.Json.JsonDocument.ParseAsync(http.Response.Body);
        if (kind?.StartsWith("http.") == true)
            Assert.Equal(kind, json.RootElement.GetProperty("code").GetString());
        else if (kind is not null)
        {
            var action = Assert.Single(json.RootElement.EnumerateArray());
            Assert.Equal(kind, action.GetProperty("Kind").GetString());
            Assert.Equal(fixture.Initial.ConcurrencyToken.Value, action.GetProperty("ConcurrencyToken").GetString());
            Assert.False(action.TryGetProperty("Input", out _));
        }
        else if (!authorized) Assert.Equal(0, json.RootElement.GetArrayLength());
    }

    [Theory]
    [InlineData(long.MaxValue - 1, ServiceTransitionAvailabilityKind.Permitted)]
    [InlineData(long.MaxValue, ServiceTransitionAvailabilityKind.Indeterminate)]
    public async Task Inspection_prepares_candidate_without_writing_and_matches_invocation(
        long version, ServiceTransitionAvailabilityKind expected)
    {
        var fixture = await Fixture.Create(version);
        var inspected = Assert.Single(await fixture.Runtime.InspectTransitionsAsync(OperationContext.Create(),
            fixture.Repository.EntityDefinition.StateShape.QualifiedId, "note-1",
            new Dictionary<string, PortableValue> { ["revise"] = fixture.Input }));
        Assert.Equal(expected, inspected.Kind);
        Assert.Equal(TransitionDecisionKind.Applied, inspected.Decision);
        Assert.Equal(fixture.Initial.ConcurrencyToken, inspected.ConcurrencyToken);
        Assert.Equal(0, fixture.Repository.Writes);
        var retained = await fixture.Repository.Inner.TryGet(OperationContext.Create(), "note-1",
            EntityReadOptions.Full.WithPartitionKey("tenant-a"));
        Assert.Equal(version, retained!.Entity.Version);
        Assert.Equal(fixture.Initial.ConcurrencyToken, retained.ConcurrencyToken);
        Assert.Equal("before", retained.Entity.Observation.GetField("Text").GetString());

        var invoked = await fixture.Invoke();
        if (expected == ServiceTransitionAvailabilityKind.Permitted)
        {
            Assert.Equal(ApiResultKind.Success, invoked.Kind);
            Assert.Empty(inspected.Diagnostics);
        }
        else
        {
            Assert.Equal(ApiResultKind.InfrastructureError, invoked.Kind);
            var diagnostic = Assert.Single(inspected.Diagnostics);
            Assert.Equal("transition.state.versionOverflow", diagnostic.Code);
            Assert.Equal("/current/version", diagnostic.Location);
            Assert.Equal(Assert.Single(invoked.Diagnostics), diagnostic);
            Assert.Equal(0, fixture.Repository.Writes);
        }
    }

    [Fact]
    public async Task Inspection_allows_no_commit_decisions_at_version_limit()
    {
        var fixture = await Fixture.Create(version: long.MaxValue);
        var entity = fixture.Repository.EntityDefinition;
        var transition = TransitionAuthoring.Create<Note, Note.ReviseInput, bool>(entity.Shape,
            new("inspection.no-change"), new("1"), t => t
                .Return(new("result"), TransitionOutcomeDisposition.NoChange, true));
        var compiled = transition.Compile();
        Assert.True(compiled.IsSuccessful);
        var service = ServiceDefinitionDocuments.Create(new("inspection"), new("1"),
            new ServiceDefinition([new ServiceTransitionOperation("revise", entity.StateShape.QualifiedId,
                compiled.Plan!.DefinitionReference, [new("notes.revise")])]),
            new(new("tests"), new("tests/inspection"), DocumentOrigin.User));
        var runtime = new ServiceRuntime(service,
            [new ServiceTransitionBinding("revise", compiled.Plan, entity, _ => fixture.Repository)], fixture.Authority);
        var input = PortableValue.Concrete(transition.Definition.Input, ObservationValue.FromObject(new Note.ReviseInput("after")));
        var inspected = Assert.Single(await runtime.InspectTransitionsAsync(OperationContext.Create(),
            entity.StateShape.QualifiedId, "note-1", new Dictionary<string, PortableValue> { ["revise"] = input }));
        Assert.Equal(ServiceTransitionAvailabilityKind.Permitted, inspected.Kind);
        Assert.Equal(TransitionDecisionKind.NoChange, inspected.Decision);
        Assert.Empty(inspected.Diagnostics);
        var invoked = await runtime.InvokeAsync(OperationContext.Create(), "revise", "note-1",
            inspected.ConcurrencyToken, new("tests/inspection/no-change"), input);
        Assert.Equal(ApiResultKind.Success, invoked.Kind);
        Assert.Equal(inspected.ConcurrencyToken, invoked.ConcurrencyToken);
        Assert.Equal(0, fixture.Repository.Writes);
    }

    [Fact]
    public async Task Candidate_preparation_failure_returns_structured_service_error_without_write()
    {
        var fixture = await Fixture.Create(version: long.MaxValue);
        var result = await fixture.Invoke();
        Assert.Equal(ApiResultKind.InfrastructureError, result.Kind);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("transition.state.versionOverflow", diagnostic.Code);
        Assert.Equal("/current/version", diagnostic.Location);
        Assert.Equal(0, fixture.Repository.Writes);
        Assert.DoesNotContain(result.Trace.Events, item => item.Kind == "commitCompleted");
    }

    [Fact]
    public async Task DeclaredOperationLoadsOnceAndCommitsWithExactReviewedToken()
    {
        var fixture = await Fixture.Create();
        Assert.Equal(0, fixture.Resolutions);
        var result = await fixture.Invoke();
        Assert.Equal(ApiResultKind.Success, result.Kind);
        Assert.NotEqual(fixture.Initial.ConcurrencyToken, result.ConcurrencyToken);
        var retained = await fixture.Repository.Inner.TryGet(OperationContext.Create(), "note-1", EntityReadOptions.Full.WithPartitionKey("tenant-a"));
        Assert.Equal("after", retained!.Entity.Observation.GetField("Text").GetString());
        Assert.Equal(fixture.Initial.Entity.Version + 1, retained.Entity.Version);
        Assert.Equal(1, fixture.Repository.Reads);
        Assert.Equal(1, fixture.Repository.Writes);
        Assert.Equal(1, fixture.Authority.ResourceChecks);
        Assert.Equal(1, fixture.Resolutions);
        Assert.NotNull(result.Outcome);
        Assert.NotNull(result.TransitionTrace);
        Assert.Equal(new[] { "authorityAdmitted", "subjectLoaded", "resourceAuthorized", "transitionDecided", "commitCompleted" },
            result.Trace.Events.Select(e => e.Kind));
        Assert.Equal("notes", result.Trace.Definition.DefinitionId.Value);
        var traceJson = ExecutionTraceJsonSerializer.Serialize(result.Trace);
        Assert.DoesNotContain("tenant-a", traceJson);
        Assert.DoesNotContain("note-1", traceJson);
        Assert.DoesNotContain("after", traceJson);
    }

    [Fact]
    public async Task StaleInvocationRejectsBeforeDecisionOrCommit()
    {
        var fixture = await Fixture.Create();
        Assert.Equal(ApiResultKind.Success, (await fixture.Invoke()).Kind);
        var stale = await fixture.Invoke();
        Assert.Equal(ApiResultKind.Conflict, stale.Kind);
        Assert.Equal("services.concurrency.stale", Assert.Single(stale.Diagnostics).Code);
        Assert.Null(stale.Outcome);
        Assert.Null(stale.TransitionTrace);
        Assert.DoesNotContain(stale.Trace.Events, e => e.Kind == "commitCompleted");
        Assert.Equal("services.concurrency.stale", stale.Trace.Events[^1].Detail);
        Assert.Equal(1, fixture.Repository.Writes);
    }

    [Fact]
    public async Task DeniedAdmissionDoesNotResolveOrReadRepository()
    {
        var fixture = await Fixture.Create();
        fixture.Authority.AllowAdmission = false;
        var denied = await fixture.Invoke();
        Assert.Equal(ApiResultKind.Forbidden, denied.Kind);
        Assert.Equal(0, fixture.Resolutions);
        Assert.Equal(0, fixture.Repository.Reads);
        Assert.Equal(0, fixture.Repository.Writes);
    }

    [Fact]
    public async Task LogicalResourceAuthorizationIsIndependentOfPhysicalReadRouting()
    {
        var fixture = await Fixture.Create();
        fixture.Authority.AllowResource = false;
        var denied = await fixture.Invoke();
        Assert.Equal(ApiResultKind.Forbidden, denied.Kind);
        Assert.Equal("services.authorization.resourceDenied", Assert.Single(denied.Diagnostics).Code);
        Assert.Equal(1, fixture.Repository.Reads);
        Assert.Equal(0, fixture.Repository.Writes);
    }

    [Fact]
    public async Task PersistedDeclarationRoundTripsAndRejectsMissingOrInexactBindings()
    {
        var fixture = await Fixture.Create();
        var json = ExecutionDefinitionJsonSerializer.Serialize(fixture.Document);
        var read = ExecutionDefinitionJsonSerializer.TryDeserialize(json, out var restored);
        Assert.True(read.IsValid);
        Assert.True(ServiceDefinitionDocuments.ValidateAndProject(restored!, out var definition).IsValid);
        Assert.Equal("revise", Assert.Single(definition!.Operations).Id);
        Assert.Throws<ServiceBindingValidationException>(() => new ServiceRuntime(restored!, [], fixture.Authority));
        var wrong = new ServiceTransitionBinding("unknown", fixture.Plan, fixture.Repository.EntityDefinition, _ => fixture.Repository);
        Assert.Throws<ServiceBindingValidationException>(() => new ServiceRuntime(restored!, [wrong], fixture.Authority));
        Assert.Equal(0, fixture.Resolutions);
    }

    [Fact]
    public async Task TransitionOnlyExecutorRejectsOtherDeclaredOperationFamiliesBeforeResolvingInfrastructure()
    {
        var fixture = await Fixture.Create();
        var document = ServiceDefinitionDocuments.Create(new("notes"), new("v2"),
            new([new ServiceQueryOperation("revise", fixture.Plan.DefinitionReference, new("tenant"))]),
            fixture.Document.Metadata.Provenance);
        var binding = new ServiceTransitionBinding("revise", fixture.Plan, fixture.Repository.EntityDefinition, _ =>
            throw new InvalidOperationException("Unsupported operations must never resolve infrastructure."));
        var exception = Assert.Throws<ServiceBindingValidationException>(() =>
            new ServiceRuntime(document, [binding], fixture.Authority));
        Assert.Equal("services.binding.operationUnsupported", Assert.Single(exception.Validation.Diagnostics).Code);
        Assert.Equal(0, fixture.Resolutions);
    }

    [Fact]
    public async Task CancellationBeforeAdmissionDoesNotResolveRepository()
    {
        var fixture = await Fixture.Create();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Runtime.InvokeAsync(
            OperationContext.Create(cancellationToken: cancellation.Token), "revise", "note-1",
            fixture.Initial.ConcurrencyToken, new("cancelled"), fixture.Input));
        Assert.Equal(0, fixture.Resolutions);
    }

    [Theory]
    [InlineData(true, "cancelled")]
    [InlineData(false, "failed")]
    public async Task ExceptionalInvocationRecordsOneBoundedOutcomeWithoutWriting(bool cancel, string expectedOutcome)
    {
        var fixture = await Fixture.Create();
        var measurements = new List<(long Count, string? Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == ExecutionTelemetry.MeterName
                && instrument.Name == ExecutionTelemetry.InvocationsInstrumentName)
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, count, tags, _) => measurements.Add((count,
            tags.ToArray().Single(tag => tag.Key == ExecutionTelemetry.OutcomeTagName).Value?.ToString())));
        listener.Start();
        if (cancel)
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Runtime.InvokeAsync(
                OperationContext.Create(cancellationToken: cancellation.Token), "revise", "note-1",
                fixture.Initial.ConcurrencyToken, new("cancelled-metric"), fixture.Input));
            Assert.Equal(0, fixture.Resolutions);
        }
        else
        {
            fixture.Repository.ReturnPartial = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Invoke());
        }
        Assert.Equal((1L, expectedOutcome), Assert.Single(measurements));
        Assert.Equal(0, fixture.Repository.Writes);
    }

    [Fact]
    public async Task CommitRaceReturnsDifferentEvidenceFromStaleLoad()
    {
        var fixture = await Fixture.Create();
        fixture.Repository.RejectWrite = true;
        var result = await fixture.Invoke();
        Assert.Equal(ApiResultKind.Conflict, result.Kind);
        Assert.Equal("/commit", Assert.Single(result.Diagnostics).Location);
        Assert.Contains(result.Trace.Events, e => e.Kind == "transitionDecided");
        Assert.DoesNotContain(result.Trace.Events, e => e.Kind == "commitCompleted");
    }

    [Fact]
    public async Task PartialSnapshotsCannotBecomeTrustedTransitionState()
    {
        var fixture = await Fixture.Create();
        fixture.Repository.ReturnPartial = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Invoke());
        Assert.Equal(0, fixture.Repository.Writes);
        Assert.Equal(0, fixture.Authority.ResourceChecks);
    }

    [Theory]
    [InlineData(true, 200)]
    [InlineData(false, 403)]
    public async Task HttpUsesSameRuntimeAuthorityAndConditionalCommit(bool allowed, int expectedStatus)
    {
        var fixture = await Fixture.Create();
        fixture.Authority.AllowAdmission = allowed;
        var http = await InvokeHttp<Note.ReviseInput, bool>(fixture.Runtime, fixture.Initial.ConcurrencyToken,
            "{\"Text\":\"after\"}", () => Assert.Equal(0, fixture.Resolutions));
        Assert.Equal(expectedStatus, http.Response.StatusCode);
        Assert.Equal(allowed ? 1 : 0, fixture.Repository.Writes);
        Assert.Equal(allowed ? 1 : 0, fixture.Repository.Reads);
        if (allowed)
        {
            http.Response.Body.Position = 0;
            Assert.Equal("true", await new StreamReader(http.Response.Body).ReadToEndAsync());
            Assert.NotEqual(fixture.Initial.ConcurrencyToken.Value, http.Response.Headers["X-Expected-Concurrency-Token"].ToString());
        }
    }

    [Fact]
    public async Task ApiProjectionCannotRedefineTheDeclaredInputContract()
    {
        var fixture = await Fixture.Create();
        Assert.Throws<ArgumentException>(() => fixture.Runtime.Project<string, bool>("revise"));
        var projected = fixture.Runtime.Project<Note.ReviseInput, bool>("revise");
        Assert.Equal("service/notes/operation/revise", projected.Id.Value);
        Assert.Equal(fixture.Plan.DefinitionReference, projected.Operation.TransitionReference);
        Assert.Equal("notes.revise", Assert.Single(projected.Operation.AuthorizationRequirements).Id);
        Assert.Equal(0, fixture.Resolutions);
    }

    [Theory]
    [InlineData("valid", true, 1)]
    [InlineData("selectedPlacement", true, 1)]
    [InlineData("noGrant", false, 0)]
    [InlineData("expired", false, 0)]
    [InlineData("otherActor", false, 0)]
    [InlineData("missingCapability", false, 0)]
    [InlineData("otherScope", false, 0)]
    [InlineData("sharedPartition", false, 1)]
    public async Task IdentityPolicyRequiresExplicitLiveActorGrantsAndLogicalOwnership(string scenario, bool allowed, int reads)
    {
        var fixture = await Fixture.Create();
        var actor = new PrincipalRef("alice", PrincipalKind.User);
        var scope = new ScopeRef(scenario == "sharedPartition" ? "tenant-b" : "tenant-a", "tenant", PartitionKey: "tenant-a");
        var grant = new IdentityScopeGrant(scenario == "otherActor" ? new("bob", PrincipalKind.User) : actor,
            scenario == "otherScope" ? scope with { Id = "tenant-b" } : scope,
            scenario == "missingCapability" ? [] : ["notes.revise"], "test",
            scenario == "expired" ? DateTimeOffset.MinValue : null);
        var identity = new IdentityContext(actor, EffectiveScope: new(
            [scenario == "selectedPlacement" ? scope with { PartitionKey = "untrusted-selection" } : scope],
            ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: scenario == "noGrant" ? [] : [grant]);
        var runtime = new ServiceRuntime(fixture.Document,
            [new ServiceTransitionBinding("revise", fixture.Plan, fixture.Repository.EntityDefinition, _ => fixture.Repository)],
            new IdentityServiceInvocationAuthorization("tenant", new("Tenant")));
        var result = await runtime.InvokeAsync(OperationContext.Create().WithIdentityContext(identity), "revise", "note-1",
            fixture.Initial.ConcurrencyToken, new("identity-test"), fixture.Input);
        Assert.Equal(allowed ? ApiResultKind.Success : ApiResultKind.Forbidden, result.Kind);
        Assert.Equal(reads, fixture.Repository.Reads);
        Assert.Equal(allowed ? 1 : 0, fixture.Repository.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstrumentationObservesOneInvocationWithoutChangingItsResult(bool observerFails)
    {
        var fixture = await Fixture.Create();
        var completed = new List<Activity>();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == ExecutionTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                completed.Add(activity);
                if (observerFails) throw new InvalidOperationException("observer failure");
            }
        };
        ActivitySource.AddActivityListener(listener);
        var result = await fixture.Invoke();
        Assert.Equal(ApiResultKind.Success, result.Kind);
        Assert.Single(completed);
        Assert.Equal(1, fixture.Repository.Writes);
        Assert.Equal(ExecutionTraceFingerprinter.ComputeSemantic(result.Trace).Value,
            completed[0].GetTagItem(ExecutionTelemetry.TraceFingerprintTagName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleInvocationRetainsEvidenceWithSamplingDisabledOrEnabled(bool sampled)
    {
        var fixture = await Fixture.Create();
        Assert.Equal(ApiResultKind.Success, (await fixture.Invoke()).Kind);
        var completed = new List<Activity>();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == ExecutionTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => sampled
                ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
            ActivityStopped = activity => completed.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);
        using var parent = new Activity("service-caller").SetIdFormat(ActivityIdFormat.W3C).Start();
        var result = await fixture.Invoke();
        Assert.Equal(ApiResultKind.Conflict, result.Kind);
        Assert.Equal(1, fixture.Repository.Writes);
        Assert.Contains(result.Trace.Events, item => item.Kind == "authorityAdmitted");
        Assert.DoesNotContain(result.Trace.Events, item => item.Kind == "commitCompleted");
        Assert.Equal("services.concurrency.stale", result.Trace.Events[^1].Detail);
        if (!sampled)
        {
            Assert.Empty(completed);
            return;
        }
        var span = Assert.Single(completed);
        Assert.Equal(parent.SpanId, span.ParentSpanId);
        Assert.Equal(parent.TraceId, span.TraceId);
        Assert.Equal("rejected", span.GetTagItem(ExecutionTelemetry.OutcomeTagName));
        Assert.Equal(ExecutionTraceFingerprinter.ComputeSemantic(result.Trace).Value,
            span.GetTagItem(ExecutionTelemetry.TraceFingerprintTagName));
        Assert.Equal(result.Trace.Events.Select(item => item.Kind), span.Events.Select(item => item.Name));
        var exported = string.Join("|", span.TagObjects.Select(tag => $"{tag.Key}={tag.Value}")
            .Concat(span.Events.SelectMany(item => item.Tags.Select(tag => $"{tag.Key}={tag.Value}"))));
        Assert.DoesNotContain("tenant-a", exported, StringComparison.Ordinal);
        Assert.DoesNotContain("note-1", exported, StringComparison.Ordinal);
        Assert.DoesNotContain("after", exported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OperationAndRequirementOrderingDoesNotChangeCanonicalIdentity()
    {
        var fixture = await Fixture.Create();
        var entity = fixture.Repository.EntityDefinition.StateShape.QualifiedId;
        var first = new ServiceTransitionOperation("a", entity, fixture.Plan.DefinitionReference, [new("read"), new("write")]);
        var reordered = new ServiceTransitionOperation("a", entity, fixture.Plan.DefinitionReference, [new("write"), new("read")]);
        var second = new ServiceTransitionOperation("b", entity, fixture.Plan.DefinitionReference);
        var provenance = fixture.Document.Metadata.Provenance;
        var left = ServiceDefinitionDocuments.Create(new("canonical"), new("v1"), new([first, second]), provenance);
        var right = ServiceDefinitionDocuments.Create(new("canonical"), new("v1"), new([second, reordered]), provenance);
        Assert.Equal(left.Metadata.Fingerprint, right.Metadata.Fingerprint);
        Assert.Equal(new ServiceDefinition([first, second]), new ServiceDefinition([second, reordered]));
        Assert.Throws<ArgumentException>(() => new ServiceDefinition([first, first]));
    }

    [Fact]
    public void EmissionRequirementIsRejectedBeforeAnyRepositoryResolution()
    {
        var plan = Cohesive.ExecutionKernel.TestFixtures.Storage.RunControlFixture.Start.Compile().Plan!;
        var entity = Cohesive.ExecutionKernel.TestFixtures.Storage.RunControlFixture.Entity;
        var service = ServiceDefinitionDocuments.Create(new("runs"), new("v1"),
            new([new ServiceTransitionOperation("start", entity.StateShape.QualifiedId, plan.DefinitionReference)]), plan.Document.Metadata.Provenance);
        var resolutions = 0;
        var binding = new ServiceTransitionBinding("start", plan, entity, _ =>
        {
            resolutions++;
            return new InMemoryEntityOutboxRepository(entity, _ => "tenant");
        });
        var failure = Assert.Throws<ServiceBindingValidationException>(() => new ServiceRuntime(service, [binding], new Authority()));
        Assert.Equal("services.binding.capabilityUnsupported", Assert.Single(failure.Validation.Diagnostics).Code);
        Assert.Equal(0, resolutions);
    }

    [Fact]
    public Task EnumOutcome_ServiceHttpWritesCanonicalStringForBareEnum() =>
        CheckServiceOutcome(RevisionStatus.Archived, "Archived", single: true);

    [Fact]
    public Task EnumOutcome_ServiceHttpWritesCanonicalStringForAliasedEnum() =>
        CheckServiceOutcome(NamedRevisionStatus.Archived, "NoteArchived", single: false);

    static async Task CheckServiceOutcome<TOutcome>(TOutcome status, string expected, bool single) where TOutcome : struct, Enum
    {
        var fixture = await Fixture.Create();
        var entity = fixture.Repository.EntityDefinition;
        var transition = TransitionAuthoring.Create<Note, Note.ReviseInput, TOutcome>(entity.Shape,
            new(new("revise"), new("v1"), new("body"), fixture.Document.Metadata.Provenance),
            t => t.Set(new("set-text"), note => note.Text, (_, input) => input.Text)
                .Return(new("status"), TransitionOutcomeDisposition.Applied, status));
        var plan = transition.Compile().Plan!;
        var declaration = ServiceDefinitionDocuments.Create(new("revision-service"), new("v1"),
            new([new ServiceTransitionOperation("revise", entity.StateShape.QualifiedId, plan.DefinitionReference, [new("notes.revise")])]),
            fixture.Document.Metadata.Provenance);
        var runtime = new ServiceRuntime(declaration, [new ServiceTransitionBinding("revise", plan, entity, _ => fixture.Repository)], fixture.Authority);

        var http = await InvokeHttp<Note.ReviseInput, TOutcome>(runtime, fixture.Initial.ConcurrencyToken,
            "{\"Text\":\"after\"}", single: single);
        Assert.Equal(200, http.Response.StatusCode);
        http.Response.Body.Position = 0;
        using var document = await System.Text.Json.JsonDocument.ParseAsync(http.Response.Body);
        Assert.Equal(expected, document.RootElement.GetString());
    }

    public enum RevisionStatus { Draft, Archived }

    [JsonConverter(typeof(JsonStringEnumConverter<NamedRevisionStatus>))]
    public enum NamedRevisionStatus { Draft, [JsonStringEnumMemberName("NoteArchived")] Archived }

    [Fact]
    public async Task HttpOutcomeUsesNativeNamingAndLosslessByteEncoding()
    {
        var fixture = await Fixture.Create();
        var entity = fixture.Repository.EntityDefinition;
        var authored = TransitionAuthoring.Create<Note, JsonReply, JsonReply>(entity.Shape,
            new(new("reply"), new("v1"), new("body"), fixture.Document.Metadata.Provenance),
            transition => transition.Return(new("reply"), TransitionOutcomeDisposition.Applied, (_, input) => input));
        var plan = authored.Compile().Plan!;
        var declaration = ServiceDefinitionDocuments.Create(new("reply-service"), new("v1"),
            new([new ServiceTransitionOperation("revise", entity.StateShape.QualifiedId, plan.DefinitionReference, [new("notes.revise")])]),
            fixture.Document.Metadata.Provenance);
        var runtime = new ServiceRuntime(declaration, [new ServiceTransitionBinding("revise", plan, entity, _ => fixture.Repository)], fixture.Authority);
        var http = await InvokeHttp<JsonReply, JsonReply>(runtime, fixture.Initial.ConcurrencyToken, "{\"label\":\"hello\",\"data\":\"AQID\"}");
        Assert.Equal(200, http.Response.StatusCode);
        http.Response.Body.Position = 0;
        var body = await new StreamReader(http.Response.Body).ReadToEndAsync();
        using var document = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal("hello", document.RootElement.GetProperty("label").GetString());
        Assert.Equal("AQID", document.RootElement.GetProperty("data").GetString());
    }

    sealed record JsonReply([property: System.Text.Json.Serialization.JsonPropertyName("label")] string Text, byte[] Data);

    static async Task<DefaultHttpContext> InvokeHttp<TInput, TOutcome>(ServiceRuntime runtime,
        EntityConcurrencyToken token, string body, Action? afterMapping = null, bool single = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(OperationContext.Create());
        await using var app = builder.Build();
        const string route = "/notes/{id}/revise";
        ApiOperation? supplied = null;
        if (single)
            app.MapServiceTransition<TInput, TOutcome>(runtime, "revise", route,
                authorizationPolicyResolver: (_, requirement) => requirement.Id);
        else
        {
            supplied = runtime.Project<TInput, TOutcome>("revise", new("POST", route,
                [new("id", HttpParameterSource.Route, typeof(string)),
                 new("X-Expected-Concurrency-Token", HttpParameterSource.Header, typeof(string))], new(typeof(TInput)))).Operation;
            app.MapServiceTransitions<TInput, TOutcome>(runtime, new ApiDefinition([supplied]),
                authorizationPolicyResolver: (_, requirement) => requirement.Id);
        }
        afterMapping?.Invoke();
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Single();
        Assert.Same(runtime.Declaration, endpoint.Metadata.GetMetadata<ExecutionDefinitionDocument>());
        var operation = Assert.IsType<ApiOperation>(endpoint.Metadata.GetMetadata<ApiOperation>());
        if (supplied is not null)
            Assert.Same(supplied, operation);
        var bytes = Encoding.UTF8.GetBytes(body);
        var http = new DefaultHttpContext { RequestServices = app.Services };
        http.Request.Method = "POST";
        http.Request.ContentType = "application/json";
        http.Request.ContentLength = bytes.Length;
        http.Request.Body = new MemoryStream(bytes);
        http.Request.RouteValues["id"] = "note-1";
        http.Request.Headers["X-Expected-Concurrency-Token"] = token.Value;
        http.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(http);
        return http;
    }

    [Fact]
    public async Task InvalidInputDiagnosticsDoNotDisclosePayloadOrDiagnosticEvidence()
    {
        var fixture = await Fixture.Create();
        var result = await fixture.Runtime.InvokeAsync(OperationContext.Create(), "revise", "note-1",
            fixture.Initial.ConcurrencyToken, new("invalid-input"), PortableValue.Concrete(fixture.Plan.Definition.Input,
                ObservationValue.FromObject(new { Text = new { Secret = "private-payload" } })));
        Assert.NotEqual(ApiResultKind.Success, result.Kind);
        Assert.NotEmpty(result.Diagnostics);
        Assert.All(result.Diagnostics, diagnostic =>
        {
            Assert.Null(diagnostic.Evidence);
            Assert.Equal("Transition invocation failed its declared contract.", diagnostic.Message);
        });
        Assert.DoesNotContain("private-payload", ExecutionTraceJsonSerializer.Serialize(result.Trace));
        Assert.Equal(0, fixture.Repository.Writes);
    }

    [Fact]
    public async Task InspectionIsAuthorizedAdvisoryAndNeverCommits()
    {
        var fixture = await Fixture.Create();
        var entity = fixture.Repository.EntityDefinition.StateShape.QualifiedId;
        var pending = Assert.Single(await fixture.Runtime.InspectTransitionsAsync(OperationContext.Create(), entity, "note-1"));
        Assert.Equal(ServiceTransitionAvailabilityKind.RequiresInput, pending.Kind);
        Assert.Equal(fixture.Plan.Definition.Input, pending.Input);
        Assert.Equal(fixture.Initial.ConcurrencyToken, pending.ConcurrencyToken);
        var permitted = Assert.Single(await fixture.Runtime.InspectTransitionsAsync(OperationContext.Create(), entity, "note-1",
            new Dictionary<string, PortableValue> { ["revise"] = fixture.Input }));
        Assert.Equal(ServiceTransitionAvailabilityKind.Permitted, permitted.Kind);
        Assert.Equal(0, fixture.Repository.Writes);
        fixture.Authority.AllowAdmission = false;
        Assert.Empty(await fixture.Runtime.InspectTransitionsAsync(OperationContext.Create(), entity, "note-1"));
        Assert.Equal(ApiResultKind.Forbidden, (await fixture.Invoke()).Kind);
        Assert.Equal(0, fixture.Repository.Writes);
    }

    [Fact]
    public async Task DiscoveryCanExposeForbiddenOperationsWithoutEvaluatingThem()
    {
        var fixture = await Fixture.Create();
        var discovery = new Authority();
        var runtime = new ServiceRuntime(fixture.Document,
            [new ServiceTransitionBinding("revise", fixture.Plan, fixture.Repository.EntityDefinition, _ => fixture.Repository)],
            fixture.Authority, discoveryAuthorization: discovery);
        fixture.Authority.AllowAdmission = false;
        var result = Assert.Single(await runtime.InspectTransitionsAsync(OperationContext.Create(),
            fixture.Repository.EntityDefinition.StateShape.QualifiedId, "note-1",
            new Dictionary<string, PortableValue> { ["revise"] = fixture.Input }));
        Assert.Equal(ServiceTransitionAvailabilityKind.Forbidden, result.Kind);
        Assert.Null(result.Decision);
        Assert.Equal(0, fixture.Repository.Writes);
        discovery.AllowResource = false;
        Assert.Empty(await runtime.InspectTransitionsAsync(OperationContext.Create(),
            fixture.Repository.EntityDefinition.StateShape.QualifiedId, "note-1"));
    }

    [Fact]
    public async Task InspectionTokenDoesNotBypassConcurrentChangesOrResourceChecks()
    {
        var fixture = await Fixture.Create();
        var entity = fixture.Repository.EntityDefinition.StateShape.QualifiedId;
        var inspected = Assert.Single(await fixture.Runtime.InspectTransitionsAsync(OperationContext.Create(), entity, "note-1",
            new Dictionary<string, PortableValue> { ["revise"] = fixture.Input }));
        Assert.Equal(ApiResultKind.Success, (await fixture.Invoke()).Kind);
        var stale = await fixture.Runtime.InvokeAsync(OperationContext.Create(), "revise", "note-1", inspected.ConcurrencyToken,
            new("stale-inspection"), fixture.Input);
        Assert.Equal(ApiResultKind.Conflict, stale.Kind);
        fixture.Authority.AllowResource = false;
        Assert.Empty(await fixture.Runtime.InspectTransitionsAsync(OperationContext.Create(), entity, "note-1"));
        Assert.Equal(1, fixture.Repository.Writes);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task InspectionUsesExplicitLiveCapabilityGrants(bool granted, bool expired, bool visible)
    {
        var fixture = await Fixture.Create();
        var actor = new PrincipalRef("dispatcher", PrincipalKind.User);
        var scope = new ScopeRef("tenant-a", "tenant");
        var identity = new IdentityContext(actor, EffectiveScope: new([scope], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: granted ? [new IdentityScopeGrant(actor, scope, ["notes.revise"], "dispatcher-role", expired ? DateTimeOffset.MinValue : null)] : []);
        var runtime = new ServiceRuntime(fixture.Document,
            [new ServiceTransitionBinding("revise", fixture.Plan, fixture.Repository.EntityDefinition, _ => fixture.Repository)],
            new IdentityServiceInvocationAuthorization("tenant", new("Tenant")));
        var results = await runtime.InspectTransitionsAsync(OperationContext.Create().WithIdentityContext(identity),
            fixture.Repository.EntityDefinition.StateShape.QualifiedId, "note-1",
            new Dictionary<string, PortableValue> { ["revise"] = fixture.Input });
        Assert.Equal(visible ? 1 : 0, results.Length);
        if (visible) Assert.Equal(ServiceTransitionAvailabilityKind.Permitted, results[0].Kind);
        Assert.Equal(visible ? 1 : 0, fixture.Repository.Reads);
        Assert.Equal(0, fixture.Repository.Writes);
    }

    static (ServiceRuntime Runtime, CompiledTransitionPlan Plan) RevisionRuntime(Fixture fixture, IServiceInvocationAuthorization authority)
    {
        var entity = fixture.Repository.EntityDefinition;
        var transition = TransitionAuthoring.Create<Note, Note.ReviseInput, bool>(entity.Shape,
            new("inspection.requires"), new("1"), t => t
                .Requires(new("allowed"), (note, input) => input.Text != "blocked", (note, input) => false)
                .Set(new("text"), note => note.Text, (note, input) => input.Text)
                .Return(new("result"), TransitionOutcomeDisposition.Applied, true));
        var compiled = transition.Compile();
        Assert.True(compiled.IsSuccessful);
        var service = ServiceDefinitionDocuments.Create(new("inspection"), new("1"),
            new ServiceDefinition([new ServiceTransitionOperation("revise", entity.StateShape.QualifiedId, compiled.Plan!.DefinitionReference,
                [new("notes.revise")])]), new(new("tests"), new("tests/inspection"), DocumentOrigin.User));
        return (new ServiceRuntime(service,
            [new ServiceTransitionBinding("revise", compiled.Plan, entity, _ => fixture.Repository)], authority), compiled.Plan);
    }

    [Fact]
    public async Task CallerAuthorizationAndTransitionAdmissionIndependentlyGuardTheWrite()
    {
        var fixture = await Fixture.Create();
        var (runtime, plan) = RevisionRuntime(fixture, new IdentityServiceInvocationAuthorization("tenant", new("Tenant")));
        var scope = new ScopeRef("tenant-a", "tenant");
        var alice = new PrincipalRef("alice", PrincipalKind.User);
        var bob = new PrincipalRef("bob", PrincipalKind.User);
        var grant = new IdentityScopeGrant(alice, scope, ["notes.revise"], "test");

        async Task Check(PrincipalRef actor, string text, ApiResultKind expected, bool? outcome, string retained, int writes)
        {
            var identity = new IdentityContext(actor, EffectiveScope: new([scope], ScopeSelectionMode.Single,
                ScopeSelectionSource.Ambient), Grants: [grant]);
            var input = PortableValue.Concrete(plan.Definition.Input,
                ObservationValue.FromObject(new Note.ReviseInput(text)));
            var result = await runtime.InvokeAsync(OperationContext.Create().WithIdentityContext(identity),
                "revise", "note-1", fixture.Initial.ConcurrencyToken, new($"revise/{actor.Id}/{text}"), input);
            Assert.Equal(expected, result.Kind);
            Assert.Equal(outcome, result.Outcome?.Value?.GetBoolean());
            var snapshot = await fixture.Repository.Inner.TryGet(OperationContext.Create(), "note-1",
                EntityReadOptions.Full.WithPartitionKey("tenant-a"));
            Assert.Equal(retained, snapshot!.Entity.Observation.GetField("Text").GetString());
            Assert.Equal(fixture.Initial.Entity.Version + writes, snapshot.Entity.Version);
            Assert.Equal(writes, fixture.Repository.Writes);
        }

        await Check(bob, "after", ApiResultKind.Forbidden, null, "before", 0);
        await Check(alice, "blocked", ApiResultKind.DomainError, false, "before", 0);
        await Check(alice, "after", ApiResultKind.Success, true, "after", 1);
    }

    [Fact]
    public async Task InspectionEvaluatesTransitionPreconditionsWithoutApplyingChanges()
    {
        var fixture = await Fixture.Create();
        var (runtime, plan) = RevisionRuntime(fixture, fixture.Authority);
        var entity = fixture.Repository.EntityDefinition;
        var rejected = Assert.Single(await runtime.InspectTransitionsAsync(OperationContext.Create(), entity.StateShape.QualifiedId, "note-1",
            new Dictionary<string, PortableValue> { ["revise"] = PortableValue.Concrete(plan.Definition.Input,
                ObservationValue.FromObject(new Note.ReviseInput("blocked"))) }));
        Assert.Equal(ServiceTransitionAvailabilityKind.Unavailable, rejected.Kind);
        Assert.Equal(TransitionDecisionKind.AdmissionRejected, rejected.Decision);
        Assert.Equal(0, fixture.Repository.Writes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task InspectionReusesSnapshotsButAuthorizesEachOperation(bool distinctRepositories, bool distinctScopes)
    {
        var fixture = await Fixture.Create();
        var second = distinctRepositories ? new RecordingRepository(fixture.Repository.Inner) : fixture.Repository;
        if (distinctScopes) fixture.Authority.ScopeFor = operation =>
            new ScopeRef(operation.Id, "tenant", PartitionKey: "tenant-a");
        var entity = fixture.Repository.EntityDefinition;
        var document = ServiceDefinitionDocuments.Create(new("two-operations"), new("1"), new ServiceDefinition([
            new ServiceTransitionOperation("first", entity.StateShape.QualifiedId, fixture.Plan.DefinitionReference, [new("notes.revise")]),
            new ServiceTransitionOperation("second", entity.StateShape.QualifiedId, fixture.Plan.DefinitionReference, [new("notes.revise")])]),
            new(new("tests"), new("discovery/reuse"), DocumentOrigin.User));
        var runtime = new ServiceRuntime(document, [
            new ServiceTransitionBinding("first", fixture.Plan, entity, _ => fixture.Repository),
            new ServiceTransitionBinding("second", fixture.Plan, entity, _ => second)], fixture.Authority);
        var inputs = new Dictionary<string, PortableValue> { ["first"] = fixture.Input, ["second"] = fixture.Input };
        var result = await runtime.InspectTransitionsAsync(OperationContext.Create(), entity.StateShape.QualifiedId, "note-1", inputs);
        Assert.Equal(2, result.Length);
        Assert.All(result, entry => Assert.Equal(ServiceTransitionAvailabilityKind.Permitted, entry.Kind));
        Assert.Equal(distinctScopes ? 2 : 1, fixture.Repository.Reads);
        if (distinctRepositories) Assert.Equal(1, second.Reads);
        Assert.Equal(2, fixture.Authority.AdmissionChecks);
        Assert.Equal(2, fixture.Authority.ResourceChecks);
        Assert.Equal(0, fixture.Repository.Writes);
        // Cache lifetime is one inspection, never a reusable permission or stale entity snapshot.
        await runtime.InspectTransitionsAsync(OperationContext.Create(), entity.StateShape.QualifiedId, "note-1", inputs);
        Assert.Equal(distinctScopes ? 4 : 2, fixture.Repository.Reads);
        Assert.Equal(4, fixture.Authority.AdmissionChecks);
        Assert.Equal(4, fixture.Authority.ResourceChecks);
        fixture.Authority.DeniedOperation = "second";
        var filtered = await runtime.InspectTransitionsAsync(OperationContext.Create(), entity.StateShape.QualifiedId, "note-1", inputs);
        Assert.Equal("first", Assert.Single(filtered).OperationId);
        Assert.Equal(6, fixture.Authority.ResourceChecks);
    }

    [Fact]
    public async Task SeparateDiscoveryAndInvocationPoliciesEachAuthorizeOnce()
    {
        var fixture = await Fixture.Create();
        var visibility = new Authority();
        var entity = fixture.Repository.EntityDefinition;
        var runtime = new ServiceRuntime(fixture.Document,
            [new ServiceTransitionBinding("revise", fixture.Plan, entity, _ => fixture.Repository)],
            fixture.Authority, visibility);
        await runtime.InspectTransitionsAsync(OperationContext.Create(), entity.StateShape.QualifiedId, "note-1");
        Assert.Equal(1, visibility.AdmissionChecks);
        Assert.Equal(1, visibility.ResourceChecks);
        Assert.Equal(1, fixture.Authority.AdmissionChecks);
        Assert.Equal(1, fixture.Authority.ResourceChecks);
    }

    sealed class Fixture
    {
        public required CompiledTransitionPlan Plan { get; init; }
        public required ExecutionDefinitionDocument Document { get; init; }
        public required RecordingRepository Repository { get; init; }
        public required EntitySnapshot Initial { get; init; }
        public Authority Authority { get; } = new();
        public ServiceRuntime Runtime { get; private set; } = null!;
        public int Resolutions { get; private set; }
        public PortableValue Input => PortableValue.Concrete(Plan.Definition.Input,
            ObservationValue.FromObject(new Note.ReviseInput("after")));
        public Task<ServiceInvocationResult> Invoke() => Runtime.InvokeAsync(OperationContext.Create(), "revise", "note-1",
            Initial.ConcurrencyToken, new("tests/services/revise"), Input);

        public static async Task<Fixture> Create(long version = 0)
        {
            var entity = Note.Instance.Definition;
            var authored = TransitionAuthoring.Create<Note, Note.ReviseInput, bool>(entity.Shape,
                new(new("tests/services/revise"), new("v1"), new("body"),
                    new(new(TransitionAuthoring.Producer), new("tests/services"), DocumentOrigin.Generated)),
                transition => transition.Set(new("set-text"), note => note.Text, (_, input) => input.Text)
                    .Return(new("applied"), TransitionOutcomeDisposition.Applied, true));
            var compiled = authored.Compile();
            Assert.True(compiled.IsSuccessful, string.Join("; ", compiled.Validation.Diagnostics.Select(d => d.Message)));
            var plan = compiled.Plan!;
            var declaration = new ServiceDefinition([new ServiceTransitionOperation("revise", entity.StateShape.QualifiedId, plan.DefinitionReference,
                [new("notes.revise")])]);
            var document = ServiceDefinitionDocuments.Create(new("notes"), new("v1"), declaration,
                new(new("tests"), new("tests/services"), DocumentOrigin.Generated));
            var inner = new InMemoryEntityOutboxRepository(entity, _ => "tenant-a");
            var initial = await inner.Upsert(OperationContext.Create(), new(entity.CreateState("note-1",
                new { Id = "note-1", Tenant = "tenant-a", Text = "before" }, version: version).Snapshot));
            var fixture = new Fixture { Plan = plan, Document = document, Repository = new(inner), Initial = initial };
            fixture.Runtime = new(document, [new ServiceTransitionBinding("revise", plan, entity, _ =>
            {
                fixture.Resolutions++;
                return fixture.Repository;
            })], fixture.Authority);
            return fixture;
        }
    }

    sealed class Authority : IServiceInvocationAuthorization
    {
        public bool AllowAdmission { get; set; } = true;
        public bool AllowResource { get; set; } = true;
        public int ResourceChecks { get; private set; }
        public int AdmissionChecks { get; private set; }
        public Func<ServiceOperation, ScopeRef>? ScopeFor { get; set; }
        public string? DeniedOperation { get; set; }
        public ValueTask<ScopeRef?> AdmitAsync(OperationContext context, ServiceOperation operation)
        {
            AdmissionChecks++;
            Assert.Equal("notes.revise", Assert.Single(operation.AuthorizationRequirements).Id);
            return ValueTask.FromResult<ScopeRef?>(AllowAdmission ? ScopeFor?.Invoke(operation) ?? new("tenant-a", "tenant") : null);
        }
        public ValueTask<bool> AuthorizeResourceAsync(OperationContext context, ServiceOperation operation, EntitySnapshot snapshot)
        {
            ResourceChecks++;
            return ValueTask.FromResult(AllowResource && operation.Id != DeniedOperation && snapshot.Entity.Observation.GetField("Tenant").GetString() == "tenant-a");
        }
    }

    sealed class RecordingRepository(IEntityRepository inner) : IEntityRepository
    {
        public IEntityRepository Inner => inner;
        public Cohesive.Transitions.Model.EntityDefinition EntityDefinition => inner.EntityDefinition;
        public string? IdentityField => inner.IdentityField;
        public bool RejectWrite { get; set; }
        public bool ReturnPartial { get; set; }
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public Task<EntitySnapshot?> TryGet(OperationContext context, string id, EntityReadOptions? options = null)
        {
            Reads++;
            return inner.TryGet(context, id, ReturnPartial ? EntityReadOptions.ForFields("Text").WithPartitionKey("tenant-a") : options);
        }
        public Task<EntitySnapshot> Upsert(OperationContext context, EntityWriteRequest write)
        {
            Writes++;
            if (RejectWrite) throw new ObservationConcurrencyConflictException("Competing write");
            return inner.Upsert(context, write);
        }
    }

    sealed class Note : Entity<Note>
    {
        public sealed record ReviseInput(string Text);
        public Note()
        {
            Id = WriteOnceField<string>(nameof(Id));
            Tenant = WriteOnceField<string>(nameof(Tenant));
            Text = MutableField<string>(nameof(Text));
        }
        public Field<string> Id { get; }
        public Field<string> Tenant { get; }
        public Field<string> Text { get; }
    }
}
