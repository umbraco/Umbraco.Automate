using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Workspaces;
using Umbraco.Automate.Testing.Builders;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>An automation whose workspace is gone isn't started, and the caller can tell why.</summary>
[Collection("WorkflowHost")]
public sealed class MissingWorkspaceTests
{
    [Fact]
    public async Task ExecuteAsync_WorkspaceMissing_ThrowsItsOwnErrorAndCreatesNoRun()
    {
        await using var host = await WorkflowEngineHost.StartAsync(
            deps => [WorkflowEngineHost.LogMessage(deps)],
            configureServices: (services, _) => services.AddSingleton(Mock.Of<IWorkspaceService>()));
        var automation = new AutomationBuilder().WithManualTrigger().Build();

        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => host.Services.GetRequiredService<IAutomationExecutor>().ExecuteAsync(
                automation, TriggerInitiatorType.User, null, null, CancellationToken.None));

        error.ShouldBeOfType<AutomationWorkspaceNotFoundException>();
        error.Message.ShouldBe($"Workspace '{automation.WorkspaceId}' not found for automation '{automation.Name}'.");
        (await host.RunRepository.GetPagedByAutomationAsync(automation.Id)).Total.ShouldBe(0);
    }
}
