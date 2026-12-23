using Microsoft.EntityFrameworkCore;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// An automation that can't be compiled gets one Failed run, and the event isn't retried. Goes through
/// the real outbox, dispatcher and trigger handler.
/// </summary>
[Collection("WorkflowHost")]
public sealed class RunStartErrorTests : IAsyncLifetime
{
    private WorkflowEngineHost _host = null!;

    public async Task InitializeAsync()
        => _host = await WorkflowEngineHost.StartAsync(
            deps => [WorkflowEngineHost.LogMessage(deps)],
            controlFlows: deps => [new ForEachControlFlow(deps)]);

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task StepSettingsUseAMissingConfigurationKey_FailsOneRunAndDoesNotRetryTheEvent()
    {
        var loop = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.forEach")
            .WithName("Loop")
            .WithAlias("loop")
            .WithSetting("collection", "$Umbraco:Automate:Variables:Missing")
            .Build();
        var automation = new AutomationBuilder()
            .WithWorkspaceId(_host.Workspace.Id)
            .WithTrigger(OutboxDelivery.ScheduledTriggerAlias)
            .AddStep(loop)
            .WithTriggerConnection(loop.Id)
            .Build();
        _host.AutomationService
            .Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([automation]);

        await _host.DeliverScheduledEventThroughOutboxAsync();

        await using (var db = _host.DbContextFactory.CreateDbContext())
        {
            var message = await db.OutboxMessages.SingleAsync();
            message.Error.ShouldBeNull();
            message.Status.ShouldBe((int)MessageStatus.Completed);
        }

        var run = (await _host.RunRepository.GetPagedByAutomationAsync(automation.Id)).Items.ShouldHaveSingleItem();
        run.Status.ShouldBe(AutomationRunStatus.Failed);
        run.Error.ShouldNotBeNull().ShouldContain("Configuration key 'Umbraco:Automate:Variables:Missing' not found");
        run.CompletedUtc.ShouldNotBeNull();
    }
}
