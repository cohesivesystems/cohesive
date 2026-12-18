using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Testing;
using Cohesive.Adapters.Elastic.Testing;
using Cohesive.Storage.Materialization;
using Npgsql;

namespace Examples;

internal static class VenueCapture
{
    internal sealed record Show(string Id, string Venue);
    internal sealed record Booking(string ShowId, int Seats);
    internal sealed record Capacity(string Venue, int Seats);

    // The query reads Show, Booking and Capacity. Show is filtered by the venue input.
    // Its view exposes show_id as Id. Booking.ShowId maps to show_id in each dependent writer.
    internal static PostgresPerInputIndex<TResult> Bind<TResult>(NpgsqlDataSource db,
        PerInputIndexBinding<string, TResult> binding)
    {
        #region WatchMapped
        // Use the same data source as the prepared PostgreSQL query reader.
        // Declare Route<Capacity>(c => c.Venue) before PrepareIndex if the query cannot infer it.
        var index = new PostgresPerInputIndex<TResult>(db, binding)
            .WatchMapped<Capacity>();
        #endregion WatchMapped
        #region WatchMappedThrough
        // Register both the child and the mutable owner. Specify a renamed physical identity.
        index.WatchMappedThrough<Booking, Show>(b => b.ShowId, parentKeyColumn: "show_id");
        #endregion WatchMappedThrough
        return index;
    }

    internal static async Task Tagged<TResult>(PostgresPerInputIndex<TResult> index, NpgsqlDataSource db,
        string traceparent, string version, CancellationToken ct,
        Func<NpgsqlTransaction, PublicationReceipt<PublicationContext>, CancellationToken, Task> stage)
    {
        #region CaptureContext
        // After watches, before initialization. Stage an outbox row keyed by (Input, Source.Id)
        // in the supplied claim transaction. Source.Context has Writer, Kind, Traceparent, Version.
        index.CaptureContext<Capacity>("capacity").CaptureContext<Booking>("booking")
            .ObservePublication("venue", "terminal", stage);
        // See snippet PublicationOutbox for durable JSON delivery. Use receipt.Source.Context.IsSampled() to decide whether to include trace fields.
        // See snippet ExecuteTaggedAsync for PublicationTag.FromHeaders and transactional writes.
        // External writers can SET LOCAL venue.traceparent and venue.source_version (writer defaults to terminal).
        #endregion CaptureContext
        #region ExecuteTaggedAsync
        // Pass null instead of a tag for ordinary writes. The helper owns commit and rollback.
        // Bind the supplied command. A command from db.CreateCommand cannot be rebound.
        // Missing or malformed headers yield null. Both 00 and 01 flags preserve the edit.
        var tag = PublicationTag.FromHeaders("venue", traceparent, version, "api", DateTimeOffset.UtcNow);
        var seats = await PublicationContext.ExecuteTaggedAsync<object?>(db,
            "UPDATE capacity SET seats=$1 WHERE venue=$2 RETURNING seats", tag, (cmd, token) =>
            {
                cmd.Parameters.AddWithValue(100);
                cmd.Parameters.AddWithValue("A");
                return cmd.ExecuteScalarAsync(token);
            }, ct);
        #endregion ExecuteTaggedAsync
    }

    internal static async Task Test(NpgsqlDataSource db, Func<string,string,Task> start,
        Func<CancellationToken,Task<bool>> ready, Func<Task> edit, Func<Task> stop)
    {
        #region ElasticPublicationFixture
        // using Cohesive.Adapters.Elastic.Testing; reference Cohesive.Adapters.Elastic
        await using var fixture = new ElasticPublicationFixture("venues", "venues-g1");
        fixture.FailWrites("A", 2);
        fixture.FailExports(1);
        // using Cohesive.Adapters.Postgres.Testing; isolate the database and finish setup first.
        var meter = await PublicationScanMeter.StartAsync(db);
        await start(fixture.Url, fixture.CollectorUrl);
        try
        {
            await fixture.WaitUntilReadyAsync(ready); // poll application state, up to 30s
            await edit();
            await fixture.WaitForDeliveryAsync(expected: 1);
        }
        finally { await stop(); } // close app connections to flush statistics
        var reads = await meter.ReadByTableAsync(); // Schema, Table, Sequential, Index, Total
        var entries = reads.Sum(row => row.Total); // or await meter.ReadAsync() for total only
        fixture.AssertReplacement("A");
        fixture.AssertRetries("A", expected: 2);
        fixture.AssertDelivered(expected: 1);
        // Inspect fixture.Writes (Location, Status, At), Exports (Body, Status, At),
        // Documents[id] and Unexpected. At uses Stopwatch.GetTimestamp().
        #endregion ElasticPublicationFixture
    }

    internal static void Export<TResult>(PostgresPerInputIndex<TResult> index, PublicationOutbox outbox)
    {
        #region PublicationOutbox
        // Register one singleton new PublicationOutbox(db, "venues", collectorUrl) and host that
        // same instance before the index. StartAsync installs storage. For migrations await outbox.InitializeAsync().
        // After CaptureContext, stage the JSON payload inside the claim. The worker retries until HTTP 204.
        index.ObservePublication("venue", "terminal", (tx, receipt, ct) =>
            outbox.StageAsync(tx, new { receipt.Source.Id, receipt.Input, receipt.Retries }, ct));
        #endregion PublicationOutbox
    }

    // After PrepareIndex with a PostgreSQL reader, before starting the hosted index.
    internal static void Observe<TResult>(PostgresPerInputIndex<TResult> index)
    {
        #region ObservePublication
        // Read in the page snapshot. Stage the receipt in the claim transaction for later export.
        index.ObservePublication<string>(ReadEdit, async (tx, receipt, ct) =>
        {
            await Stage(tx, receipt.Input, receipt.Source.Id, receipt.Source.Context,
                receipt.Lag.TotalMilliseconds, receipt.Retries, ct);
        });
        #endregion ObservePublication

        static async Task<PublicationEdit<string>?> ReadEdit(NpgsqlTransaction tx, string venue, CancellationToken ct)
        {
            // One pending edit per venue, written with the business change.
            await using var cmd = new NpgsqlCommand(
                "SELECT id, started_at, origin FROM venue_edit WHERE venue=$1", tx.Connection, tx);
            cmd.Parameters.AddWithValue(venue);
            await using var row = await cmd.ExecuteReaderAsync(ct);
            return await row.ReadAsync(ct)
                ? new PublicationEdit<string>(row.GetString(0), row.GetDateTime(1), row.GetString(2))
                : null;
        }

        static async Task Stage(NpgsqlTransaction tx, string venue, string id, string origin,
            double lag, int retries, CancellationToken ct)
        {
            // Export later. Retrying the exporter must not repeat the replacement.
            await using var cmd = new NpgsqlCommand("""
                WITH consumed AS (DELETE FROM venue_edit WHERE venue=$1 AND id=$2)
                INSERT INTO venue_outbox(venue,id,origin,lag_ms,retries) VALUES ($1,$2,$3,$4,$5)
                ON CONFLICT (venue,id) DO NOTHING
                """, tx.Connection, tx);
            cmd.Parameters.AddWithValue(venue);
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(origin);
            cmd.Parameters.AddWithValue(lag);
            cmd.Parameters.AddWithValue(retries);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
