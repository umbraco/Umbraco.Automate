using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Notifications;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Workspaces;
using Umbraco.Cms.Core.Events;
using WorkflowCore.Interface;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Default <see cref="IAutomationExecutor"/> that compiles an automation definition
/// into a WorkflowCore workflow and starts execution.
/// </summary>
internal sealed class AutomationExecutor : IAutomationExecutor
{
    private readonly IWorkflowHost _workflowHost;
    private readonly IWorkflowRegistry _workflowRegistry;
    private readonly IWorkflowCompiler _compiler;
    private readonly IAutomationRunRepository _runRepository;
    private readonly IWorkspaceService _workspaceService;
    private readonly IRateLimitService _rateLimitService;
    private readonly ICircuitBreakerService _circuitBreaker;
    private readonly ConditionEvaluator _conditionEvaluator;
    private readonly BindingEvaluator _bindingEvaluator;
    private readonly IOptions<ExecutionOptions> _executionOptions;
    private readonly AutomateMetrics _metrics;
    private readonly AutomateReadinessSignal _readinessSignal;
    private readonly IEventAggregator _eventAggregator;
    private readonly ILogger<AutomationExecutor> _logger;

    public AutomationExecutor(
        IWorkflowHost workflowHost,
        IWorkflowRegistry workflowRegistry,
        IWorkflowCompiler compiler,
        IAutomationRunRepository runRepository,
        IWorkspaceService workspaceService,
        IRateLimitService rateLimitService,
        ICircuitBreakerService circuitBreaker,
        ConditionEvaluator conditionEvaluator,
        BindingEvaluator bindingEvaluator,
        IOptions<ExecutionOptions> executionOptions,
        AutomateMetrics metrics,
        AutomateReadinessSignal readinessSignal,
        IEventAggregator eventAggregator,
        ILogger<AutomationExecutor> logger)
    {
        _workflowHost = workflowHost;
        _workflowRegistry = workflowRegistry;
        _compiler = compiler;
        _runRepository = runRepository;
        _workspaceService = workspaceService;
        _rateLimitService = rateLimitService;
        _circuitBreaker = circuitBreaker;
        _conditionEvaluator = conditionEvaluator;
        _bindingEvaluator = bindingEvaluator;
        _executionOptions = executionOptions;
        _metrics = metrics;
        _readinessSignal = readinessSignal;
        _eventAggregator = eventAggregator;
        _logger = logger;
    }

    public async Task<Guid> ExecuteAsync(
        Automation automation,
        string initiatorType,
        string? initiatorId,
        Dictionary<string, object?>? triggerOutputData,
        CancellationToken cancellationToken,
        IReadOnlyList<Guid>? originChain = null)
    {
        // Startup recovery failed on this node, so its WorkflowCore host never started. The refusal
        // is deliberate and per node: on a multi-node setup another healthy node could have run
        // this, but this node can't tell, and on a single node a run created now would sit in
        // Running with nothing to execute it. A clear error beats a run that may never execute.
        if (_readinessSignal.EngineStartFailed)
        {
            throw new AutomationEngineNotRunningException();
        }

        // Check rate limits before creating the run record.
        await _rateLimitService.CheckRateLimitAsync(automation.Id, cancellationToken);

        // Circuit breaker gate: an auto-disabled automation does not run, except for permitted
        // interactive test runs. Quiet skip (no run record, no workflow) — the trigger dispatch
        // path ignores the return value; interactive Web controllers gate earlier and return 409.
        if (!await _circuitBreaker.IsRunAllowedAsync(automation.Id, initiatorType, cancellationToken))
        {
            _logger.LogDebug(
                "Run skipped — circuit open for automation {AutomationId} ({AutomationAlias}), initiator {Initiator}",
                automation.Id, automation.Alias, initiatorType);
            return Guid.Empty;
        }

        // Resolve workspace and service account.
        var workspace = await _workspaceService.GetWorkspaceAsync(automation.WorkspaceId, cancellationToken)
            ?? throw new AutomationWorkspaceNotFoundException(automation.WorkspaceId, automation.Name);

        // Serialized once and reused: it is both the run's persisted TriggerData and the size
        // measurement that decides whether the workflow data carries the payload inline or only
        // a marker referencing this run.
        var triggerJson = triggerOutputData is not null
            ? JsonSerializer.Serialize(triggerOutputData, Dispatch.JsonOptions.Default)
            : null;

        // Create the automation run record.
        var run = new AutomationRun
        {
            Id = Guid.NewGuid(),
            AutomationId = automation.Id,
            AutomationVersion = automation.PublishedVersion ?? automation.Version,
            WorkspaceId = workspace.Id,
            ServiceAccountKey = workspace.ServiceAccountKey,
            Status = AutomationRunStatus.Running,
            StartedUtc = DateTime.UtcNow,
            InitiatedBy = initiatorType,
            CorrelationId = initiatorId,
            TriggerData = triggerJson,
        };

        await _runRepository.SaveAsync(run, cancellationToken);

        _metrics.RunStarted(automation.Alias);

        // Set the execution context for the current async flow.
        var executionContext = new AutomationExecutionContext
        {
            ServiceAccountKey = workspace.ServiceAccountKey,
            WorkspaceId = workspace.Id,
            WorkspaceName = workspace.Name,
            AutomationId = automation.Id,
            AutomationName = automation.Name,
            RunId = run.Id,
            InitiatorType = initiatorType,
            InitiatorId = initiatorId,
            AllowedConnections = workspace.AllowedConnections.ToList(),
            OriginChain = originChain ?? [],
        };

        using var _ = ExecutionContextAccessor.Set(executionContext);

        // The run record exists now, so an error from here on ends that run instead of reaching the
        // caller. Most come from how the automation is set up, and a retry would add another failed
        // run and alert each time. The run shows the error and can be replayed. Only the caller
        // giving up is passed on.
        try
        {
            await StartRunAsync(automation, run, executionContext, triggerOutputData, triggerJson, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await FailRunBeforeStartAsync(automation, run, ex.Message, ex);
        }

        return run.Id;
    }

    /// <summary>
    /// Compiles the automation and starts the workflow for a run that has been saved.
    /// </summary>
    private async Task StartRunAsync(
        Automation automation,
        AutomationRun run,
        AutomationExecutionContext executionContext,
        Dictionary<string, object?>? triggerOutputData,
        string? triggerJson,
        CancellationToken cancellationToken)
    {
        // Register the workflow definition if not already registered.
        var workflowId = $"automate-{automation.Id}-v{automation.Version}";
        var existing = _workflowRegistry.GetDefinition(workflowId);

        if (existing is null)
        {
            var definition = _compiler.Compile(automation, workflowId);
            try
            {
                _workflowRegistry.RegisterWorkflow(definition);
            }
            catch (InvalidOperationException) when (_workflowRegistry.GetDefinition(workflowId) is not null)
            {
                // Another start of the same version registered it since the check above. Use that one.
            }
        }

        // Start the workflow with our data. Trigger output starts out inline so the trigger-edge
        // filter below binds against the in-memory payload (no database read); it is swapped for
        // a marker, if oversized, immediately afterwards — before the data reaches WorkflowCore.
        var workflowData = new AutomationWorkflowData
        {
            RunId = run.Id,
            AutomationId = automation.Id,
            AutomationAlias = automation.Alias,
            TriggerOutput = triggerOutputData ?? [],
            StepAliases = automation.Steps
                .Where(s => !string.IsNullOrEmpty(s.Alias))
                .ToDictionary(s => s.Id, s => s.Alias!),
            ExecutionContext = executionContext,
        };

        // A connection filter that uses an unknown binding filter fails the run before it starts.
        // Filters on connections from the trigger are checked first, so they fail with a clear
        // error instead of comparing the unfiltered value.
        if (await FailRunOnUnknownConnectionFiltersAsync(automation, run, c => c.SourceStepId == Guid.Empty))
        {
            return;
        }

        // Trigger-edge filters can't be wired as ValueOutcomes (the trigger isn't a
        // WorkflowCore step), so evaluate them here against trigger data only.
        // If the entry edge's filter rejects the run, complete it without starting
        // the workflow at all.
        var proceed = EvaluateTriggerFilter(automation, workflowData, cancellationToken);

        if (!proceed)
        {
            run.Status = AutomationRunStatus.Completed;
            run.CompletedUtc = DateTime.UtcNow;
            await _runRepository.SaveAsync(run, cancellationToken);

            _metrics.RunCompleted(automation.Alias);

            _logger.LogInformation(
                "Skipped run {RunId} for automation {AutomationName}: trigger-edge filter evaluated to false",
                run.Id, automation.Name);

            return;
        }

        // Filters on connections between steps are evaluated by the source step's wrapped body right
        // after the body runs, so an exception there is handled as that step's error and would only
        // surface once the step has already done its work. The check is static, so it is made up
        // front, but only after the trigger-edge filter: a run that filter skips stays a quiet skip,
        // not a failure alert.
        if (await FailRunOnUnknownConnectionFiltersAsync(automation, run, c => c.SourceStepId != Guid.Empty))
        {
            return;
        }

        // A large trigger payload would be re-serialized into the WorkflowCore instance blob on
        // every execution pass, so only a marker referencing this run (whose TriggerData above is
        // written once) goes into the workflow data — binding evaluation hydrates it on demand via
        // StepOutputHydrationCache, exactly as it does for offloaded step outputs.
        if (triggerOutputData is not null && triggerJson is not null)
        {
            workflowData.TriggerOutput = StepOutputReference.CreateInlineOrTriggerMarker(
                triggerOutputData, triggerJson, run.Id, _executionOptions.Value.MaxInlineOutputBytes);
        }

        string instanceId;
        var queued = true;
        try
        {
            instanceId = await _workflowHost.StartWorkflow(workflowId, workflowData);
        }
        catch (WorkflowNotQueuedException ex)
        {
            // WorkflowCore saves the workflow before it queues it, and its poller queues a saved
            // workflow again, so the run still goes ahead and needs its instance ID stored.
            instanceId = ex.WorkflowInstanceId;
            queued = false;
            _logger.LogWarning(
                ex,
                "Workflow {WorkflowId} for run {RunId} could not be queued, so it starts once the outbox has room again",
                workflowId, run.Id);
        }

        // Scoped update so lifecycle operations (suspend / resume / terminate) can
        // map the run back to its workflow. A full SaveAsync here would overwrite
        // Status / CompletedUtc / Error with the stale local run (still Running)
        // and race with RunFinalizer when the first step is WaitForEvent or
        // fast-completing.
        run.WorkflowInstanceId = instanceId;
        try
        {
            // The workflow is saved, so a shutdown or an aborted request must not lose the link.
            await _runRepository.SetWorkflowInstanceIdAsync(run.Id, instanceId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Started workflow instance {InstanceId} for run {RunId}, but could not store the instance ID on the run",
                instanceId, run.Id);
            return;
        }

        if (!queued)
        {
            return;
        }

        _logger.LogInformation(
            "Started workflow {WorkflowId} (instance {InstanceId}) for run {RunId} as service account {ServiceAccountKey}",
            workflowId, instanceId, run.Id, executionContext.ServiceAccountKey);
    }

    /// <summary>
    /// Fails the run before it starts when a filter on one of the selected connections uses a binding
    /// filter alias that does not exist. Returns whether the run was failed.
    /// </summary>
    private async Task<bool> FailRunOnUnknownConnectionFiltersAsync(
        Automation automation,
        AutomationRun run,
        Func<StepConnection, bool> include)
    {
        var errors = UnknownBindingFilterScanner.GetConnectionFilterErrors(automation, _bindingEvaluator, include);
        if (errors.Count == 0)
        {
            return false;
        }

        await FailRunBeforeStartAsync(automation, run, string.Join(" ", errors), null);
        return true;
    }

    /// <summary>
    /// Fails a run whose workflow did not start. No step runs, so RunFinalizer never sees this
    /// run: it is finalized here instead, and
    /// <see cref="AutomationRunCompletedNotification"/> is published as RunFinalizer would, so
    /// failure alerts and the circuit breaker still count it.
    /// </summary>
    private async Task FailRunBeforeStartAsync(
        Automation automation,
        AutomationRun run,
        string error,
        Exception? exception)
    {
        _logger.LogError(
            exception,
            "Run {RunId} for automation {AutomationName} failed before it started: {Error}",
            run.Id, automation.Name, error);

        run.Status = AutomationRunStatus.Failed;
        run.CompletedUtc = DateTime.UtcNow;
        run.Error = error;

        // Not the caller's token: once the run has failed, a caller that gave up must not leave it Running.
        await _runRepository.SaveAsync(run, CancellationToken.None);

        _metrics.RunFailed(automation.Alias);
        if (run.StartedUtc.HasValue)
        {
            _metrics.RecordRunDuration((run.CompletedUtc.Value - run.StartedUtc.Value).TotalMilliseconds, automation.Alias);
        }

        try
        {
            await _eventAggregator.PublishAsync(
                new AutomationRunCompletedNotification(run, new EventMessages()),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The run is saved as Failed. Letting this out would retry the event and add another one.
            _logger.LogError(ex, "A handler of the completed notification for run {RunId} threw", run.Id);
        }
    }

    /// <summary>
    /// Evaluates filters on connections originating from the trigger (Guid.Empty source)
    /// against trigger data only. Returns true if the run should proceed:
    /// — no trigger-edge filter exists, or
    /// — at least one trigger-edge filter passes.
    /// Returns false only when every trigger-edge has a filter and all of them fail.
    /// </summary>
    /// <exception cref="ConnectionFilterException">A filter threw before any edge let the run proceed.</exception>
    private bool EvaluateTriggerFilter(
        Automation automation,
        AutomationWorkflowData workflowData,
        CancellationToken cancellationToken)
    {
        var triggerEdges = automation.Connections
            .Where(c => c.SourceStepId == Guid.Empty)
            .ToList();

        if (triggerEdges.Count == 0)
        {
            return true;
        }

        var bindingData = BindingDataBuilder.Build(workflowData);

        var passed = false;
        var any = false;
        foreach (var edge in triggerEdges)
        {
            if (edge.Filter is null)
            {
                // An unfiltered trigger edge always proceeds.
                return true;
            }

            any = true;
            var target = WorkflowCompiler.DescribeTarget(
                automation.Steps.FirstOrDefault(s => s.Id == edge.TargetStepId), edge.TargetStepId);
            if (ConnectionFilterException.Evaluate(
                target, () => _conditionEvaluator.Evaluate(edge.Filter, bindingData), cancellationToken))
            {
                passed = true;
                break;
            }
        }

        return !any || passed;
    }
}
