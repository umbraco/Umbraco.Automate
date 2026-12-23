using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Notifications;
using Umbraco.Cms.Core.Events;
using WorkflowCore.Interface;

namespace Umbraco.Automate.Core.Runs;

/// <summary>
/// Default implementation of <see cref="IAutomationRunService"/>.
/// </summary>
internal sealed class AutomationRunService : IAutomationRunService
{
    private readonly IAutomationRunRepository _runRepository;
    private readonly IRunDataSanitizer _runDataSanitizer;
    private readonly IWorkflowHost _workflowHost;
    private readonly IEventAggregator _eventAggregator;
    private readonly ILogger<AutomationRunService> _logger;

    public AutomationRunService(
        IAutomationRunRepository runRepository,
        IRunDataSanitizer runDataSanitizer,
        IWorkflowHost workflowHost,
        IEventAggregator eventAggregator,
        ILogger<AutomationRunService> logger)
    {
        _runRepository = runRepository;
        _runDataSanitizer = runDataSanitizer;
        _workflowHost = workflowHost;
        _eventAggregator = eventAggregator;
        _logger = logger;
    }

    public Task<AutomationRun?> GetRunAsync(Guid id, CancellationToken cancellationToken = default)
        => _runRepository.GetAsync(id, cancellationToken);

    public async Task<StepRunData?> GetStepRunDataAsync(Guid runId, Guid stepRunId, CancellationToken cancellationToken = default)
    {
        var stored = await _runRepository.GetStepRunDataAsync(runId, stepRunId, cancellationToken);
        return stored is null ? null : StepRunData.Create(stored, _runDataSanitizer);
    }

    public async Task<RunTriggerData?> GetTriggerDataAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var stored = await _runRepository.GetTriggerDataAsync(runId, cancellationToken);
        return stored is null ? null : RunTriggerData.Create(stored, _runDataSanitizer);
    }

    public Task<(IEnumerable<AutomationRun> Items, int Total)> GetRunsByAutomationPagedAsync(
        Guid automationId,
        int skip = 0,
        int take = 100,
        CancellationToken cancellationToken = default)
        => _runRepository.GetPagedByAutomationAsync(automationId, skip, take, cancellationToken);

    public Task<(IReadOnlyList<AutomationRunListItem> Items, int Total)> GetRunsPagedAsync(
        IReadOnlySet<Guid>? workspaceIds,
        int skip = 0,
        int take = 100,
        CancellationToken cancellationToken = default)
        => _runRepository.GetPagedAsync(workspaceIds, skip, take, cancellationToken);

    public Task<AutomationRunStatus?> GetPreviousTerminalRunStatusAsync(
        Guid automationId,
        Guid currentRunId,
        CancellationToken cancellationToken = default)
        => _runRepository.GetPreviousTerminalRunStatusAsync(automationId, currentRunId, cancellationToken);

    public Task<IReadOnlyList<AutomationRunStatus>> GetRecentTerminalStatusesAsync(
        Guid automationId,
        int windowSize,
        DateTime since,
        CancellationToken cancellationToken = default)
        => _runRepository.GetRecentTerminalStatusesAsync(automationId, windowSize, since, cancellationToken);

    public Task<IReadOnlyList<(AutomationRun Run, StepRun StepRun)>> GetStepRunsByStatusAsync(
        string actionAlias,
        StepRunStatus status,
        CancellationToken cancellationToken = default)
        => _runRepository.GetStepRunsByActionAndStatusAsync(actionAlias, status, cancellationToken);

    public async Task<RunSummary> GetRunSummaryAsync(
        IReadOnlySet<Guid>? workspaceIds = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default)
    {
        var byStatus = await _runRepository.GetRunCountsByStatusAsync(workspaceIds, from, to, cancellationToken);
        var totalRuns = byStatus.Values.Sum();

        byStatus.TryGetValue(AutomationRunStatus.Completed, out var completedCount);

        var successRate = totalRuns > 0
            ? Math.Round((decimal)completedCount / totalRuns, 4)
            : 0m;

        return new RunSummary
        {
            TotalRuns = totalRuns,
            ByStatus = byStatus,
            SuccessRate = successRate,
        };
    }

    public Task<IReadOnlyList<AutomationRunCount>> GetRunCountsByAutomationAsync(
        IReadOnlySet<Guid>? workspaceIds = null,
        DateTime? from = null,
        DateTime? to = null,
        int take = 10,
        CancellationToken cancellationToken = default)
        => _runRepository.GetRunCountsByAutomationAsync(workspaceIds, from, to, take, cancellationToken);

    public async Task<RunLifecycleResult> SuspendRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await _runRepository.GetAsync(runId, cancellationToken);
        if (run is null)
        {
            return RunLifecycleResult.NotFound;
        }

        if (run.Status is not AutomationRunStatus.Running)
        {
            _logger.LogWarning(
                "Cannot suspend run {RunId} in status {Status}", runId, run.Status);
            return RunLifecycleResult.InvalidState;
        }

        if (string.IsNullOrEmpty(run.WorkflowInstanceId))
        {
            return RunLifecycleResult.NoWorkflowInstance;
        }

        // A refusal can mean the call itself took over an abandoned lease, which fails the run. Saving
        // the copy read above would then bring the run back as Suspended.
        if (!await _workflowHost.SuspendWorkflow(run.WorkflowInstanceId)
            && (await _runRepository.GetAsync(runId, cancellationToken))?.Status is not AutomationRunStatus.Running)
        {
            _logger.LogWarning("Cannot suspend run {RunId}: it ended while being suspended", runId);
            return RunLifecycleResult.InvalidState;
        }

        run.Status = AutomationRunStatus.Suspended;
        await _runRepository.SaveAsync(run, cancellationToken);

        _logger.LogInformation("Run {RunId} suspended via lifecycle API", runId);
        return RunLifecycleResult.Success;
    }

    public async Task<RunLifecycleResult> ResumeRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await _runRepository.GetAsync(runId, cancellationToken);
        if (run is null)
        {
            return RunLifecycleResult.NotFound;
        }

        if (run.Status is not AutomationRunStatus.Suspended)
        {
            _logger.LogWarning(
                "Cannot resume run {RunId} in status {Status}", runId, run.Status);
            return RunLifecycleResult.InvalidState;
        }

        if (string.IsNullOrEmpty(run.WorkflowInstanceId))
        {
            return RunLifecycleResult.NoWorkflowInstance;
        }

        // WorkflowCore only resumes a workflow it suspended itself. A run suspended while a step
        // waits for an approval has a Runnable workflow, and only the decision can release it —
        // marking the run Running here would misreport a run that is still waiting.
        if (!await _workflowHost.ResumeWorkflow(run.WorkflowInstanceId))
        {
            _logger.LogWarning(
                "Cannot resume run {RunId}: its workflow is not suspended (it may be waiting for input)", runId);
            return RunLifecycleResult.InvalidState;
        }

        run.Status = AutomationRunStatus.Running;
        run.Error = null;
        await _runRepository.SaveAsync(run, cancellationToken);

        await _eventAggregator.PublishAsync(
            new AutomationRunResumedNotification(run, new EventMessages()),
            cancellationToken);

        _logger.LogInformation("Run {RunId} resumed via lifecycle API", runId);
        return RunLifecycleResult.Success;
    }

    public async Task<RunLifecycleResult> TerminateRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await _runRepository.GetAsync(runId, cancellationToken);
        if (run is null)
        {
            return RunLifecycleResult.NotFound;
        }

        if (run.Status is not (AutomationRunStatus.Running or AutomationRunStatus.Suspended or AutomationRunStatus.Pending))
        {
            _logger.LogWarning(
                "Cannot terminate run {RunId} in status {Status}", runId, run.Status);
            return RunLifecycleResult.InvalidState;
        }

        if (string.IsNullOrEmpty(run.WorkflowInstanceId))
        {
            return RunLifecycleResult.NoWorkflowInstance;
        }

        // Write the terminal Cancelled state first so RunFinalizer's early-return
        // guard (Status is Completed or Failed or Cancelled) kicks in when
        // WorkflowCore persists Terminated — otherwise the finalizer observes a
        // still-Running row and dispatches AutomationRunCompletedNotification
        // with Status = Failed before we overwrite with Cancelled.
        run.Status = AutomationRunStatus.Cancelled;
        run.CompletedUtc = DateTime.UtcNow;
        run.Error ??= "Workflow terminated by user";
        await _runRepository.SaveAsync(run, cancellationToken);

        // A step suspended on WaitForInput (e.g. RequestApprovalAction) has no next step
        // running, so RunCancellationStepMiddleware never observes it, and RunFinalizer's
        // terminal sweep only ever looks at steps left in Running. Left alone, the step
        // would stay WaitingForInput forever and keep showing up on the pending-approvals
        // dashboard even though its parent run is dead. Close that gap here rather than
        // faking a real approval decision (Completed/Rejected) that never happened.
        foreach (var stepRun in run.StepRuns.Where(sr => sr.Status == StepRunStatus.WaitingForInput))
        {
            stepRun.Status = StepRunStatus.Cancelled;
            stepRun.CompletedUtc = run.CompletedUtc;
            stepRun.Duration = stepRun.CompletedUtc - stepRun.StartedUtc;
            stepRun.Error = "Step was awaiting input when the run was terminated by a user";
            await _runRepository.UpdateStepRunAsync(stepRun, cancellationToken);
        }

        // TerminateWorkflow is best-effort: it makes a single attempt to acquire the
        // per-workflow lock and returns false if the executor is mid-pass (the common
        // case for an actively executing run). RunCancellationStepMiddleware observes
        // the Cancelled run row and stops the workflow at the next step boundary.
        var terminated = await _workflowHost.TerminateWorkflow(run.WorkflowInstanceId);
        if (!terminated)
        {
            _logger.LogInformation(
                "Engine terminate for run {RunId} was locked out by an in-flight execution pass; " +
                "cooperative cancellation will stop it at the next step boundary",
                runId);
        }

        _logger.LogInformation("Run {RunId} terminated via lifecycle API", runId);
        return RunLifecycleResult.Success;
    }
}
