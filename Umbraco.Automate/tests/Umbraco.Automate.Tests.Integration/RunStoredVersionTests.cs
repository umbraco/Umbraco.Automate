using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// The version stored on a run is the one that runs, through the real publish, trigger handler and
/// automation executor.
/// </summary>
[Collection("WorkflowHost")]
public sealed class RunStoredVersionTests : EventDispatchTestBase
{
    [Fact]
    public async Task PublishedTwiceAndStartedByATrigger_StoresTheSecondVersion()
    {
        await using WorkflowEngineHost host = await WorkflowEngineHost.StartAsync(_ => []);
        var executor = host.Services.GetRequiredService<IAutomationExecutor>();
        Guid runId = Guid.Empty;
        OnStart = async started => runId = await executor.ExecuteAsync(started, "test", null, null, CancellationToken.None);

        Automation automation = await CreatePublishedAsync();
        await EditAsync(automation.Id);
        Automation published = await Service.PublishAutomationAsync(automation.Id);
        await RaiseEventAsync();
        await DispatchWaitingEventsAsync();

        AutomationRun run = (await host.RunRepository.GetAsync(runId))!;
        published.PublishedVersion.ShouldBe(2);
        run.AutomationVersion.ShouldBe(2);
    }
}
