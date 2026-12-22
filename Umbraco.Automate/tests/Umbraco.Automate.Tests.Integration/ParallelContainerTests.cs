using System.Text.Json;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// End-to-end checks on the Parallel container's fan-out. WorkflowCore spawns one child pointer
/// per (branch value × child step) pair, so a container that branches once per child runs every
/// branch once per branch — three branches would log nine times. These tests run a real Parallel
/// automation and count what actually executed, which is the only place that mistake shows up:
/// the step body's return value on its own looks reasonable either way.
/// </summary>
[Collection("WorkflowHost")]
public class ParallelContainerTests : IAsyncLifetime
{
    private WorkflowEngineHost _host = null!;
    private IAutomationRunRepository _runRepository = null!;
    private IPersistenceProvider _persistence = null!;

    public async Task InitializeAsync()
    {
        _host = await WorkflowEngineHost.StartAsync(
            deps => [WorkflowEngineHost.LogMessage(deps)],
            deps => [new ParallelControlFlow(deps)]);
        _runRepository = _host.RunRepository;
        _persistence = _host.Persistence;
    }

    [Fact]
    public async Task Parallel_WithThreeBranches_RunsEachBranchExactlyOnce()
    {
        var (automation, _) = await RunParallelAutomationAsync("test-parallel-fanout");

        var messages = await GetLogMessagesAsync(automation.Id);

        messages.Count(m => m == "branch-a").ShouldBe(1);
        messages.Count(m => m == "branch-b").ShouldBe(1);
        messages.Count(m => m == "branch-c").ShouldBe(1);
    }

    [Fact]
    public async Task Parallel_DoneHandle_RunsOnceAfterEveryBranch()
    {
        var (automation, _) = await RunParallelAutomationAsync("test-parallel-done-handle");

        var messages = await GetLogMessagesAsync(automation.Id);

        // Exactly one "after" and it is last — the container only fires its Done outcome
        // once IsBranchComplete reports the whole fan-out has drained.
        messages.Count(m => m == "after").ShouldBe(1);
        messages[^1].ShouldBe("after");
        messages.Count.ShouldBe(4);
    }

    [Fact]
    public async Task Parallel_CompletedRun_LeavesNoIterationState()
    {
        var (_, instance) = await RunParallelAutomationAsync("test-parallel-iteration-state");

        var data = instance.Data.ShouldBeOfType<AutomationWorkflowData>();
        data.IterationStepOutputs.ShouldBeEmpty();
        data.IterationLastCompletedStepId.ShouldBeEmpty();
    }

    /// <summary>
    /// Builds and triggers a ManualTrigger → Parallel automation with three body branches and
    /// one Done branch, then waits for the workflow instance to complete.
    /// </summary>
    private async Task<(Automation Automation, WorkflowInstance Instance)> RunParallelAutomationAsync(string alias)
    {
        var parallelStep = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.parallel",
            Name = "Parallel",
            Alias = "fanOut",
            Settings = new Dictionary<string, object?>(),
        };

        var branchA = LogStep("Branch A", "branchA", "branch-a");
        var branchB = LogStep("Branch B", "branchB", "branch-b");
        var branchC = LogStep("Branch C", "branchC", "branch-c");
        var after = LogStep("After", "afterParallel", "after");

        var automation = new AutomationBuilder()
            .WithAlias(alias)
            .WithName(alias)
            .WithManualTrigger()
            .AddStep(parallelStep)
            .AddStep(branchA)
            .AddStep(branchB)
            .AddStep(branchC)
            .AddStep(after)
            .WithTriggerConnection(parallelStep.Id)
            .WithConnection(parallelStep.Id, branchA.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(parallelStep.Id, branchB.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(parallelStep.Id, branchC.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(parallelStep.Id, after.Id, sourceHandle: ContainerHandles.Done)
            .Build();

        await _host.TriggerAsync(automation);

        var run = await WaitForRunAsync(automation.Id, TestTimeouts.WorkflowWait);
        var instance = await WaitForWorkflowCompleteAsync(run, TestTimeouts.WorkflowWait);
        return (automation, instance);
    }

    private static StepConfiguration LogStep(string name, string stepAlias, string message) => new()
    {
        Id = Guid.NewGuid(),
        ActionAlias = "umbracoAutomate.logMessage",
        Name = name,
        Alias = stepAlias,
        Settings = new Dictionary<string, object?>
        {
            ["message"] = message,
            ["logLevel"] = "Information",
        },
    };

    private async Task<List<string?>> GetLogMessagesAsync(Guid automationId)
    {
        var paged = await _runRepository.GetPagedByAutomationAsync(automationId);
        var completed = await _runRepository.GetAsync(paged.Items.First().Id);

        return completed!.StepRuns
            .Where(s => s.ActionAlias == "umbracoAutomate.logMessage")
            .OrderBy(s => s.StartedUtc)
            .Select(s =>
            {
                using var doc = JsonDocument.Parse(s.OutputData!);
                return doc.RootElement.GetProperty("message").GetString();
            })
            .ToList();
    }

    private async Task<AutomationRun> WaitForRunAsync(Guid automationId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var result = await _runRepository.GetPagedByAutomationAsync(automationId);
            if (result.Items.Any())
            {
                return result.Items.First();
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"No automation run found within {timeout}.");
    }

    private async Task<WorkflowInstance> WaitForWorkflowCompleteAsync(AutomationRun run, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            // WorkflowInstanceId is set once the executor has started the workflow.
            var refreshed = await _runRepository.GetAsync(run.Id);
            var workflowInstanceId = refreshed?.WorkflowInstanceId;
            if (!string.IsNullOrEmpty(workflowInstanceId))
            {
                var instance = await _persistence.GetWorkflowInstance(workflowInstanceId);
                if (instance is { Status: WorkflowStatus.Complete })
                {
                    return instance;
                }
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Workflow for run {run.Id} did not complete within {timeout}.");
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();
}
