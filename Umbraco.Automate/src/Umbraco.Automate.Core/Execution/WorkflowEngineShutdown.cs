namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Tells the rest of the engine that this server is shutting down. From then on no step starts here,
/// while <see cref="WorkflowHostLifecycle"/> gives the steps already running time to finish.
/// </summary>
internal sealed class WorkflowEngineShutdown
{
    private volatile bool _hasBegun;

    public bool HasBegun => _hasBegun;

    /// <summary>
    /// How long the steps already running get. Well below the 30 seconds the .NET host allows by
    /// default for the whole shutdown, so there is time left to stop the engine.
    /// </summary>
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromSeconds(20);

    public void Begin() => _hasBegun = true;
}
