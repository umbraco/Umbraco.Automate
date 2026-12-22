using System.Text.Json;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// End-to-end test: a Manual Trigger executes a Run Script action, and the script's returned
/// value is persisted as the step's output through the real execution pipeline.
/// </summary>
[Collection("WorkflowHost")]
public class ManualTriggerRunScriptTests : IAsyncLifetime
{
    private WorkflowEngineHost _host = null!;
    private IAutomationRunRepository _runRepository = null!;
    private Automation _automation = null!;

    public async Task InitializeAsync()
    {
        _host = await WorkflowEngineHost.StartAsync(deps => [WorkflowEngineHost.RunScript(deps)]);
        _runRepository = _host.RunRepository;

        _automation = new AutomationBuilder()
            .WithAlias("test-manual-runscript")
            .WithName("Test Manual Run Script")
            .WithManualTrigger()
            .AddStep("umbracoAutomate.runScript", "Run Script", new Dictionary<string, object?>
            {
                ["script"] = "export default function () { return { answer: 21 * 2 }; }",
            })
            .Build();
    }

    [Fact]
    public async Task ManualTrigger_RunScript_PersistsScriptResultAsStepOutput()
    {
        await _host.TriggerAsync(_automation);

        var completedRun = await WaitForStepRunAsync(TestTimeouts.WorkflowWait, expectedStepRuns: 1);

        completedRun.StepRuns.ShouldNotBeEmpty();
        var stepRun = completedRun.StepRuns.First();
        stepRun.ActionAlias.ShouldBe("umbracoAutomate.runScript");
        stepRun.Status.ShouldBe(StepRunStatus.Completed);

        // The script's returned object is serialized as the step output.
        stepRun.OutputData.ShouldNotBeNull();
        using var doc = JsonDocument.Parse(stepRun.OutputData!);
        doc.RootElement.GetProperty("result").GetProperty("answer").GetInt32().ShouldBe(42);
    }

    [Fact]
    public async Task RunScript_ReadsTriggerAndPreviousStepOutputsFromData()
    {
        // The script's `data` argument carries the binding context, so a script can read a prior
        // step's output at the same path a binding would (${ steps.first.result.answer }).
        var first = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.runScript")
            .WithName("First")
            .WithAlias("first")
            .WithSetting("script", "export default function () { return { answer: 42, tags: ['a', 'b', 'c'] }; }")
            .Build();
        var second = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.runScript")
            .WithName("Second")
            .WithAlias("second")
            .WithSetting(
                "script",
                "export default function (data) { return [data.trigger.name, data.steps.first.result.answer, data.previous.result.tags.length].join('|'); }")
            .Build();

        _automation = new AutomationBuilder()
            .WithAlias("test-manual-runscript-binding-context")
            .WithName("Test Run Script Binding Context")
            .WithManualTrigger()
            .AddStep(first)
            .AddStep(second)
            .WithTriggerConnection(first.Id)
            .WithConnection(first.Id, second.Id)
            .Build();

        await _host.TriggerAsync(_automation, new Dictionary<string, object?> { ["name"] = "Home" });

        var completedRun = await WaitForStepRunAsync(TestTimeouts.WorkflowWait, expectedStepRuns: 2);

        var secondRun = completedRun.StepRuns.Single(s => s.StepId == second.Id);
        secondRun.Status.ShouldBe(StepRunStatus.Completed, secondRun.Error);
        using var doc = JsonDocument.Parse(secondRun.OutputData!);
        doc.RootElement.GetProperty("result").GetString().ShouldBe("Home|42|3");
    }

    [Fact]
    public async Task RunScript_DoesNotResolveBindingsInsideTheScriptBody()
    {
        // `${ }` in the script source is JavaScript, not an Automate binding: the Script field does
        // not support bindings, so a string that looks like one reaches the engine verbatim and a
        // template literal keeps its JS meaning. Values come in through `data` instead.
        const string script =
            "export default function (data) {\n" +
            "    return {\n" +
            "        literal: '${ trigger.name }',\n" +
            "        template: `Hello ${data.trigger.name}`,\n" +
            "    };\n" +
            "}";

        var step = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.runScript")
            .WithName("No Bindings")
            .WithAlias("noBindings")
            .WithSetting("script", script)
            .Build();

        _automation = new AutomationBuilder()
            .WithAlias("test-manual-runscript-no-bindings")
            .WithName("Test Run Script No Bindings")
            .WithManualTrigger()
            .AddStep(step)
            .WithTriggerConnection(step.Id)
            .Build();

        await _host.TriggerAsync(_automation, new Dictionary<string, object?> { ["name"] = "Home" });

        var completedRun = await WaitForStepRunAsync(TestTimeouts.WorkflowWait, expectedStepRuns: 1);

        var stepRun = completedRun.StepRuns.Single();
        stepRun.Status.ShouldBe(StepRunStatus.Completed, stepRun.Error);
        using var doc = JsonDocument.Parse(stepRun.OutputData!);
        var result = doc.RootElement.GetProperty("result");
        result.GetProperty("literal").GetString().ShouldBe("${ trigger.name }");
        result.GetProperty("template").GetString().ShouldBe("Hello Home");
    }

    private async Task<AutomationRun> WaitForStepRunAsync(TimeSpan timeout, int expectedStepRuns)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var paged = await _runRepository.GetPagedByAutomationAsync(_automation.Id);
            if (paged.Items.FirstOrDefault() is { } run)
            {
                var full = await _runRepository.GetAsync(run.Id);
                if (full?.StepRuns.Count >= expectedStepRuns && full.StepRuns.All(s => s.Status != StepRunStatus.Running))
                {
                    return full;
                }
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Step runs did not complete within {timeout}.");
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();
}
