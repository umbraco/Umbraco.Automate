using Umbraco.Automate.Core.Notifications;
using Umbraco.Automate.Core.Persistence.Scoping;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Scoping;

namespace Umbraco.Automate.Core.Connections;

/// <summary>
/// Default implementation of <see cref="IConnectionService"/>.
/// Publishes lifecycle notifications and delegates to the repository.
/// </summary>
internal sealed class ConnectionService : IConnectionService
{
    private const string EntityTypeName = "Connection";

    private readonly IConnectionRepository _connectionRepository;
    private readonly ConnectionTypeCollection _connectionTypeCollection;
    private readonly IEntityVersionService _versionService;
    private readonly ICoreScopeProvider _scopeProvider;
    private readonly IAmbientWriteLock _writeLock;
    private readonly IEventMessagesFactory _eventMessagesFactory;
    private readonly IReadOnlyList<IConnectionSettingsSaveHandler> _settingsSaveHandlers;

    public ConnectionService(
        IConnectionRepository connectionRepository,
        ConnectionTypeCollection connectionTypeCollection,
        IEntityVersionService versionService,
        ICoreScopeProvider scopeProvider,
        IAmbientWriteLock writeLock,
        IEventMessagesFactory eventMessagesFactory,
        IEnumerable<IConnectionSettingsSaveHandler> settingsSaveHandlers)
    {
        _connectionRepository = connectionRepository;
        _connectionTypeCollection = connectionTypeCollection;
        _versionService = versionService;
        _scopeProvider = scopeProvider;
        _writeLock = writeLock;
        _eventMessagesFactory = eventMessagesFactory;
        _settingsSaveHandlers = settingsSaveHandlers.ToList();
    }

    public Task<Connection?> GetConnectionAsync(Guid id, CancellationToken cancellationToken = default)
        => _connectionRepository.GetAsync(id, cancellationToken);

    public Task<Connection?> GetConnectionByAliasAsync(string alias, CancellationToken cancellationToken = default)
        => _connectionRepository.GetByAliasAsync(alias, cancellationToken);

    public Task<IEnumerable<Connection>> GetAllConnectionsAsync(CancellationToken cancellationToken = default)
        => _connectionRepository.GetAllAsync(cancellationToken);

    public Task<(IEnumerable<Connection> Items, int Total)> GetConnectionsPagedAsync(
        string? filter = null,
        int skip = 0,
        int take = 100,
        CancellationToken cancellationToken = default)
        => _connectionRepository.GetPagedAsync(filter, skip, take, cancellationToken);

    public async Task<Connection> CreateConnectionAsync(Connection connection, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        if (connection.Id == Guid.Empty)
        {
            connection.Id = Guid.NewGuid();
        }

        using ICoreScope scope = _scopeProvider.CreateCoreScope();
        _writeLock.Acquire();

        await PrepareSettingsAsync(connection, persistedSettings: null, isRollback: false, cancellationToken);

        var eventMessages = _eventMessagesFactory.Get();

        var savingNotification = new ConnectionSavingNotification(connection, eventMessages);
        if (scope.Notifications.PublishCancelable(savingNotification))
        {
            throw new OperationCanceledException("Connection creation was cancelled by a notification handler.");
        }

        var saved = await _connectionRepository.SaveAsync(connection, userId, cancellationToken);

        await _versionService.SaveVersionAsync(saved, userId, "Created", cancellationToken);

        scope.Notifications.Publish(new ConnectionSavedNotification(saved, eventMessages));
        scope.Complete();

        return saved;
    }

    public Task<Connection> UpdateConnectionAsync(Connection connection, Guid? userId = null, CancellationToken cancellationToken = default)
        => UpdateConnectionAsync(connection, userId, isRollback: false, cancellationToken);

    private async Task<Connection> UpdateConnectionAsync(Connection connection, Guid? userId, bool isRollback, CancellationToken cancellationToken)
    {
        using ICoreScope scope = _scopeProvider.CreateCoreScope();
        _writeLock.Acquire();

        // Callers usually mutate the instance they loaded, so re-read what is actually persisted.
        var persisted = _settingsSaveHandlers.Count > 0
            ? await _connectionRepository.GetAsync(connection.Id, cancellationToken)
            : null;
        await PrepareSettingsAsync(connection, persisted?.Settings, isRollback, cancellationToken);

        var eventMessages = _eventMessagesFactory.Get();

        var savingNotification = new ConnectionSavingNotification(connection, eventMessages);
        if (scope.Notifications.PublishCancelable(savingNotification))
        {
            throw new OperationCanceledException("Connection update was cancelled by a notification handler.");
        }

        var saved = await _connectionRepository.SaveAsync(connection, userId, cancellationToken);

        await _versionService.SaveVersionAsync(saved, userId, cancellationToken: cancellationToken);

        scope.Notifications.Publish(new ConnectionSavedNotification(saved, eventMessages));
        scope.Complete();

        return saved;
    }

    public async Task<bool> DeleteConnectionAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using ICoreScope scope = _scopeProvider.CreateCoreScope();
        _writeLock.Acquire();

        var connection = await _connectionRepository.GetAsync(id, cancellationToken);
        if (connection is null)
        {
            return false;
        }

        var eventMessages = _eventMessagesFactory.Get();

        var deletingNotification = new ConnectionDeletingNotification(connection, eventMessages);
        if (scope.Notifications.PublishCancelable(deletingNotification))
        {
            throw new OperationCanceledException("Connection deletion was cancelled by a notification handler.");
        }

        await _versionService.DeleteVersionsAsync(id, EntityTypeName, cancellationToken);

        var deleted = await _connectionRepository.DeleteAsync(id, cancellationToken);

        if (deleted)
        {
            scope.Notifications.Publish(new ConnectionDeletedNotification(connection, eventMessages));
        }

        scope.Complete();
        return deleted;
    }

    public async Task<Connection> RollbackConnectionAsync(
        Guid connectionId,
        int targetVersion,
        Guid? userId = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await _versionService.GetVersionSnapshotAsync<Connection>(
            connectionId, targetVersion, cancellationToken)
            ?? throw new InvalidOperationException($"Version {targetVersion} not found for connection '{connectionId}'.");

        var current = await _connectionRepository.GetAsync(connectionId, cancellationToken)
            ?? throw new InvalidOperationException($"Connection '{connectionId}' not found.");

        current.Alias = snapshot.Alias;
        current.Name = snapshot.Name;
        current.Type = snapshot.Type;
        current.Settings = snapshot.Settings;

        return await UpdateConnectionAsync(current, userId, isRollback: true, cancellationToken);
    }

    /// <summary>
    /// Runs every registered <see cref="IConnectionSettingsSaveHandler"/> against the connection about
    /// to be saved. Handlers may rewrite its settings, or throw <see cref="ConnectionSettingsValidationException"/>.
    /// </summary>
    private async Task PrepareSettingsAsync(
        Connection connection,
        IReadOnlyDictionary<string, object?>? persistedSettings,
        bool isRollback,
        CancellationToken cancellationToken)
    {
        if (_settingsSaveHandlers.Count == 0)
        {
            return;
        }

        var connectionType = _connectionTypeCollection.GetByAlias(connection.Type);
        if (connectionType is null)
        {
            return;
        }

        var context = new ConnectionSettingsSaveContext(
            connection,
            connectionType,
            persistedSettings,
            isRollback,
            _connectionRepository.GetAllAsync);

        foreach (var handler in _settingsSaveHandlers)
        {
            await handler.PrepareSettingsAsync(context, cancellationToken);
        }
    }

    public async Task<ConfiguredConnection?> GetConfiguredConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        var connection = await _connectionRepository.GetAsync(connectionId, cancellationToken);
        if (connection is null)
        {
            return null;
        }

        var connectionType = _connectionTypeCollection.GetByAlias(connection.Type);
        if (connectionType is null)
        {
            return null;
        }

        var resolvedSettings = connectionType.ResolveSettings(connection.Settings);
        return new ConfiguredConnection(connection, connectionType, resolvedSettings);
    }

    public async Task<ConnectionValidationResult?> TestConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        var connection = await _connectionRepository.GetAsync(connectionId, cancellationToken);
        if (connection is null)
        {
            return null;
        }

        var connectionType = _connectionTypeCollection.GetByAlias(connection.Type);
        if (connectionType is null)
        {
            return ConnectionValidationResult.Failure(
                $"Connection type '{connection.Type}' is not registered. The provider package may be missing.");
        }

        object? resolvedSettings;
        try
        {
            resolvedSettings = connectionType.ResolveSettings(connection.Settings);
        }
        catch (Exception ex)
        {
            return ConnectionValidationResult.Failure(
                "Connection settings could not be resolved.",
                [ex.Message]);
        }

        try
        {
            return await connectionType.ValidateAsync(resolvedSettings, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ConnectionValidationResult.Failure(
                "The connectivity check threw an unexpected error.",
                [ex.Message]);
        }
    }

    public async Task<IReadOnlyList<ConfiguredConnection>> GetConfiguredConnectionsByIdsAsync(IReadOnlyCollection<Guid> connectionIds, CancellationToken cancellationToken = default)
    {
        var connections = await _connectionRepository.GetByIdsAsync(connectionIds, cancellationToken);

        var result = new List<ConfiguredConnection>();
        foreach (var connection in connections)
        {
            var connectionType = _connectionTypeCollection.GetByAlias(connection.Type);
            if (connectionType is null)
            {
                continue;
            }

            var resolvedSettings = connectionType.ResolveSettings(connection.Settings);
            result.Add(new ConfiguredConnection(connection, connectionType, resolvedSettings));
        }

        return result;
    }
}
