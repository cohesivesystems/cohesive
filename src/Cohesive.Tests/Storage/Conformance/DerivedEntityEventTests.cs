using Cohesive.Execution;
using Cohesive.Storage;
using Cohesive.Transitions.Execution;
using Cohesive.Transitions.IR;

namespace Cohesive.Tests.Storage.Conformance;

public sealed class DerivedEntityEventTests
{
    public sealed record Account(decimal Balance);
    public sealed record Payment(decimal Amount, decimal ExchangeRate, string Currency, bool Authorized, string Secret);
    static readonly DomainEntity<Account> Accounts = new DomainModelBuilder().Entity<Account>("finance/accounts");
    static readonly EntityEvent<Account> Applied = Accounts.Event(new("PaymentApplied"), new("1"));

    static Transition<Account, Payment, bool> Pay(string name) =>
        Accounts.Transition<Payment, bool>(new(name), new("1"), t => t
            .Requires((s, c) => c.Authorized, (_, _) => false)
            .Set(s => s.Balance, (s, c) => s.Balance - c.Amount * c.ExchangeRate)
            .Emit(Applied, e => e.Include(c => c.Currency).Include(c => c.Amount))
            .Return(true));

    [Fact]
    public void PaymentReplaysFromOnlyItsSelectedFactAndNeverRepeatsAdmission()
    {
        var command = Pay("pay");
        var fact = Assert.IsType<DerivedEntityEvent>(command.DerivedEvent);
        var evolution = fact.Evolution.GetDefinition<TransitionDefinition>();
        Assert.Empty(evolution.Preconditions);
        Assert.Collection(evolution.Body.Steps, s => Assert.IsType<UpdateTransitionNode>(s),
            s => Assert.IsType<OutcomeTransitionNode>(s));
        var policy = EntityRuntime.For(Accounts).EventSourced().Record(command).Events!;
        var prior = Accounts.Definition.CreateState("a", ObservationValue.FromObject(new Account(300)).Fields!).Snapshot;
        var opening = policy.Apply(null, policy.Prepare(null, new(prior)));
        var result = command.Compile();
        Assert.True(result.IsSuccessful, string.Join(Environment.NewLine, result.Validation.Diagnostics.Select(d => d.Message)));
        var plan = result.Plan!;
        TransitionDecision Decide(bool authorized) => TransitionReferenceInterpreter.DecideFullState(plan, new("pay"),
            PortableValue.Concrete(plan.Definition.Input, ObservationValue.FromObject(new Payment(100, 1.15m, "EUR", authorized, "private"))),
            PortableValue.Concrete(plan.Definition.Observation, prior.Observation.Value));
        Assert.Empty(Decide(false).Emissions);
        var decision = Decide(true);
        var emission = Assert.Single(decision.Emissions);
        Assert.Equal(fact.Contract.Reference, emission.Contract);
        Assert.True(InteractionContractCatalog.TryCreate([fact.Contract], out var catalog).IsValid);
        var lowering = TransitionEmissionEnvelopeLowerer.TryLower(decision, catalog!, new((intent, _) => new(
            new("payment/1"), new TransitionInteractionOrigin(decision.Evidence.Definition, intent.Node,
                new(new("finance/accounts"), new("a")), command.Definition.Body.Steps[^1].Id),
            new("payment"), null, new("finance", "tenant"), new("payment/1"), null,
            new(InteractionDurabilityDemand.Durable, InteractionVisibilityDemand.AfterOriginCommit),
            new(new("test"), new("payment"), Cohesive.Model.Serialization.DocumentOrigin.Generated))), out var envelopes);
        Assert.True(lowering.IsValid, string.Join(Environment.NewLine, lowering.Diagnostics.Select(d => d.Message)));
        Assert.Equal(emission.Payload.Value, Assert.IsType<DomainEventEnvelope>(Assert.Single(envelopes)).Payload.Value);
        var expected = ObservationValue.FromObject(new { Amount = 100, Currency = "EUR", ExchangeRate = 1.15m });
        Assert.Equal(expected, emission.Payload.Value);
        var after = TransitionStateProjector.ApplyToEntity(Accounts.Definition, "a", decision, prior).Snapshot;
        Assert.Equal(ObservationValue.FromObject(new Account(185)), after.Observation.Value);
        var entry = policy.Prepare(opening, new(after) { Decision = decision });
        Assert.Empty(entry.Changes);
        Assert.Equal(fact.Evolution.Reference, entry.Reducer);
        Assert.Equal(expected, entry.Fact!.Value);
        var restored = EntityRuntime.For(Accounts).EventSourced().Record(Pay("pay")).Events!;
        Assert.Equal(after, restored.Apply(opening, entry).State);
        Assert.Throws<InvalidOperationException>(() => policy.Prepare(opening, new(prior) { Decision = decision }));
    }

    [Fact]
    public void CompatibleProducersShareOneReducerButContractOrArithmeticDriftRequiresRevision()
    {
        var runtime = EntityRuntime.For(Accounts).EventSourced().Record(Pay("card")).Record(Pay("wire"));
        Assert.Single(runtime.Events!.Reducers);
        var changed = Accounts.Transition<Payment, bool>(new("credit"), new("1"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance + c.Amount * c.ExchangeRate)
            .Emit(Applied, e => e.Include(c => c.Currency)).Return(true));
        var smaller = Accounts.Transition<Payment, bool>(new("smaller"), new("1"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Amount * c.ExchangeRate)
            .Emit(Applied).Return(true));
        Assert.Throws<ArgumentException>(() => runtime.Record(changed));
        Assert.Throws<ArgumentException>(() => runtime.Record(smaller));
    }

    [Fact]
    public void CommandCollectsTheContractAndIncludesUpdatesDeclaredAfterEmit()
    {
        var reset = Accounts.Event("BalanceSet");
        var command = Accounts.Command<Payment, bool>(t => t.Emit(reset)
            .Set(s => s.Balance, (s, c) => c.Amount).Return(true));
        var fact = command.Transition.DerivedEvent!;
        Assert.Equal(fact.Contract.Reference, Assert.Single(command.Events).Reference);
        var contract = Assert.IsType<DomainEventContractDefinition>(fact.Contract.GetDefinition<InteractionContractDefinition>()).Payload.Contract;
        Assert.Equal("Amount", Assert.Single(Assert.IsType<ObjectTypeRef>(contract.Type).Fields).Name);
        Assert.Equal(contract, fact.Evolution.GetDefinition<TransitionDefinition>().Input);
    }

    [Fact]
    public void LocalsOnlyContributeWhenUsedByUpdates()
    {
        var command = Accounts.Transition<Payment, bool>(new("manual"), new("1"), t =>
        {
            t.Let(new("unused"), new("secret"), (s, c) => c.Secret);
            var amount = t.Let(new("convert"), new("converted"), (s, c) => c.Amount * c.ExchangeRate);
            t.Set(new("write"), s => s.Balance, amount).Emit(Applied).Return(true);
        });
        var replay = command.DerivedEvent!.Evolution.GetDefinition<TransitionDefinition>();
        Assert.Equal(["Amount", "ExchangeRate"], Assert.IsType<ObjectTypeRef>(replay.Input.Type).Fields.Select(f => f.Name));
        Assert.Single(replay.Body.Steps.OfType<LetTransitionNode>());
    }

    public sealed record Batch(Payment Payment);

    [Fact]
    public void NestedReadCannotSilentlyDiscloseTheContainingObject()
    {
        Assert.Throws<NotSupportedException>(() => Accounts.Transition<Batch, bool>(new("nested"), new("1"), t => t
            .Set(a => a.Balance, (s, c) => c.Payment.Amount).Emit(Applied).Return(true)));
    }

    [Fact]
    public void ConstantUpdateNeedsNoCommandFields()
    {
        var command = Accounts.Transition<bool>(new("clear"), new("1"), t => t
            .Set(a => a.Balance, 0m).Emit(Accounts.Event("Cleared")).Return(true));
        var result = command.Compile();
        Assert.True(result.IsSuccessful, string.Join(Environment.NewLine, result.Validation.Diagnostics.Select(d => d.Message)));
        var replay = command.DerivedEvent!.Evolution.GetDefinition<TransitionDefinition>();
        Assert.Empty(Assert.IsType<ObjectTypeRef>(replay.Input.Type).Fields);
    }

    [Fact]
    public void RejectsForeignEntitiesRepeatedDeclarationsAndComputedContext()
    {
        var other = new DomainModelBuilder().Entity<Account>("other").Event("Paid");
        void Build(Action<TransitionBuilder<Account, Payment, bool>> configure) =>
            Accounts.Transition(new("invalid"), new("1"), configure);
        Assert.Throws<ArgumentException>(() => Build(t => t.Emit(other)));
        Assert.Throws<InvalidOperationException>(() => Build(t => t.Emit(Applied).Emit(Applied)));
        Assert.Throws<ArgumentException>(() => Build(t => t.Emit(Applied, e => e.Include(c => c.Amount + 1))));
    }
}
