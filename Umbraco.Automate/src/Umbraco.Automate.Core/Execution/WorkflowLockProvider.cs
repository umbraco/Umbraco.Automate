using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkflowCore.Interface;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// WorkflowCore <see cref="IDistributedLockProvider"/> backed by <see cref="IWorkflowLockStore"/>,
/// using a lease (owner token + expiry) so locks are held across nodes rather than in a single
/// process's memory (WorkflowCore's default <c>SingleNodeLockProvider</c>).
/// <para>
/// While the host runs it also writes this node's heartbeat (see <see cref="IWorkflowNodeHeartbeatStore"/>),
/// keyed by the same owner token its leases carry, but only while the node is eligible to consume
/// workflow work: a lease is held only during an execution pass, so startup recovery needs the
/// heartbeat to see that a run with no lease will still be picked up by a live node.
/// </para>
/// </summary>
internal sealed class WorkflowLockProvider : IDistributedLockProvider
{
    private readonly IWorkflowLockStore _store;
    private readonly IWorkflowNodeHeartbeatStore _heartbeatStore;
    private readonly IExecutionNodeEligibility _nodeEligibility;
    private readonly IOptions<WorkflowLockOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WorkflowLockProvider> _logger;
    private readonly Guid _ownerToken = Guid.NewGuid();

    // The value identifies the acquisition, so a release only forgets the one it released.
    private readonly ConcurrentDictionary<string, long> _owned = new();
    private long _acquisitions;

    private CancellationTokenSource? _renewalCts;
    private Task? _renewalLoop;
    private bool _heartbeatWritten;

    public WorkflowLockProvider(
        IWorkflowLockStore store,
        IWorkflowNodeHeartbeatStore heartbeatStore,
        IExecutionNodeEligibility nodeEligibility,
        IOptions<WorkflowLockOptions> options,
        TimeProvider timeProvider,
        ILogger<WorkflowLockProvider> logger)
    {
        _store = store;
        _heartbeatStore = heartbeatStore;
        _nodeEligibility = nodeEligibility;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<bool> AcquireLock(string Id, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var expiresUtc = now + _options.Value.LeaseDuration;

        var acquired = await _store.TryAcquireAsync(Id, _ownerToken, now, expiresUtc, cancellationToken);
        if (acquired)
        {
            _owned[Id] = Interlocked.Increment(ref _acquisitions);
        }

        return acquired;
    }

    public async Task ReleaseLock(string Id)
    {
        // Read before the row is freed: another worker may acquire the lock before the release returns,
        // and its lease must go on being renewed.
        var isOwned = _owned.TryGetValue(Id, out var acquisition);

        await _store.ReleaseAsync(Id, _ownerToken, CancellationToken.None);

        if (isOwned)
        {
            _owned.TryRemove(KeyValuePair.Create(Id, acquisition));
        }
    }

    public Task Start()
    {
        _renewalCts = new CancellationTokenSource();
        _renewalLoop = Task.Run(() => RunRenewalLoopAsync(_renewalCts.Token));
        return Task.CompletedTask;
    }

    public async Task Stop()
    {
        if (_renewalCts is null)
        {
            return;
        }

        await _renewalCts.CancelAsync();

        if (_renewalLoop is not null)
        {
            try
            {
                await _renewalLoop;
            }
            catch (OperationCanceledException)
            {
            }
        }

        // Best-effort clean release of everything this process still owns, so other nodes don't
        // wait out the full lease on a graceful shutdown.
        try
        {
            var ids = _owned.Keys.ToList();
            foreach (var id in ids)
            {
                await _store.ReleaseAsync(id, _ownerToken, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release owned workflow locks during shutdown");
        }

        _owned.Clear();

        // Likewise drop the heartbeat, so the next node to start does not wait for it to stop changing.
        await RemoveHeartbeatAsync(CancellationToken.None);

        _renewalCts.Dispose();
        _renewalCts = null;
        _renewalLoop = null;
    }

    private async Task RunRenewalLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_options.Value.RenewalInterval, _timeProvider);

        try
        {
            // Beat straight away rather than after the first interval, so a node that starts while
            // this one is coming up sees it as soon as possible.
            await WriteHeartbeatAsync(cancellationToken);

            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await RenewOwnedLocksAsync(cancellationToken);
                await WriteHeartbeatAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RenewOwnedLocksAsync(CancellationToken cancellationToken)
    {
        if (_owned.IsEmpty)
        {
            return;
        }

        try
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var expiresUtc = now + _options.Value.LeaseDuration;
            var ids = _owned.Keys.ToList();

            await _store.RenewAsync(ids, _ownerToken, expiresUtc, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to renew owned workflow locks");
        }
    }

    private async Task WriteHeartbeatAsync(CancellationToken cancellationToken)
    {
        // A node that is not consuming workflow work (a subscriber in SchedulerOnly mode, or any node
        // before role election) would not run a waiting run's next pass, so it must not look live.
        if (!_nodeEligibility.CanExecuteWorkflows())
        {
            await RemoveHeartbeatAsync(cancellationToken);
            return;
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        try
        {
            await _heartbeatStore.BeatAsync(_ownerToken, now, cancellationToken);
            _heartbeatWritten = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to write workflow node heartbeat");
            return;
        }

        // Rows left by nodes that crashed are otherwise only removed by a recovery that waits them out,
        // so while nodes stay up they pile up and make the next lone restart wait on them. A live node
        // drops them once they are as old as recovery treats as long gone.
        try
        {
            var staleBefore = now - _options.Value.LeaseDuration * WorkflowNodeHeartbeat.StaleLeaseMultiple;
            await _heartbeatStore.RemoveStaleAsync(staleBefore, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to remove stale workflow node heartbeats");
        }
    }

    private async Task RemoveHeartbeatAsync(CancellationToken cancellationToken)
    {
        if (!_heartbeatWritten)
        {
            return;
        }

        try
        {
            await _heartbeatStore.RemoveAsync(_ownerToken, cancellationToken);
            _heartbeatWritten = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to remove workflow node heartbeat");
        }
    }
}
