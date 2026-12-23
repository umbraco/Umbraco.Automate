using Microsoft.EntityFrameworkCore;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// An error thrown by the filter on a connection from the trigger fails the run, and the event isn't
/// retried. Goes through the real outbox, dispatcher and trigger handler.
/// </summary>
[Collection("WorkflowHost")]
public sealed class TriggerConnectionFilterErrorTests : IAsyncLifetime
{
    private const string TriggerAlias = OutboxDelivery.ScheduledTriggerAlias;

    private WorkflowEngineHost _host = null!;

    public async Task InitializeAsync()
        => _host = await WorkflowEngineHost.StartAsync(
            deps => [WorkflowEngineHost.LogMessage(deps)],
            bindingFilters: [new ThrowingBindingFilter(ThrowingBindingFilter.Always)]);

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task TriggerConnectionFilterThrows_FailsOneRunAndDoesNotRetryTheEvent()
    {
        var step = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.logMessage")
            .WithName("First")
            .WithAlias("first")
            .WithSetting("message", "hello")
            .Build();
        var automation = new AutomationBuilder()
            .WithWorkspaceId(_host.Workspace.Id)
            .WithTrigger(TriggerAlias)
            .AddStep(step)
            .WithConnection(Guid.Empty, step.Id, filter: new ConditionSet
            {
                Groups =
                [
                    new ConditionGroup
                    {
                        Conditions =
                        [
                            new Condition
                            {
                                LeftOperand = "${ trigger.cronExpression | explode }",
                                Operator = ConditionOperator.Equals,
                                RightOperand = "x",
                            },
                        ],
                    },
                ],
            })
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
        run.Error.ShouldBe("The filter on the connection to 'First' (first) failed: boom");
    }
}
