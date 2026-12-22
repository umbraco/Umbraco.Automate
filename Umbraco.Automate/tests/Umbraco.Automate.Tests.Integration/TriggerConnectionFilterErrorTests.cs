using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Dispatch.Authorization;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.BuiltIn;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Automate.Core.Workspaces;
using Umbraco.Automate.Persistence.Outbox;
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
    private const string TriggerAlias = "umbracoAutomate.scheduled";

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

        await DispatchThroughOutboxAsync();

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

    /// <summary>Raises the trigger's event and returns once the outbox dispatcher is done with its first delivery.</summary>
    private async Task DispatchThroughOutboxAsync()
    {
        var services = _host.Services;
        var readiness = services.GetRequiredService<AutomateReadinessSignal>();
        readiness.Signal();
        var metrics = services.GetRequiredService<AutomateMetrics>();
        var eligibility = Mock.Of<IExecutionNodeEligibility>(e => e.CanExecuteWorkflows());
        var options = Options.Create(new OutboxOptions { PollInterval = TimeSpan.FromMilliseconds(10) });
        var store = new EFCoreOutboxStore(_host.DbContextFactory, options, NullLogger<EFCoreOutboxStore>.Instance);

        await new OutboxTriggerDispatcher(
                new DatabaseOutbox(store, options, readiness, NullLogger<DatabaseOutbox>.Instance),
                metrics,
                NullLogger<OutboxTriggerDispatcher>.Instance)
            .DispatchAsync(
                new TriggerEvent<ScheduledTriggerOutput>
                {
                    TriggerAlias = TriggerAlias,
                    InitiatorType = TriggerInitiatorType.Scheduled,
                    Output = new ScheduledTriggerOutput { CronExpression = "0 * * * *" },
                },
                CancellationToken.None);

        var handler = new HandledSignal(new TriggerEventHandler(
            _host.AutomationService.Object,
            Mock.Of<IEntityVersionService>(),
            services.GetRequiredService<IAutomationExecutor>(),
            eligibility,
            services.GetRequiredService<TriggerCollection>(),
            services.GetRequiredService<IWorkspaceServiceAccountResolver>(),
            services.GetRequiredService<ISectionAccessChecker>(),
            services.GetRequiredService<TriggerDispatchAuthorizerCollection>(),
            services.GetRequiredService<IOptionsMonitor<ExecutionOptions>>(),
            NullLogger<TriggerEventHandler>.Instance));
        using var dispatcher = new OutboxDispatcher(
            store, [handler], readiness, options, metrics, eligibility, NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        await handler.Handled.WaitAsync(TestTimeouts.WorkflowWait);

        // Stopping lets the delivery finish, so the message has its outcome by the time this returns.
        await dispatcher.StopAsync(CancellationToken.None);
    }

    /// <summary>Passes the message on, and tells when the handler is done with it, whichever way that went.</summary>
    private sealed class HandledSignal(IMessageHandler inner) : IMessageHandler
    {
        private readonly TaskCompletionSource _handled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Handled => _handled.Task;

        public string Topic => inner.Topic;

        public bool CanProcessNow() => inner.CanProcessNow();

        public Task HandleAsync(string body, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The dispatcher should pass the whole message.");

        public async Task HandleAsync(OutboxMessage message, CancellationToken cancellationToken)
        {
            try
            {
                await inner.HandleAsync(message, cancellationToken);
            }
            finally
            {
                _handled.TrySetResult();
            }
        }
    }
}
