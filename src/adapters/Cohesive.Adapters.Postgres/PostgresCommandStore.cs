using System.Text.Json;
using Cohesive.Adapters.Sql;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>One flat entity, dedicated receipt partition and dedicated direct outbox on a borrowed data source.</summary>
public sealed partial class PostgresCommandStore
{
    readonly NpgsqlDataSource database;
    readonly string positions;
    readonly string subscribers;
    readonly string commits;
    readonly Cohesive.Execution.InteractionAuthorityScope scope;
    /// <summary>Direct receipt commits and their ordered, atomic event log.</summary>
    public PostgresEntityOutboxRepository Repository { get; }

    PostgresCommandStore(NpgsqlDataSource database, string positions, string subscribers, string commits,
        Cohesive.Execution.InteractionAuthorityScope scope, PostgresEntityOutboxRepository repository)
        => (this.database, this.positions, this.subscribers, this.commits, this.scope, Repository) =
            (database, positions, subscribers, commits, scope, repository);

    /// <summary>Prepare defaults for Id and Tenant fields with snake-case columns. Schema creation is opt-in.
    /// Use an exclusive table prefix per authority and partition. Existing receipts are not backfilled.</summary>
    public static async Task<PostgresCommandStore> OpenAsync<TEntity>(DomainEntity<TEntity> entity,
        IServiceProvider services, NpgsqlDataSource database, string table, string authority, string partition,
        PostgresSchemaInitialization initialization = PostgresSchemaInitialization.ValidateOnly,
        string schema = "public", PostgresEntityRepositoryMapping? mapping = null,
        CancellationToken cancellationToken = default) where TEntity : notnull
    {
        var positions = new SqlQualifiedTable(schema, table + "_delivery").ToSql(PostgresSqlDialect.Instance);
        var subscribers = new SqlQualifiedTable(schema, table + "_subscribers").ToSql(PostgresSqlDialect.Instance);
        var defaults = new PostgresEntityMappingConvention(JsonNamingPolicy.SnakeCaseLower, "Id", "Tenant");
        var bindings = PostgresPersistenceBindings.Define(new(table), b => b
            .Entity(entity, mapping ?? defaults.For(entity, schema, table).Build())
            .Schema(initialization)
            .TransitionReceipts(new(schema, table + "_receipts", partition), initialization)
            .Outbox(new(schema, table + "_events"), initialization));
        var prepared = await bindings.PrepareAsync(services, database, authority, cancellationToken).ConfigureAwait(false);
        var repository = (PostgresEntityRepository)prepared.Persistence.Repository(
            ValueContract.FromShape(entity.Definition.Shape), prepared.Receipts);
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
        return new(database, positions, subscribers, prepared.Outbox!.Options.Commits, new(authority, partition),
            PostgresEntityOutboxRepository.ForDirectCommands(repository, prepared.Outbox));
    }
}
