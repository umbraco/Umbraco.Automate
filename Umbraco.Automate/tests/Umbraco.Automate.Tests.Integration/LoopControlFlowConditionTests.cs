using System.Text.Json;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;
/// <summary>
/// An If or Switch step inside a For Each body must evaluate its conditions with the iteration
/// context (<c>loop.item</c>). Drives a real WorkflowCore engine through <see cref="WorkflowCompiler"/>.
/// </summary>
[Collection("WorkflowHost")]
public class LoopControlFlowConditionTests : IAsyncLifetime
{
    private WorkflowEngineHost _host = null!;
    private IAutomationRunRepository _runRepository = null!;
    private Automation _automation = null!;

    public async Task InitializeAsync()
    {
        _host = await WorkflowEngineHost.StartAsync(
            deps => [WorkflowEngineHost.LogMessage(deps)],
            deps => [new ForEachControlFlow(deps), new IfControlFlow(deps), new SwitchControlFlow(deps)]);
        _runRepository = _host.RunRepository;
    }

    [Fact]
    public async Task IfInsideForEach_RoutesEachIterationByLoopItem()
    {
        var forEachStep = ForEachStep();
        var decide = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.if").WithName("decide").WithAlias("decide")
            .WithSetting("conditions", Filter("${ loop.item }", "beta"))
            .Build();
        var onTrue = LogStep("onTrue", "true:${ loop.item }");
        var onFalse = LogStep("onFalse", "false:${ loop.item }");

        _automation = new AutomationBuilder()
            .WithAlias("test-loop-if")
            .WithName("Test Loop If")
            .WithManualTrigger()
            .AddStep(forEachStep)
            .AddStep(decide)
            .AddStep(onTrue)
            .AddStep(onFalse)
            .WithTriggerConnection(forEachStep.Id)
            .WithConnection(forEachStep.Id, decide.Id)
            .WithConnection(decide.Id, onTrue.Id, outcome: "true")
            .WithConnection(decide.Id, onFalse.Id, outcome: "false")
            .Build();

        var messages = await RunAsync();

        messages.ShouldBe(new[] { "false:alpha", "false:gamma", "true:beta" });
    }

    [Fact]
    public async Task SwitchInsideForEach_RoutesEachIterationToTheMatchingCase()
    {
        var forEachStep = ForEachStep();
        var route = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.switch").WithName("route").WithAlias("route")
            .WithSetting("cases", new List<SwitchCase>
            {
                new() { Name = "first", Conditions = Filter("${ loop.item }", "alpha") },
                new() { Name = "second", Conditions = Filter("${ loop.item }", "beta") },
            })
            .Build();
        var onFirst = LogStep("onFirst", "first:${ loop.item }");
        var onSecond = LogStep("onSecond", "second:${ loop.item }");
        var onDefault = LogStep("onDefault", "default:${ loop.item }");

        _automation = new AutomationBuilder()
            .WithAlias("test-loop-switch")
            .WithName("Test Loop Switch")
            .WithManualTrigger()
            .AddStep(forEachStep)
            .AddStep(route)
            .AddStep(onFirst)
            .AddStep(onSecond)
            .AddStep(onDefault)
            .WithTriggerConnection(forEachStep.Id)
            .WithConnection(forEachStep.Id, route.Id)
            .WithConnection(route.Id, onFirst.Id, outcome: "first")
            .WithConnection(route.Id, onSecond.Id, outcome: "second")
            .WithConnection(route.Id, onDefault.Id, outcome: "default")
            .Build();

        var messages = await RunAsync();

        messages.ShouldBe(new[] { "default:gamma", "first:alpha", "second:beta" });
    }

    private async Task<List<string>> RunAsync()
    {
        await _host.TriggerAsync(_automation);

        var completed = await WaitForCompletedWorkflowAsync(_automation.Id, TestTimeouts.WorkflowWait);
        var run = (await _runRepository.GetAsync(completed.Id))!;

        return LogStepRuns(run)
            .Select(ExtractMessage)
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToList();
    }

    private static StepConfiguration ForEachStep() => new()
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
                    if (instance?.Status == WorkflowStatus.Terminated)
                    {
                        throw new InvalidOperationException($"Workflow for automation {automationId} terminated.");
                    }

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
