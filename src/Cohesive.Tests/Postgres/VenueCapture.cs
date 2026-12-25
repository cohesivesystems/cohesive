using Cohesive.Adapters.Postgres;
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
                ? new PublicationEdit<string>(row.GetString(0), row.GetFieldValue<DateTimeOffset>(1), row.GetString(2))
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
