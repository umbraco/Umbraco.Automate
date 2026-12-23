namespace Umbraco.Automate.Core.Runs;

/// <summary>
/// Closes off what a node that stopped left behind and no engine pass will move on: runs whose
/// workflow instance has ended, and steps whose run has ended.
/// </summary>
internal interface IAbandonedRunCleanup
{
    /// <summary>
    /// Fails in-flight runs whose instance ended, and unfinished steps whose run ended, longer ago
    /// than the grace period.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task CleanupAbandonedRunsAsync(CancellationToken cancellationToken);
}
