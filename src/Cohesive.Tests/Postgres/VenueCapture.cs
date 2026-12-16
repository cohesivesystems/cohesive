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
}
