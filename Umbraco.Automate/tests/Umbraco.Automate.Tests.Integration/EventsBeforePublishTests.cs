using System.Data;
using System.Diagnostics.Metrics;
using System.Text.Json;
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
/// An event only starts an automation that was published when the event was raised, through the real
/// outbox, trigger handler and automation service, on a database made by the real migrations.
/// </summary>
public sealed class EventsBeforePublishTests : IAsyncLifetime
{
    private readonly string _connectionString =
        $"Data Source={Path.Combine(Path.GetTempPath(), $"automate_publish_{Guid.NewGuid():N}.sqlite.db")};Pooling=false";

    // The trigger the builder's WithManualTrigger() puts on an automation.
    private static readonly string TriggerAlias =
        new AutomationBuilder().WithManualTrigger().Build().Trigger!.TriggerAlias;

    private readonly List<Guid> _ran = [];

    private EFCoreOutboxStore _outboxStore = null!;
    private AutomationService _service = null!;
    private OutboxTriggerDispatcher _dispatcher = null!;
    private TriggerEventHandler _handler = null!;

    // Runs once, straight after a publish has read the newest message ID.
    private Func<Task>? _afterMarkerRead;

    public async Task InitializeAsync()
    {
        await using (UmbracoAutomateDbContext db = CreateContext())
        {
            await db.Database.MigrateAsync();
        }

        var contexts = new TestDbContextFactory(CreateContext);
        _outboxStore = new EFCoreOutboxStore(
            contexts, Options.Create(new OutboxOptions()), NullLogger<EFCoreOutboxStore>.Instance);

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
                    settingsProtector,
                    NullLogger<AutomationVersionableEntityAdapter>.Instance),
            ]),
            Mock.Of<IOptionsMonitor<VersionCleanupPolicy>>(o => o.CurrentValue == new VersionCleanupPolicy()));

        var serviceAccounts = Mock.Of<IWorkspaceServiceAccountResolver>(r =>
            r.GetServiceAccountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())
                == Task.FromResult<IUser?>(Mock.Of<IUser>()));

        _service = new AutomationService(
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

        var readiness = new AutomateReadinessSignal();
        readiness.Signal();
        _dispatcher = new OutboxTriggerDispatcher(
            new DatabaseOutbox(
                _outboxStore, Options.Create(new OutboxOptions()), readiness, NullLogger<DatabaseOutbox>.Instance),
            new AutomateMetrics(Mock.Of<IMeterFactory>(f => f.Create(It.IsAny<MeterOptions>()) == new Meter("test"))),
            NullLogger<OutboxTriggerDispatcher>.Instance);

        _handler = new TriggerEventHandler(
            _service,
            versionService,
            CreateExecutor(),
            Mock.Of<IExecutionNodeEligibility>(e => e.CanExecuteWorkflows() == true),
            triggers,
            serviceAccounts,
            new SectionAccessChecker(),
            new TriggerDispatchAuthorizerCollection(() => []),
            Mock.Of<IOptionsMonitor<ExecutionOptions>>(o => o.CurrentValue == new ExecutionOptions()),
            NullLogger<TriggerEventHandler>.Instance);
    }

    public async Task DisposeAsync()
    {
        await using UmbracoAutomateDbContext db = CreateContext();
        await db.Database.EnsureDeletedAsync();
    }

    [Fact]
    public async Task EventWaitingWhenPublished_DoesNotStartTheAutomation()
    {
        Automation existing = await CreatePublishedAsync();
        Automation late = await CreateDraftAsync();
        await RaiseEventAsync();

        await _service.PublishAutomationAsync(late.Id);
        await DispatchWaitingEventsAsync();

        _ran.ShouldBe([existing.Id]);
    }

    [Fact]
    public async Task EventRaisedAfterPublishing_StartsTheAutomation()
    {
        Automation existing = await CreatePublishedAsync();
        Automation late = await CreateDraftAsync();
        await RaiseEventAsync();
        await _service.PublishAutomationAsync(late.Id);
        await DispatchWaitingEventsAsync();
        _ran.Clear();

        await RaiseEventAsync();
        await DispatchWaitingEventsAsync();

        _ran.ShouldBe([existing.Id, late.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task EventWaitingWhenAPublishedAutomationIsPublishedAgain_StartsIt()
    {
        Automation automation = await CreatePublishedAsync();
        await RaiseEventAsync();
        await EditAsync(automation.Id);

        await _service.PublishAutomationAsync(automation.Id);
        await DispatchWaitingEventsAsync();

        _ran.ShouldBe([automation.Id]);
    }

    [Fact]
    public async Task EventWaitingWhenUnpublishedAndPublishedAgain_DoesNotStartTheAutomation()
    {
        Automation automation = await CreatePublishedAsync();
        await RaiseEventAsync();

        await _service.UnpublishAutomationAsync(automation.Id);
        await _service.PublishAutomationAsync(automation.Id);

        (await DispatchWaitingEventsAsync()).ShouldBe(1);
        _ran.ShouldBeEmpty();
    }

    [Fact]
    public async Task EventWaitingForAnAutomationPublishedBeforeTheUpgrade_StartsIt()
    {
        await RaiseEventAsync();
        Automation automation = await CreatePublishedAsync();
        await using (UmbracoAutomateDbContext db = CreateContext())
        {
            await db.Automations.ExecuteUpdateAsync(set => set
                .SetProperty(a => a.PublishedAfterMessageId, (long?)null)
                .SetProperty(a => a.PublishMarkerSetUtc, (DateTime?)null));
        }

        await DispatchWaitingEventsAsync();

        _ran.ShouldBe([automation.Id]);
    }

    [Fact]
    public async Task EventRaisedWhileThePublishIsBeingSaved_StartsTheAutomation()
    {
        await RaiseEventAsync();
        Automation automation = await CreateDraftAsync();
        _afterMarkerRead = RaiseEventAsync;

        await _service.PublishAutomationAsync(automation.Id);

        // Two events are waiting: only the one raised during the publish starts it.
        (await DispatchWaitingEventsAsync()).ShouldBe(2);
        _ran.ShouldBe([automation.Id]);
    }

    [Fact]
    public async Task RollbackAndDraftSave_KeepTheMarker()
    {
        await RaiseEventAsync();
        Automation automation = await CreatePublishedAsync();
        (long? Id, DateTime? SetUtc) marker = await ReadMarkerAsync(automation.Id);
        await RaiseEventAsync();

        await EditAsync(automation.Id);
        (long? Id, DateTime? SetUtc) afterSave = await ReadMarkerAsync(automation.Id);
        await _service.RollbackAutomationAsync(automation.Id, targetVersion: 1);

        marker.Id.ShouldNotBeNull();
        afterSave.ShouldBe(marker);
        (await ReadMarkerAsync(automation.Id)).ShouldBe(marker);
    }

    [Fact]
    public async Task Export_DoesNotCarryTheMarker()
    {
        await RaiseEventAsync();
        Automation automation = await CreatePublishedAsync();
        (await ReadMarkerAsync(automation.Id)).Id.ShouldNotBeNull();

        string json = JsonSerializer.Serialize(
            await _service.ExportAutomationAsync(automation.Id), JsonOptions.Default);

        json.ShouldNotContain(nameof(Automation.PublishedAfterMessageId), Case.Insensitive);
        json.ShouldNotContain(nameof(Automation.PublishMarkerSetUtc), Case.Insensitive);
    }

    [Fact]
    public async Task ImportingAnExportAsANewAutomation_StoresNoMarker()
    {
        await RaiseEventAsync();
        Automation automation = await CreatePublishedAsync();
        AutomationExportModel export = (await _service.ExportAutomationAsync(automation.Id))!;
        await _service.DeleteAutomationAsync(automation.Id);

        AutomationImportResult result = await _service.ImportAutomationAsync(export, automation.WorkspaceId);

        result.Success.ShouldBeTrue(string.Join(", ", result.Errors));
        (await ReadMarkerAsync(result.AutomationId!.Value)).ShouldBe((null, null));
    }

    private UmbracoAutomateDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<UmbracoAutomateDbContext>();
        UmbracoAutomateDbContext.ConfigureProvider(options, _connectionString, Cms.Core.Constants.ProviderNames.SQLLite);

        return new UmbracoAutomateDbContext(options.Options);
    }

    private Task<Automation> CreateDraftAsync()
    {
        Guid id = Guid.NewGuid();

        return _service.CreateAutomationAsync(new AutomationBuilder()
            .WithId(id)
            .WithAlias($"automation-{id:N}")
            .AsDraft()
            .WithManualTrigger()
            .Build());
    }

    private async Task<Automation> CreatePublishedAsync()
    {
        Automation draft = await CreateDraftAsync();

        return await _service.PublishAutomationAsync(draft.Id);
    }

    private async Task EditAsync(Guid id)
    {
        Automation automation = (await _service.GetAutomationAsync(id))!;
        automation.Name = "Renamed";

        await _service.UpdateAutomationAsync(automation);
    }

    private async Task<(long? Id, DateTime? SetUtc)> ReadMarkerAsync(Guid id)
    {
        Automation automation = (await _service.GetAutomationAsync(id))!;

        return (automation.PublishedAfterMessageId, automation.PublishMarkerSetUtc);
    }

    private Task RaiseEventAsync()
        => _dispatcher.DispatchAsync(
            new TriggerEvent { TriggerAlias = TriggerAlias, InitiatorType = "test" },
            CancellationToken.None);

    // Claims and handles each waiting message the way OutboxDispatcher does, without its polling.
    private async Task<int> DispatchWaitingEventsAsync()
    {
        var handled = 0;
        while (await _outboxStore.ClaimNextAsync([_handler.Topic], "test", CancellationToken.None) is { } message)
        {
            await _handler.HandleAsync(message, CancellationToken.None);
            await _outboxStore.MarkCompletedAsync(message.Id, CancellationToken.None);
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
                long? newest = await _outboxStore.GetNewestMessageIdAsync(cancellationToken);

                if (_afterMarkerRead is { } hook)
                {
                    _afterMarkerRead = null;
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
            .Callback((Automation automation, string _, string? _, Dictionary<string, object?>? _, CancellationToken _, IReadOnlyList<Guid>? _)
                => _ran.Add(automation.Id))
            .ReturnsAsync(Guid.NewGuid);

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
