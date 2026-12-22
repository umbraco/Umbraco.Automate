using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;
using Umbraco.Cms.Core.Events;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Verifies that terminating a run stops workflow execution while the engine is actively
/// executing steps. WorkflowCore's <c>TerminateWorkflow</c> makes a single attempt to acquire
/// the per-workflow lock, which the executor holds for the duration of each execution pass —
/// so a terminate issued mid-run almost always fails silently unless the run is cooperatively
/// cancelled at the step boundary. The body action sleeps per iteration so the lock is
/// reliably held when the terminate is issued, mirroring a user cancelling a long loop.
/// </summary>
[Collection("WorkflowHost")]
public class RunCancellationTests : IAsyncLifetime
{
    private const int CollectionSize = 150;

    private WorkflowEngineHost _host = null!;
    private IAutomationRunRepository _runRepository = null!;
    private IAutomationRunService _runService = null!;
    private Automation _automation = null!;

    public async Task InitializeAsync()
    {
        _host = await WorkflowEngineHost.StartAsync(
            deps => [new SlowStepAction(deps)],
            deps => [new ForEachControlFlow(deps)],
            configureServices: (services, _) =>
            {
                // Backs RunCancellationStepMiddleware's short-TTL run-status cache.
                services.AddMemoryCache();
                services.AddWorkflowStepMiddleware<RunCancellationStepMiddleware>();
            });
        _runRepository = _host.RunRepository;

        _runService = new AutomationRunService(
            _runRepository,
            Mock.Of<IRunDataSanitizer>(),
            _host.WorkflowHost,
            _host.Services.GetRequiredService<IEventAggregator>(),
            _host.Services.GetRequiredService<ILogger<AutomationRunService>>());

        // Build: ManualTrigger → ForEach(150 items, sequential) → SlowStep
        var collection = string.Join(",", Enumerable.Range(0, CollectionSize).Select(i => $"item{i}"));
        var forEachStep = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.forEach",
            Name = "ForEach",
            Alias = "forEach",
            Settings = new Dictionary<string, object?>
            {
                ["collection"] = collection,
                ["runParallel"] = false,
            },
        };
        var slowStep = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = SlowStepAction.StepAlias,
            Name = "Slow Step",
            Alias = "slowStep",
            Settings = new Dictionary<string, object?>(),
        };

        _automation = new AutomationBuilder()
            .WithAlias("test-run-cancellation")
            .WithName("Test Run Cancellation")
            .WithManualTrigger()
            .AddStep(forEachStep)
            .AddStep(slowStep)
            .WithTriggerConnection(forEachStep.Id)
            .WithConnection(forEachStep.Id, slowStep.Id)
            .Build();
    }

    [Fact]
    public async Task TerminateRun_WhileActivelyExecuting_StopsExecution()
    {
        await _host.TriggerAsync(_automation);

        // Wait until the run is actively executing: workflow instance assigned and a few
        // body iterations already recorded, so the terminate lands mid-loop.
        var run = await WaitForActiveExecutionAsync(minBodySteps: 3, TestTimeouts.Cancellation);

        var result = await _runService.TerminateRunAsync(run.Id);
        result.ShouldBe(RunLifecycleResult.Success);

        // The engine should stop promptly: the workflow instance must leave Runnable via
        // Terminated — not run the remaining ~145 iterations to completion.
        var instance = await WaitForWorkflowToStopAsync(run.WorkflowInstanceId!, TestTimeouts.Cancellation);
        instance.Status.ShouldBe(WorkflowStatus.Terminated);

        var finalRun = await _runRepository.GetAsync(run.Id);
        finalRun.ShouldNotBeNull();
        finalRun.Status.ShouldBe(AutomationRunStatus.Cancelled);
        finalRun.StepRuns
            .Count(s => s.ActionAlias == SlowStepAction.StepAlias)
            .ShouldBeLessThan(CollectionSize / 2);
    }

    private async Task<AutomationRun> WaitForActiveExecutionAsync(int minBodySteps, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var paged = await _runRepository.GetPagedByAutomationAsync(_automation.Id);
            var candidate = paged.Items.FirstOrDefault();
            if (candidate is not null)
            {
                var run = await _runRepository.GetAsync(candidate.Id);
                if (run is not null
                    && !string.IsNullOrEmpty(run.WorkflowInstanceId)
                    && run.StepRuns.Count(s => s.ActionAlias == SlowStepAction.StepAlias) >= minBodySteps)
                {
                    return run;
                }
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Run did not reach {minBodySteps} executed body steps within {timeout}.");
    }

    private async Task<WorkflowInstance> WaitForWorkflowToStopAsync(string workflowInstanceId, TimeSpan timeout)
    {
        var persistence = _host.Persistence;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var instance = await persistence.GetWorkflowInstance(workflowInstanceId, CancellationToken.None);
            if (instance.Status != WorkflowStatus.Runnable)
            {
                return instance;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Workflow {workflowInstanceId} still runnable after {timeout}.");
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();
}

/// <summary>
/// Test action that sleeps long enough per invocation that the WorkflowCore executor is
/// reliably mid-pass (holding the workflow lock) whenever a terminate is issued.
/// </summary>
[Action(StepAlias, "Slow Step", Description = "Sleeps briefly.", Group = "Test")]
public sealed class SlowStepAction : ActionBase<SlowStepSettings, SlowStepOutput>
{
    public const string StepAlias = "test.slowStep";

    public SlowStepAction(ActionInfrastructure infrastructure)
        : base(infrastructure)
    {
    }

    public override async Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(100, cancellationToken);
        return Success(new SlowStepOutput());
    }
}

/// <summary>Settings for <see cref="SlowStepAction"/> (none).</summary>
public sealed class SlowStepSettings
{
}

/// <summary>Output for <see cref="SlowStepAction"/> (none).</summary>
public sealed class SlowStepOutput
{
}
