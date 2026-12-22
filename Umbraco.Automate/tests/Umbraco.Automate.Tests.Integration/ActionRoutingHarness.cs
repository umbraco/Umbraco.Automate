using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Bindings.Filters;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Extensions;
using Umbraco.Automate.Tests.Common;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// A <see cref="WorkflowEngineHost"/> with every container and If, that runs an automation made of
/// test actions to completion. It also records the latest <see cref="StepRun"/>
/// object each step handed to the run repository, because the persistence layer does not store
/// <see cref="StepRun.BranchOutcome"/> and a read-back would always show it empty.
/// </summary>
internal sealed class ActionRoutingHarness : IAsyncDisposable
{
    private readonly WorkflowEngineHost _host;
    private readonly RecordingRepositoryProxy _recorder;

    private ActionRoutingHarness(WorkflowEngineHost host, RecordingRepositoryProxy recorder)
    {
        _host = host;
        _recorder = recorder;
        _host.WorkflowHost.OnStepError += (_, _, exception) => StepErrors.Enqueue(exception.Message);
    }

    public static async Task<ActionRoutingHarness> StartAsync(
        Func<ActionInfrastructure, IEnumerable<IAction>> testActions,
        IReadOnlyList<IBindingFilter>? bindingFilters = null,
        TimeSpan? retryInterval = null)
    {
        var recordingRepository = DispatchProxy.Create<IAutomationRunRepository, RecordingRepositoryProxy>();
        var recorder = (RecordingRepositoryProxy)(object)recordingRepository;

        var host = await WorkflowEngineHost.StartAsync(
            actions: deps => [WorkflowEngineHost.LogMessage(deps), .. testActions(deps)],
            controlFlows: deps => [new IfControlFlow(deps), new ForEachControlFlow(deps), new WhileControlFlow(deps), new ParallelControlFlow(deps)],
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
            configureServices: (services, _) =>
            {
                if (retryInterval is { } defaultRetryInterval)
                {
                    services.Configure<ExecutionOptions>(o => o.DefaultRetryInterval = defaultRetryInterval);
                }

                // Wire the Retry error handler as production does, so a step that retrying can't fix ends
                // the run (Terminated) instead of being retried by WorkflowCore's default handler.
                services.ReplaceWorkflowRetryHandler();
            },
            wrapRunRepository: runRepository =>
            {
                recorder.Inner = runRepository;
                return recordingRepository;
            });

        return new ActionRoutingHarness(host, recorder);
    }

    /// <summary>The messages of the errors the engine reported for steps, which is what it logs and records.</summary>
    public ConcurrentQueue<string> StepErrors { get; } = new();

    /// <summary>
    /// Starts the automation from its manual trigger and waits for the workflow to finish: either
    /// complete, or terminated by a step failure that retrying can't fix.
    /// </summary>
    public async Task<ActionRoutingRun> RunToCompletionAsync(Automation automation, Dictionary<string, object?>? triggerOutput = null)
    {
        await _host.TriggerAsync(automation, triggerOutput);

        var deadline = DateTime.UtcNow + TestTimeouts.WorkflowWait;
        while (DateTime.UtcNow < deadline)
        {
            var run = (await _host.RunRepository.GetPagedByAutomationAsync(automation.Id)).Items.FirstOrDefault();
            var instanceId = run is null ? null : (await _host.RunRepository.GetAsync(run.Id))?.WorkflowInstanceId;
            if (!string.IsNullOrEmpty(instanceId)
                && await _host.Persistence.GetWorkflowInstance(instanceId) is { Status: WorkflowStatus.Complete or WorkflowStatus.Terminated } instance)
            {
                var completed = (await _host.RunRepository.GetAsync(run!.Id))!;
                return new ActionRoutingRun(completed.StepRuns.ToList(), _recorder.Latest, instance.Status);
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"The workflow for automation {automation.Id} did not complete within {TestTimeouts.WorkflowWait}.");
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

/// <summary>What a finished run looked like: persisted step runs, and the step runs as the engine last saved them.</summary>
internal sealed record ActionRoutingRun(
    IReadOnlyList<StepRun> StepRuns,
    IReadOnlyDictionary<Guid, StepRun> SavedStepRuns,
    WorkflowStatus WorkflowStatus)
{
    public IReadOnlyList<StepRun> For(Guid stepId) => StepRuns.Where(s => s.StepId == stepId).ToList();

    /// <summary>The branch outcome the step last saved. See <see cref="ActionRoutingHarness"/> for why this is not read back.</summary>
    public string? BranchOutcomeOf(Guid stepId)
        => SavedStepRuns.Values.Single(s => s.StepId == stepId).BranchOutcome;
}
