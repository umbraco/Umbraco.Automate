using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Dispatch.Authorization;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.BuiltIn;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Automate.Core.Workspaces;
using Umbraco.Automate.Persistence.Outbox;
using Umbraco.Automate.Tests.Common;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>Sends an event the whole way it goes in production: outbox, dispatcher and trigger handler.</summary>
internal static class OutboxDelivery
{
    public const string ScheduledTriggerAlias = "umbracoAutomate.scheduled";

    /// <summary>Raises the scheduled trigger's event and returns once the outbox dispatcher is done with its first delivery.</summary>
    public static async Task DeliverScheduledEventThroughOutboxAsync(this WorkflowEngineHost host)
    {
        var services = host.Services;
        var readiness = services.GetRequiredService<AutomateReadinessSignal>();
        readiness.Signal();
        var metrics = services.GetRequiredService<AutomateMetrics>();
        var eligibility = Mock.Of<IExecutionNodeEligibility>(e => e.CanExecuteWorkflows());
        var options = Options.Create(new OutboxOptions { PollInterval = TimeSpan.FromMilliseconds(10) });
        var store = new EFCoreOutboxStore(host.DbContextFactory, options, NullLogger<EFCoreOutboxStore>.Instance);

        await new OutboxTriggerDispatcher(
                new DatabaseOutbox(store, options, readiness, NullLogger<DatabaseOutbox>.Instance),
                metrics,
                NullLogger<OutboxTriggerDispatcher>.Instance)
            .DispatchAsync(
                new TriggerEvent<ScheduledTriggerOutput>
                {
                    TriggerAlias = ScheduledTriggerAlias,
                    InitiatorType = TriggerInitiatorType.Scheduled,
                    Output = new ScheduledTriggerOutput { CronExpression = "0 * * * *" },
                },
                CancellationToken.None);

        var handler = new HandledSignal(new TriggerEventHandler(
            host.AutomationService.Object,
            Mock.Of<IEntityVersionService>(),
            services.GetRequiredService<IAutomationExecutor>(),
            eligibility,
            services.GetRequiredService<TriggerCollection>(),
            services.GetRequiredService<IWorkspaceServiceAccountResolver>(),
            services.GetRequiredService<ISectionAccessChecker>(),
            services.GetRequiredService<TriggerDispatchAuthorizerCollection>(),
            services.GetRequiredService<IOptionsMonitor<ExecutionOptions>>(),
            store,
            metrics,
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
