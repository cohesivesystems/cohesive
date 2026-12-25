using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.IR;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

[Process("shop/guarded", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class GuardedOrder : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var read = await process.PointRead(Orders, input);
        if (read.Entity == null) return Admission.Missing;
        if (read.Entity.Reserved) return Admission.Conflict;
        return Admission.Accepted;
    }
}

[Process("shop/open", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class CheckOpenOrder : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var read = await process.PointRead(Orders, input);
        var row = read.Entity;
        var open = row is not null && !row.Reserved;
        return open ? Admission.Accepted : Admission.Conflict;
    }
}

[Process("shop/fallback", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class OrderWithFallback : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var read = await process.PointRead(Orders, input);
        var blocked = read.Entity?.Reserved ?? true;
        return blocked ? Admission.Conflict : Admission.Accepted;
    }
}

[Process("shop/not-open", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class CheckBlockedOrder : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var read = await process.PointRead(Orders, input);
        if (read.Entity == null || read.Entity.Reserved) return Admission.Conflict;
        return Admission.Accepted;
    }
}

[Process("shop/conditional", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class ConditionalOrder : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var read = await process.PointRead(Orders, input);
        var blocked = read.Entity is null ? false : read.Entity.Reserved;
        return blocked ? Admission.Conflict : Admission.Accepted;
    }
}

[Process("shop/other", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class OtherOrder : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var read = await process.PointRead(Orders, input);
        var other = await process.PointRead(Orders, "other");
        if (read.Entity == null) return Admission.Missing;
        if (other.Entity!.Reserved) return Admission.Conflict;
        return Admission.Accepted;
    }
}

[Process("shop/suppressed", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class SuppressedOrder : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var read = await process.PointRead(Orders, input);
        var row = read.Entity!;
        if (row.Reserved) return Admission.Conflict;
        return Admission.Accepted;
    }
}

public sealed class PointReadGuardTests
{
    [Fact]
    public void SuppressionThroughAnAliasIsNotAGuard()
    {
        var model = new SuppressedOrder();
        Assert.Throws<ServiceBindingValidationException>(() =>
            Service.Define(new("shop/suppressed"), new("1"), model.Provenance).Operation("check").Run(model.Definition));
    }

    [Fact]
    public void GuardDoesNotProveAnotherRowExists()
    {
        var model = new OtherOrder();
        var error = Assert.Throws<ServiceBindingValidationException>(() =>
            Service.Define(new("shop/other"), new("1"), model.Provenance).Operation("check").Run(model.Definition));
        Assert.Contains("expr.result.typeMismatch", error.Message);
    }

    [Fact]
    public void SupportedGuardsRegisterWithoutAPostgresFixture()
    {
        foreach (var model in Supported())
            Service.Define(new("shop/guards"), new("1"), model.Process.Provenance)
                .Operation("check").Run(model.Process.Definition);
    }

    internal static (ProcessModel<string, Admission> Process, Admission Missing)[] Supported() =>
    [
        (new GuardedOrder(), Admission.Missing),
        (new CheckOpenOrder(), Admission.Conflict),
        (new CheckBlockedOrder(), Admission.Conflict),
        (new ConditionalOrder(), Admission.Accepted),
        (new OrderWithFallback(), Admission.Conflict)
    ];
}
