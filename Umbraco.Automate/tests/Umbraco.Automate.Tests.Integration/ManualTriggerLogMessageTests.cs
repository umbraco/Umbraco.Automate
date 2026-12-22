using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// End-to-end smoke test: fires a Manual Trigger that executes a Log Message action.
/// Verifies the full execution pipeline without the outbox dispatcher loop.
/// </summary>
[Collection("WorkflowHost")]
public class ManualTriggerLogMessageTests : IAsyncLifetime
{
    private WorkflowEngineHost _host = null!;
    private IAutomationRunRepository _runRepository = null!;
    private Automation _automation = null!;

    public async Task InitializeAsync()
    {
        _host = await WorkflowEngineHost.StartAsync(deps => [WorkflowEngineHost.LogMessage(deps)]);
        _runRepository = _host.RunRepository;

        // Build the test automation: Manual Trigger → Log Message.
        _automation = new AutomationBuilder()
            .WithAlias("test-manual-log")
            .WithName("Test Manual Log")
            .WithManualTrigger()
            .AddLogMessageStep("Hello from smoke test!")
            .Build();
    }

    [Fact]
    public async Task ManualTrigger_LogMessage_CreatesRunAndCompletesStep()
    {
        // Act — invoke the handler directly (bypassing outbox dispatch loop).
        await _host.TriggerAsync(_automation);

        // Assert — poll for the step run to complete.
        // WorkflowCore processes steps asynchronously in its background thread.
        var runs = await WaitForRunAsync(_automation.Id, timeout: TestTimeouts.WorkflowWait);

        runs.Items.ShouldNotBeEmpty();

        var run = runs.Items.First();
        run.AutomationId.ShouldBe(_automation.Id);
        run.InitiatedBy.ShouldBe("system");

        // Wait for the step run to be recorded.
        var completedRun = await WaitForStepRunAsync(run.Id, timeout: TestTimeouts.WorkflowWait);

        completedRun.ShouldNotBeNull();
        completedRun.StepRuns.ShouldNotBeEmpty();

        var stepRun = completedRun.StepRuns.First();
        stepRun.ActionAlias.ShouldBe("umbracoAutomate.logMessage");
        stepRun.Status.ShouldBe(StepRunStatus.Completed);

        var logEntry = stepRun.LogEntries.ShouldHaveSingleItem();
        logEntry.Level.ShouldBe(ActionLogLevel.Info);
        logEntry.Message.ShouldBe("Hello from smoke test!");
    }

    private async Task<(IEnumerable<AutomationRun> Items, int Total)> WaitForRunAsync(
        Guid automationId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var result = await _runRepository.GetPagedByAutomationAsync(automationId);
            if (result.Items.Any())
            {
                return result;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"No automation run found within {timeout}.");
    }

    private async Task<AutomationRun?> WaitForStepRunAsync(Guid runId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var run = await _runRepository.GetAsync(runId);
            if (run?.StepRuns.Count > 0 && run.StepRuns.All(s => s.Status != StepRunStatus.Running))
            {
                return run;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Step runs did not complete within {timeout}.");
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();
}
