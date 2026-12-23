using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorkflowCore.Interface;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Background service that starts the WorkflowCore <see cref="IWorkflowHost"/>
/// after Automate migrations have completed, and stops it when the site shuts down.
/// <para>
/// WorkflowCore's own stop cancels every running step and doesn't wait for it, so the wait is here:
/// a step that is running gets <see cref="WorkflowEngineShutdown.GracePeriod"/> to finish and be saved,
/// and its run carries on elsewhere or after the restart. The lock of a step that takes longer is left
/// as if this server had crashed, so the next server treats its run as interrupted.
/// </para>
/// </summary>
internal sealed class WorkflowHostLifecycle : BackgroundService
{
    private readonly IWorkflowHost _workflowHost;
    private readonly IStuckRunRecovery _stuckRunRecovery;
    private readonly StartupRunTracker _startupRuns;
    private readonly WorkflowDefinitionRecovery _definitionRecovery;
    private readonly AutomateReadinessSignal _readinessSignal;
    private readonly WorkflowEngineShutdown _shutdown;
    private readonly WorkflowLockProvider _lockProvider;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly ILogger<WorkflowHostLifecycle> _logger;

    public WorkflowHostLifecycle(
        IWorkflowHost workflowHost,
        IStuckRunRecovery stuckRunRecovery,
        StartupRunTracker startupRuns,
        WorkflowDefinitionRecovery definitionRecovery,
        AutomateReadinessSignal readinessSignal,
        WorkflowEngineShutdown shutdown,
        WorkflowLockProvider lockProvider,
        IHostApplicationLifetime applicationLifetime,
        ILogger<WorkflowHostLifecycle> logger)
    {
        _workflowHost = workflowHost;
        _stuckRunRecovery = stuckRunRecovery;
        _startupRuns = startupRuns;
        _definitionRecovery = definitionRecovery;
        _readinessSignal = readinessSignal;
        _shutdown = shutdown;
        _lockProvider = lockProvider;
        _applicationLifetime = applicationLifetime;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!await _readinessSignal.WaitUntilReadyAsync(stoppingToken))
        {
            _logger.LogError(
                "Automate startup migrations failed; the WorkflowCore host will not start. " +
                "Resolve the migration failure and restart.");
            return;
        }

        try
        {
            // Fail runs the previous process left in flight, and terminate their instances, before
            // the host starts — otherwise the engine resumes them and re-executes the interrupted step
            // behind a run already reported as failed.
            await _stuckRunRecovery.RecoverStuckRunsAsync(stoppingToken);
            _startupRuns.Stop();

            // Re-register workflow definitions for in-flight instances before starting the host,
            // and end the ones that can no longer run.
            await _definitionRecovery.RecoverAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            // An exception escaping a BackgroundService stops the whole host, taking the site down.
            // Leave the engine off instead: starting it after a failed recovery would resume
            // interrupted steps behind runs already reported as failed. Signalling it keeps the
            // outbox from claiming work and new runs from being created that nothing would execute.
            _readinessSignal.SignalEngineStartFailed();
            _logger.LogError(
                ex,
                "Automate startup recovery failed; the WorkflowCore host will not start. " +
                "Resolve the cause and restart.");
            return;
        }

        _logger.LogInformation("Starting WorkflowCore host");
        _workflowHost.Start();

        // Keep alive until shutdown is requested. The host stops its services one after another within
        // one time limit, so waiting for this one's turn would eat into the time running steps get.
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, _applicationLifetime.ApplicationStopping);
        try
        {
            await Task.Delay(Timeout.Infinite, stopping.Token);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Expected during shutdown.
        }

        _logger.LogInformation("Stopping WorkflowCore host");
        _shutdown.Begin();

        if (!await _lockProvider.WaitForLocksReleasedAsync(_shutdown.GracePeriod))
        {
            // Before the stop below, which has the engine unwind the running steps and release their locks.
            _lockProvider.AbandonHeldLocks();
            _logger.LogWarning(
                "Automation steps were still running {GracePeriod} after shutdown began. They are cancelled and their runs are treated as interrupted",
                _shutdown.GracePeriod);
        }

        _workflowHost.Stop();
    }
}
