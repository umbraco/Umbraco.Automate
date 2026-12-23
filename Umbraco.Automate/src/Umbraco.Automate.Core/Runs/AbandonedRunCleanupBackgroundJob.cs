using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Runtime;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Infrastructure.HostedServices;

namespace Umbraco.Automate.Core.Runs;

/// <summary>
/// Background service that periodically runs <see cref="IAbandonedRunCleanup"/>, so runs and steps
/// left behind by a node that died don't read Running until some node restarts.
/// </summary>
internal sealed class AbandonedRunCleanupBackgroundJob : RecurringHostedServiceBase
{
    private readonly IAbandonedRunCleanup _cleanup;
    private readonly IRuntimeState _runtimeState;
    private readonly IServerRoleAccessor _serverRoleAccessor;
    private readonly IMainDom _mainDom;
    private readonly ILogger<AbandonedRunCleanupBackgroundJob> _logger;

    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(5);

    public AbandonedRunCleanupBackgroundJob(
        IAbandonedRunCleanup cleanup,
        IRuntimeState runtimeState,
        IServerRoleAccessor serverRoleAccessor,
        IMainDom mainDom,
        ILogger<AbandonedRunCleanupBackgroundJob> logger)
        : base(logger, CleanupInterval, StartupDelay, TimeProvider.System)
    {
        _cleanup = cleanup;
        _runtimeState = runtimeState;
        _serverRoleAccessor = serverRoleAccessor;
        _mainDom = mainDom;
        _logger = logger;
    }

    public override async Task PerformExecuteAsync(CancellationToken cancellationToken)
    {
        if (_runtimeState.Level != RuntimeLevel.Run)
        {
            return;
        }

        if (_serverRoleAccessor.CurrentServerRole is ServerRole.Subscriber or ServerRole.Unknown)
        {
            _logger.LogDebug(
                "Abandoned run cleanup will not run on a server with role {ServerRole}",
                _serverRoleAccessor.CurrentServerRole);
            return;
        }

        if (!_mainDom.IsMainDom)
        {
            _logger.LogDebug("Abandoned run cleanup will not run if not MainDom");
            return;
        }

        try
        {
            await _cleanup.CleanupAbandonedRunsAsync(cancellationToken);
        }
        // A cancellation from shutdown is not a failure: the base class handles it.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Failed to cleanup abandoned automation runs");
        }
    }
}
