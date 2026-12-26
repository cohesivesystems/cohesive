using System.Text.Json.Serialization;
using Cohesive.Adapters.Postgres;
using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Storage;
using Cohesive.Tests.Postgres;
using Cohesive.Transitions.Execution;
using Npgsql;

namespace Cohesive.Tests.ExecutionKernel;

[JsonConverter(typeof(JsonStringEnumConverter<SubmissionStatus>))]
public enum SubmissionStatus { Submitted, [JsonStringEnumMemberName("OrderArchived")] Archived }
public enum PlainStatus { Submitted, Archived }

[GenerateProcessDefinition(nameof(Run))]
public static partial class ComparedOutcome
{
    static async ProcessTask<string> Run(ProcessContext process, SubmissionStatus status)
    {
        if (status == SubmissionStatus.Archived)
            return "OrderArchived";
        return "Submitted";
    }
}

[GenerateProcessDefinition(nameof(Run))]
public static partial class SwitchedOutcome
{
    static async ProcessTask<string> Run(ProcessContext process, SubmissionStatus status)
    {
        switch (status)
        {
            case SubmissionStatus.Archived: return "OrderArchived";
            case SubmissionStatus.Submitted: return "Submitted";
        }
        return process.Unreachable<string>();
    }
}

[GenerateProcessDefinition(nameof(Run))]
public static partial class PlainOutcome
{
    static async ProcessTask<string> Run(ProcessContext process, PlainStatus status)
    {
        if (status != PlainStatus.Archived)
            return "Submitted";
        switch (status)
        {
            case PlainStatus.Archived: return "Archived";
            default: return "Unexpected";
        }
    }
}

public sealed partial class ProcessComputationAuthoringTests
{
    public sealed record Submission(string Id, string Tenant, int Attempts);
    public sealed record Submit(bool Allowed);
    public sealed record Attempted(int Count);

    static DomainEntity<Submission> Submissions() => new DomainModelBuilder().Entity<Submission>("test/submissions");
    static readonly Submission Before = new("a", "tenant", 0);

    static Transition<Submission, Submit, SubmissionStatus> Aliased(DomainEntity<Submission> submissions) => submissions.Transition<Submit, SubmissionStatus>(
        new("test/submit"), new("1"), t => t
            .Requires((_, c) => c.Allowed, (_, _) => SubmissionStatus.Archived)
            .Set(s => s.Attempts, (s, _) => s.Attempts + 1)
            .Return(SubmissionStatus.Submitted));

    static Transition<Submission, Submit, PlainStatus> Plain(DomainEntity<Submission> submissions) => submissions.Transition<Submit, PlainStatus>(
        new("test/plain"), new("1"), t => t
            .Requires((_, c) => c.Allowed, (_, _) => PlainStatus.Archived)
            .Set(s => s.Attempts, (s, _) => s.Attempts + 1)
            .Return(PlainStatus.Submitted));

    static ObservationValue Direct<T>(Transition<Submission, Submit, T> model, bool accepted)
    {
        var plan = OfflineTransition.Prepare(model).Plan;
        var decision = TransitionReferenceInterpreter.DecideFullState(plan, new("direct"),
            PortableValue.Concrete(plan.Definition.Input, ObservationValue.FromObject(new Submit(accepted))),
            PortableValue.Concrete(plan.Definition.Observation, ObservationValue.FromObject(Before)));
        Assert.Equal(accepted, decision.IsAccepted);
        return decision.Outcome?.Value ?? throw new InvalidOperationException("Missing direct outcome.");
    }

    static void CheckProcess(CompiledProcessPlan plan, ObservationValue value)
    {
        var attempt = new ProcessContinuationIdentity(new("submission"), new("attempt"));
        var state = ProcessReferenceInterpreter.Create(plan, attempt, PortableValue.Concrete(plan.Definition.Input, value));
        var decision = ProcessReferenceInterpreter.Activate(plan, state,
            Activation(plan, attempt, "start", ProcessActivationCause.Start, new(2026, 8, 22, 10, 0, 0, TimeSpan.Zero)),
            EchoRelationHost.Instance);
        Assert.Equal(ProcessActivationDisposition.Completed, decision.Disposition);
        Assert.Equal(value, decision.State.Terminal.Detail?.Value?.Value);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void EnumOutcome_Alias(bool accepted, bool comparison)
    {
        var value = Direct(Aliased(Submissions()), accepted);
        Assert.Equal(accepted ? "Submitted" : "OrderArchived", value.String);
        var generated = comparison ? ComparedOutcome.Define(Metadata()) : SwitchedOutcome.Define(Metadata());
        Assert.True(generated.IsValid, Format(generated.Validation));
        CheckProcess(Assert.IsType<CompiledProcessPlan>(generated.Compile(new ProcessDefinitionValidationContext()).Plan), value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnumOutcome_Plain(bool accepted)
    {
        var value = Direct(Plain(Submissions()), accepted);
        Assert.Equal(accepted ? "Submitted" : "Archived", value.String);
        var generated = PlainOutcome.Define(Metadata());
        Assert.True(generated.IsValid, Format(generated.Validation));
        CheckProcess(Assert.IsType<CompiledProcessPlan>(generated.Compile(new ProcessDefinitionValidationContext()).Plan), value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnumOutcome_Offline(bool accepted)
    {
        var submissions = Submissions();
        var alias = OfflineTransition.Prepare(Aliased(submissions)).Execute(Before, new(accepted), new("alias"));
        Assert.Equal(accepted ? SubmissionStatus.Submitted : SubmissionStatus.Archived, alias.Outcome);
        var runner = OfflineTransition.Prepare(Plain(submissions));
        var preview = runner.WhenChanged(s => s.Attempts, submissions.Event<Attempted>(),
            (_, after) => new Attempted(after.Attempts));
        var (result, fact) = preview.Execute(Before, new(accepted), new("preview"));
        Assert.Equal(accepted ? PlainStatus.Submitted : PlainStatus.Archived, result.Outcome);
        Assert.Equal(accepted, result.IsAccepted);
        Assert.Equal(accepted ? 1 : 0, result.State.Attempts);
        Assert.Equal(accepted, fact is not null);
    }

    [Theory]
    [InlineData("Archived")]
    [InlineData("orderarchived")]
    [InlineData("Unknown")]
    [InlineData("1")]
    public void EnumOutcome_DecoderRejectsNonCanonicalNames(string name)
    {
        Assert.Throws<System.Text.Json.JsonException>(() =>
            TransitionDecision.DecodeOutcome<SubmissionStatus>(ObservationValue.FromString(name)));
    }

    [Fact]
    public void EnumOutcome_DecoderRejectsNumericTokens()
    {
        Assert.Throws<System.Text.Json.JsonException>(() =>
            TransitionDecision.DecodeOutcome<PlainStatus>(ObservationValue.FromObject(1)));
    }

    static Transition<Submission, Submit, PlainStatus> Invalid(DomainEntity<Submission> entity) =>
        entity.Transition<Submit, PlainStatus>(new("test/invalid"), new("1"), t => t.Return((PlainStatus)42));

    [Fact]
    public void EnumOutcome_UnknownIsRejectedBeforeExecution()
    {
        var model = Invalid(Submissions());
        Assert.Throws<ArgumentException>(() => OfflineTransition.Prepare(model));
        foreach (var process in new[] { ComparedOutcome.Define(Metadata()), SwitchedOutcome.Define(Metadata()) })
        {
            var plan = Assert.IsType<CompiledProcessPlan>(process.Compile(new ProcessDefinitionValidationContext()).Plan);
            var invalid = PortableValue.Concrete(plan.Definition.Input, ObservationValue.FromString("Archived"));
            Assert.Throws<ArgumentException>(() => ProcessReferenceInterpreter.Create(plan,
                new ProcessContinuationIdentity(new("submission"), new("attempt")), invalid));
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task EnumOutcome_PostgresApplied() => RunLocal(allowed: true);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task EnumOutcome_PostgresRejected() => RunLocal(allowed: false);

    static async Task RunLocal(bool allowed)
    {
        var submissions = Submissions();
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "submission_" + Guid.NewGuid().ToString("N");
        var storage = PostgresPersistenceBindings.Define(new("local"), b => b
            .Entity(submissions, PostgresEntityRepositoryMapping.For(submissions).Table("public", table)
                .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant").Column(x => x.Attempts, "attempts").Build()))
            .Bind(db, "test");
        var invalid = Invalid(submissions);
        Assert.Throws<ArgumentException>(() => storage.PrepareTransition(submissions, invalid));
        var context = OperationContext.Create();
        async Task Check<T>(Transition<Submission, Submit, T> model, T submitted, T archived)
        {
            var prepared = storage.PrepareTransition(submissions, model);
            var result = await storage.InTransactionAsync(tx => prepared.ApplyAsync(tx, context,
                Before.Tenant, Before.Id, new(allowed), new($"apply/{typeof(T).Name}/{allowed}")));
            Assert.NotNull(result);
            Assert.Equal(allowed ? submitted : archived, result.Outcome);
        }
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {table}(id text, tenant text, attempts integer, observation_version bigint NOT NULL,
                    PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES('a','tenant',0,0);
                """);
            await setup.ExecuteNonQueryAsync();
            await Check(Aliased(submissions), SubmissionStatus.Submitted, SubmissionStatus.Archived);
            await Check(Plain(submissions), PlainStatus.Submitted, PlainStatus.Archived);
            await using var count = db.CreateCommand($"SELECT attempts FROM {table}");
            Assert.Equal(allowed ? 2 : 0, await count.ExecuteScalarAsync());
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {table}");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
