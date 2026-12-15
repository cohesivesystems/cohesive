using System.Diagnostics.Tracing;

namespace Cohesive.Adapters.Postgres;

/// <summary>Reason a PostgreSQL reader could not use compiled assembly.</summary>
public enum PostgresProjectionRejection
{
    /// <summary>No projection was prepared for this shape.</summary>
    Unavailable,
    /// <summary>The parent identity was missing, blank or not a string.</summary>
    InvalidParentIdentity,
    /// <summary>A parent field failed compiled scalar or JSON admission.</summary>
    InvalidParentField,
    /// <summary>Multiple rows disagree on parent identity or fields.</summary>
    ConflictingParent,
    /// <summary>A present child identity was blank or not a string.</summary>
    InvalidChildIdentity,
    /// <summary>A child field failed compiled scalar or JSON admission.</summary>
    InvalidChildField,
    /// <summary>The same child identity carries conflicting values.</summary>
    ConflictingChild,
    /// <summary>A direct array field failed compiled scalar or JSON admission.</summary>
    InvalidRowField
}

// Emit decisions only. SQL, parameters and row values must never reach diagnostics.
[EventSource(Name = "Cohesive-Postgres-Projection")]
internal sealed class PostgresProjectionEvents : EventSource
{
    internal static readonly PostgresProjectionEvents Log = new();

    [Event(1, Level = EventLevel.Informational)]
    public void Declined(string reason) => WriteEvent(1, reason);

    [Event(3, Level = EventLevel.Verbose)]
    public void CompactOrderUnavailable() => WriteEvent(3);

    [Event(2, Level = EventLevel.Informational)]
    public void Rejected(PostgresProjectionRejection reason) => WriteEvent(2, (int)reason);
}
