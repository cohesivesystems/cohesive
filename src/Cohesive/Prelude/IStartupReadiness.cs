namespace Cohesive.Prelude;

/// <summary>Implemented by hosted services whose startup work may outlive host startup.</summary>
public interface IStartupReadiness
{
    /// <summary>True once the required startup step succeeds. This must be a thread-safe,
    /// nonblocking observation of local state, independent of subsequent service health.</summary>
    bool IsStartupReady { get; }
}
