using System.Text.Json;
using Cohesive.Adapters.Sql;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>One entity and its dedicated subscription outbox on a borrowed data source.</summary>
public sealed partial class PostgresCommandStore
{
    readonly NpgsqlDataSource database;
    internal NpgsqlDataSource Database => database;
    internal PostgresPersistenceRegistration? PublicationOwner { get; private init; }
    internal string CursorTable => positions;
    internal PostgresSchemaInitialization SchemaMode => initialization;
    readonly string positions;
    readonly string subscribers;
    readonly string commits;
    readonly PostgresEntityOutboxStorage outbox;
    readonly string policies;
    readonly PostgresSchemaInitialization initialization;
    readonly Cohesive.Execution.InteractionAuthorityScope scope;
    internal Cohesive.Execution.InteractionAuthorityScope AuthorityScope => scope;
    /// <summary>Committed entity snapshots and their ordered, atomic event log.</summary>
    public PostgresEntityOutboxRepository Repository { get; }

    PostgresCommandStore(NpgsqlDataSource database, string positions, string subscribers, PostgresEntityOutboxStorage outbox,
        string policies, PostgresSchemaInitialization initialization,
        Cohesive.Execution.InteractionAuthorityScope scope, PostgresEntityOutboxRepository repository)
    {
        this.database = database;
        this.positions = positions;
        this.subscribers = subscribers;
        this.outbox = outbox;
        commits = outbox.Options.Commits;
        this.policies = policies;
        this.initialization = initialization;
        this.scope = scope;
        Repository = repository;
    }

    /// <summary>Prepare defaults for Id and Tenant fields with snake-case columns. Schema creation is opt-in.
    /// Use an exclusive table prefix per authority and partition. Existing receipts are not backfilled.</summary>
    public static async Task<PostgresCommandStore> OpenAsync<TEntity>(DomainEntity<TEntity> entity,
        IServiceProvider services, NpgsqlDataSource database, string table, string authority, string partition,
        PostgresSchemaInitialization initialization = PostgresSchemaInitialization.ValidateOnly,
        string schema = "public", PostgresEntityRepositoryMapping? mapping = null,
        CancellationToken cancellationToken = default) where TEntity : notnull
    {
        var defaults = new PostgresEntityMappingConvention(JsonNamingPolicy.SnakeCaseLower, "Id", "Tenant");
        var bindings = PostgresPersistenceBindings.Define(new(table), b => b
            .Entity(entity, mapping ?? defaults.For(entity, schema, table).Build())
            .Schema(initialization)
            .TransitionReceipts(new(schema, table + "_receipts", partition), initialization)
            .Outbox(new(schema, table + "_events"), initialization));
        var prepared = await bindings.PrepareAsync(services, database, authority, cancellationToken).ConfigureAwait(false);
        var repository = (PostgresEntityRepository)prepared.Persistence.Repository(
            ValueContract.FromShape(entity.Definition.Shape), prepared.Receipts);
        return await OpenReadersAsync(database, schema, table, new(authority, partition), initialization,
            PostgresEntityOutboxRepository.ForDirectCommands(repository, prepared.Outbox!), prepared.Outbox!,
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<PostgresCommandStore> OpenReadersAsync(NpgsqlDataSource database, string schema,
        string table, Cohesive.Execution.InteractionAuthorityScope scope, PostgresSchemaInitialization initialization,
        PostgresEntityOutboxRepository repository, PostgresEntityOutboxStorage outbox, CancellationToken cancellationToken,
        PostgresPersistenceRegistration? publicationOwner = null)
    {
        var positions = new SqlQualifiedTable(schema, table + "_delivery").ToSql(PostgresSqlDialect.Instance);
        var subscribers = new SqlQualifiedTable(schema, table + "_subscribers").ToSql(PostgresSqlDialect.Instance);
        if (initialization == PostgresSchemaInitialization.CreateIfMissing)
        {
            await using var create = database.CreateCommand($"""
                CREATE TABLE IF NOT EXISTS {positions} (
                    subscriber text NOT NULL, subject text NOT NULL, through bigint NOT NULL,
                    PRIMARY KEY (subscriber, subject));
                CREATE TABLE IF NOT EXISTS {subscribers} (
                    subscriber text PRIMARY KEY, binding text NOT NULL)
                """);
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        var catalog = new PostgresCatalogSchema([
            new(subscribers, [new("subscriber", "text", true), new("binding", "text", true)],
                [new(["subscriber"], PostgresCatalogSchema.PrimaryKey)], RequireDeterministicText: true),
            new(positions, [new("subscriber", "text", true), new("subject", "text", true), new("through", "bigint", true)],
                [new(["subscriber", "subject"], PostgresCatalogSchema.PrimaryKey)], RequireDeterministicText: true)]);
        await catalog.ValidateAsync(database, PostgresSchemaInitialization.ValidateOnly, cancellationToken).ConfigureAwait(false);
        var policies = new SqlQualifiedTable(schema, table + "_policies").ToSql(PostgresSqlDialect.Instance);
        return new(database, positions, subscribers, outbox, policies, initialization, scope, repository)
        { PublicationOwner = publicationOwner };
    }
}
