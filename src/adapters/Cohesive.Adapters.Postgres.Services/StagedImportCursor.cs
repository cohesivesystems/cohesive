using Cohesive.Execution;
using Cohesive.Processes.Authoring;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Adapters.Postgres.Services;

/// <summary>Position of one immutable staged row before the application command runs.</summary>
/// <param name="BatchId">Stable identity of the complete batch.</param>
/// <param name="Expected">Committed row count observed during selection.</param>
/// <param name="Ordinal">Unique source key in this batch. Gaps and negative values are allowed.</param>
public sealed record StagedPosition(string BatchId, int Expected, int Ordinal);

/// <summary>Exposes the selected position to the atomic command.</summary>
public interface IStagedRow
{
    /// <summary>Original position supplied by the host.</summary>
    StagedPosition Position { get; }
}

/// <summary>Durable application progress. Only the atomic command advances it.</summary>
/// <param name="Id">Immutable batch identity.</param>
/// <param name="Tenant">Trusted worker partition.</param>
/// <param name="State">Running, Paused or Completed.</param>
/// <param name="Imported">Number of committed rows.</param>
/// <param name="Total">Frozen source count.</param>
/// <param name="Last">Last committed ordinal. Ignored until the first commit.</param>
public sealed record StagedImportCursor(string Id, string Tenant, string State, int Imported, int Total, int Last)
{
    /// <summary>The same entity is used by the transition and its physical mapping.</summary>
    public static DomainEntity<StagedImportCursor> Jobs { get; } =
        new DomainModelBuilder().Entity<StagedImportCursor>("staged-import/job");

    /// <summary>Apply first with TryTransition. Return false immediately on a stale or paused selection.
    /// Later writes must abort the same transaction on refusal.</summary>
    public static Transition<StagedImportCursor, StagedPosition, bool> Advance { get; } =
        Jobs.Transition<StagedPosition, bool>(new("staged-import/advance"), new("1"), t => t
            .Requires((job, row) => job.State == "Running" && job.Id == row.BatchId &&
                job.Imported == row.Expected && job.Imported < job.Total &&
                (job.Imported == 0 || row.Ordinal > job.Last), (_, _) => false)
            .Set(job => job.State, (job, row) => row.Expected + 1 == job.Total ? "Completed" : "Running")
            .Set(job => job.Imported, (_, row) => row.Expected + 1)
            .Set(job => job.Last, (_, row) => row.Ordinal).Return(true));

    /// <summary>Registers the cursor in the same storage binding as the application effects.</summary>
    /// <param name="storage">Application binding under construction.</param>
    /// <param name="table">Dedicated table for one immutable source and worker partition.</param>
    /// <param name="schema">PostgreSQL schema containing the job table.</param>
    public static void Map(PostgresPersistenceBindings storage, string table, string schema = "public") =>
        storage.Entity(Jobs, m => m.Table(schema, table)
            .Identity(x => x.Id, "batch_id").Partition(x => x.Tenant, "tenant")
            .Column(x => x.State, "state").Column(x => x.Imported, "imported")
            .Column(x => x.Total, "total").Column(x => x.Last, "last_ordinal"));
}
