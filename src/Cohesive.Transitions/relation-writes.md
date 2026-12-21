# Coordinate a transition with related state

Use one writer for a complete set of subjects and their reference facts. Here
`Bookings` and `Rooms` are domain entities. The prepared `book` transition
sets the requested room and interval and activates the booking. The
`release` transition deactivates it.

```csharp
var exclusive = Bookings.ExcludePeers("overlap", (a, b) =>
    a.Active && b.Active && a.Room == b.Room &&
    a.Start < b.End && b.Start < a.End);
var enabled = Bookings.RequireMatch("room-enabled", Rooms,
    (booking, room) => booking.Room == room.Code && room.Enabled);

var plan = new RelationWritePlan<Booking, Booking, bool>(Bookings, exclusive)
    .On("book", book, enabled)
    .On("release", release);
var writer = plan.Open(new Booking("", 0, 0, false));
writer.Put(Rooms, "R", new Room("R", true));
var decision = writer.Execute("book", "A", new Booking("R", 10, 20, true), new("request-1"));
```

The writer reads the latest state of A, or the initial value if absent.
A locally accepted transition proposes a new state. The SDK binds that
state to the left side of each relation and reads the declared source
on the right. A peer check excludes A itself. Adjacent bookings are legal.
For pairwise exclusion use a symmetric predicate. A match requirement
is existential, so use a stable fact key to replace the same room on
each update. Disabling a room blocks new bookings and still permits release.
Changing a reference fact does not revalidate existing bookings.

`writer.InvariantsFor("book")` exposes the ordered rules, source IDs and
lowered expressions. The first failed rule supplies `ViolatedInvariant`.
Local transition rejection leaves that field null. Both refusals leave
`Accepted` null and the checkpoint unchanged. Evaluation errors throw
before publication. Only a successful replacement exposes the accepted
result. Invocation IDs alone do not deduplicate retries.

## Consistency boundary

One in-memory gate covers proposal, reads and replacement, including
reference updates through `Put`. The writer derives which sets to scan
from the rules. Each check can visit the entire related set. Keep all
rows available, use one writer and avoid external I/O in state accessors.
Independent writers opened on the same snapshot do not coordinate.

Use `writer.Snapshot` to save the immutable tables and `plan.Open(initial,
snapshot)` to restore a trusted checkpoint of the same schema. A durable
host must serialize the complete read, decision and commit across writers,
persist receipts and downstream changes together with the snapshot, and
discard speculative state on commit failure. This API supplies no database
locks, schema migration or distributed transaction.
