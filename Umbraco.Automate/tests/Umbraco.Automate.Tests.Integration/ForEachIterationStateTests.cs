using System.Text.Json;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Execution.ControlFlow;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// End-to-end checks that a completed ForEach loop leaves no per-iteration state behind:
/// iteration-scoped step outputs are pruned from the workflow data, and execution pointers
/// carry index-only iteration contexts (no item payloads). Collection items use a
/// distinctive sentinel and the body steps never echo them, so asserting the sentinel is
/// absent from the serialised pointers proves items are not persisted per pointer.
/// </summary>
[Collection("WorkflowHost")]
public class ForEachIterationStateTests : IAsyncLifetime
{
    private WorkflowEngineHost _host = null!;
    private IAutomationRunRepository _runRepository = null!;
    private IPersistenceProvider _persistence = null!;

    public async Task InitializeAsync()
    {
        _host = await WorkflowEngineHost.StartAsync(
            deps => [WorkflowEngineHost.LogMessage(deps)],
            deps => [new ForEachControlFlow(deps)]);
        _runRepository = _host.RunRepository;
        _persistence = _host.Persistence;
    }

    [Fact]
    public async Task SequentialForEach_CompletedRun_LeavesNoIterationState()
    {
        var instance = await RunForEachAutomationAsync(
            alias: "test-foreach-sequential-iteration-state",
            collection: "sentinel-alpha,sentinel-beta,sentinel-gamma",
            runParallel: false);

        AssertNoIterationState(instance, sentinel: "sentinel-");
    }

    [Fact]
    public async Task ParallelForEach_CompletedRun_LeavesNoIterationState()
    {
        var instance = await RunForEachAutomationAsync(
            alias: "test-foreach-parallel-iteration-state",
            collection: "psentinel-x,psentinel-y,psentinel-z",
            runParallel: true);

        AssertNoIterationState(instance, sentinel: "psentinel-");
    }

    [Fact]
    public async Task NestedSequentialForEach_ItemsResolveThroughCache_AndAllScopesPrune()
    {
        // Outer loop over two JSON arrays; inner loop over ${loop.item} — the inner
        // collection can only materialise by resolving the outer iteration's item, which
        // exercises the recursive cache path since branched contexts carry no items.
        var outerStep = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.forEach",
            Name = "Outer ForEach",
            Alias = "outerForEach",
            Settings = new Dictionary<string, object?>
            {
                ["collection"] = "[[\"nsent-a\",\"nsent-b\"],[\"nsent-c\",\"nsent-d\"]]",
                ["runParallel"] = false,
            },
        };
        var innerStep = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.forEach",
            Name = "Inner ForEach",
            Alias = "innerForEach",
            Settings = new Dictionary<string, object?>
            {
                ["collection"] = "${ loop.item }",
                ["runParallel"] = false,
            },
        };
        var log = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.logMessage",
            Name = "Nested Log",
            Alias = "nestedLog",
            Settings = new Dictionary<string, object?>
            {
                ["message"] = "n:${ loop.item }",
                ["logLevel"] = "Information",
            },
        };

        var automation = new AutomationBuilder()
            .WithAlias("test-foreach-nested-iteration-state")
            .WithName("Test Nested ForEach Iteration State")
            .WithManualTrigger()
            .AddStep(outerStep)
            .AddStep(innerStep)
            .AddStep(log)
            .WithTriggerConnection(outerStep.Id)
            .WithConnection(outerStep.Id, innerStep.Id)
            .WithConnection(innerStep.Id, log.Id)
            .Build();

        await _host.TriggerAsync(automation);

        var run = await WaitForRunAsync(automation.Id, TestTimeouts.WorkflowWait);
        var instance = await WaitForWorkflowCompleteAsync(run, TestTimeouts.WorkflowWait);

        // Items resolved correctly per inner iteration, in depth-first order.
        var completed = await _runRepository.GetAsync(run.Id);
        var messages = completed!.StepRuns
            .Where(s => s.ActionAlias == "umbracoAutomate.logMessage")
            .OrderBy(s => s.StartedUtc)
            .Select(s =>
            {
                using var doc = JsonDocument.Parse(s.OutputData!);
                return doc.RootElement.GetProperty("message").GetString();
            })
            .ToList();
        messages.ShouldBe(new[] { "n:nsent-a", "n:nsent-b", "n:nsent-c", "n:nsent-d" });

        // All nested scopes pruned, and no item payloads persisted into pointers.
        AssertNoIterationState(instance, sentinel: "nsent-");
    }

    /// <summary>
    /// Builds and triggers a ManualTrigger → ForEach → LogA → LogB automation whose body
    /// steps reference loop.index and each other (never loop.item), then waits for the
    /// workflow instance to complete and returns it.
    /// </summary>
    private async Task<WorkflowInstance> RunForEachAutomationAsync(string alias, string collection, bool runParallel)
    {
        var forEachStep = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.forEach",
            Name = "ForEach",
            Alias = "stateForEach",
            Settings = new Dictionary<string, object?>
            {
                ["collection"] = collection,
                ["runParallel"] = runParallel,
            },
        };
        var logA = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.logMessage",
            Name = "State A",
            Alias = "stateLogA",
            Settings = new Dictionary<string, object?>
            {
                ["message"] = "idx-${ loop.index }",
                ["logLevel"] = "Information",
            },
        };
        var logB = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.logMessage",
            Name = "State B (reads A)",
            Alias = "stateLogB",
            Settings = new Dictionary<string, object?>
            {
                ["message"] = "saw:${ steps.stateLogA.message }",
                ["logLevel"] = "Information",
            },
        };

        var automation = new AutomationBuilder()
            .WithAlias(alias)
            .WithName(alias)
            .WithManualTrigger()
            .AddStep(forEachStep)
            .AddStep(logA)
            .AddStep(logB)
            .WithTriggerConnection(forEachStep.Id)
            .WithConnection(forEachStep.Id, logA.Id)
            .WithConnection(logA.Id, logB.Id)
            .Build();

        await _host.TriggerAsync(automation);

        var run = await WaitForRunAsync(automation.Id, TestTimeouts.WorkflowWait);
        return await WaitForWorkflowCompleteAsync(run, TestTimeouts.WorkflowWait);
    }

    private void AssertNoIterationState(WorkflowInstance instance, string sentinel)
    {
        var data = instance.Data.ShouldBeOfType<AutomationWorkflowData>();

        // Every iteration scope must have been pruned when its branch drained.
        data.IterationStepOutputs.ShouldBeEmpty();
        data.IterationLastCompletedStepId.ShouldBeEmpty();

        // Body-step pointers carry index-only iteration contexts — no item payloads.
        foreach (var pointer in instance.ExecutionPointers)
        {
            if (pointer.ContextItem is ForEachIterationContext iterationContext)
            {
                iterationContext.Item.ShouldBeNull();
            }
        }

        // Belt and braces: serialise the pointers the way the EF persistence provider
        // serialises the instance and prove no collection item leaked into any pointer.
        var pointersJson = Newtonsoft.Json.JsonConvert.SerializeObject(
            instance.ExecutionPointers,
            new Newtonsoft.Json.JsonSerializerSettings { TypeNameHandling = Newtonsoft.Json.TypeNameHandling.All });
        pointersJson.ShouldNotContain(sentinel);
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
