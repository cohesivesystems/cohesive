using Cohesive.Api;
using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Prelude;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.IR;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

internal enum Fulfilment { Queued, Changed, Missing }

[Process("shop/queue", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class QueueOrder : ProcessModel<string, Fulfilment>
{
    protected override async ProcessTask<Fulfilment> Execute(ProcessContext process, string input)
    {
        var order = await process.PointRead(Orders, input);
        if (order.Entity == null) return Fulfilment.Missing;
        return Fulfilment.Queued;
    }
}

[Process("shop/finish", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class FinishOrder : ProcessModel<string, Fulfilment>
{
    protected override async ProcessTask<Fulfilment> Execute(ProcessContext process, string input)
    {
        var order = await process.PointRead(Orders, input);
        return order.Entity == null ? Fulfilment.Missing : Fulfilment.Changed;
    }
}

[Process("shop/either", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class EitherResult : ProcessModel<string, Fulfilment>
{
    protected override async ProcessTask<Fulfilment> Execute(ProcessContext process, string input)
    {
        var order = await process.PointRead(Orders, input);
        return order.Entity == null ? Fulfilment.Queued : Fulfilment.Changed;
    }
}

internal sealed record DynamicInput(string Id, Fulfilment Result);

[Process("shop/dynamic", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class DynamicResult : ProcessModel<DynamicInput, Fulfilment>
{
    protected override async ProcessTask<Fulfilment> Execute(ProcessContext process, DynamicInput input)
    {
        var order = await process.PointRead(Orders, input.Id);
        if (order.Entity == null) return Fulfilment.Missing;
        return input.Result;
    }
}

public sealed class SubjectSuccessTests
{
    static ServiceSubjectBuilder<Fulfilment> Shared(bool reverse = false) =>
        Service.Define(new("shop/tasks"), new("1"), AtomicOrder.Source)
            .Subjects<Fulfilment>(new("write"), TimeSpan.FromSeconds(5), rules =>
            {
                if (reverse) rules.NoContent(Fulfilment.Changed).Accepted(Fulfilment.Queued);
                else rules.Accepted(Fulfilment.Queued).NoContent(Fulfilment.Changed);
                rules.NotFound(Fulfilment.Missing);
            });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EachOperationExposesOnlyItsOwnSuccess(bool reverse)
    {
        var prefix = Shared(reverse);
        var group = prefix.Post("queue", "/queue/{id}", new QueueOrder())
            .Post("finish", "/finish/{id}", new FinishOrder()).Build();
        Check(group.Commands.Single(c => c.OperationId == "queue").Responses,
            Fulfilment.Queued, ApiResultKind.Accepted, 202, Fulfilment.Changed);
        Check(group.Commands.Single(c => c.OperationId == "finish").Responses,
            Fulfilment.Changed, ApiResultKind.NoContent, 204, Fulfilment.Queued);
        var again = prefix.Post("finish", "/again/{id}", new FinishOrder()).Build();
        Check(again.Commands.Single().Responses, Fulfilment.Changed, ApiResultKind.NoContent, 204, Fulfilment.Queued);
    }

    static void Check(SubjectProcessResponses<Fulfilment> response, Fulfilment outcome, ApiResultKind kind,
        int status, Fulfilment other)
    {
        var operation = response.Endpoint.Operation;
        var success = Assert.Single(operation.Results, r => r.Kind is ApiResultKind.Accepted or ApiResultKind.NoContent);
        Assert.Same(success, operation.PrimaryResult);
        Assert.Equal(kind, success.Kind);
        Assert.Equal(typeof(void), success.BodyType);
        Assert.Equal(status, success.Http!.StatusCode);
        Assert.Equal(status, response.Status(outcome));
        Assert.Equal(404, response.Status(Fulfilment.Missing));
        Assert.Throws<InvalidOperationException>(() => response.Status(other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TypedAndEmptySuccessesAreScopedToTheirOwnRoutes(bool reverse)
    {
        var builder = Service.Define(new("shop/tasks"), new("1"), AtomicOrder.Source)
            .Subjects<Fulfilment>(new("write"), rules =>
            {
                if (reverse) rules.Accepted(Fulfilment.Queued).Ok(Fulfilment.Changed);
                else rules.Ok(Fulfilment.Changed).Accepted(Fulfilment.Queued);
                rules.NotFound(Fulfilment.Missing);
            });
        var group = builder.Post("queue", "/queue/{id}", new QueueOrder())
            .Post<string>("either", "/either/{id}", new EitherResult(),
                (_, id) => Task.FromResult(SubjectResult<string>.Ok(id))).Build();
        Check(group.Commands[0].Responses, Fulfilment.Queued, ApiResultKind.Accepted, 202, Fulfilment.Changed);
        var mixed = group.Commands[1].Responses;
        Assert.Equal(ApiResultKind.Success, mixed.Endpoint.Operation.PrimaryResult.Kind);
        Assert.Equal(typeof(string), mixed.Endpoint.Operation.ResponseType);
        Assert.Equal(200, mixed.Status(Fulfilment.Changed));
        Assert.Equal(202, mixed.Status(Fulfilment.Queued));
        Assert.Equal(404, mixed.Status(Fulfilment.Missing));
        var missing = builder.Post("either", "/either/{id}", new EitherResult());
        Assert.Equal("services.subjectProjection", Assert.Throws<PreparationArgumentException>(() => missing.Build()).Code);
    }

    [Fact]
    public void AmbiguousAndDynamicResultsAreRejectedDuringRegistration()
    {
        var either = Shared().Post("either", "/either/{id}", new EitherResult());
        var mixed = Assert.Throws<PreparationArgumentException>(() => either.Build());
        Assert.Equal("services.subjectSuccessConflict", mixed.Code);
        Assert.Contains("either", mixed.Message);
        var dynamicResult = Shared().Post("dynamic", "/dynamic/{id}", new DynamicResult(),
            (string id, DynamicInput body) => new DynamicInput(id, body.Result));
        var unknown = Assert.Throws<PreparationArgumentException>(() => dynamicResult.Build());
        Assert.Equal("services.subjectSuccessConflict", unknown.Code);
        Assert.Contains("statically", unknown.Message);
    }
}
