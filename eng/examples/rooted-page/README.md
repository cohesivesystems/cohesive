# Independent collections on a rooted page

Run `dotnet run --project eng/examples/rooted-page` from the repository root with .NET 10. No database is required. [Program.cs](Program.cs) checks a catalog page with tracks, artist names and reviews.

Give each sibling its own `Children` edge and `Collection` mapping. The item ID controls identity and breaks sort ties. An optional lookup from a child follows that child’s edge. Keep the returned child rows separate so admission can check each source bound.

For a persisted PostgreSQL view, register each SQL table by the lookup key or child owner key. A custom reader receives the distinct keys, the provider limit including the overflow row, and a cancellation token. Pass the limit through to the query. The adapter maintains dependencies and refreshes a moved child's old and new owners from the two delivered images. See the [database example](../load-search/README.md) for a full deployment.
