using Cohesive.Model;
using System.Net;
using System.Net.Http.Json;
using Cohesive.Adapters.AspNet;
using Cohesive.Adapters.AspNet.Entities;
using Cohesive.Api;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Cohesive.Tests.Api;

public sealed class TypedEntityApiBindingsTests
{
    public sealed record Order(string Id, string Partition, string Status);
    public sealed record Submit(string Id);
    public sealed record Outcome(string Status);
    static readonly Cohesive.Transitions.Model.EntityDefinition Entity = ObjectEntityDefinition.For<Order>(new("typed/order"));
    static readonly Transition<Order, Submit, Outcome> SubmitTransition = TransitionAuthoring.Create<Order, Submit, Outcome>(
        Entity.Shape, new("typed/submit"), new("1"), transition => transition
            .Requires((state, input) => state.Id == input.Id && state.Status == "Draft", (state, _) => new Outcome(state.Status))
            .Set(state => state.Status, "Submitted").Return(new Outcome("Submitted")));

    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<SubmitCode>))]
    public enum SubmitCode
    {
        Applied,
        [System.Text.Json.Serialization.JsonStringEnumMemberName("not-draft")] NotDraft
    }
    public sealed record ClosedOutcome(SubmitCode Code);
    static readonly Transition<Order, Cohesive.Prelude.Unit, ClosedOutcome> NoInputSubmit =
        TransitionAuthoring.Create<Order, ClosedOutcome>(Entity.Shape, new("typed/no-input"), new("1"), transition => transition
            .Requires(state => state.Status == "Draft", state => new ClosedOutcome(SubmitCode.NotDraft))
            .Set(state => state.Status, "Submitted").Return(new ClosedOutcome(SubmitCode.Applied)));

    public sealed record PointState(string Partition, SubmitCode Status);
    public sealed record PointResponse(string Id, SubmitCode Status);

    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<BodyCode>))]
    public enum BodyCode { Applied, IdMismatch }
    public sealed record BodyOutcome(BodyCode Code);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Grouped_commands_keep_typed_responses_route_filters_and_input_validation(bool registerAccessor)
    {
        var repository = new InMemoryEntityOutboxRepository(Entity, partitionKeyFieldName: "Partition");
        await repository.Upsert(OperationContext.Create(), new(Entity.CreateState("one", new Order("one", "local", "Draft")).Snapshot));
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRequestOperationContext(registerAccessor);
        await using var app = builder.Build();
        app.UseRequestOperationContext();
        var routes = app.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers["X-Group"] = "orders";
            return await next(context);
        });
        routes.MapEntityApi<Order>(Entity, repository, "local", bindings =>
        {
            var group = bindings.Group("/orders/{id}/", state => TypedResults.Ok(state.Status),
                code => TypedResults.Conflict(new Outcome(code)));
            group.Command("Submit", "submit", NoInputSubmit, code => code.Code.ToString());
            group.Command("Retry", "retry", NoInputSubmit, "retry-conflict");
            group.Transition("Custom", "custom", SubmitTransition)
                .FromBody().OnApplied((state, _) => TypedResults.Ok(state))
                .OnRejected(outcome => TypedResults.Conflict(outcome));
        });
        var incomplete = new TypedEntityApiBindings<Order>(Entity, repository, "local");
        incomplete.Group("/orders/{id}", state => TypedResults.Ok(state), code => TypedResults.Conflict(code))
            .Transition("Pending", "pending", SubmitTransition);
        Assert.Throws<InvalidOperationException>(() => incomplete.Map(app));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ok = await client.PostAsync("/orders/one/submit", null);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("Submitted", await ok.Content.ReadFromJsonAsync<string>());
        Assert.Equal("orders", Assert.Single(ok.Headers.GetValues("X-Group")));
        foreach (var (path, code) in new[] { ("submit", "NotDraft"), ("retry", "retry-conflict") })
        {
            var response = await client.PostAsync($"/orders/one/{path}", null);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal(new Outcome(code), await response.Content.ReadFromJsonAsync<Outcome>());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/orders/missing/submit", null)).StatusCode);
        var bad = await client.PostAsync("/orders/one/custom", new StringContent("{", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Json_body_drives_typed_transition_and_declared_invalid_input_response()
    {
        var transition = TransitionAuthoring.Create<Order, Submit, BodyOutcome>(Entity.Shape,
            new("typed/body"), new("1"), t => t.Requires((state, input) => state.Id == input.Id,
                (_, _) => new BodyOutcome(BodyCode.IdMismatch)).Return(new BodyOutcome(BodyCode.Applied)));
        var repository = new InMemoryEntityOutboxRepository(Entity, partitionKeyFieldName: "Partition");
        await repository.Upsert(OperationContext.Create(), new(Entity.CreateState("one", new Order("one", "local", "Draft")).Snapshot));
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRequestOperationContext();
        await using var app = builder.Build();
        app.UseRequestOperationContext();
        app.MapEntityApi<Order>(Entity, repository, "local", bindings => bindings
            .Transition("Submit", "/orders/{id}/submit", transition).FromBody<string>((ctx, suffix) => new Submit(ctx.RequiredEntityId + suffix))
            .OnApplied((state, _) => TypedResults.Ok(state))
            .OnRejected(o => o.Code, "orders.submit", r => r.InvalidInput(BodyCode.IdMismatch, "Invalid", "Invalid input.")
                .NotRejected(BodyCode.Applied)));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var route = Assert.Single(((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints));
        var operation = Assert.IsType<ApiOperation>(route.Metadata.GetMetadata<ApiOperation>());
        Assert.Equal(typeof(string), operation.Http!.Body!.BodyType);
        Assert.Equal(typeof(string), route.Metadata.GetMetadata<Microsoft.AspNetCore.Http.Metadata.IAcceptsMetadata>()?.RequestType);
        foreach (var status in new[] { 400, 415 })
        {
            var result = Assert.Single(operation.Results, r => r.Http?.StatusCode == status);
            Assert.Equal(typeof(ApiValidationProblem), result.BodyType);
            Assert.Equal("application/problem+json", result.Http!.ContentType);
            Assert.Equal(status == 415, result.IsHttpBodyDefault);
        }
        const string path = "/orders/one/submit";
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(path, "")).StatusCode);
        var invalid = await client.PostAsJsonAsync(path, "-other");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("orders.submit.IdMismatch", await invalid.Content.ReadAsStringAsync());
        foreach (var (payload, media, expected, code) in new[]
        {
            ("{", "application/json", HttpStatusCode.BadRequest, "http.invalidJson"),
            ("null", "application/json", HttpStatusCode.BadRequest, "http.invalidJson"),
            ("one", "text/plain", HttpStatusCode.UnsupportedMediaType, "http.unsupportedMediaType")
        })
        {
            var response = await client.PostAsync(path, new StringContent(payload, System.Text.Encoding.UTF8, media));
            Assert.Equal(expected, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var problem = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.Equal(code, problem.GetProperty("code").GetString());
            Assert.Equal((int)expected, problem.GetProperty("status").GetInt32());
        }
    }

    [Fact]
    public void Body_and_response_contract_errors_fail_during_setup()
    {
        var repository = new InMemoryEntityOutboxRepository(Entity, partitionKeyFieldName: "Partition");
        var bindings = new TypedEntityApiBindings<Order>(Entity, repository, "local");
        var declared = Cohesive.Api.Api.Define().Entity<Order>().Command("Submit").Route("POST", "/orders/{id}")
            .RouteParameter<string>("id").Body<string>().Transition(SubmitTransition.Reference).Returns<Order>()
            .Result<Outcome>(ApiResultKind.Conflict).Build();
        var typed = bindings.Transition(declared, SubmitTransition);
        Assert.Throws<ArgumentException>(() => typed.FromBody());
        typed.FromBody<string>((_, id) => new Submit(id));
        Assert.Throws<InvalidOperationException>(() => typed.Input(ctx => new Submit(ctx.RequiredEntityId)));
        typed.OnApplied((state, _) => TypedResults.Ok(state));
        typed.OnRejected(outcome => TypedResults.Conflict(outcome));
        var routed = bindings.Transition("Other", "/other/{id}", SubmitTransition)
            .Input(ctx => new Submit(ctx.RequiredEntityId));
        Assert.Throws<InvalidOperationException>(() => routed.FromBody());
    }

    [Fact]
    public async Task Typed_point_read_supplies_identity_and_enum_without_manual_observation_access()
    {
        var entity = ObjectEntityDefinition.For<PointState>(new("point"));
        var repository = new InMemoryEntityOutboxRepository(entity, partitionKeyFieldName: "Partition");
        await repository.Upsert(OperationContext.Create(),
            new(entity.CreateState("one", new PointState("local", SubmitCode.Applied)).Snapshot));
        var endpoint = Cohesive.Api.Api.Define().Entity<PointState>().Query("Details").Route("GET", "/points/{id}")
            .RouteParameter<string>("id").Returns<PointResponse>().Result(ApiResultKind.NotFound).Build();
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRequestOperationContext();
        await using var app = builder.Build();
        app.UseRequestOperationContext();
        app.MapEntityApi<PointState>(entity, repository, "local", bindings =>
            bindings.Get(endpoint, (id, state) => TypedResults.Ok(new PointResponse(id, state.Status))));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var result = await client.GetFromJsonAsync<PointResponse>("/points/one");
        Assert.Equal(new PointResponse("one", SubmitCode.Applied), result);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/points/missing")).StatusCode);
        await app.StopAsync();
    }

    [Fact]
    public async Task Non_rejection_outcome_rejected_by_transition_returns_safe_problem_over_http()
    {
        var invalid = TransitionAuthoring.Create<Order, ClosedOutcome>(Entity.Shape, new("typed/invalid-rejection"), new("1"),
            transition => transition.Requires(state => state.Status == "Never", state => new ClosedOutcome(SubmitCode.Applied))
                .Return(new ClosedOutcome(SubmitCode.Applied)));
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRequestOperationContext();
        await using var app = builder.Build();
        app.UseRequestOperationContext();
        var repository = new InMemoryEntityOutboxRepository(Entity, partitionKeyFieldName: "Partition");
        app.MapEntityApi<Order>(Entity, repository, "local", bindings => bindings
            .Create("Create", "/orders", EntityCreationPolicy.IfAbsent, partition => new Order("one", partition, "Draft"),
                state => state.Id, state => TypedResults.Created("/orders/one", state))
            .Transition("Submit", "/orders/{id}/submit", invalid)
            .OnApplied((state, outcome) => TypedResults.Ok(state))
            .OnRejected(outcome => outcome.Code, "orders.submit", responses => responses
                .Conflict(SubmitCode.NotDraft, "Cannot submit", "Order must be draft.").NotRejected(SubmitCode.Applied)));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/orders", null)).StatusCode);
        var rejected = await client.PostAsync("/orders/one/submit", null);
        Assert.Equal(HttpStatusCode.InternalServerError, rejected.StatusCode);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType!.MediaType);
        var body = await rejected.Content.ReadAsStringAsync();
        Assert.Contains("cohesive.transitions.rejection_mapping_invalid", body);
        Assert.DoesNotContain("Applied", body);
        Assert.DoesNotContain("InvalidOperationException", body);
        await app.StopAsync();
    }

    [Fact]
    public void No_input_authoring_retains_exact_unit_contract_after_serialization()
    {
        var bytes = Cohesive.Execution.ExecutionDefinitionJsonSerializer.GetCanonicalBytes(NoInputSubmit.Document);
        var validation = Cohesive.Transitions.IR.TransitionDefinitionDocuments.TryDeserialize(
            System.Text.Encoding.UTF8.GetString(bytes), out var document, out var definition);
        Assert.True(validation.IsValid);
        Assert.Equal(NoInputSubmit.Reference.Fingerprint, document!.Metadata.Fingerprint);
        Assert.True(Cohesive.Transitions.Compilation.TransitionStaticCompiler.Compile(document).IsSuccessful);
        Assert.True(definition!.Input.IsSatisfiedByConstant(Cohesive.Model.ObservationValue.FromObject(Cohesive.Prelude.Unit.Value)));
        Assert.False(definition.Input.IsSatisfiedByConstant(Cohesive.Model.ObservationValue.FromString("unexpected payload")));
        Assert.False(definition.Input.IsSatisfiedByConstant(Cohesive.Model.ObservationValue.Null));
    }

    public enum BareOutcome { Submitted, Archived }

    [Fact]
    public async Task EnumOutcome_TypedHttpHandlesAppliedAndRejectedBareEnums()
    {
        var submit = TransitionAuthoring.Create<Order, BareOutcome>(Entity.Shape, new("typed/bare"), new("1"),
            transition => transition.Requires(order => order.Status == "Draft", _ => BareOutcome.Archived)
                .Set(order => order.Status, "Submitted").Return(BareOutcome.Submitted));
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRequestOperationContext();
        await using var app = builder.Build();
        app.UseRequestOperationContext();
        var repository = new InMemoryEntityOutboxRepository(Entity, partitionKeyFieldName: "Partition");
        app.MapEntityApi<Order>(Entity, repository, "local", bindings => bindings
            .Create("Create", "/orders", EntityCreationPolicy.IfAbsent, partition => new Order("one", partition, "Draft"),
                state => state.Id, state => TypedResults.Created("/orders/one", state))
            .Transition("Submit", "/orders/{id}/submit", submit)
            .OnApplied((_, outcome) => TypedResults.Ok(new Outcome(outcome.ToString())))
            .OnRejected(outcome => TypedResults.Conflict(new Outcome(outcome.ToString()))));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var created = await client.PostAsync("/orders", null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var applied = await client.PostAsync("/orders/one/submit", null);
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.Equal(new Outcome("Submitted"), await applied.Content.ReadFromJsonAsync<Outcome>());
        using var rejected = await client.PostAsync("/orders/one/submit", null);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal(new Outcome("Archived"), await rejected.Content.ReadFromJsonAsync<Outcome>());
        await app.StopAsync();
    }

    [Fact]
    public async Task No_input_transition_and_prepared_rejection_mapping_execute_over_http()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRequestOperationContext();
        await using var app = builder.Build();
        app.UseRequestOperationContext();
        var repository = new InMemoryEntityOutboxRepository(Entity, partitionKeyFieldName: "Partition");
        app.MapEntityApi<Order>(Entity, repository, "local", bindings => bindings
            .Create("Create", "/orders", EntityCreationPolicy.IfAbsent, partition => new Order("one", partition, "Draft"),
                state => state.Id, state => TypedResults.Created("/orders/one", state))
            .Transition("Submit", "/orders/{id}/submit", NoInputSubmit)
            .OnApplied((state, outcome) => TypedResults.Ok(state))
            .OnRejected(outcome => outcome.Code, "orders.submit", responses => responses
                .Conflict(SubmitCode.NotDraft, "Cannot submit", "Order must be draft.").NotRejected(SubmitCode.Applied)));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/orders", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/orders/one/submit", null)).StatusCode);
        var rejected = await client.PostAsync("/orders/one/submit", null);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("orders.submit.not-draft", await rejected.Content.ReadAsStringAsync());
        await app.StopAsync();
    }

    [Fact]
    public void Missing_outcome_mapping_fails_during_registration()
    {
        var repository = new InMemoryEntityOutboxRepository(Entity, partitionKeyFieldName: "Partition");
        var pending = new TypedEntityApiBindings<Order>(Entity, repository, "local")
            .Transition("Submit", "/orders/{id}/submit", NoInputSubmit)
            .OnApplied((state, outcome) => TypedResults.Ok(state));
        Assert.Throws<ArgumentException>(() => pending.OnRejected(outcome => outcome.Code, "orders.submit",
            responses => responses.NotRejected(SubmitCode.Applied)));
        // Failed classification does not complete/mutate the binding; the corrected mapping can be registered.
        pending.OnRejected(outcome => outcome.Code, "orders.submit", responses => responses
            .Conflict(SubmitCode.NotDraft, "Cannot submit", "Order must be draft.").NotRejected(SubmitCode.Applied));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Combined_and_separate_declarations_share_typed_execution(bool separate)
    {
        var repository = new InMemoryEntityOutboxRepository(Entity, partitionKeyFieldName: "Partition");
        TypedEntityApiBindings<Order>? retained = null;
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRequestOperationContext();
        await using var app = builder.Build();
        app.UseRequestOperationContext();
        app.MapEntityApi<Order>(Entity, repository, "configured-partition", bindings =>
        {
            retained = bindings;
            if (separate)
            {
                var create = Cohesive.Api.Api.Define().Entity<Order>().Command("Create").Route("POST", "/orders").Returns<Order>(ApiResultKind.Created).Build();
                var get = Cohesive.Api.Api.Define().Entity<Order>().Query("Get").Route("GET", "/orders/{id}").RouteParameter<string>("id").Returns<Order>().Build();
                var submit = Cohesive.Api.Api.Define().Entity<Order>().Command("Submit").Route("POST", "/orders/{id}/submit")
                    .RouteParameter<string>("id").Returns<Order>().Result<Outcome>(ApiResultKind.Conflict).Transition(SubmitTransition.Reference).Build();
                bindings.Create(create, EntityCreationPolicy.ReplaceExisting, partition => new Order("one", partition, "Draft"), state => state.Id, state => TypedResults.Created("/orders/one", state))
                    .Get(get, state => TypedResults.Ok(state))
                    .Transition(submit, SubmitTransition).Input(request => new Submit(request.RequiredEntityId))
                    .OnApplied((state, outcome) => TypedResults.Ok(state)).OnRejected(outcome => TypedResults.Conflict(outcome));
            }
            else
            {
                bindings.Create("Create", "/orders", EntityCreationPolicy.ReplaceExisting, partition => new Order("one", partition, "Draft"), state => state.Id, state => TypedResults.Created("/orders/one", state))
                    .Get("Get", "/orders/{id}", state => TypedResults.Ok(state))
                    .Transition("Submit", "/orders/{id}/submit", SubmitTransition).Input(request => new Submit(request.RequiredEntityId))
                    .OnApplied((state, outcome) => TypedResults.Ok(state)).OnRejected(outcome => TypedResults.Conflict(outcome));
            }
        });
        Assert.Throws<InvalidOperationException>(() => retained!.Map(app));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/orders", null)).StatusCode);
        var created = await client.GetFromJsonAsync<Order>("/orders/one");
        Assert.Equal("Draft", created!.Status);
        Assert.Equal("configured-partition", created.Partition);
        var submitted = await client.PostAsync("/orders/one/submit", null);
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        Assert.Equal("Submitted", (await submitted.Content.ReadFromJsonAsync<Order>())!.Status);
        var rejected = await client.PostAsync("/orders/one/submit", null);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal("Submitted", (await rejected.Content.ReadFromJsonAsync<Outcome>())!.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/orders/missing")).StatusCode);
        await app.StopAsync();
    }

    [Fact]
    public void Create_if_absent_requires_native_capability_during_registration()
    {
        var bindings = new TypedEntityApiBindings<Order>(Entity, new UnsupportedCreationRepository(), "local");
        var endpoint = Cohesive.Api.Api.Define().Entity<Order>().Command("Create").Route("POST", "/orders")
            .Returns<Order>(ApiResultKind.Created).Build();
        Assert.Throws<NotSupportedException>(() => bindings.Create(endpoint, EntityCreationPolicy.IfAbsent,
            partition => new Order("one", partition, "Draft"), value => value.Id,
            value => TypedResults.Created("/orders/one", value)));
    }

    sealed class UnsupportedCreationRepository : IEntityRepository
    {
        public Cohesive.Transitions.Model.EntityDefinition EntityDefinition => Entity;
        public string? IdentityField => "Id";
        public Task<EntitySnapshot?> TryGet(OperationContext context, string id, EntityReadOptions? options = null) =>
            throw new InvalidOperationException("Registration must not perform reads.");
        public Task<EntitySnapshot> Upsert(OperationContext context, EntityWriteRequest write) =>
            throw new InvalidOperationException("Registration must not perform writes.");
    }

    [Fact]
    public async Task Create_if_absent_returns_conflict_without_overwriting_existing_state()
    {
        var repository = new InMemoryEntityOutboxRepository(Entity, partitionKeyFieldName: "Partition");
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRequestOperationContext();
        await using var app = builder.Build();
        app.UseRequestOperationContext();
        var endpoint = Cohesive.Api.Api.Define().Entity<Order>().Command("Create").Route("POST", "/orders")
            .Returns<Order>(ApiResultKind.Created).Build();
        app.MapEntityApi<Order>(Entity, repository, "local", bindings => bindings.Create(endpoint, EntityCreationPolicy.IfAbsent,
            partition => new Order("one", partition, "Draft"), value => value.Id,
            value => TypedResults.Created("/orders/one", value)));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/orders", null)).StatusCode);
        var before = await repository.TryGet(OperationContext.Create(), "one", new(partitionKey: "local"));
        var rejected = await client.PostAsync("/orders", null);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains(ApiProblemCodes.ConcurrencyConflict, await rejected.Content.ReadAsStringAsync());
        Assert.Equal(before, await repository.TryGet(OperationContext.Create(), "one", new(partitionKey: "local")));
        Assert.Equal(0, before!.Entity.Version);
        await app.StopAsync();
    }

    [Fact]
    public async Task Registration_rejects_mismatched_response_duplicate_and_incomplete_binding()
    {
        var repository = new InMemoryEntityOutboxRepository(Entity, partitionKeyFieldName: "Partition");
        var bindings = new TypedEntityApiBindings<Order>(Entity, repository, "local");
        var wrong = Cohesive.Api.Api.Define().Entity<Order>().Query("Get").Route("GET", "/orders/{id}").Returns<string>().Build();
        Assert.Throws<ArgumentException>(() => bindings.Get(wrong, state => TypedResults.Ok(state)));
        var good = Cohesive.Api.Api.Define().Entity<Order>().Query("Get").Route("GET", "/orders/{id}").Returns<Order>().Build();
        var foreign = Cohesive.Api.Api.Define().Entity<Outcome>().Query("Foreign").Route("GET", "/foreign/{id}").Returns<Order>().Build();
        Assert.Throws<ArgumentException>(() => bindings.Get(foreign, state => TypedResults.Ok(state)));
        var wrongTransition = Cohesive.Api.Api.Define().Entity<Order>().Command("Submit").Route("POST", "/orders/{id}/submit").Returns<Order>().Build();
        Assert.Throws<ArgumentException>(() => new TypedEntityApiBindings<Order>(Entity, repository, "local")
            .Transition(wrongTransition, SubmitTransition).Input(request => new Submit(request.RequiredEntityId))
            .OnApplied((state, outcome) => TypedResults.Ok(state)));
        bindings.Get(good, state => TypedResults.Ok(state));
        Assert.Throws<InvalidOperationException>(() => bindings.Get(good, state => TypedResults.Ok(state)));
        var incomplete = bindings.Transition("Submit", "/orders/{id}/submit", SubmitTransition)
            .Input(request => new Submit(request.RequiredEntityId));
        Assert.Throws<InvalidOperationException>(() => incomplete.Input(request => new Submit(request.RequiredEntityId)));
        await using var app = WebApplication.CreateBuilder().Build();
        Assert.Throws<InvalidOperationException>(() => bindings.Map(app));
    }
}
