using Cohesive.Processes.IR;

namespace Cohesive.Processes.Authoring;

/// <summary>Syntax-only declarations lowered by the C# process generator.</summary>
public static class Process
{
    /// <summary>
    /// Declare in a private parameterless method on a partial class. Use the generated cached ProcessModel
    /// property, never call the declaration method. The generator lowers the lambda to one atomic process. Normal
    /// completion commits staged writes. A strict transition refusal rolls them back.
    /// </summary>
    /// <typeparam name="TInput">Invocation input.</typeparam>
    /// <typeparam name="TResult">Canonical process result.</typeparam>
    /// <param name="name">Constant C# identifier for the generated property.</param>
    /// <param name="body">Inline async block inspected at compile time.</param>
    /// <param name="id">Stable semantic identity. Defaults to the qualified property name.</param>
    /// <param name="revision">Exact semantic revision, initially 1.</param>
    /// <param name="isolation">Minimum transaction isolation for the entire process.</param>
    /// <exception cref="InvalidOperationException">Always thrown if invoked at runtime.</exception>
    public static void Atomic<TInput, TResult>(string name,
        Func<ProcessContext, TInput, ProcessTask<TResult>> body,
        string? id = null, string revision = "1", ProcessIsolation isolation = ProcessIsolation.ReadCommitted) =>
        throw new InvalidOperationException("Process.Atomic is syntax only. Read the generated process property.");
}
