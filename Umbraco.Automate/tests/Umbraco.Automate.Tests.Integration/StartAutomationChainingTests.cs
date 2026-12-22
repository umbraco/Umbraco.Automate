using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.BuiltIn;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Automate.Core.Workspaces;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// End-to-end tests for automation chaining: a Start Automation step in one automation's run
/// starts a real run of another automation through the same executor trigger dispatch uses,
/// carrying the origin chain so a cycle is rejected at run time.
/// </summary>
[Collection("WorkflowHost")]
public class StartAutomationChainingTests : IAsyncLifetime
{
    private const string StartAutomationAlias = "umbracoAutomate.startAutomation";
    private const string RunScriptAlias = "umbracoAutomate.runScript";

    private readonly Dictionary<Guid, Automation> _automations = [];
    private WorkflowEngineHost _host = null!;
    private IAutomationRunRepository _runRepository = null!;
    private Guid _workspaceId;

    public async Task InitializeAsync()
    {
        // The actions are created on first use, by which time _host is set: the Start Automation
        // action takes the host's own executor.
        _host = await WorkflowEngineHost.StartAsync(deps =>
        [
            new StartAutomationAction(
                deps,
                _host.AutomationService.Object,
                // No snapshots: the action falls back to the automation's current state.
                Mock.Of<IEntityVersionService>(),
                _host.Services.GetRequiredService<IAutomationExecutor>(),
                _host.Services.GetRequiredService<IOptionsMonitor<ExecutionOptions>>(),
                _host.Services.GetRequiredService<ILogger<StartAutomationAction>>()),
            WorkflowEngineHost.RunScript(deps),
        ]);
        _runRepository = _host.RunRepository;
        _workspaceId = _host.Workspace.Id;

        // Only the automation under test answers the manual trigger; the chained one is reached
        // exclusively through the Start Automation step, which looks it up here.
        _host.AutomationService.Setup(s => s.GetAutomationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => _automations.GetValueOrDefault(id));
    }

    [Fact]
    public async Task StartAutomationStep_StartsChildRunAsSystemWithOriginChain()
    {
        var child = BuildAutomation(
            "child",
            new StepConfigurationBuilder()
                .WithActionAlias(RunScriptAlias)
                .WithName("Echo")
                .WithAlias("echo")
                .WithSetting("script", "export default function (data) { return data.trigger.greeting; }")
                .Build());

        var startChild = new StepConfigurationBuilder()
            .WithActionAlias(StartAutomationAlias)
            .WithName("Start child")
            .WithAlias("startChild")
            .WithSetting("automationKey", child.Id.ToString())
            .WithSetting("triggerData", """{ "greeting": "hello from the parent" }""")
            .Build();
        var parent = BuildAutomation("parent", startChild);

        await _host.TriggerAsync(parent, initiatorType: "user");

        var parentRun = await WaitForRunAsync(parent.Id, expectedStepRuns: 1);
        var startStep = parentRun.StepRuns.Single();
        startStep.Status.ShouldBe(StepRunStatus.Completed, startStep.Error);

        var childRun = await WaitForRunAsync(child.Id, expectedStepRuns: 1);

        // The step's output names the child run it started.
        using (var output = JsonDocument.Parse(startStep.OutputData!))
        {
            output.RootElement.GetProperty("started").GetBoolean().ShouldBeTrue();
            output.RootElement.GetProperty("runId").GetGuid().ShouldBe(childRun.Id);
        }

        // Started imperatively, so the child is a system run correlated to the parent run.
        childRun.InitiatedBy.ShouldBe(TriggerInitiatorType.System);
        childRun.CorrelationId.ShouldBe(parentRun.Id.ToString());

        // The configured trigger data reached the child as its trigger output.
        var echo = childRun.StepRuns.Single();
        echo.Status.ShouldBe(StepRunStatus.Completed, echo.Error);
        using (var echoOutput = JsonDocument.Parse(echo.OutputData!))
        {
            echoOutput.RootElement.GetProperty("result").GetString().ShouldBe("hello from the parent");
        }

        // The origin chain is not a run column; it travels in the workflow's execution context,
        // which is what a grandchild Start Automation step would read.
        childRun.WorkflowInstanceId.ShouldNotBeNull();
        var instance = await _host.Persistence.GetWorkflowInstance(childRun.WorkflowInstanceId!);
        var data = instance.Data.ShouldBeOfType<AutomationWorkflowData>();
        data.ExecutionContext.ShouldNotBeNull();
        data.ExecutionContext!.OriginChain.ShouldBe([parent.Id]);
    }

    [Fact]
    public async Task StartAutomationStep_CycleBackToAnAncestor_IsRejectedAtRunTime()
    {
        // Publish-time validation only rejects an automation starting itself directly; a cycle
        // through another automation (A -> B -> A) can only be caught when the run reaches it.
        var secondId = Guid.NewGuid();

        var a = BuildAutomation(
            "cycle-a",
            new StepConfigurationBuilder()
                .WithActionAlias(StartAutomationAlias)
                .WithName("Start B")
                .WithSetting("automationKey", secondId.ToString())
                .Build());
        var b = BuildAutomation(
            "cycle-b",
            new StepConfigurationBuilder()
                .WithActionAlias(StartAutomationAlias)
                .WithName("Start A")
                .WithSetting("automationKey", a.Id.ToString())
                .Build(),
            id: secondId);

        await _host.TriggerAsync(a, initiatorType: "user");

        var aRun = await WaitForRunAsync(a.Id, expectedStepRuns: 1);
        aRun.StepRuns.Single().Status.ShouldBe(StepRunStatus.Completed, aRun.StepRuns.Single().Error);

        var bRun = await WaitForRunAsync(b.Id, expectedStepRuns: 1);
        var startA = bRun.StepRuns.Single();
        startA.Status.ShouldBe(StepRunStatus.Failed);
        startA.ErrorCategory.ShouldBe(StepRunErrorCategory.ConfigurationError);
        startA.Error.ShouldNotBeNull();
        startA.Error.ShouldContain("would create a cycle");

        // A was not started a second time.
        var aRuns = await _runRepository.GetPagedByAutomationAsync(a.Id);
        aRuns.Items.Count().ShouldBe(1);
    }

    private Automation BuildAutomation(string alias, StepConfiguration step, Guid? id = null)
    {
        var automation = new AutomationBuilder()
            .WithId(id ?? Guid.NewGuid())
            .WithAlias($"test-chaining-{alias}")
            .WithName($"Chaining {alias}")
            .WithWorkspaceId(_workspaceId)
            .WithManualTrigger()
            .AddStep(step)
            .WithTriggerConnection(step.Id)
            .Build();

        _automations[automation.Id] = automation;
        return automation;
    }

    private async Task<AutomationRun> WaitForRunAsync(Guid automationId, int expectedStepRuns)
    {
        var timeout = TestTimeouts.WorkflowWait;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var paged = await _runRepository.GetPagedByAutomationAsync(automationId);
            if (paged.Items.FirstOrDefault() is { } run)
            {
                var full = await _runRepository.GetAsync(run.Id);
                if (full?.StepRuns.Count >= expectedStepRuns
                    && full.StepRuns.All(s => s.Status != StepRunStatus.Running)
                    && full.WorkflowInstanceId is not null)
                {
                    return full;
                }
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Run of automation {automationId} did not complete within {timeout}.");
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();
}
