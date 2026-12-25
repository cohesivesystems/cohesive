using Cohesive.Prelude;

namespace Cohesive.Api.Execution.Services;

/// <summary>Typed point read after a successful command. A read failure cannot undo the commit.</summary>
/// <typeparam name="T">Public representation disclosed by the command.</typeparam>
public sealed class SubjectResult<T> where T : notnull
{
    SubjectResult(ApiResultKind kind, T? value) => (Kind, Value) = (kind, value);

    /// <summary>Success, NotFound or Conflict.</summary>
    public ApiResultKind Kind { get; }
    /// <summary>The view, populated only on success.</summary>
    public T? Value { get; }

    /// <summary>Return the committed view.</summary>
    /// <param name="value">Non-null representation read after commit.</param>
    /// <returns>A successful response carrying the view.</returns>
    /// <exception cref="ArgumentNullException">The view is null.</exception>
    public static SubjectResult<T> Ok(T value) =>
        new(ApiResultKind.Success, value ?? throw new ArgumentNullException(nameof(value)));

    /// <summary>The subject is absent at read time.</summary>
    /// <returns>A missing-subject decision without a view.</returns>
    public static SubjectResult<T> NotFound() => new(ApiResultKind.NotFound, default);

    /// <summary>The subject is present but cannot supply this view.</summary>
    /// <returns>A conflict decision without a view.</returns>
    public static SubjectResult<T> Conflict() => new(ApiResultKind.Conflict, default);
}

/// <summary>Stable public code for a command refusal, without private execution evidence.</summary>
/// <param name="Code">Application-defined code safe for the caller.</param>
public sealed record SubjectConflict(string Code);

// Keep the reader at the host boundary. Only the response type enters the HTTP contract.
internal sealed record SubjectProjection(Type View,
    Func<OperationContext, string, Task<(ApiResultKind Kind, object? Value)>> Read)
{
    public static SubjectProjection Create<T>(Func<OperationContext, string, Task<SubjectResult<T>>> read) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(read);
        return new(typeof(T), async (context, id) =>
        {
            var result = await read(context, id).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The post-commit projection returned null.");
            return (result.Kind, result.Kind == ApiResultKind.Success ? result.Value : null);
        });
    }
}
