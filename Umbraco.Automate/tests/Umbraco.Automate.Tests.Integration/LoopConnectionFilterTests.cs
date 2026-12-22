using System.Text.Json;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;
/// <summary>
/// A filter on a connection between two For Each body steps must see the iteration context:
/// <c>loop.item</c>, <c>loop.index</c> and the outputs of earlier steps in the same iteration.
/// Drives a real WorkflowCore engine through <see cref="WorkflowCompiler"/>.
/// </summary>
[Collection("WorkflowHost")]
public class LoopConnectionFilterTests : IAsyncLifetime
{
    private WorkflowEngineHost _host = null!;
    private IAutomationRunRepository _runRepository = null!;
    private Automation _automation = null!;

    public async Task InitializeAsync()
    {
        _host = await WorkflowEngineHost.StartAsync(
            deps => [WorkflowEngineHost.LogMessage(deps)],
            deps => [new ForEachControlFlow(deps)]);
        _runRepository = _host.RunRepository;

        // ManualTrigger -> ForEach(alpha,beta,gamma) -> A, with three filtered edges A -> B*.
        // Each filter reads a different part of the iteration context.
        var forEachStep = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.forEach",
            Name = "ForEach",
            Alias = "forEach",
            Settings = new Dictionary<string, object?>
            {
                ["collection"] = "alpha,beta,gamma",
                ["runParallel"] = false,
            },
        };
        var stepA = LogStep("a", "msg-${ loop.item }");
        var onItem = LogStep("onItem", "item:${ loop.item }");
        var onIndex = LogStep("onIndex", "index:${ loop.index }");
        var onOutput = LogStep("onOutput", "output:${ loop.item }");

        _automation = new AutomationBuilder()
            .WithAlias("test-loop-connection-filter")
            .WithName("Test Loop Connection Filter")
            .WithManualTrigger()
            .AddStep(forEachStep)
            .AddStep(stepA)
            .AddStep(onItem)
            .AddStep(onIndex)
            .AddStep(onOutput)
            .WithTriggerConnection(forEachStep.Id)
            .WithConnection(forEachStep.Id, stepA.Id)
            .WithConnection(stepA.Id, onItem.Id, filter: Filter("${ loop.item }", "beta"))
            .WithConnection(stepA.Id, onIndex.Id, filter: Filter("${ loop.index }", "2"))
            .WithConnection(stepA.Id, onOutput.Id, filter: Filter("${ steps.a.message }", "msg-alpha"))
            .Build();
    }

    [Fact]
    public async Task ForEachBodyConnectionFilters_SeeLoopItemIndexAndIterationStepOutput()
    {
        await _host.TriggerAsync(_automation);

        var completed = await WaitForCompletedWorkflowAsync(_automation.Id, TestTimeouts.WorkflowWait);
        var run = (await _runRepository.GetAsync(completed.Id))!;

        var messages = LogStepRuns(run)
            .Select(ExtractMessage)
            .Where(m => !m.StartsWith("msg-", StringComparison.Ordinal))
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToList();

        // Each filtered step runs only for the iteration whose item, index or step output matches.
        messages.ShouldBe(new[] { "index:2", "item:beta", "output:alpha" });
    }

    private static StepConfiguration LogStep(string alias, string message) => new()
    {
        Id = Guid.NewGuid(),
        ActionAlias = "umbracoAutomate.logMessage",
        Name = alias,
        Alias = alias,
        Settings = new Dictionary<string, object?>
        {
            ["message"] = message,
            ["logLevel"] = "Information",
        },
    };

    private static ConditionSet Filter(string left, string right) => new()
    {
        Groups =
        [
            new ConditionGroup
            {
                Conditions = [new Condition { LeftOperand = left, Operator = ConditionOperator.Equals, RightOperand = right }],
            },
        ],
    };

    private static string ExtractMessage(StepRun stepRun)
    {
        if (string.IsNullOrEmpty(stepRun.OutputData))
        {
            return string.Empty;
        }

        using var doc = JsonDocument.Parse(stepRun.OutputData);
        return doc.RootElement.TryGetProperty("message", out var msg) ? msg.GetString() ?? string.Empty : string.Empty;
    }

    private async Task<AutomationRun> WaitForCompletedWorkflowAsync(Guid automationId, TimeSpan timeout)
    {
        var persistence = _host.Persistence;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var result = await _runRepository.GetPagedByAutomationAsync(automationId);
            var summary = result.Items.FirstOrDefault();
            if (summary is not null)
            {
                var run = await _runRepository.GetAsync(summary.Id);
                if (!string.IsNullOrEmpty(run?.WorkflowInstanceId))
                {
                    var instance = await persistence.GetWorkflowInstance(run.WorkflowInstanceId);
                    if (instance?.Status == WorkflowStatus.Complete)
                    {
                        return run;
                    }
                }
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Workflow for automation {automationId} did not complete within {timeout}.");
    }

    private static IEnumerable<StepRun> LogStepRuns(AutomationRun run)
        => run.StepRuns.Where(s => s.ActionAlias == "umbracoAutomate.logMessage");

    public async Task DisposeAsync() => await _host.DisposeAsync();
}
