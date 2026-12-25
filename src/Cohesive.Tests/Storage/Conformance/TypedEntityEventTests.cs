using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cohesive.Execution;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.Execution;
using Cohesive.Transitions.IR;

namespace Cohesive.Tests.Storage.Conformance;

public sealed class TypedEntityEventTests
{
    public sealed record Account(decimal Balance);
    public sealed record Payment(decimal Amount, decimal ExchangeRate, string Currency, string Secret);
    public sealed record PaymentApplied(decimal Amount, decimal ExchangeRate, string Currency);
    public sealed record Incomplete(decimal Amount);
    public sealed record Extra(decimal Amount, decimal ExchangeRate, string Reference);
    public sealed record Wrong(decimal Amount, string ExchangeRate);
    public sealed record Renamed([property: JsonPropertyName("debit")] decimal OriginalAmount, decimal ExchangeRate, string Currency);
    public sealed record Aliased([property: JsonPropertyName("Amount")] decimal Debit, decimal ExchangeRate);
    static readonly DomainEntity<Account> Accounts = new DomainModelBuilder().Entity<Account>("accounts");

    static Transition<Account, Payment, bool> Pay<TFact>(EntityEvent<Account, TFact> fact,
        Action<EventMapping<Payment, TFact>>? map = null) where TFact : notnull =>
        Accounts.Transition<Payment, bool>(new("pay"), new("1"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Amount * c.ExchangeRate)
            .Emit(fact, map).Return(true));

    static void CheckReplay<TInput>(Transition<Account, TInput, bool> producer, object expectedPayload, object? command = null,
        decimal expectedBalance = 185)
    {
        var policy = EntityRuntime.For(Accounts).EventSourced().Record(producer).Events!;
        var prior = Accounts.Definition.CreateState("a", ObservationValue.FromObject(new Account(300)).Fields!).Snapshot;
        var opening = policy.Apply(null, policy.Prepare(null, new(prior)));
        var compiled = producer.Compile();
        Assert.True(compiled.IsSuccessful, string.Join(Environment.NewLine, compiled.Validation.Diagnostics.Select(d => d.Message)));
        var plan = compiled.Plan!;
        var input = ObservationValue.FromObject(command ?? new Payment(100, 1.15m, "EUR", "private"));
        var decision = TransitionReferenceInterpreter.DecideFullState(plan, new("pay"),
            PortableValue.Concrete(plan.Definition.Input, input),
            PortableValue.Concrete(plan.Definition.Observation, prior.Observation.Value));
        var after = TransitionStateProjector.ApplyToEntity(Accounts.Definition, "a", decision, prior).Snapshot;
        Assert.Equal(ObservationValue.FromObject(new Account(expectedBalance)), after.Observation.Value);
        var entry = policy.Prepare(opening, new(after) { Decision = decision });
        Assert.Equal(ObservationValue.FromObject(expectedPayload), entry.Fact!.Value);
        Assert.Equal(after, policy.Apply(opening, entry).State);
    }

    [Fact]
    public void ContractPrecedesProducerAndOnlyDeclaredFieldsAreRetained()
    {
        var fact = Accounts.Event<PaymentApplied>();
        Assert.Equal("shape.entity.accounts/events/payment-applied", fact.Id.Value);
        Assert.Equal("1", fact.Revision.Value);
        var command = Accounts.Command<Payment, bool>(t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Amount * c.ExchangeRate)
            .Emit(fact).Return(true));
        Assert.Equal(fact.Contract.Document.Reference, Assert.Single(command.Events).Reference);
        CheckReplay(command.Transition, new PaymentApplied(100, 1.15m, "EUR"));
        CheckReplay(Pay(Accounts.Event<Aliased>()), new { Amount = 100, ExchangeRate = 1.15m });
    }

    [Fact]
    public void DirectMappingRewritesLocalsAndPreservesContext()
    {
        var fact = Accounts.Event<Renamed>(new("payments"), new("2"));
        var command = Accounts.Transition<Payment, bool>(new("debit"), new("1"), t =>
        {
            var balance = t.Let(new("calculate"), new("available"), (s, c) => s.Balance - c.Amount * c.ExchangeRate);
            t.Set(new("write"), s => s.Balance, balance)
                .Emit(fact, e => e.Map(f => f.OriginalAmount, c => c.Amount)).Return(true);
        });
        CheckReplay(command, new { debit = 100, ExchangeRate = 1.15m, Currency = "EUR" });
        var runtime = EntityRuntime.For(Accounts).EventSourced().Record(command);
        Assert.Equal(command.DerivedEvent!.Evolution.Reference, runtime.EventsOf(fact).Definition.Evolution);
        Assert.Throws<ArgumentException>(() => runtime.EventsOf(Accounts.Event<Renamed>(new("payments"), new("1"))));
        Assert.Throws<ArgumentException>(() => runtime.EventsOf(Accounts.Event<Incomplete>(new("payments"), new("2"))));
        Assert.Throws<ArgumentException>(() => EntityRuntime.For(Accounts).EventSourced().EventsOf(fact));
    }

    [Fact]
    public void PopulationAndReplayFailuresIdentifyTheMissingOrIncompatibleMember()
    {
        var missing = Assert.Throws<EventMappingException>(() => Pay(Accounts.Event<Extra>()));
        Assert.Equal(EventMappingException.Population, missing.Code);
        Assert.Equal("Reference", missing.Field);
        var mismatch = Assert.Throws<EventMappingException>(() => Pay(Accounts.Event<Wrong>()));
        Assert.Equal(EventMappingException.Population, mismatch.Code);
        Assert.Equal("ExchangeRate", mismatch.Field);
        var incomplete = Accounts.Event<Incomplete>();
        var replay = Assert.Throws<EventMappingException>(() => Pay(incomplete));
        Assert.Equal(EventMappingException.Replay, replay.Code);
        Assert.Equal(incomplete.Id, replay.EventId);
        Assert.Equal("ExchangeRate", replay.Field);
        Assert.Contains("Balance", replay.Message);
    }

    [Fact]
    public void ExplicitMappingsOverrideSameNameMatchesSimultaneously()
    {
        var fact = Accounts.Event<PaymentApplied>();
        var command = Pay(fact, e => e
            .Map(f => f.Amount, c => c.ExchangeRate)
            .Map(f => f.ExchangeRate, c => c.Amount));
        CheckReplay(command, new PaymentApplied(1.15m, 100, "EUR"));
        var runtime = EntityRuntime.For(Accounts).EventSourced().Record(command);
        Assert.Throws<ArgumentException>(() => runtime.Record(Pay(fact)));
    }

    public sealed record Converted(decimal ConvertedAmount, string Currency);
    public sealed record Request([property: JsonPropertyName("input")] Payment Payment);
    public sealed record Posted([property: JsonPropertyName("paid")] Converted Details);
    public sealed record PublicPayment(decimal Amount, decimal ExchangeRate);
    public sealed record Receipt([property: JsonPropertyName("input")] PublicPayment Payment);
    public sealed record FullReceipt(Payment Details);

    [Fact]
    public void ReplacesTheProductBeforeCheckingItsPrivateOperands()
    {
        var command = Pay(Accounts.Event<Converted>(), e =>
            e.Map(f => f.ConvertedAmount, c => c.Amount * c.ExchangeRate));
        CheckReplay(command, new Converted(115m, "EUR"));
        var replay = command.DerivedEvent!.Evolution.GetDefinition<TransitionDefinition>();
        var update = Assert.IsType<UpdateTransitionNode>(replay.Body.Steps[0]);
        var debit = Assert.IsType<SetTransitionPatch>(update.Operation);
        Assert.Equal(Expr.Sub(Expr.Field("Balance"), Expr.Param("ConvertedAmount")), debit.Value);
    }

    public sealed record Breakdown(decimal Debit, decimal Amount, decimal Rate);

    [Fact]
    public void CompleteExpressionWinsEvenWhenBothOperandsAreAlsoMapped()
    {
        var command = Pay(Accounts.Event<Breakdown>(), e => e
            .Map(f => f.Rate, c => c.ExchangeRate)
            .Map(f => f.Debit, c => c.Amount * c.ExchangeRate));
        CheckReplay(command, new Breakdown(115m, 100, 1.15m));
        var replay = command.DerivedEvent!.Evolution.GetDefinition<TransitionDefinition>();
        var update = Assert.IsType<UpdateTransitionNode>(replay.Body.Steps[0]);
        Assert.Equal(Expr.Sub(Expr.Field("Balance"), Expr.Param("Debit")),
            Assert.IsType<SetTransitionPatch>(update.Operation).Value);
    }

    [Fact]
    public void NestedComputedFieldsUseSerializedPathsAndSubstituteInsideLocals()
    {
        var posted = Accounts.Event<Posted>();
        var command = Accounts.Transition<Request, bool>(new("post"), new("1"), t =>
        {
            var balance = t.Let(new("calc"), new("balance"),
                (s, c) => s.Balance - c.Payment.Amount * c.Payment.ExchangeRate);
            t.Set(new("write"), s => s.Balance, balance)
                .Emit(posted, e => e
                    .Map(f => f.Details.ConvertedAmount, c => c.Payment.Amount * c.Payment.ExchangeRate)
                    .Map(f => f.Details.Currency, c => c.Payment.Currency)).Return(true);
        });
        CheckReplay(command, new { paid = new Converted(115m, "EUR") },
            new Request(new Payment(100, 1.15m, "EUR", "private")));
        var replay = command.DerivedEvent!.Evolution.GetDefinition<TransitionDefinition>();
        var local = Assert.IsType<LetTransitionNode>(replay.Body.Steps[0]);
        Assert.Equal(Expr.Sub(Expr.Field("Balance"), Expr.Field(TransitionBindingIds.Input, "paid.ConvertedAmount")), local.Value);
    }

    [Fact]
    public void NestedConventionProjectsOnlyDeclaredMembersAndWholeRecordRenamesPreserveSuffixes()
    {
        var request = new Request(new Payment(100, 1.15m, "EUR", "private"));
        var narrow = Accounts.Transition<Request, bool>(new("narrow"), new("1"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Payment.Amount * c.Payment.ExchangeRate)
            .Emit(Accounts.Event<Receipt>()).Return(true));
        CheckReplay(narrow, new { input = new PublicPayment(100, 1.15m) }, request);
        var whole = Accounts.Transition<Request, bool>(new("whole"), new("1"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Payment.Amount * c.Payment.ExchangeRate)
            .Emit(Accounts.Event<FullReceipt>(), e => e.Map(f => f.Details, c => c.Payment)).Return(true));
        CheckReplay(whole, new FullReceipt(request.Payment), request);
    }

    [Fact]
    public void AComputedFieldCoversOnlyExactOccurrences()
    {
        var fact = Accounts.Event<Converted>();
        var mismatch = Assert.Throws<EventMappingException>(() => Pay(fact,
            e => e.Map(f => f.ConvertedAmount, c => c.ExchangeRate * c.Amount)));
        Assert.Equal(EventMappingException.Replay, mismatch.Code);
        var missing = Assert.Throws<EventMappingException>(() => Accounts.Transition<Request, bool>(new("fee"), new("1"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Payment.Amount * c.Payment.ExchangeRate - c.Payment.Amount)
            .Emit(fact, e => e.Map(f => f.ConvertedAmount, c => c.Payment.Amount * c.Payment.ExchangeRate)
                .Map(f => f.Currency, c => c.Payment.Currency)).Return(true)));
        Assert.Equal(EventMappingException.Replay, missing.Code);
        Assert.Equal("input.Amount", missing.Field);
        Assert.Contains("Balance", missing.Message);
    }

    [Fact]
    public void RejectsOverlappingAndDuplicateOverrides()
    {
        var fact = Accounts.Event<Renamed>();
        Assert.Throws<ArgumentException>(() => Pay(Accounts.Event<FullReceipt>(), e =>
            e.Map(f => f.Details.Amount, c => c.Amount).Map(f => f.Details, c => c)));
        Assert.Throws<ArgumentException>(() => Pay(fact, e => e
            .Map(x => x.OriginalAmount, c => c.Amount).Map(x => x.OriginalAmount, c => c.ExchangeRate)));
    }

    public sealed record BalancePosted(decimal PreviousBalance, decimal NewBalance, decimal Debit, string Currency);

    [Fact]
    public void CapturesFinalBalanceEvenWhenEmissionPrecedesAssignmentAndReplaysWithoutCommandOrLocal()
    {
        var fact = Accounts.Event<BalancePosted>();
        var command = Accounts.Transition<Payment, bool>(new("pay"), new("1"), t =>
        {
            t.Emit(fact, e => e
                .Before(f => f.PreviousBalance, s => s.Balance)
                .After(f => f.NewBalance, s => s.Balance)
                .Map(f => f.Debit, (before, after, c) => before.Balance - after.Balance));
            var balance = t.Let(new("calc"), new("balance"), (s, c) => s.Balance - c.Amount * c.ExchangeRate);
            t.Set(new("write"), s => s.Balance, balance).Return(true);
        });
        CheckReplay(command, new BalancePosted(300, 185, 115, "EUR"));
        var replay = command.DerivedEvent!.Evolution.GetDefinition<TransitionDefinition>();
        Assert.Empty(replay.Body.Steps.OfType<LetTransitionNode>());
        var update = Assert.Single(replay.Body.Steps.OfType<UpdateTransitionNode>());
        Assert.Equal(Expr.Param("NewBalance"), Assert.IsType<SetTransitionPatch>(update.Operation).Value);
    }

    [Fact]
    public void FailedInvariantPrecedesEvaluationOfFinalStatePayload()
    {
        var command = Accounts.Transition<Payment, bool>(new("pay"), new("1"), t => t
            .Invariant(new("positive"), s => s.Balance > 0m)
            .Set(s => s.Balance, (s, c) => s.Balance - c.Amount)
            .Emit(Accounts.Event<BalancePosted>(), e => e
                .Before(f => f.PreviousBalance, s => s.Balance)
                .After(f => f.NewBalance, s => s.Balance)
                .Map(f => f.Debit, (before, after, c) => c.Amount / after.Balance))
            .Return(true));
        var plan = command.Compile().Plan!;
        var decision = TransitionReferenceInterpreter.DecideFullState(plan, new("pay"),
            PortableValue.Concrete(plan.Definition.Input, ObservationValue.FromObject(new Payment(100, 1m, "EUR", "private"))),
            PortableValue.Concrete(plan.Definition.Observation, ObservationValue.FromObject(new Account(100))));
        Assert.Empty(decision.Emissions);
        Assert.Equal(TransitionExecutionDiagnosticCodes.InvariantViolated, Assert.Single(decision.Diagnostics).Code);
    }

    public sealed record Ledger(decimal Balance, string Name, string PrivateNote);
    public sealed record PostedToLedger(decimal NewBalance, string Name);

    [Fact]
    public void SparseReadsPreserveUnchangedFieldsAndAuthoredEmissionOrder()
    {
        var ledgers = new DomainModelBuilder().Entity<Ledger>("ledgers");
        var notice = InteractionContractAuthoring.CreateDomainEvent<Account>(new("notify"), new("1"));
        var command = ledgers.Transition<Payment, bool>(new("pay"), new("1"), t => t
            .Emit(ledgers.Event<PostedToLedger>(), e => e
                .After(f => f.NewBalance, s => s.Balance)
                .After(f => f.Name, s => s.Name))
            .Set(s => s.Balance, (s, c) => c.Amount)
            .Emit(notice, (s, c) => new Account(s.Balance)).Return(true));
        var plan = command.Compile().Plan!;
        var decision = TransitionReferenceInterpreter.DecideSparse(plan, new("pay"),
            PortableValue.Concrete(plan.Definition.Input, ObservationValue.FromObject(new Payment(100, 1m, "EUR", "private"))),
            [
                new(TransitionObservationAccess.At(FieldPath.Parse("Balance")),
                    PortableValue.Concrete(new(new ScalarTypeRef(ScalarTypeKind.Decimal)), ObservationValue.FromDecimal(300m))),
                new(TransitionObservationAccess.At(FieldPath.Parse("Name")),
                    PortableValue.Concrete(new(new ScalarTypeRef(ScalarTypeKind.String)), ObservationValue.FromString("cash")))
            ]);
        Assert.Equal(TransitionDecisionKind.Applied, decision.Kind);
        Assert.Collection(decision.Emissions,
            fact => Assert.Equal(ObservationValue.FromObject(new PostedToLedger(100, "cash")), fact.Payload.Value),
            original => Assert.Equal(ObservationValue.FromObject(new Account(300)), original.Payload.Value));
    }

    public sealed record ChargedPayment(Payment Payment, decimal Fee);
    public sealed record PaymentPosted(decimal Debit, decimal Fee, string Currency);

    [Fact]
    public void SharedCalculationRecordsTheConvertedPaymentIndependentlyOfFees()
    {
        var posted = Accounts.Event<PaymentPosted>();
        var command = Accounts.Transition<ChargedPayment, bool>(new("pay"), new("1"), t =>
        {
            var debit = t.Let("debit", (s, c) => c.Payment.Amount * c.Payment.ExchangeRate);
            t.Set(s => s.Balance, (s, c) => s.Balance - debit.Value - c.Fee)
                .Emit(posted, e => e
                    .Map(f => f.Debit, debit)
                    .Map(f => f.Currency, c => c.Payment.Currency))
                .Return(true);
        });
        CheckReplay(command, new PaymentPosted(115, 5, "EUR"),
            new ChargedPayment(new Payment(100, 1.15m, "EUR", "private"), 5), expectedBalance: 180);
        var body = command.Compile().Plan!.Definition.Body.Steps;
        var local = Assert.Single(body.OfType<LetTransitionNode>());
        var assignment = Assert.Single(body.OfType<UpdateTransitionNode>());
        Assert.Equal(Expr.Sub(Expr.Sub(Expr.Field("Balance"), Expr.BoundValue(local.Binding)), Expr.Param("Fee")),
            Assert.IsType<SetTransitionPatch>(assignment.Operation).Value);
        var payload = Assert.IsType<CallExpr>(Assert.Single(body.OfType<EmitTransitionNode>()).Payload);
        Assert.Contains(Expr.BoundValue(local.Binding), payload.Arguments);
        var replay = command.DerivedEvent!.Evolution.GetDefinition<TransitionDefinition>();
        Assert.Empty(replay.Body.Steps.OfType<LetTransitionNode>());
        var update = Assert.Single(replay.Body.Steps.OfType<UpdateTransitionNode>());
        Assert.Equal(Expr.Sub(Expr.Sub(Expr.Field("Balance"), Expr.Param("Debit")), Expr.Param("Fee")),
            Assert.IsType<SetTransitionPatch>(update.Operation).Value);
    }

    [Fact]
    public void SubstitutionDropsPrivateOperandsButRetainsDependentCalculations()
    {
        var command = Accounts.Transition<Payment, bool>(new("pay"), new("1"), t =>
        {
            var amount = t.Let("amount", (s, c) => c.Amount);
            var debit = t.Let("debit", (s, c) => amount.Value * c.ExchangeRate);
            var balance = t.Let("balance", (s, c) => s.Balance - debit.Value);
            t.Set(new("write"), s => s.Balance, balance)
                .Emit(Accounts.Event<Converted>(), e => e.Map(f => f.ConvertedAmount, c => debit.Value))
                .Return(true);
        });
        CheckReplay(command, new Converted(115, "EUR"));
        var replay = command.DerivedEvent!.Evolution.GetDefinition<TransitionDefinition>();
        var retained = Assert.Single(replay.Body.Steps.OfType<LetTransitionNode>());
        Assert.Equal(Expr.Sub(Expr.Field("Balance"), Expr.Param("ConvertedAmount")), retained.Value);
    }

    [Fact]
    public void ARecordedLocalDoesNotCoverOtherUsesOfItsInputs()
    {
        var error = Assert.Throws<EventMappingException>(() =>
            Accounts.Transition<Payment, bool>(new("pay"), new("1"), t =>
            {
                var debit = t.Let("debit", (s, c) => c.Amount * c.ExchangeRate);
                t.Set(s => s.Balance, (s, c) => s.Balance - debit.Value - c.Amount)
                    .Emit(Accounts.Event<Converted>(), e => e.Map(f => f.ConvertedAmount, debit))
                    .Return(true);
            }));
        Assert.Equal(EventMappingException.Replay, error.Code);
        Assert.Equal("Amount", error.Field);
    }

    [Fact]
    public void LocalHandlesCannotCrossTransitionBoundariesEvenWithTheSameName()
    {
        TransitionLocal<decimal> foreign = null!;
        Accounts.Transition<Payment, bool>(new("first"), new("1"), t =>
        {
            foreign = t.Let("amount", (s, c) => c.Amount);
            t.Return(true);
        });
        Assert.Throws<InvalidOperationException>(() => foreign.Value);
        Assert.Throws<InvalidOperationException>(() =>
            Accounts.Transition<Payment, bool>(new("second"), new("1"), t =>
            {
                t.Let("amount", (s, c) => c.ExchangeRate);
                t.Set(s => s.Balance, (s, c) => s.Balance - foreign.Value).Return(true);
            }));
        Assert.Throws<InvalidOperationException>(() =>
            Accounts.Transition<Payment, bool>(new("third"), new("1"), t =>
            {
                t.Let("amount", (s, c) => c.ExchangeRate);
                t.Emit(Accounts.Event<Converted>(), e => e.Map(f => f.ConvertedAmount, foreign)).Return(true);
            }));
    }

    [Fact]
    public void LocalFromOneBranchIsInvisibleInItsSibling()
    {
        TransitionLocal<decimal> debit = null!;
        var error = Assert.Throws<InvalidOperationException>(() =>
            Accounts.Transition<Payment, bool>(new("pay"), new("1"), t =>
            {
                var amount = t.Let("amount", (s, c) => c.Amount);
                t.Choose(new("choice"), choice => choice
                    .Case(new("positive"), (s, c) => c.Amount > 0m, branch =>
                    {
                        debit = branch.Let("debit", (s, c) => amount.Value * c.ExchangeRate);
                        branch.Return(true);
                    })
                    .Fallback(new("other"), branch =>
                        branch.Set(s => s.Balance, (s, c) => s.Balance - debit.Value).Return(false)));
            }));
        Assert.Contains("not visible", error.Message);
    }

    public sealed record OriginalPayment(decimal Debit);
    public sealed record PaymentWithFee(decimal Debit, [property: JsonPropertyName("processing_fee")] decimal Fee);

    [Fact]
    public void DecimalDefaultsUseSerializedNamesAndRequireTheOriginalFingerprint()
    {
        var original = Accounts.Event<OriginalPayment>(new("payment"), new("1"));
        var next = Accounts.Event<PaymentWithFee>(original.Id, new("2"));
        var pay = Accounts.Transition<OriginalPayment, bool>(new("pay"), new("1"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Debit).Emit(original).Return(true));
        var charge = Accounts.Transition<PaymentWithFee, bool>(new("pay"), new("2"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Debit - c.Fee).Emit(next).Return(true));
        var runtime = EntityRuntime.For(Accounts).EventSourced().Retain(pay).Record(charge);
        var current = runtime.EventsOf(next);
        var prior = runtime.EventsOf(original).Definition;
        var entry = new EntityStreamEntry(2, 2, null, [], prior.Evolution,
            PortableValue.Concrete(prior.Payload, ObservationValue.FromObject(new OriginalPayment(115))));
        Assert.Equal("processing_fee", Assert.Single(current.CompareRevision(original).Required));
        Assert.Throws<InvalidOperationException>(() => current.Project(entry));
        var combined = current.IncludeRevision(original, d => d.Default(f => f.Fee, 0m));
        Assert.Equal(ObservationValue.FromObject(new PaymentWithFee(115, 0)), combined.Project(entry));
        Assert.Throws<InvalidOperationException>(() => combined.Project(entry with { Reducer = current.Definition.Evolution }));
        Assert.Throws<InvalidOperationException>(() => combined.Project(entry with { Reducer = null }));
        Assert.False(entry.Fact!.Value!.Value.TryGetProperty("processing_fee", out _));
    }

    [Fact]
    public void PortableArchiveRetainsOnlyTheFactAndEvolution()
    {
        var command = Pay(Accounts.Event<Converted>(), e =>
            e.Map(f => f.ConvertedAmount, c => c.Amount * c.ExchangeRate));
        var original = command.DerivedEvent!;
        var json = original.ToJson();
        Assert.DoesNotContain("ExchangeRate", json);
        Assert.DoesNotContain("Secret", json);
        var archived = DerivedEntityEvent.FromJson(json);
        Assert.Equal(original.Contract.Reference, archived.Contract.Reference);
        Assert.Equal(original.Evolution.Reference, archived.Evolution.Reference);
        Assert.Equal(json, archived.ToJson());
        var runtime = EntityRuntime.For(Accounts).EventSourced().Retain(archived);
        Assert.Equal(archived.Evolution.Reference, Assert.Single(runtime.Events!.Reducers));
        Assert.False(runtime.Events.RecordsEmission(command.Reference, archived.Contract.Reference));
        Assert.Throws<ArgumentException>(() => runtime.Retain(archived));
        Assert.Throws<ArgumentException>(() => runtime.Record(command));
        var other = new DomainModelBuilder().Entity<Account>("other");
        Assert.Throws<ArgumentException>(() => EntityRuntime.For(other).EventSourced().Retain(archived));
    }

    [Fact]
    public void RejectsUnknownFormatCorruptDocumentsAndMixedRevisions()
    {
        var id = new ExecutionDefinitionId("payment");
        var first = Pay(Accounts.Event<PaymentApplied>(id, new("1"))).DerivedEvent!;
        var second = Pay(Accounts.Event<PaymentApplied>(id, new("2"))).DerivedEvent!;
        var json = first.ToJson();
        Assert.Throws<JsonException>(() => DerivedEntityEvent.FromJson(json.Replace("\"format\":1", "\"format\":2")));
        Assert.Throws<JsonException>(() => DerivedEntityEvent.FromJson(json.Replace("Balance", "OtherBalance")));
        var wrongOwner = JsonNode.Parse(json)!;
        wrongOwner["entity"] = "shape.entity.other";
        Assert.Throws<JsonException>(() => DerivedEntityEvent.FromJson(wrongOwner.ToJsonString()));
        var mixed = JsonNode.Parse(json)!;
        mixed["evolution"] = JsonNode.Parse(second.ToJson())!["evolution"]!.DeepClone();
        Assert.Throws<JsonException>(() => DerivedEntityEvent.FromJson(mixed.ToJsonString()));
    }

    [Fact]
    public void ArchivedProjectionRequiresTheExactRegisteredReducerEvenForTheSameSchema()
    {
        var old = Accounts.Event<OriginalPayment>(new("payment"), new("1"));
        var current = Accounts.Event<PaymentWithFee>(old.Id, new("2"));
        var original = Accounts.Transition<OriginalPayment, bool>(new("pay"), new("1"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Debit).Emit(old).Return(true));
        var alternate = Accounts.Transition<OriginalPayment, bool>(new("credit"), new("1"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance + c.Debit).Emit(old).Return(true));
        var revised = Accounts.Transition<PaymentWithFee, bool>(new("pay"), new("2"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Debit - c.Fee).Emit(current).Return(true));
        var prior = DerivedEntityEvent.FromJson(original.DerivedEvent!.ToJson());
        var runtime = EntityRuntime.For(Accounts).EventSourced().Record(revised).Retain(prior);
        var events = runtime.EventsOf(current);
        Assert.Equal("processing_fee", Assert.Single(events.CompareRevision(prior).Required));
        Assert.Throws<ArgumentException>(() => runtime.Record(alternate));
        Assert.Throws<ArgumentException>(() => events.IncludeRevision(alternate.DerivedEvent!, d => d.Default(f => f.Fee, 0m)));
        Assert.Equal(2, events.IncludeRevision(prior, d => d.Default(f => f.Fee, 0m)).Revisions.Length);
    }

    [Fact]
    public void FrozenPaymentArchiveReplaysWithoutTheHistoricalProducerOrPayloadRecord()
    {
        // Exported by the first release in the storage guide. Never regenerate it in this test.
        using var file = typeof(TypedEntityEventTests).Assembly.GetManifestResourceStream("payment-v1.json")!;
        using var reader = new StreamReader(file);
        var archived = DerivedEntityEvent.FromJson(reader.ReadToEnd());
        var current = Accounts.Event<PaymentWithFee>(new("payment-posted"), new("2"));
        var charge = Accounts.Transition<PaymentWithFee, bool>(new("pay"), new("2"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Debit - c.Fee).Emit(current).Return(true));
        var runtime = EntityRuntime.For(Accounts).EventSourced().Retain(archived).Record(charge);
        var payments = runtime.EventsOf(current).IncludeRevision(archived, d => d.Default(f => f.Fee, 0m));
        var historical = payments.Revisions[1].Source;
        var prior = Accounts.Definition.CreateState("a", ObservationValue.FromObject(new Account(300)).Fields!).Snapshot;
        var policy = runtime.Events!;
        var opening = policy.Apply(null, policy.Prepare(null, new(prior)));
        var payload = ObservationValue.FromObject(new Dictionary<string, ObservationValue>
        {
            ["Debit"] = ObservationValue.FromDecimal(115m)
        });
        var entry = new EntityStreamEntry(2, prior.Version + 1, null, [], historical.Evolution,
            PortableValue.Concrete(historical.Payload, payload));
        Assert.Equal(ObservationValue.FromObject(new PaymentWithFee(115, 0)), payments.Project(entry));
        Assert.Equal(ObservationValue.FromObject(new Account(185)), policy.Apply(opening, entry).State.Observation.Value);
    }
}
