using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Expressions;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Execution;

namespace Cohesive.Tests.Storage.Conformance;

public sealed class EntityEventProjectionTests
{
    public sealed record Account(decimal Balance);
    public sealed record PaymentPosted(decimal Debit, decimal Fee);
    public sealed record Inventory(Stock Stock, string Note);
    public sealed record Stock(int OnHand, int Reserved);

    static EntityStreamEntry Opening<T>(DomainEntity<T> entity, T value) where T : notnull
    {
        var snapshot = entity.Definition.CreateState("a", ObservationValue.FromObject(value).Fields!).Snapshot;
        return new(1, snapshot.Version, snapshot, [], null, null);
    }

    static EntityProjectionUpdate Check(EntityEventPolicy policy, ExprDifferential plan,
        EntityEventProjection projection, EntityStreamEntry entry)
    {
        var expected = policy.Apply(projection.Action, entry);
        var update = projection.Apply(entry);
        var before = projection.Action.State.Observation.Value;
        var after = expected.State.Observation.Value;
        Assert.Equal(expected, update.Next.Action);
        Assert.Equal(after, ObservationValue.Changes.Apply(before, update.EntityChange));
        Assert.IsType<ObservationChange.Unchanged>(
            ObservationValue.Changes.Diff(after, ObservationValue.Changes.Apply(before, update.EntityChange)));
        Assert.Equal(plan.Evaluate(after), update.Next.Value);
        Assert.Equal(update.Next.Value, ObservationValue.Changes.Apply(projection.Value, update.Change));
        return update;
    }

    [Fact]
    public void ArchivedAndActiveReducersPropagateTheirOwnEditsAcrossAStablePredicate()
    {
        using var reader = new StreamReader(typeof(EntityEventProjectionTests).Assembly.GetManifestResourceStream("payment-v1.json")!);
        var archived = DerivedEntityEvent.FromJson(reader.ReadToEnd());
        var accounts = new DomainModelBuilder().Entity<Account>("accounts");
        var posted = accounts.Event<PaymentPosted>(new("payment-posted"), new("2"));
        var charge = accounts.Transition<PaymentPosted, bool>(new("pay"), new("2"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Debit - c.Fee).Emit(posted).Return(true));
        var runtime = EntityRuntime.For(accounts).EventSourced().Retain(archived).Record(charge);
        var sources = runtime.EventsOf(posted).IncludeRevision(archived, d => d.Default(f => f.Fee, 99m)).Revisions;
        var policy = runtime.Events!;
        var plan = Expr.Gt(Expr.Field("Balance"), Expr.Const(100m)).Differentiate();
        var opening = Opening(accounts, new Account(300));
        var initial = policy.Project(opening, plan);
        EntityStreamEntry Fact(int step, int revision, object data)
        {
            var source = sources[revision].Source;
            return new(1 + step, opening.Version + step, null, [], source.Evolution,
                PortableValue.Concrete(source.Payload, ObservationValue.FromObject(data)));
        }

        var first = Fact(1, 1, new { Debit = 115m });
        var stable = Check(policy, plan, initial, first);
        Assert.IsType<ObservationChange.Unchanged>(stable.Change);
        Assert.Equal(ObservationValue.FromObject(new Account(185)), stable.Next.Action.State.Observation.Value);
        Assert.True(stable.EntityChange.Affects(FieldPath.Parse("Balance")));
        var second = Fact(2, 0, new PaymentPosted(80, 5));
        var changed = Check(policy, plan, stable.Next, second);
        Assert.Equal(ObservationValue.FromBool(false), changed.Next.Value);
        Assert.Equal(ObservationValue.FromBool(true), initial.Value);
        Assert.Throws<InvalidOperationException>(() => initial.Apply(second));
        Assert.Throws<InvalidOperationException>(() => stable.Next.Apply(first));
        Assert.Throws<InvalidOperationException>(() => stable.Next.Apply(second with { Reducer = first.Reducer }));
        Assert.Equal(changed.Next.Value, stable.Next.Apply(second).Next.Value);
    }

    [Fact]
    public void SequentialPaymentsMatchFullReplayAcrossBranchesAndRetries()
    {
        var accounts = new DomainModelBuilder().Entity<Account>("accounts");
        var posted = accounts.Event<PaymentPosted>();
        var charge = accounts.Transition<PaymentPosted, bool>(new("pay"), new("1"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Debit - c.Fee).Emit(posted).Return(true));
        var runtime = EntityRuntime.For(accounts).EventSourced().Record(charge);
        var source = runtime.EventsOf(posted).Definition;
        var policy = runtime.Events!;
        var balance = Expr.Field("Balance");
        var plan = Expr.Call(ExprFunctionNames.Object,
            Expr.Const("Overdrawn"), Expr.Gt(Expr.Const(0m), balance),
            Expr.Const("Available"), Expr.If(Expr.Gt(balance, Expr.Const(0m)), balance, Expr.Const(0m)))
            .Differentiate();
        var opening = Opening(accounts, new Account(5));
        var projection = policy.Project(opening, plan);
        decimal expected = 5;
        for (var i = 1; i <= 100; i++)
        {
            var payment = new PaymentPosted(i % 2 == 0 ? -10.25m : 9.75m, 0.25m);
            var entry = new EntityStreamEntry(i + 1, opening.Version + i, null, [], source.Evolution,
                PortableValue.Concrete(source.Payload, ObservationValue.FromObject(payment)));
            var step = Check(policy, plan, projection, entry);
            expected -= payment.Debit + payment.Fee;
            Assert.Equal(ObservationValue.FromObject(new { Overdrawn = expected < 0, Available = Math.Max(0, expected) }),
                step.Next.Value);
            Assert.Equal(step.Next.Value, projection.Apply(entry).Next.Value);
            projection = step.Next;
        }
    }

    [Fact]
    public void PatchReplaySkipsUnrelatedFieldsAndAdvancesAllCachedOperands()
    {
        var items = new DomainModelBuilder().Entity<Inventory>("inventory");
        var policy = EntityRuntime.For(items).EventSourced().Events!;
        var opening = Opening(items, new Inventory(new Stock(5, 2), "old"));
        var plan = Expr.Sub(Expr.Field("Stock.OnHand"), Expr.Field("Stock.Reserved")).Differentiate();
        var initial = policy.Project(opening, plan);
        static TransitionExecutedPatch Write(string name, object from, object to)
        {
            var type = new ValueContract(new ScalarTypeRef(from is string ? ScalarTypeKind.String : ScalarTypeKind.Int32));
            var before = PortableValue.Concrete(type, ObservationValue.FromObject(from));
            var after = PortableValue.Concrete(type, ObservationValue.FromObject(to));
            return new(new(name), FieldPath.Parse(name), new EvaluatedSetTransitionPatch(after), before, after);
        }
        var note = new EntityStreamEntry(2, opening.Version + 1, null, [Write("Note", "old", "new")], null, null);
        var skipped = Check(policy, plan, initial, note);
        Assert.Equal(0, skipped.EvaluatedNodes);
        Assert.IsType<ObservationChange.Unchanged>(skipped.Change);
        var both = new EntityStreamEntry(3, opening.Version + 2, null,
            [Write("Stock.OnHand", 5, 8), Write("Stock.Reserved", 2, 5)], null, null);
        var stable = Check(policy, plan, skipped.Next, both);
        Assert.IsType<ObservationChange.Unchanged>(stable.Change);
        var sale = new EntityStreamEntry(4, opening.Version + 3, null, [Write("Stock.OnHand", 8, 7)], null, null);
        Assert.Throws<TransitionStatePreparationException>(() =>
            stable.Next.Apply(sale with { Changes = [Write("Stock.OnHand", 5, 7)] }));
        var result = Check(policy, plan, stable.Next, sale);
        Assert.Equal(ObservationValue.FromInt64(2), result.Next.Value);
        Assert.False(result.EntityChange.Affects(FieldPath.Parse("Stock.Reserved")));
    }
}
