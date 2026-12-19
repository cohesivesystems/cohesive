using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Machines;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Machines;

namespace Cohesive.Tests.Storage.Conformance;

public sealed class HistoricalSimulationTests
{
    [JsonConverter(typeof(JsonStringEnumConverter<Phase>))]
    public enum Phase { Ready, Done }

    [DomainEntity(typeof(Module), "preview/job")]
    public sealed record Job([property: JsonPropertyName("phase")] Phase Status, int Remaining, string Private);
    public sealed record Finish(int Amount);
    sealed class Module { }

    [Fact]
    public async Task MachineGuardsAndDiscriminatorUseHistoricalValues()
    {
        var machine = Machine.Define("job", "1");
        var states = machine.EnumStates(Phase.Ready, finals: [Phase.Done]);
        var finish = machine.Action("finish");
        finish.Edge().From(states[Phase.Ready]).To(states[Phase.Done])
            .When((Job job, Finish step) => job.Remaining == step.Amount);
        var binding = states.Bind((Job job) => job.Status);
        var job = new DomainModelBuilder().Discover(DomainDiscovery.For<Module>().WithMachine(binding)).Entity<Job>();
        var transition = job.Transition<Finish, bool>(new("preview/finish"), new("1"),
            t => t.Move(finish, (_, _) => false).Return(true));
        var runtime = EntityRuntime.For(job).EventSourced();
        var incomplete = runtime.Audit(a => a.WithAttribution().Field(x => x.Status));
        var complete = runtime.Audit(a => a.WithAttribution().Field(x => x.Status, name: "stage").Field(x => x.Remaining));
        HistoricalSimulation<Job, Finish> Prepare(EntityRuntime<Job> model) =>
            new History(model).Simulation<Finish>((_, _) => new(Phase.Done, 99, ""), _ => "finish", maximumSteps: 3)
                .Command("finish", transition, input => input);
        Assert.Throws<NotSupportedException>(() => Prepare(incomplete));
        var plan = Prepare(complete);
        var trace = await plan.RunAsync("tenant", "subject", 1, [new(3), new(2), new(2)]);
        Assert.Equal([false, true, false], trace!.Select(step => step.IsAccepted));
        Assert.Equal([Phase.Ready, Phase.Done, Phase.Done], trace!.Select(step => step.State.Status));
        Assert.Equal([2, 2, 2], trace!.Select(step => step.State.Remaining));
    }

    sealed class History(EntityRuntime<Job> model) : EntityHistory<Job>(model, new Reader(model.AuditPolicy!))
    {
        protected override Task<RecordedEvent<TFact>?> LookupAsync<TFact>(EntityEventRelation<Job, TFact> source,
            string partition, string id, Guid changeId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulation should only need the timeline.");
    }

    sealed class Reader(EntityAuditPolicy policy) : IEntityAuditReader
    {
        public AuditWriterCoverage Coverage => AuditWriterCoverage.Repository;
        public EntityAuditPolicy Policy => policy;
        public Task<EntityTimeline?> ReadAsync(string partitionKey, string id, int maximumSnapshots = 1000,
            CancellationToken cancellationToken = default) => Task.FromResult(policy.Project(id, [
                JsonSerializer.SerializeToElement(new object[] { "Ready", 3 }),
                JsonSerializer.SerializeToElement(new object[] { "Ready", 2 }),
                JsonSerializer.SerializeToElement(new object[] { "Done", 0 })
            ]));
    }
}
