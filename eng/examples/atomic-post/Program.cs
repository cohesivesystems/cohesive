using Cohesive.Adapters.AspNet.Services;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Model;
using Cohesive.Prelude;
using Cohesive.Processes.Authoring;
using Cohesive.Relations.Authoring;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Npgsql;

await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("PASS_DATABASE")!);
var gate = new Gate();
var storage = PostgresPersistenceBindings.Define(new("venue"), b =>
    b.Entity(gate.Passes, PostgresEntityRepositoryMapping.For(gate.Passes).Table("public", "passes")
        .Identity(p => p.Id, "id").Partition(p => p.Site, "site")
        .Column(p => p.Code, "code").Column(p => p.Used, "used").Build()))
    .Bind(db, authority: "venue");

// One local test identity. In a real host use authenticated request context and grants.
var actor = new PrincipalRef("attendant", PrincipalKind.User);
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddScoped(_ => OperationContext.Create().WithIdentityContext(new IdentityContext(actor)));
var app = builder.Build();
#region PrepareAtomic
var checkIn = storage.PrepareAtomic(gate.CheckIn, new("venue", "hall"),
    (_, _) => ValueTask.FromResult(true), TimeSpan.FromSeconds(5),
    authorizeQuery: (_, query, _) => ValueTask.FromResult(query == gate.ByCode.Reference),
    receipts: AtomicReceiptPolicy.StateOnly);

#endregion PrepareAtomic
#region MapAtomicPost
var status = storage.Query(gate.ByCode.Query, maximumRows: 2, maximumBytes: 4096);
app.MapAtomicPost<Reply>("/passes/{id}/check-in", checkIn.ExecuteAsync,
    (ctx, _) => ValueTask.FromResult(ctx.GetIdentityContextOrDefault()?.Actor == actor),
    r => r.NotFound(Reply.Missing)
        .On(Reply.Ambiguous, () => Results.Conflict(new { code = "DuplicateCode" }))
        .OnTransitionRejected(() => Results.Conflict(new { code = "AlreadyUsed" }))
        .OnSuccess(async (code, token) =>
            Results.Ok((await status.ReadAsync(code, token)).Row), Reply.Accepted));
#endregion MapAtomicPost
await app.RunAsync("http://127.0.0.1:5087");

record Pass(string Id, string Site, string Code, bool Used);
record Ticket(string Id, bool Used);
enum Reply { Missing, Ambiguous, Accepted }

sealed partial class Gate : QueryModel
{
    public readonly DomainEntity<Pass> Passes = new DomainModelBuilder().Entity<Pass>("venue/pass");
    public readonly ProcessQuery<string, QueryMatch<Ticket>> ByCode;
    readonly Transition<Pass, Unit, bool> MarkUsed;

    public Gate()
    {
        // q.Source(Passes) needs using Cohesive.Transitions.Authoring; for the domain entity overload.
        var rows = Queries.WithInput<string>("code").Array("venue/by-code", (q, code) =>
            q.Source(Passes).Where(p => p.Site == "hall" && p.Code == code.Value)
                .Select(p => new Ticket(p.Id, p.Used)));
        ByCode = ProcessQuery.Match(rows, new("1"), maximumBytes: 4096);
        MarkUsed = Passes.Transition<bool>(new("venue/use"), new("1"), t => t
            .Requires(p => !p.Used, _ => false).Set(new("mark"), p => p.Used, true).Return(true));
    }

    void Declare()
    {
        #region Process.Atomic
        Process.Atomic<string, Reply>("CheckIn", async (process, code) =>
        {
            var ticket = await process.Query(ByCode, code);
            if (ticket.IsAmbiguous) return Reply.Ambiguous;
            if (ticket.Row == null) return Reply.Missing;
            // A strict refusal rolls back earlier writes. Normal returns commit.
            var used = await process.Transition(MarkUsed, ticket.Row.Id);
            return Reply.Accepted;
        });
        #endregion Process.Atomic
    }
}
