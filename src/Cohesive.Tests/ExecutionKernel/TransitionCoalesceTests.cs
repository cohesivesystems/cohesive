using Cohesive.Execution;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.Execution;

namespace Cohesive.Tests.ExecutionKernel;

public sealed class TransitionCoalesceTests
{
    sealed record Booking(int Start, int? AssignedFrom, string? Note = null, bool? Enabled = null);
    sealed record Change(int At, int Divisor = 1);

    [Theory]
    [InlineData(null, 10, false)]
    [InlineData(null, 11, true)]
    [InlineData(0, 1, true)]
    [InlineData(20, 20, false)]
    [InlineData(20, 21, true)]
    public void GuardUsesCurrentInterval(int? assignedFrom, int at, bool expected)
    {
        var entity = new DomainModelBuilder().Entity<Booking>("bookings");
        var plan = OfflineTransition.Prepare(entity.Transition<Change, bool>(new("switch"), new("1"), t => t
            .Requires((s, c) => c.At > (s.AssignedFrom ?? s.Start), (_, _) => false)
            .Set(s => s.AssignedFrom, (_, c) => (int?)c.At)
            .Return(true)));
        var result = plan.Execute(new Booking(10, assignedFrom), new Change(at), new("request"));
        Assert.Equal(expected, result.IsAccepted);
        if (expected)
            Assert.Equal(at, result.State.AssignedFrom);
    }

    [Fact]
    public void AssignmentsRetainZeroFalseAndEmptyText()
    {
        var entity = new DomainModelBuilder().Entity<Booking>("bookings");
        var plan = OfflineTransition.Prepare(entity.Transition<Change, bool>(new("resolve"), new("1"), t => t
            .Set(s => s.Start, (s, c) => s.AssignedFrom ?? c.At / c.Divisor)
            .Set(s => s.Note, (s, _) => s.Note ?? "default")
            .Set(s => s.Enabled, (s, _) => s.Enabled ?? true)
            .Return(true)));
        var kept = plan.Execute(new Booking(1, 0, "", false), new Change(10, 0), new("keep"));
        Assert.Equal(new Booking(0, 0, "", false), kept.State);
        var filled = plan.Execute(new Booking(1, null), new Change(10, 2), new("fill"));
        Assert.Equal(new Booking(5, null, "default", true), filled.State);
    }

    [Fact]
    public void ReadOnceAndFallBackOnlyForNullOrMissing()
    {
        var evaluator = new PortableExpressionReferenceEvaluator(TransitionExpressionLanguage.Capabilities, "test");
        var reads = new List<string>();
        var first = PortableExpressionValue.Unknown;
        var context = new PortableExpressionEvaluationContext.Callbacks
        {
            Binding = _ => throw new InvalidOperationException(),
            Field = (_, _) => throw new InvalidOperationException(),
            Parameter = name =>
            {
                reads.Add(name);
                return name == "first" ? first : PortableExpressionValue.Concrete(ObservationValue.FromString("second"));
            }
        };
        var expression = Expr.Coalesce(Expr.Param("first"), Expr.Param("second"));
        Assert.Equal(first, evaluator.Evaluate(expression, context));
        Assert.Equal(["first"], reads);
        foreach (var missing in new[] { PortableExpressionValue.Null, PortableExpressionValue.Absent,
                     new PortableExpressionValue(PortableValueState.Missing, default) })
        {
            reads.Clear();
            first = missing;
            Assert.Equal("second", evaluator.Evaluate(expression, context).Observation.GetString());
            Assert.Equal(["first", "second"], reads);
        }
    }
}
