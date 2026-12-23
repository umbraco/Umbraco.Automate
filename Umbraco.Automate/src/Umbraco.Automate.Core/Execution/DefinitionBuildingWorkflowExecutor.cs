using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Configuration;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Builds the definition of an instance this node does not know, such as one another node started,
/// before WorkflowCore executes it. WorkflowCore itself only logs an error and leaves the instance due,
/// so it is queued again at once, over and over.
/// </summary>
internal sealed class DefinitionBuildingWorkflowExecutor : IWorkflowExecutor
{
    // What WorkflowCore polls with when no interval is configured.
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(10);

    private readonly IWorkflowRegistry _registry;
    private readonly IServiceProvider _serviceProvider;
    private readonly TimeProvider _timeProvider;
    private readonly WorkflowEngineShutdown _shutdown;
    private readonly ILogger<DefinitionBuildingWorkflowExecutor> _logger;
    private readonly TimeSpan _retryInterval;

    // Definitions that could not be built, and until when not to try them again.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _skipUntil = new();

    public DefinitionBuildingWorkflowExecutor(
        IWorkflowExecutor inner,
        IWorkflowRegistry registry,
        IServiceProvider serviceProvider,
        IOptions<ExecutionOptions> executionOptions,
        TimeProvider timeProvider,
        WorkflowEngineShutdown shutdown,
        ILogger<DefinitionBuildingWorkflowExecutor> logger)
    {
        Inner = inner;
        _registry = registry;
        _serviceProvider = serviceProvider;
        _timeProvider = timeProvider;
        _shutdown = shutdown;
        _logger = logger;

        var options = executionOptions.Value;
        var pollInterval = options.PollInterval > TimeSpan.Zero ? options.PollInterval : DefaultPollInterval;

        // Under the poll interval WorkflowCore requeues in memory, which is not deduplicated.
        _retryInterval = options.DefaultRetryInterval > 2 * pollInterval ? options.DefaultRetryInterval : 2 * pollInterval;
    }

    internal IWorkflowExecutor Inner { get; }

    public Task<WorkflowExecutorResult> Execute(WorkflowInstance workflow, CancellationToken cancellationToken = default)
        => _registry.IsRegistered(workflow.WorkflowDefinitionId, workflow.Version)
            ? Inner.Execute(workflow, cancellationToken)
            : BuildAndExecuteAsync(workflow, cancellationToken);

    private async Task<WorkflowExecutorResult> BuildAndExecuteAsync(
        WorkflowInstance workflow, CancellationToken cancellationToken)
    {
        var workflowId = workflow.WorkflowDefinitionId;
        if (_skipUntil.TryGetValue(workflowId, out var skipUntil) && _timeProvider.GetUtcNow() < skipUntil)
        {
            return Postpone(workflow);
        }

        // Building stops when the server starts shutting down. No step is running yet, and a pass still
        // going when the time for running steps is up has its run marked as failed.
        using var building = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Begun);

        WorkflowDefinitionRegistration registration;
        try
        {
            // Resolved only now: the compiler and the automation service lead to actions, which may
            // depend on IWorkflowHost, which depends on this executor.
            var registrar = _serviceProvider.GetRequiredService<WorkflowDefinitionRegistrar>();
            registration = await registrar.TryRegisterAsync(
                workflowId, workflow.Version, requireStepTypes: true, building.Token);
        }
        catch (Exception) when (building.IsCancellationRequested)
        {
            // Left as it was, so it goes back in the queue. Throwing makes WorkflowCore persist without a result.
            return new WorkflowExecutorResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the automation for workflow '{WorkflowId}', trying again later", workflowId);
            return Postpone(workflow);
        }

        switch (registration.Outcome)
        {
            case WorkflowDefinitionOutcome.Registered:
                _skipUntil.TryRemove(workflowId, out _);
                return await Inner.Execute(workflow, cancellationToken);

            case WorkflowDefinitionOutcome.AutomationDeleted:
                _skipUntil.TryRemove(workflowId, out _);
                return Terminate(workflow);

            default:
                if (StartSkipping(workflowId))
                {
                    _logger.LogWarning(
                        registration.Error,
                        "Cannot build workflow '{WorkflowId}' on this server: {Reason}. Leaving its runs for another server",
                        workflowId, registration.Reason ?? "The automation's version is gone");
                }

                return Postpone(workflow);
        }
    }

    // True for the one caller that starts the interval, so instances running side by side warn once.
    private bool StartSkipping(string workflowId)
    {
        var now = _timeProvider.GetUtcNow();
        var until = now + _retryInterval;
        return _skipUntil.TryAdd(workflowId, until)
            || (_skipUntil.TryGetValue(workflowId, out var current)
                && current <= now
                && _skipUntil.TryUpdate(workflowId, until, current));
    }

    private WorkflowExecutorResult Postpone(WorkflowInstance workflow)
    {
        workflow.NextExecution = (_timeProvider.GetUtcNow() + _retryInterval).UtcTicks;
        return new WorkflowExecutorResult();
    }

    private WorkflowExecutorResult Terminate(WorkflowInstance workflow)
    {
        workflow.Status = WorkflowStatus.Terminated;
        workflow.CompleteTime = _timeProvider.GetUtcNow().UtcDateTime;
        _logger.LogWarning(
            "Terminated workflow instance '{InstanceId}': the automation of '{WorkflowId}' no longer exists",
            workflow.Id, workflow.WorkflowDefinitionId);

        return new WorkflowExecutorResult();
    }
}
