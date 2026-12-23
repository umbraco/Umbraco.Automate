namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Tells the rest of the engine that this server is shutting down. From then on no step starts here,
/// while <see cref="WorkflowHostLifecycle"/> gives the steps already running time to finish.
/// </summary>
internal sealed class WorkflowEngineShutdown
{
    private readonly CancellationTokenSource _begun = new();

    public bool HasBegun => _begun.IsCancellationRequested;

    /// <summary>
    /// Cancelled when the shutdown begins. For work that can be dropped at once, not for a running step.
    /// </summary>
    public CancellationToken Begun => _begun.Token;

    /// <summary>
    /// How long the steps already running get. Well below the 30 seconds the .NET host allows by
    /// default for the whole shutdown, so there is time left to stop the engine.
    /// </summary>
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromSeconds(20);

    // Not Cancel: that runs what is registered on the token here, and throws what it throws.
    public void Begin() => _ = _begun.CancelAsync();
}
