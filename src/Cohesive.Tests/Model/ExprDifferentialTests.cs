using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Expressions;
using static Cohesive.Model.ObservationChange;
using V = Cohesive.Model.ObservationValue;

namespace Cohesive.Tests.Model;

public sealed class ExprDifferentialTests
{
    static V Row(params (string Name, V Value)[] fields) =>
        V.FromObject(fields.ToDictionary(f => f.Name, f => f.Value, StringComparer.Ordinal));

    [Fact]
    public void StablePredicateStopsPropagationButAdvancesItsTypedOperands()
    {
        var x = new FieldRefExpr(FieldPath.FromField("x"), new ScalarTypeRef(ScalarTypeKind.Int64));
        var plan = Expr.If(Expr.Gt(x, Expr.Field("y")), Expr.Const(1), Expr.Const(0)).Differentiate();
        var initial = plan.Initialize(V.FromObject(new { x = 2, y = 1 }));
        var stable = initial.Apply(Edit(("x", new Replace(V.FromInt64(5)))));
        Assert.Equal(2, stable.EvaluatedNodes);
        Assert.IsType<Unchanged>(stable.Change);
        var raise = Edit(("y", new Replace(V.FromInt64(3))));
        Assert.Equal(V.FromInt64(1), stable.State.Apply(raise).State.Value);
        Assert.Equal(V.FromInt64(0), initial.Apply(raise).State.Value);
    }

    [Fact]
    public void IdentityReusesStateWithoutAllocatingEvenForLargeNestedValues()
    {
        var values = V.FromArray([.. Enumerable.Range(0, 1024).Select(i => V.FromInt64(i))]);
        var state = Expr.Field("row.values").Differentiate().Initialize(Row(("row", Row(("values", values)))));
        var identity = V.Changes.Identity;
        var next = state.Apply(identity);
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 256; i++)
            next = next.State.Apply(identity);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Same(state, next.State);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void NestedEditsComposeAndPreservePresenceAndLiteralNames()
    {
        var initial = Row(("a", Row(("b", V.Null))), ("a.b", V.FromInt64(3)));
        var first = Edit(("a", Edit(("b", new Remove()), ("B", new Replace(V.Null)))));
        var second = Edit(("a.b", new Replace(V.FromInt64(4))), ("x", new Replace(V.Undefined)));
        var expected = Row(("a", Row(("B", V.Null))), ("a.b", V.FromInt64(4)), ("x", V.Undefined));
        Assert.Equal(initial, V.Changes.Apply(initial, V.Changes.Identity));
        Assert.True(first.Affects(FieldPath.Parse("a.b")));
        Assert.True(first.Affects(FieldPath.Parse("a")));
        Assert.False(first.Affects(FieldPath.FromField("a.b")));
        var composed = V.Changes.Compose(initial, first, second);
        Assert.Equal(expected, V.Changes.Apply(initial, composed));
        Assert.Equal(expected, V.Changes.Apply(initial, V.Changes.Diff(initial, expected)));
        Assert.Equal(initial, V.Changes.Apply(expected, V.Changes.Diff(expected, initial)));
        Assert.IsType<Unchanged>(V.Changes.Compose(initial, composed, V.Changes.Diff(expected, initial)));
        Assert.Throws<ArgumentException>(() => Edit(("a", new Remove()), ("a", new Replace(V.Null))));
        Assert.Throws<ArgumentException>(() => V.Changes.Apply(initial, new Remove()));
        Assert.Throws<ArgumentException>(() => V.Changes.Apply(V.Null, first));
    }

    [Fact]
    public void EqualNumericValuesCanChangeRepresentationEvenInsideArrays()
    {
        var a = Row(("x", V.FromArray([V.FromInt64(1)])));
        var b = Row(("x", V.FromArray([V.FromDouble(1)])));
        Assert.Equal(a, b);
        var step = Expr.Field("x").Differentiate().Initialize(a).Apply(V.Changes.Diff(a, b));
        Assert.IsType<Replace>(step.Change);
        Assert.Equal(ObservationValueKind.Double, step.State.Value.Array[0].Kind);
        Assert.IsType<Unchanged>(V.Changes.Diff(V.FromInt64(1), V.FromDecimal(1)));
        Assert.IsType<Replace>(V.Changes.Diff(V.FromDouble(1), V.FromDouble(Math.BitIncrement(1))));
    }

    [Fact]
    public void ProjectionOnlyEmitsChangedFieldsAndRetainsTheNewInputWhenOutputIsStable()
    {
        var price = Expr.Field("Order.Price");
        var plan = Expr.Call(ExprFunctionNames.Object,
            Expr.Const("Total"), Expr.Mul(price, Expr.Field("Quantity")),
            Expr.Const("Status"), Expr.Call(ExprFunctionNames.Object,
                Expr.Const("Expensive"), Expr.Gt(price, Expr.Const(100)))).Differentiate();
        var multiply = Assert.IsType<BinaryExpr>(plan.Inputs[1].Update);
        Assert.Equal(Expr.Param("0"), multiply.Left);
        Assert.Equal(Expr.Param("1"), multiply.Right);
        var state = plan.Initialize(V.FromObject(new { Order = new { Price = 40 }, Quantity = 2 }));
        var unrelated = state.Apply(Edit(("Memo", new Replace(V.Null))));
        Assert.Equal(0, unrelated.EvaluatedNodes);
        Assert.IsType<Unchanged>(unrelated.Change);
        var step = state.Apply(Edit(("Order", Edit(("Price", new Replace(V.FromInt64(45)))))));
        Assert.Equal("Total", Assert.Single(Assert.IsType<ObservationChange.Record>(step.Change).Fields).Key);
        Assert.Equal(Row(("Total", V.FromInt64(90)), ("Status", Row(("Expensive", V.FromBool(false))))), step.State.Value);
        Assert.Equal(step.State.Value, V.Changes.Apply(state.Value, step.Change));
        Assert.Equal(plan.Evaluate(state.Input), state.Value);
        Assert.Equal(0, step.State.Apply(V.Changes.Identity).EvaluatedNodes);
    }

    [Fact]
    public void DormantBranchesNeverEvaluateOrResurrectStaleValues()
    {
        var plan = Expr.If(Expr.Field("on"), Expr.Div(Expr.Const(12), Expr.Field("n")), Expr.Const(3)).Differentiate();
        var start = plan.Initialize(V.FromObject(new { on = true, n = 2 }));
        var off = start.Apply(Edit(("on", new Replace(V.FromBool(false))), ("n", new Replace(V.FromInt64(0)))));
        Assert.Equal(V.FromInt64(3), off.State.Value);
        var dormant = off.State.Apply(Edit(("n", new Replace(V.FromInt64(4)))));
        Assert.Equal(0, dormant.EvaluatedNodes);
        var same = dormant.State.Apply(Edit(("on", new Replace(V.FromBool(true)))));
        Assert.IsType<Unchanged>(same.Change);
        var changed = same.State.Apply(Edit(("n", new Replace(V.FromInt64(3)))));
        Assert.Equal(V.FromInt64(4), changed.State.Value);
        Assert.Equal(V.FromInt64(6), start.Value);
    }

    [Fact]
    public void FailedUpdatesMatchTheReferenceErrorAndDoNotPoisonRetries()
    {
        foreach (var (expression, badValue) in new[]
        {
            (Expr.Div(Expr.Const(1), Expr.Field("x")), 0),
            (Expr.Mul(Expr.Const(decimal.MaxValue), Expr.Field("x")), 2)
        })
        {
            var plan = expression.Differentiate();
            var state = plan.Initialize(V.FromObject(new { x = 1 }));
            var invalid = V.FromObject(new { x = badValue });
            var full = Assert.Throws<PortableExpressionEvaluationException>(() => plan.Evaluate(invalid));
            var update = Assert.Throws<PortableExpressionEvaluationException>(() => state.Apply(V.Changes.Diff(state.Input, invalid)));
            Assert.Equal(full.Error, update.Error);
            Assert.Equal(full.Message, update.Message);
            Assert.Equal(state.Value, plan.Evaluate(state.Input));
            Assert.Equal(state.Value, state.Apply(V.Changes.Identity).State.Value);
        }
    }

    [Fact]
    public void MissingNullAndLazyBooleanOperandsStayDistinct()
    {
        var field = Expr.Field("p.q").Differentiate();
        var missing = field.Initialize(Row());
        Assert.Equal(V.Undefined, missing.Value);
        var explicitNull = missing.Apply(Edit(("p", new Replace(Row(("q", V.Null))))));
        Assert.Equal(V.Null, explicitNull.State.Value);
        Assert.Equal(V.Undefined, explicitNull.State.Apply(Edit(("p", new Remove()))).State.Value);

        var unsafeTest = Expr.Gt(Expr.Div(Expr.Const(1), Expr.Field("x")), Expr.Const(0));
        var boolean = Expr.Or(Expr.Not(Expr.Field("enabled")), Expr.And(Expr.Field("ok"), unsafeTest)).Differentiate();
        var state = boolean.Initialize(Row(("enabled", V.FromBool(false))));
        var next = state.Apply(Edit(("enabled", new Replace(V.FromBool(true))), ("ok", new Replace(V.FromBool(false)))));
        Assert.Equal(V.FromBool(false), next.State.Value);
        Assert.Throws<PortableExpressionEvaluationException>(() => next.State.Apply(Edit(("ok", new Replace(V.FromBool(true))))));
    }

    [Fact]
    public void GeneratedEditsAgreeWithFullEvaluationForAllScalarOperators()
    {
        var x = Expr.Field("x");
        var y = Expr.Field("y");
        var arithmetic = Expr.Div(Expr.Mul(Expr.Add(x, y), Expr.Sub(x, y)), y);
        var expression = Expr.Call(ExprFunctionNames.Object,
            Expr.Const("n"), Expr.If(Expr.Eq(y, Expr.Const(0)), x, arithmetic),
            Expr.Const("p"), Expr.And(Expr.Ge(x, y), Expr.Or(Expr.Lt(x, Expr.Const(8)), Expr.Ne(x, y))),
            Expr.Const("q"), Expr.Not(Expr.Le(x, y)));
        var plan = expression.Differentiate();
        var state = plan.Initialize(V.FromObject(new { x = 0, y = 0 }));
        var random = new Random(166);
        for (int i = 0; i < 500; i++)
        {
            var input = V.FromObject(new { x = random.Next(-9, 10), y = random.Next(-4, 5) });
            var step = state.Apply(V.Changes.Diff(state.Input, input));
            var expected = plan.Evaluate(input);
            Assert.Equal(input, step.State.Input);
            Assert.Equal(expected, step.State.Value);
            Assert.Equal(expected, V.Changes.Apply(state.Value, step.Change));
            state = step.State;
        }
    }

    [Fact]
    public void CompilationRejectsUnsupportedNodesEvenInDormantBranches()
    {
        var error = Assert.Throws<NotSupportedException>(() =>
            Expr.If(Expr.Const(true), Expr.Const(1), Expr.Call("custom")).Differentiate());
        Assert.Contains("custom", error.Message);
        Assert.Throws<NotSupportedException>(() => Expr.Field(new ValueBindingId("source"), "x").Differentiate());
        Assert.Throws<NotSupportedException>(() => Expr.Param("0").Differentiate());
    }
}
