using Cohesive.Adapters.AspNet.Services;
using Cohesive.Prelude;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.IR;
using Cohesive.Transitions.Authoring;
using Microsoft.AspNetCore.Builder;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

[Process("shop/strict", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class StrictBranch(Transition<Order, Unit, bool> action) : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var accepted = await process.Transition(action, input);
        if (!accepted)
            return Admission.Conflict;
        return Admission.Accepted;
    }
}

[Process("shop/handled", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class HandledBranch : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var accepted = await process.TryTransition(Confirm, input);
        if (!accepted)
            return Admission.Conflict;
        return Admission.Accepted;
    }
}

[Process("shop/explicit", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class ExplicitBranch : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var accepted = await process.Transition(Confirm, input, onRejection: TransitionRejection.ReturnOutcome);
        if (accepted == false)
            return Admission.Conflict;
        return Admission.Accepted;
    }
}

[Process("shop/comparison", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class ComparisonBranch : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var accepted = await process.Transition(Confirm, input);
        if (accepted != true)
            return Admission.Conflict;
        return Admission.Accepted;
    }
}

public sealed partial class ServiceSubjectRegistrationTests
{
    [Fact]
    public async Task PreflightChecksExactCommandBeforePreparingStorage()
    {
        var strict = new StrictBranch(Confirm);
        var api = new OrderApi(Command("confirm", strict, "write"));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddCohesiveServices(api, (_, _) => throw new Exception("Must not open storage."));
        await using var app = builder.Build();
        var checks = new WebApplicationPreflight(app).Service<OrderApi>("orders");
        var result = Assert.Single(await checks.Checks.EvaluateAsync());
        Assert.Equal("failed", result.Status);
        Assert.Equal("processes.unreachableRejection", result.Code);
        Assert.Contains("shop/strict", result.Message);
        Assert.Contains("shop/confirm", result.Message);
        Assert.Contains("TryTransition", result.Message);
        Assert.False(app.Lifetime.ApplicationStarted.IsCancellationRequested);
        Assert.False(Assert.Single(strict.Definition.Definition.Nodes.OfType<InvokeTransitionProcessNode>()).ReturnRejection);
    }

    [Fact]
    public void PreflightAllowsHandledRefusalsStrictWritesAndOrdinaryBooleanOutcomes()
    {
        new HandledBranch().ValidateRejectionHandling();
        new ExplicitBranch().ValidateRejectionHandling();
        Assert.ThrowsAny<PreparationException>(() => new ComparisonBranch().ValidateRejectionHandling());
        new AdmitOrder().ValidateRejectionHandling();
        new TryConfirm().ValidateRejectionHandling();
        var returnsFalse = Orders.Transition<bool>(new("shop/false"), new("1"),
            t => t.Requires(row => !row.Reserved, _ => false).Set(row => row.Reserved, true).Return(false));
        new StrictBranch(returnsFalse).ValidateRejectionHandling();
        Assert.ThrowsAny<PreparationException>(() => new StrictBranch(Confirm).ValidateRejectionHandling());
    }
}
