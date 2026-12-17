using System.Net;
using Cohesive.Adapters.AspNet;
using Cohesive.Adapters.AspNet.Services;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Application;
using Cohesive.Identity;
using Cohesive.Model;
using Cohesive.Prelude;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.IR;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Npgsql;
using static Library;

record Member(string Id, string Campus, int Credits);
record Card(string Id, string Campus, bool Active);
record CardStatus(bool Active);
record SuspendedCard(string Id);
enum Admission { Accepted, Missing, Conflict, Suspended }

static class Library
{
    static readonly DomainModelBuilder Domain = new();
    public static readonly DomainEntity<Member> Members = Domain.Entity<Member>("library/member");
    public static readonly DomainEntity<Card> Cards = Domain.Entity<Card>("library/card");

    #region CreatesFrom
    public static readonly Transition<Card, Member, bool> Issue = Cards.Transition<Member, bool>(
        new("library/issue"), new("1"), t => t
            .CreatesFrom(new("initial"), m => new Card(m.Id, m.Campus, true))
            .Requires((_, m) => m.Credits > 0, (_, _) => false).Return(true));
    #endregion CreatesFrom

    public static readonly Transition<Member, Unit, bool> Spend = Members.Transition<bool>(
        new("library/spend"), new("1"), t => t.Requires(m => m.Credits > 0, _ => false)
            .Set(new("credit"), m => m.Credits, (m, _) => m.Credits - 1).Return(true));

    public static readonly Transition<Card, Unit, bool> Suspend = Cards.Transition<bool>(
        new("library/suspend"), new("1"), t => t
            .Requires(c => c.Active, _ => false)
            .Set(c => c.Active, false).Return(true));
}

#region PointRead
[Process("library/issue-card", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
sealed partial class IssueCard : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        // Lock the existing member first so concurrent retries see the winning card.
        var member = await process.PointRead(Members, input);
        if (member.Entity is null)
            return Admission.Missing;
        var card = await process.PointRead(Cards, input);
        if (card.Entity != null)
            return Admission.Accepted;
        if (member.Entity.Credits == 0)
            return Admission.Conflict;
        var issued = await process.Transition(Issue, input, process.RequireValue(member.Entity));
        var spent = await process.Transition(Spend, input);
        return Admission.Accepted;
    }
}
#endregion PointRead

#region TryTransition
[Process("library/suspend-card", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
sealed partial class SuspendCard : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var card = await process.PointRead(Cards, input);
        if (card.Entity == null)
            return Admission.Missing;
        // Suspend returns false when already inactive. Both outcomes acknowledge the request.
        var changed = await process.TryTransition(Suspend, input);
        return Admission.Suspended;
    }
}
#endregion TryTransition

#region Subjects
sealed class CardApi : ApiBindingModel
{
    public CardApi()
    {
        var issue = new IssueCard();
        #region GetMany
        var access = new IdentityServiceInvocationAuthorization("campus", new("Campus"));
        var service = Service.Define(new("library/cards"), new("1"), issue.Provenance)
            .Subjects<Admission>(new("cards.write"), TimeSpan.FromSeconds(5),
                r => r.Accepted(Admission.Accepted).NoContent(Admission.Suspended)
                    .NotFound(Admission.Missing).Conflict(Admission.Conflict))
            .Post("issue", "/cards/{id}/issue", issue)
            .Post("suspend", "/cards/{id}/suspend", new SuspendCard())
            .Get("status", "/cards/{id}", Cards, new("cards.read"), c => new CardStatus(c.Active))
            .GetMany("suspended", "/suspended-cards", Cards, new("cards.read"), access,
                where: c => !c.Active, select: c => new SuspendedCard(c.Id))
            .Build();
        #endregion GetMany
        Bindings.BindAtomic(new("library", "north"), access, service);
    }
}
#endregion Subjects

#region Storage.Postgres
sealed class LibraryStorage : StorageModel
{
    public PostgresPersistenceBindings Mappings { get; }

    public LibraryStorage(string schema) =>
        Mappings = Storage.Postgres(new("library"), b =>
        {
            #region initialForPartition
            b.Entity(Members, PostgresEntityRepositoryMapping.For(Members).Table(schema, "members")
                .Identity(m => m.Id, "id").Partition(m => m.Campus, "campus").Column(m => m.Credits, "credits").Build(),
                initialForPartition: campus => new Member("ada", campus, 2));
            #endregion initialForPartition
            b.Entity(Cards, PostgresEntityRepositoryMapping.For(Cards).Table(schema, "cards")
                .Identity(c => c.Id, "id").Partition(c => c.Campus, "campus").Column(c => c.Active, "active").Build());
        }, "library");
}
#endregion Storage.Postgres

sealed class LibraryApp : ApplicationModel
{
    public required LibraryStorage Storage { get; init; }
    public required CardApi Api { get; init; }
}

// Separate binding example. Map Requests on the same primary as the membership directory.
record CardRequest(string Id, string Campus, string RequestedBy, string ApprovedBy);

#region ApproveCard
[Process("library/approve", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
sealed partial class ApproveCard : ProcessModel<Approval, Admission>
{
    public static readonly DomainEntity<CardRequest> Requests =
        new DomainModelBuilder().Entity<CardRequest>("library/request");
    public static readonly Transition<CardRequest, Approval, bool> Approve =
        Requests.Transition<Approval, bool>(new("library/approve-request"), new("1"), t => t
            .Requires((r, _) => r.ApprovedBy == "", (_, _) => false)
            .Set(r => r.ApprovedBy, (_, input) => input.Actor).Return(true));

    protected override async ProcessTask<Admission> Execute(ProcessContext process, Approval input)
    {
        var row = await process.PointRead(Requests, input.Id);
        if (row.Entity == null) return Admission.Missing;
        if (row.Entity.ApprovedBy != "") return Admission.Accepted;
        var approved = await process.Transition(Approve, input.Id, input);
        return Admission.Accepted;
    }
}

#endregion ApproveCard

record Approval(string Id, string Actor) : IActorCommand;

sealed class ApprovalApi : ApiBindingModel
{
    public ApprovalApi(NpgsqlDataSource db)
    {
#region PostAs
        var access = new IdentityServiceInvocationAuthorization("campus", new("Campus"),
            new PostgresMembershipDirectory(db));
        var approve = new ApproveCard();
        var service = Service.Define(new("library/approvals"), new("1"), approve.Provenance)
            .Subjects<Admission>(new("cards.approve"), TimeSpan.FromSeconds(5),
                r => r.Accepted(Admission.Accepted).NoContent(Admission.Suspended)
                    .NotFound(Admission.Missing)
                    .Conflict(Admission.Conflict), access: access)
            .PostAs("approve", "/requests/{id}/approve", approve, ["id"],
                (route, caller) => new Approval(route["id"], caller.Id),
                participant: ParticipantGrant.On(ApproveCard.Requests, ApproveCard.Approve,
                    r => r.RequestedBy, new("cards.request")))
            .Build();
        Bindings.BindAtomic(new("library", "north"), access, service);
#endregion PostAs
    }
}
static class Program
{
    // Give each loopback host one fixed test identity. Use authenticated callers in production.
    static async Task<WebApplication> Start(NpgsqlDataSource db, LibraryStorage storage, string grant, bool existingHost)
    {
        var actor = new PrincipalRef("librarian", PrincipalKind.User);
        var campus = new ScopeRef("north", "campus", PartitionKey: "north");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddRequestOperationContext();
        builder.Services.AddFixedRequestIdentity(new IdentityContext(actor,
            EffectiveScope: new([campus], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: [new(actor, campus, [grant], "demo")]));
        if (existingHost)
        {
            // Incremental adoption. Reuse the host's data source and one registration for both entities.
            builder.Services.AddSingleton(db);
            builder.Services.AddSingleton(sp =>
                storage.Mappings.Bind(sp.GetRequiredService<NpgsqlDataSource>(), "library"));
            #region AddPostgresPartition
            // After schema setup, initialize each campus before serving requests.
            // Reopening the campus preserves the current credit balance.
            builder.Services.AddPostgresPartition("north");
            #endregion AddPostgresPartition
            #region AddCohesiveServices
            builder.Services.AddCohesiveServices(new CardApi(), (sp, _) =>
                new(sp.GetRequiredService<PostgresPersistenceRegistration>().ForServices()));
            #endregion AddCohesiveServices
        }
        else
        {
            builder.Services.AddKeyedSingleton(storage.Mappings.Database.Value, db);
            builder.Services.AddCohesiveServices(ModelActivator.Create<LibraryApp>(s => s.AddSingleton(storage)));
        }
        var app = builder.Build();
        app.UseRequestOperationContext();
        app.UseAuthorization();
        if (existingHost)
        {
            #region UseStartupReadiness
            // Hosted partition initialization contributes its readiness automatically.
            app.UseStartupReadiness();
            var hours = new[] { "Mon-Fri 09:00-17:00" };
            var published = new StartupReadPolicy("opening-hours", () => hours.Length > 0);
            app.MapGet("/hours", () => hours).AllowDuringStartup(published);
            #endregion UseStartupReadiness
            await app.MapServicesAsync<CardApi>();
        }
        else
            await app.MapServicesAsync();
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        return app;
    }

    static async Task Expect(Task<HttpResponseMessage> call, HttpStatusCode expected)
    {
        using var response = await call;
        if (response.StatusCode != expected)
            throw new InvalidOperationException($"{response.RequestMessage?.RequestUri} expected {expected}, got {response.StatusCode}");
    }

    static async Task Main(string[] args)
    {
        var existingHost = args.Contains("--existing-host");
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("LIBRARY_DB")
            ?? throw new InvalidOperationException("Set LIBRARY_DB to a disposable PostgreSQL database."));
        _ = new ApprovalApi(db); // Validate the separate approval binding without mounting its routes.
        var schema = "library_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.members (id text, campus text, credits int NOT NULL CHECK (credits >= 0),
                observation_version bigint NOT NULL, PRIMARY KEY(campus,id));
            CREATE TABLE {schema}.cards (id text, campus text, active boolean NOT NULL,
                observation_version bigint NOT NULL, PRIMARY KEY(campus,id));
            INSERT INTO {schema}.members VALUES ('lin','north',0,0);
            INSERT INTO {schema}.cards VALUES ('sam','south',false,0);
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            if (!existingHost)
            {
                await using var seed = db.CreateCommand($"INSERT INTO {schema}.members VALUES ('ada','north',2,0)");
                await seed.ExecuteNonQueryAsync();
            }
            var storage = new LibraryStorage(schema);
            await using var writer = await Start(db, storage, "cards.write", existingHost);
            await using var reader = await Start(db, storage, "cards.read", existingHost);
            using var write = new HttpClient { BaseAddress = new(writer.Urls.Single()) };
            using var read = new HttpClient { BaseAddress = new(reader.Urls.Single()) };
            if (existingHost) await Expect(read.GetAsync("/hours"), HttpStatusCode.OK);
            await Expect(read.PostAsync("/cards/ada/issue", null), HttpStatusCode.Forbidden);
            await Expect(read.GetAsync("/cards/ada"), HttpStatusCode.NotFound);
            await Expect(write.PostAsync("/cards/missing/issue", null), HttpStatusCode.NotFound);
            await Expect(write.PostAsync("/cards/lin/issue", null), HttpStatusCode.Conflict);
            await Expect(read.GetAsync("/cards/lin"), HttpStatusCode.NotFound);
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
                Expect(write.PostAsync("/cards/ada/issue", null), HttpStatusCode.Accepted)));
            await Expect(write.GetAsync("/cards/ada"), HttpStatusCode.Forbidden);
            await Expect(read.GetAsync("/cards/sam"), HttpStatusCode.NotFound);
            if (await read.GetFromJsonAsync<CardStatus>("/cards/ada") != new CardStatus(true))
                throw new InvalidOperationException("Expected an active card.");
            await Expect(write.GetAsync("/suspended-cards"), HttpStatusCode.Forbidden);
            await Expect(write.PostAsync("/cards/missing/suspend", null), HttpStatusCode.NotFound);
            if (await read.GetFromJsonAsync<SuspendedCard[]>("/suspended-cards") is not [])
                throw new InvalidOperationException("The south campus card must be excluded.");

            await Expect(write.PostAsync("/cards/ada/suspend", null), HttpStatusCode.NoContent);
            await using var version = db.CreateCommand($"SELECT observation_version FROM {schema}.cards WHERE id = 'ada'");
            var suspendedVersion = await version.ExecuteScalarAsync();
            await Expect(write.PostAsync("/cards/ada/suspend", null), HttpStatusCode.NoContent);
            if (!Equals(suspendedVersion, await version.ExecuteScalarAsync())
                || await read.GetFromJsonAsync<SuspendedCard[]>("/suspended-cards") is not [{ Id: "ada" }])
                throw new InvalidOperationException("Repeated suspension must leave one unchanged card.");
            await Expect(write.PostAsync("/cards/ada/issue", null), HttpStatusCode.Accepted);
            // Recreate the host after the debit. A destructive initializer would restore two credits.
            await using var restarted = existingHost ? await Start(db, storage, "cards.read", existingHost) : null;
            await using var credits = db.CreateCommand($"SELECT credits FROM {schema}.members WHERE id = 'ada'");
            if (await read.GetFromJsonAsync<CardStatus>("/cards/ada") != new CardStatus(false)
                || await credits.ExecuteScalarAsync() is not 1)
                throw new InvalidOperationException("Replay must preserve suspension and spend just one credit.");
            Console.WriteLine("Library checks passed.");
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
