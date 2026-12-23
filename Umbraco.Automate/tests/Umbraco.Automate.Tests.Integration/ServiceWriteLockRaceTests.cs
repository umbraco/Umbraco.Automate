using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Core.ControlFlow;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Notifications.Channels;
using Umbraco.Automate.Core.Persistence.Scoping;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Automations.Transfer;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.Webhooks;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Automate.Core.Workspaces;
using Umbraco.Automate.Persistence;
using Umbraco.Automate.Persistence.Automations;
using Umbraco.Automate.Persistence.Connections;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Persistence.Versioning;
using Umbraco.Automate.Persistence.Workspaces;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Forces the SQLite race the services' write lock exists for: another connection commits between a
/// scope's first read and its first write. Without the lock the write then fails with
/// <c>SQLITE_BUSY_SNAPSHOT</c>, however long it waits.
/// </summary>
/// <remarks>
/// The services and repositories are the real ones, enlisted in one ambient transaction. Only the
/// Umbraco scope is stubbed, with the deferred transaction a real SQLite scope has.
/// </remarks>
public sealed class ServiceWriteLockRaceTests : IDisposable
{
    private readonly SharedSqliteDatabase _database = new();
    private readonly AmbientScopes _scopes;
    private readonly RivalAfterFirstRead _rival;

    private readonly IAutomationService _automations;
    private readonly IConnectionService _connections;
    private readonly IWorkspaceService _workspaces;
    private readonly IWorkspaceGroupService _groups;

    private int _handlerReads;

    public ServiceWriteLockRaceTests()
    {
        _scopes = new AmbientScopes(_database.ConnectionString);
        _rival = new RivalAfterFirstRead(_database);

        var dbContextFactory = new AmbientDbContextFactory<UmbracoAutomateDbContext>(
            new DetachedContexts(_database), _scopes, CreateEnlistedContext);
        var writeLock = new AmbientSqliteWriteLock(
            _scopes, SharedSqliteDatabase.ConnectionStringOptions(), _database.Configuration());

        var serializer = new EditableModelSerializer(
            Mock.Of<ISensitiveFieldProtector>(p => p.IsProtected(It.IsAny<string>()) == false),
            new ConfigurationReferenceResolver(_database.Configuration()));
        var actions = new ActionCollection(() => []);
        var triggers = new TriggerCollection(() => []);
        var controlFlows = new ControlFlowCollection(() => []);
        var connectionTypes = new ConnectionTypeCollection(() => []);
        var authenticators = new WebhookAuthenticatorCollection(() => []);
        var channels = new NotificationChannelCollection(() => []);
        var settingsProtector = new AutomationSettingsProtector(serializer, actions, triggers, authenticators, channels);

        var automationRepository = new EFCoreAutomationRepository(
            dbContextFactory, new AutomationFactory(serializer, settingsProtector));
        var groupRepository = new EFCoreWorkspaceGroupRepository(dbContextFactory, new WorkspaceGroupFactory());

        // The adapters only build snapshots here, which never calls back into a service.
        var versionService = new EntityVersionService(
            new EFCoreEntityVersionRepository(dbContextFactory),
            new VersionableEntityAdapterCollection(() =>
            [
                new AutomationVersionableEntityAdapter(
                    Mock.Of<IAutomationService>(),
                    Mock.Of<IAutomationRunService>(),
                    settingsProtector,
                    NullLogger<AutomationVersionableEntityAdapter>.Instance),
                new ConnectionVersionableEntityAdapter(
                    Mock.Of<IConnectionService>(),
                    connectionTypes,
                    serializer,
                    NullLogger<ConnectionVersionableEntityAdapter>.Instance),
                new WorkspaceVersionableEntityAdapter(
                    Mock.Of<IWorkspaceService>(),
                    NullLogger<WorkspaceVersionableEntityAdapter>.Instance),
            ]),
            Mock.Of<IOptionsMonitor<VersionCleanupPolicy>>(o => o.CurrentValue == new VersionCleanupPolicy()));

        var userService = new Mock<IUserService>();
        userService.Setup(s => s.GetAsync(It.IsAny<Guid>()))
            .ReturnsAsync(Mock.Of<IUser>(u => u.Kind == UserKind.Api));

        _workspaces = new WorkspaceService(
            new EFCoreWorkspaceRepository(dbContextFactory),
            groupRepository,
            versionService,
            _scopes.Provider,
            writeLock,
            Mock.Of<IEventMessagesFactory>(),
            userService.Object);

        _connections = new ConnectionService(
            new EFCoreConnectionRepository(dbContextFactory, new ConnectionFactory(serializer, connectionTypes)),
            connectionTypes,
            versionService,
            _scopes.Provider,
            writeLock,
            Mock.Of<IEventMessagesFactory>(),
            // Any save handler makes an update re-read the saved connection first.
            [Mock.Of<IConnectionSettingsSaveHandler>()]);

        _automations = new AutomationService(
            automationRepository,
            new EFCoreAutomationRunRepository(dbContextFactory),
            versionService,
            _workspaces,
            _connections,
            Mock.Of<IWorkspaceServiceAccountResolver>(r =>
                r.GetServiceAccountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())
                    == Task.FromResult<IUser?>(Mock.Of<IUser>())),
            _scopes.Provider,
            writeLock,
            Mock.Of<IOutboxStore>(),
            Mock.Of<IEventMessagesFactory>(),
            actions,
            triggers,
            controlFlows,
            new SensitiveSettingsStripper(actions, triggers, controlFlows, connectionTypes, authenticators, channels),
            new SectionAccessChecker(),
            Mock.Of<IConfigurationReferenceResolver>(),
            new BindingEvaluator(new BindingFilterCollection(() => [])));

        _groups = new WorkspaceGroupService(
            groupRepository,
            _automations,
            automationRepository,
            _workspaces,
            _scopes.Provider,
            writeLock,
            Mock.Of<IEventMessagesFactory>());
    }

    [Fact]
    public async Task CreateAutomation_SurvivesARivalCommit()
    {
        Automation automation = await NewDraftAutomationAsync();

        await ShouldSurviveARivalCommitAsync(() => _automations.CreateAutomationAsync(automation));
    }

    [Fact]
    public async Task UpdateAutomation_SurvivesARivalCommit()
    {
        Automation automation = await CreateAutomationAsync();
        automation.Name = "Renamed";

        await ShouldSurviveARivalCommitAsync(() => _automations.UpdateAutomationAsync(automation));
    }

    [Fact]
    public async Task PublishAutomation_SurvivesARivalCommit()
    {
        Automation automation = await CreateAutomationAsync();

        await ShouldSurviveARivalCommitAsync(() => _automations.PublishAutomationAsync(automation.Id));
    }

    [Fact]
    public async Task UnpublishAutomation_SurvivesARivalCommit()
    {
        Automation automation = await CreateAutomationAsync();
        await _automations.PublishAutomationAsync(automation.Id);

        await ShouldSurviveARivalCommitAsync(() => _automations.UnpublishAutomationAsync(automation.Id));
    }

    [Fact]
    public async Task DeleteAutomation_SurvivesARivalCommit()
    {
        Automation automation = await CreateAutomationAsync();

        await ShouldSurviveARivalCommitAsync(() => _automations.DeleteAutomationAsync(automation.Id));
    }

    [Fact]
    public async Task CreateConnection_SurvivesARivalCommit()
        => await ShouldSurviveARivalCommitAsync(
            () => _connections.CreateConnectionAsync(new ConnectionBuilder().Build()));

    [Fact]
    public async Task UpdateConnection_SurvivesARivalCommit()
    {
        Connection connection = await _connections.CreateConnectionAsync(new ConnectionBuilder().Build());
        connection.Name = "Renamed";

        await ShouldSurviveARivalCommitAsync(() => _connections.UpdateConnectionAsync(connection));
    }

    [Fact]
    public async Task DeleteConnection_SurvivesARivalCommit()
    {
        Connection connection = await _connections.CreateConnectionAsync(new ConnectionBuilder().Build());

        await ShouldSurviveARivalCommitAsync(() => _connections.DeleteConnectionAsync(connection.Id));
    }

    [Fact]
    public async Task CreateWorkspace_SurvivesARivalCommit()
        => await ShouldSurviveARivalCommitAsync(
            () => _workspaces.CreateWorkspaceAsync(new WorkspaceBuilder().Build()));

    [Fact]
    public async Task UpdateWorkspace_SurvivesARivalCommit()
    {
        Workspace workspace = await CreateWorkspaceAsync();
        workspace.Name = "Renamed";

        await ShouldSurviveARivalCommitAsync(() => _workspaces.UpdateWorkspaceAsync(workspace));
    }

    [Fact]
    public async Task DeleteWorkspace_SurvivesARivalCommit()
    {
        Workspace workspace = await CreateWorkspaceAsync();

        await ShouldSurviveARivalCommitAsync(() => _workspaces.DeleteWorkspaceAsync(workspace.Id));
    }

    [Fact]
    public async Task CreateGroup_SurvivesARivalCommit()
    {
        Workspace workspace = await CreateWorkspaceAsync();

        await ShouldSurviveARivalCommitAsync(() => _groups.CreateGroupAsync(NewGroup(workspace)));
    }

    [Fact]
    public async Task UpdateGroup_SurvivesARivalCommit()
    {
        Workspace workspace = await CreateWorkspaceAsync();
        WorkspaceGroup group = await _groups.CreateGroupAsync(NewGroup(workspace));
        group.Name = "Renamed";

        await ShouldSurviveARivalCommitAsync(() => _groups.UpdateGroupAsync(group));
    }

    [Fact]
    public async Task DeleteGroup_SurvivesARivalCommit()
    {
        Workspace workspace = await CreateWorkspaceAsync();
        WorkspaceGroup group = await _groups.CreateGroupAsync(NewGroup(workspace));

        await ShouldSurviveARivalCommitAsync(() => _groups.DeleteGroupAsync(group.Id));
    }

    // The creates read nothing of their own before the "saving" notification, so these fail if the
    // lock is taken after it.
    [Fact]
    public async Task CreateAutomation_SurvivesARivalCommit_WhenASavingHandlerReads()
    {
        Automation automation = await NewDraftAutomationAsync();
        ReadWhenNotified(() => _automations.GetAllAutomationsAsync());

        await ShouldSurviveARivalCommitAsync(() => _automations.CreateAutomationAsync(automation));

        _handlerReads.ShouldBe(1);
    }

    [Fact]
    public async Task CreateConnection_SurvivesARivalCommit_WhenASavingHandlerReads()
    {
        ReadWhenNotified(() => _connections.GetAllConnectionsAsync());

        await ShouldSurviveARivalCommitAsync(
            () => _connections.CreateConnectionAsync(new ConnectionBuilder().Build()));

        _handlerReads.ShouldBe(1);
    }

    [Fact]
    public async Task CreateWorkspace_SurvivesARivalCommit_WhenASavingHandlerReads()
    {
        ReadWhenNotified(() => _workspaces.GetAllWorkspacesAsync());

        await ShouldSurviveARivalCommitAsync(
            () => _workspaces.CreateWorkspaceAsync(new WorkspaceBuilder().Build()));

        _handlerReads.ShouldBe(1);
    }

    [Fact]
    public async Task CreateGroup_SurvivesARivalCommit_WhenASavingHandlerReads()
    {
        Workspace workspace = await CreateWorkspaceAsync();
        ReadWhenNotified(() => _groups.GetAllGroupsAsync());

        await ShouldSurviveARivalCommitAsync(() => _groups.CreateGroupAsync(NewGroup(workspace)));

        _handlerReads.ShouldBe(1);
    }

    public void Dispose()
    {
        _scopes.Dispose();
        _database.Dispose();
    }

    private async Task ShouldSurviveARivalCommitAsync(Func<Task> operation)
    {
        _rival.Arm();

        Exception? failure = await Record.ExceptionAsync(operation);

        _rival.Tried.ShouldBeTrue("the rival never got to run, so nothing raced the operation");
        failure.ShouldBeNull(Describe(failure));
        _rival.Committed.ShouldBeFalse("the write lock should have kept the rival out");
    }

    private static string Describe(Exception? failure)
    {
        for (Exception? current = failure; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite)
            {
                return $"SqliteErrorCode {sqlite.SqliteErrorCode}, extended {sqlite.SqliteExtendedErrorCode}";
            }
        }

        return failure?.ToString() ?? string.Empty;
    }

    // Stands in for a notification handler that reads, synchronously as such handlers do.
    private void ReadWhenNotified(Func<Task> read)
        => _scopes.OnCancelableNotification = () =>
        {
            read().GetAwaiter().GetResult();
            _handlerReads++;
        };

    private Task<Workspace> CreateWorkspaceAsync()
        => _workspaces.CreateWorkspaceAsync(new WorkspaceBuilder().Build());

    private async Task<Automation> NewDraftAutomationAsync()
    {
        Workspace workspace = await CreateWorkspaceAsync();

        return new AutomationBuilder().AsDraft().WithManualTrigger().WithWorkspaceId(workspace.Id).Build();
    }

    private async Task<Automation> CreateAutomationAsync()
        => await _automations.CreateAutomationAsync(await NewDraftAutomationAsync());

    private static WorkspaceGroup NewGroup(Workspace workspace)
        => new() { WorkspaceId = workspace.Id, Name = "Group" };

    private UmbracoAutomateDbContext CreateEnlistedContext(DbConnection connection)
    {
        var options = new DbContextOptionsBuilder<UmbracoAutomateDbContext>();
        UmbracoAutomateDbContext.ConfigureProvider(options, connection, Cms.Core.Constants.ProviderNames.SQLLite);
        options.AddInterceptors(_rival);

        return new UmbracoAutomateDbContext(options.Options);
    }

    private sealed class DetachedContexts(SharedSqliteDatabase database) : IDbContextFactory<UmbracoAutomateDbContext>
    {
        public UmbracoAutomateDbContext CreateDbContext() => database.CreateContext();
    }

    /// <summary>
    /// Lets the rival try to commit once, straight after the first SELECT on the ambient connection.
    /// </summary>
    private sealed class RivalAfterFirstRead(SharedSqliteDatabase database) : DbCommandInterceptor
    {
        private bool _armed;

        public bool Tried { get; private set; }

        public bool Committed { get; private set; }

        public void Arm() => _armed = true;

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (_armed && command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                _armed = false;
                Tried = true;
                Committed = database.TryCommitRivalChange();
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// Stands in for Umbraco's scoping: each scope is one deferred transaction on its own connection,
    /// ambient until the scope is disposed. The services under test never nest scopes.
    /// </summary>
    private sealed class AmbientScopes : IAmbientAutomateConnection, IDisposable
    {
        private readonly string _connectionString;
        private SqliteConnection? _connection;
        private SqliteTransaction? _transaction;

        public AmbientScopes(string connectionString)
        {
            _connectionString = connectionString;

            var provider = new Mock<ICoreScopeProvider>();
            provider.Setup(p => p.CreateCoreScope(
                    It.IsAny<IsolationLevel>(),
                    It.IsAny<RepositoryCacheMode>(),
                    It.IsAny<IEventDispatcher?>(),
                    It.IsAny<IScopedNotificationPublisher?>(),
                    It.IsAny<bool?>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>()))
                .Returns(Begin);
            Provider = provider.Object;
        }

        public ICoreScopeProvider Provider { get; }

        public DbTransaction? Transaction => _transaction;

        public Action? OnCancelableNotification { get; set; }

        public void Dispose()
        {
            _transaction?.Dispose();
            _connection?.Dispose();
            _transaction = null;
            _connection = null;
        }

        private ICoreScope Begin()
        {
            _transaction.ShouldBeNull();

            _connection = new SqliteConnection(_connectionString);
            _connection.Open();
            _transaction = _connection.BeginTransaction(deferred: true);

            var completed = false;
            var scope = new Mock<ICoreScope>();
            var notifications = new Mock<IScopedNotificationPublisher>();
            notifications.Setup(n => n.PublishCancelable(It.IsAny<ICancelableNotification>()))
                .Returns(() =>
                {
                    OnCancelableNotification?.Invoke();
                    return false;
                });

            scope.Setup(s => s.Notifications).Returns(notifications.Object);
            scope.Setup(s => s.Complete()).Returns(() => completed = true);
            scope.Setup(s => s.Dispose()).Callback(() =>
            {
                if (completed)
                {
                    _transaction!.Commit();
                }

                Dispose();
            });

            return scope.Object;
        }
    }
}
