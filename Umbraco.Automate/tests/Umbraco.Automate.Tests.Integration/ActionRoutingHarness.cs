using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.BuiltIn;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Bindings.Filters;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Notifications;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Tests.Common;
using Umbraco.Automate.Tests.Common.Fixtures;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// A <see cref="WorkflowEngineHost"/> with every control-flow step and the engine services production
/// registers, that runs an automation made of test actions until its run ends or is suspended. It also records the latest <see cref="StepRun"/>
/// object each step handed to the run repository, because the persistence layer does not store
/// <see cref="StepRun.BranchOutcome"/> and a read-back would always show it empty.
/// </summary>
internal sealed class ActionRoutingHarness : IAsyncDisposable
{
    private readonly WorkflowEngineHost _host;
    private readonly RecordingRepositoryProxy _recorder;

    private ActionRoutingHarness(
        WorkflowEngineHost host,
        RecordingRepositoryProxy recorder,
        ConcurrentQueue<PublishedRunNotification> runNotifications)
    {
        _host = host;
        _recorder = recorder;
        RunNotifications = runNotifications;
        _host.WorkflowHost.OnStepError += (_, _, exception) => StepErrors.Enqueue(exception.Message);
    }

    public static async Task<ActionRoutingHarness> StartAsync(
        Func<ActionInfrastructure, IEnumerable<IAction>> testActions,
        IReadOnlyList<IBindingFilter>? bindingFilters = null,
        TimeSpan? retryInterval = null)
    {
        var recordingRepository = DispatchProxy.Create<IAutomationRunRepository, RecordingRepositoryProxy>();
        var recorder = (RecordingRepositoryProxy)(object)recordingRepository;

        // The status and error are copied as they are published: the run object goes on being used.
        var runNotifications = new ConcurrentQueue<PublishedRunNotification>();
        var publisher = new Mock<IScopedNotificationPublisher>();
        publisher
            .Setup(p => p.Publish(It.IsAny<AutomationRunCompletedNotification>()))
            .Callback((INotification notification) =>
            {
                var run = ((AutomationRunCompletedNotification)notification).Run;
                runNotifications.Enqueue(new PublishedRunNotification(run.Status, run.Error));
            });

        var host = await WorkflowEngineHost.StartAsync(
            actions: deps => [WorkflowEngineHost.LogMessage(deps), .. testActions(deps)],
            controlFlows: deps => [new IfControlFlow(deps), new SwitchControlFlow(deps), new ForEachControlFlow(deps), new WhileControlFlow(deps), new ParallelControlFlow(deps)],
            bindingFilters: [new LowercaseFilter(), .. bindingFilters ?? []],
            configureWorkflow: options =>
            {
                if (retryInterval is { } interval)
                {
                    // Containers have no retry interval of their own, so they use the engine's; the
                    // poll picks the sleeping pointer up again.
                    options.UseErrorRetryInterval(interval);
                    options.UsePollInterval(interval);
                }
            },
            configureServices: (services, dbContextFactory) =>
            {
                if (retryInterval is { } defaultRetryInterval)
                {
                    services.Configure<ExecutionOptions>(o => o.DefaultRetryInterval = defaultRetryInterval);
                }

                WorkflowEngineHost.AddProductionEngineServices(services, dbContextFactory, publisher.Object);

                // An approval's decision is an event, which the grey list can hold back for minutes.
                services.AddSingleton<IGreyList, NoGreyList>();
            },
            wrapRunRepository: runRepository =>
            {
                recorder.Inner = runRepository;
                return recordingRepository;
            });

        return new ActionRoutingHarness(host, recorder, runNotifications);
    }

    /// <summary>The messages of the errors the engine reported for steps, which is what it logs and records.</summary>
    public ConcurrentQueue<string> StepErrors { get; } = new();

    /// <summary>The notifications published for a run that ended or was suspended, which failure alerts and the circuit breaker act on.</summary>
    public ConcurrentQueue<PublishedRunNotification> RunNotifications { get; }

    /// <summary>
    /// Starts the automation from its manual trigger and waits for its run to end: completed, or
    /// failed by a step failure that retrying can't fix.
    /// </summary>
    public async Task<ActionRoutingRun> RunToCompletionAsync(Automation automation, Dictionary<string, object?>? triggerOutput = null)
    {
        await _host.TriggerAsync(automation, triggerOutput);
        return await WaitForEndAsync(automation);
    }

    /// <summary>Starts the automation from its manual trigger and waits for its run to be suspended.</summary>
    public async Task<ActionRoutingRun> RunUntilSuspendedAsync(Automation automation)
    {
        await _host.TriggerAsync(automation);
        return await WaitForSuspensionAsync(automation);
    }

    /// <summary>
    /// Starts the automation from its manual trigger, approves its approval step once that waits for a
    /// decision, and waits for the run to be suspended after it.
    /// </summary>
    public async Task<ActionRoutingRun> ApproveAndRunUntilSuspendedAsync(Automation automation, StepConfiguration approval)
    {
        await _host.TriggerAsync(automation);
        var runId = (await _host.RunRepository.GetPagedByAutomationAsync(automation.Id)).Items.Single().Id;
        await PollAsync(
            async () => (await _host.RunRepository.GetAsync(runId))!.StepRuns
                .Any(s => s.StepId == approval.Id && s.Status == StepRunStatus.WaitingForInput),
            $"The approval step of run {runId} did not ask for a decision");

        await _host.WorkflowHost.PublishEvent(
            RequestApprovalAction.ApprovalEventName,
            $"{runId}:{approval.Id}",
            new ApprovalDecision
            {
                Outcome = ApprovalOutcome.Approved,
                ApprovedByUserKey = Guid.NewGuid(),
                DecisionUtc = DateTime.UtcNow,
            });

        return await WaitForSuspensionAsync(automation);
    }

    /// <summary>Resumes a suspended run as the backoffice does. Returns once it is running again, not when it ends.</summary>
    public async Task ResumeAsync(ActionRoutingRun run)
    {
        // Refused while the engine still holds the workflow's lock, just after it saved the run as suspended.
        var service = _host.CreateRunService();
        await PollAsync(async () => await service.ResumeRunAsync(run.Id) == RunLifecycleResult.Success, $"Run {run.Id} could not be resumed");
    }

    /// <summary>Waits for the automation's run to end.</summary>
    public Task<ActionRoutingRun> WaitForEndAsync(Automation automation)
        => WaitForRunAsync(
            automation,
            status => status is AutomationRunStatus.Completed or AutomationRunStatus.Failed or AutomationRunStatus.Rejected);

    /// <summary>Waits for the automation's run to be suspended.</summary>
    public Task<ActionRoutingRun> WaitForSuspensionAsync(Automation automation)
        => WaitForRunAsync(automation, status => status is AutomationRunStatus.Suspended);

    private async Task<ActionRoutingRun> WaitForRunAsync(Automation automation, Func<AutomationRunStatus, bool> reached)
    {
        AutomationRun? run = null;
        await PollAsync(
            async () =>
            {
                run = (await _host.RunRepository.GetPagedByAutomationAsync(automation.Id)).Items.FirstOrDefault();

                // The status is saved just before its notification is published, which is the last thing to happen.
                return run is not null && reached(run.Status) && RunNotifications.Any(n => n.Status == run.Status);
            },
            $"The run for automation {automation.Id} did not end as expected");

        run = (await _host.RunRepository.GetAsync(run!.Id))!;
        var instance = await _host.Persistence.GetWorkflowInstance(run.WorkflowInstanceId!);
        return new ActionRoutingRun(run.Id, run.Status, run.Error, run.StepRuns.ToList(), _recorder.Latest, instance.Status);
    }

    private static async Task PollAsync(Func<Task<bool>> condition, string failure)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.WorkflowWait;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"{failure} within {TestTimeouts.WorkflowWait}.");
            }

            await Task.Delay(50);
        }
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    /// <summary>Passes every call through and remembers the step run objects saved through it.</summary>
    internal class RecordingRepositoryProxy : DispatchProxy
    {
        public IAutomationRunRepository Inner { get; set; } = null!;

        public ConcurrentDictionary<Guid, StepRun> Latest { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name is nameof(IAutomationRunRepository.AddStepRunAsync) or nameof(IAutomationRunRepository.UpdateStepRunAsync)
                && args?[0] is StepRun stepRun)
            {
                Latest[stepRun.Id] = stepRun;
            }

            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}

/// <summary>A published <see cref="AutomationRunCompletedNotification"/>, with the run's status and error at that moment.</summary>
internal sealed record PublishedRunNotification(AutomationRunStatus Status, string? Error);

/// <summary>What a run looked like when it ended or was suspended: persisted step runs, and the step runs as the engine last saved them.</summary>
internal sealed record ActionRoutingRun(
    Guid Id,
    AutomationRunStatus Status,
    string? Error,
    IReadOnlyList<StepRun> StepRuns,
    IReadOnlyDictionary<Guid, StepRun> SavedStepRuns,
    WorkflowStatus WorkflowStatus)
{
    public IReadOnlyList<StepRun> For(Guid stepId) => StepRuns.Where(s => s.StepId == stepId).ToList();

    /// <summary>The branch outcome the step last saved. See <see cref="ActionRoutingHarness"/> for why this is not read back.</summary>
    public string? BranchOutcomeOf(Guid stepId)
        => SavedStepRuns.Values.Single(s => s.StepId == stepId).BranchOutcome;
}
