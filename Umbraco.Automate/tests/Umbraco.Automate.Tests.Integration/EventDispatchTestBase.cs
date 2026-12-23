using System.Data;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Automations.Transfer;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Core.ControlFlow;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Dispatch.Authorization;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Notifications.Channels;
using Umbraco.Automate.Core.Persistence.Scoping;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.Webhooks;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Automate.Core.Workspaces;
using Umbraco.Automate.Persistence;
using Umbraco.Automate.Persistence.Automations;
using Umbraco.Automate.Persistence.Outbox;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Persistence.Versioning;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common.Fixtures;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Scoping;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Raises events for real automations: the real outbox, trigger handler and automation service, on a
/// database made by the real migrations. Only starting a run is a stand-in, which records what ran.
/// </summary>
public abstract class EventDispatchTestBase : IAsyncLifetime
{
    private readonly string _connectionString =
        $"Data Source={Path.Combine(Path.GetTempPath(), $"automate_publish_{Guid.NewGuid():N}.sqlite.db")};Pooling=false";

    // The trigger the builder's WithManualTrigger() puts on an automation.
    private static readonly string TriggerAlias =
        new AutomationBuilder().WithManualTrigger().Build().Trigger!.TriggerAlias;

    private OutboxTriggerDispatcher _dispatcher = null!;

    /// <summary>Each start that succeeded, in order.</summary>
    protected List<Guid> Ran { get; } = [];

    private protected OutboxOptions OutboxOptions { get; } = new();

    private protected AutomateReadinessSignal Readiness { get; } = new();

    private protected AutomateMetrics Metrics { get; } =
        new(Mock.Of<IMeterFactory>(f => f.Create(It.IsAny<MeterOptions>()) == new Meter("test")));

    private protected IExecutionNodeEligibility NodeEligibility { get; } =
        Mock.Of<IExecutionNodeEligibility>(e => e.CanExecuteWorkflows() == true);

    private protected EFCoreOutboxStore OutboxStore { get; private set; } = null!;

    private protected AutomationService Service { get; private set; } = null!;

    private protected TriggerEventHandler Handler { get; private set; } = null!;

    /// <summary>Runs once, straight after a publish has read the newest message ID.</summary>
    protected Func<Task>? AfterMarkerRead { get; set; }

    /// <summary>Runs when an automation is started. A throw fails the start.</summary>
    protected Func<Automation, Task>? OnStart { get; set; }

    public async Task InitializeAsync()
    {
        await using (UmbracoAutomateDbContext db = CreateContext())
        {
            await db.Database.MigrateAsync();
        }

        var contexts = new TestDbContextFactory(CreateContext);
        OutboxStore = new EFCoreOutboxStore(
            contexts, Options.Create(OutboxOptions), NullLogger<EFCoreOutboxStore>.Instance);

        var serializer = new EditableModelSerializer(
            Mock.Of<ISensitiveFieldProtector>(p => p.IsProtected(It.IsAny<string>()) == false),
            new ConfigurationReferenceResolver(new ConfigurationBuilder().Build()));
        var actions = new ActionCollection(() => []);
        // Import refuses a trigger that isn't registered.
        var trigger = Mock.Of<ITrigger>(t => t.Alias == TriggerAlias && t.RequiredSections == Array.Empty<string>());
        var triggers = new TriggerCollection(() => [trigger]);
        var controlFlows = new ControlFlowCollection(() => []);
        var authenticators = new WebhookAuthenticatorCollection(() => []);
        var channels = new NotificationChannelCollection(() => []);
        var settingsProtector = new AutomationSettingsProtector(serializer, actions, triggers, authenticators, channels);

        var versionService = new EntityVersionService(
            new EFCoreEntityVersionRepository(contexts),
            new VersionableEntityAdapterCollection(() =>
            [
                new AutomationVersionableEntityAdapter(
                    Mock.Of<IAutomationService>(),
                    Mock.Of<IAutomationRunService>(),
                    settingsProtector,
                    NullLogger<AutomationVersionableEntityAdapter>.Instance),
            ]),
            Mock.Of<IOptionsMonitor<VersionCleanupPolicy>>(o => o.CurrentValue == new VersionCleanupPolicy()));

        var serviceAccounts = Mock.Of<IWorkspaceServiceAccountResolver>(r =>
            r.GetServiceAccountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())
                == Task.FromResult<IUser?>(Mock.Of<IUser>()));

        Service = new AutomationService(
            new EFCoreAutomationRepository(contexts, new AutomationFactory(serializer, settingsProtector)),
            new EFCoreAutomationRunRepository(contexts),
            versionService,
            Mock.Of<IWorkspaceService>(w =>
                w.GetWorkspaceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())
                    == Task.FromResult<Workspace?>(new WorkspaceBuilder().Build())),
            Mock.Of<IConnectionService>(),
            serviceAccounts,
            CreateScopeProvider(),
            Mock.Of<IAmbientWriteLock>(),
            OutboxAsPublishSeesIt(),
            Mock.Of<IEventMessagesFactory>(),
            actions,
            triggers,
            controlFlows,
            new SensitiveSettingsStripper(
                actions, triggers, controlFlows, new ConnectionTypeCollection(() => []), authenticators, channels),
            new SectionAccessChecker(),
            Mock.Of<IConfigurationReferenceResolver>(),
            new BindingEvaluator(new BindingFilterCollection(() => [])));

        Readiness.Signal();
        _dispatcher = new OutboxTriggerDispatcher(
            new DatabaseOutbox(
                OutboxStore, Options.Create(OutboxOptions), Readiness, NullLogger<DatabaseOutbox>.Instance),
            Metrics,
            NullLogger<OutboxTriggerDispatcher>.Instance);

        Handler = new TriggerEventHandler(
            Service,
            versionService,
            CreateExecutor(),
            NodeEligibility,
            triggers,
            serviceAccounts,
            new SectionAccessChecker(),
            new TriggerDispatchAuthorizerCollection(() => []),
            Mock.Of<IOptionsMonitor<ExecutionOptions>>(o => o.CurrentValue == new ExecutionOptions()),
            OutboxStore,
            Metrics,
            NullLogger<TriggerEventHandler>.Instance);
    }

    public async Task DisposeAsync()
    {
        await using UmbracoAutomateDbContext db = CreateContext();
        await db.Database.EnsureDeletedAsync();
    }

    private protected UmbracoAutomateDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<UmbracoAutomateDbContext>();
        UmbracoAutomateDbContext.ConfigureProvider(options, _connectionString, Cms.Core.Constants.ProviderNames.SQLLite);

        return new UmbracoAutomateDbContext(options.Options);
    }

    protected Task<Automation> CreateDraftAsync(string name = "Automation")
    {
        Guid id = Guid.NewGuid();

        return Service.CreateAutomationAsync(new AutomationBuilder()
            .WithId(id)
            .WithName(name)
            .WithAlias($"automation-{id:N}")
            .AsDraft()
            .WithManualTrigger()
            .Build());
    }

    protected async Task<Automation> CreatePublishedAsync(string name = "Automation")
    {
        Automation draft = await CreateDraftAsync(name);

        return await Service.PublishAutomationAsync(draft.Id);
    }

    protected Task RaiseEventAsync()
        => _dispatcher.DispatchAsync(
            new TriggerEvent { TriggerAlias = TriggerAlias, InitiatorType = "test" },
            CancellationToken.None);

    protected async Task EditAsync(Guid id)
    {
        Automation automation = (await Service.GetAutomationAsync(id))!;
        automation.Name = "Renamed";

        await Service.UpdateAutomationAsync(automation);
    }

    /// <summary>Claims and handles each waiting message the way OutboxDispatcher does, without its polling.</summary>
    protected async Task<int> DispatchWaitingEventsAsync()
    {
        var handled = 0;
        while (await OutboxStore.ClaimNextAsync([Handler.Topic], "test", CancellationToken.None) is { } message)
        {
            await Handler.HandleAsync(message, CancellationToken.None);
            await OutboxStore.MarkCompletedAsync(message.Id, CancellationToken.None);
            handled++;
        }

        return handled;
    }

    // The real store, with a hook so a test can commit a message in the middle of a publish.
    private IOutboxStore OutboxAsPublishSeesIt()
    {
        var outbox = new Mock<IOutboxStore>(MockBehavior.Strict);
        outbox.Setup(o => o.GetNewestMessageIdAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken cancellationToken) =>
            {
                long? newest = await OutboxStore.GetNewestMessageIdAsync(cancellationToken);

                if (AfterMarkerRead is { } hook)
                {
                    AfterMarkerRead = null;
                    await hook();
                }

                return newest;
            });

        return outbox.Object;
    }

    private IAutomationExecutor CreateExecutor()
    {
        var executor = new Mock<IAutomationExecutor>();
        executor.Setup(e => e.ExecuteAsync(
                It.IsAny<Automation>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>?>()))
            .Returns(async (Automation automation, string _, string? _, Dictionary<string, object?>? _, CancellationToken _, IReadOnlyList<Guid>? _) =>
            {
                if (OnStart is { } hook)
                {
                    await hook(automation);
                }

                Ran.Add(automation.Id);

                return Guid.NewGuid();
            });

        return executor.Object;
    }

    // No ambient transaction: every repository call commits on its own.
    private static ICoreScopeProvider CreateScopeProvider()
    {
        var scope = new Mock<ICoreScope>();
        scope.Setup(s => s.Notifications).Returns(Mock.Of<IScopedNotificationPublisher>());

        var provider = new Mock<ICoreScopeProvider>();
        provider.Setup(p => p.CreateCoreScope(
                It.IsAny<IsolationLevel>(),
                It.IsAny<RepositoryCacheMode>(),
                It.IsAny<IEventDispatcher?>(),
                It.IsAny<IScopedNotificationPublisher?>(),
                It.IsAny<bool?>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()))
            .Returns(scope.Object);

        return provider.Object;
    }
}
