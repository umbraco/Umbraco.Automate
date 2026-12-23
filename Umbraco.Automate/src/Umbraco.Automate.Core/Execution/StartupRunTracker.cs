using System.Collections.Concurrent;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Remembers the runs this process creates until startup recovery has finished. The outbox and the
/// backoffice can start runs while recovery is still going, and in the database those look the same as
/// runs a previous process left behind.
/// </summary>
internal sealed class StartupRunTracker
{
    private volatile ConcurrentDictionary<Guid, byte>? _runIds = new();

    /// <summary>
    /// Remembers a run. Call it before the run is saved, so that recovery can't read a run that isn't
    /// tracked yet. Does nothing once tracking has stopped.
    /// </summary>
    /// <param name="runId">The ID of the run about to be saved.</param>
    public void Track(Guid runId) => _runIds?.TryAdd(runId, 0);

    /// <summary>
    /// Whether this process created the run. Ask only after reading the run from the database: one
    /// created in between would otherwise be missed.
    /// </summary>
    /// <param name="runId">The ID of a run read from the database.</param>
    public bool IsTracked(Guid runId) => _runIds?.ContainsKey(runId) ?? false;

    /// <summary>Forgets the runs and tracks no more. For when startup recovery has finished.</summary>
    public void Stop() => _runIds = null;
}
