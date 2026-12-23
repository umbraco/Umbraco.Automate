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
/// <para>
/// A released lease tells the next node that the pass was saved and it is safe to carry on. So on
/// shutdown the lease of a pass that is still going is expired instead of released.
/// </para>
/// </summary>
internal sealed class WorkflowLockProvider : IDistributedLockProvider
{
    // What WorkflowCore puts before an event's ID to lock the event.
    private const string EventLockPrefix = "evt:";

    private static readonly TimeSpan ReleasePollInterval = TimeSpan.FromMilliseconds(100);

    private readonly IWorkflowLockStore _store;
    private readonly IWorkflowNodeHeartbeatStore _heartbeatStore;
    private readonly IExecutionNodeEligibility _nodeEligibility;
    private readonly IOptions<WorkflowLockOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly WorkflowEngineShutdown _shutdown;
    private readonly ILogger<WorkflowLockProvider> _logger;
    private readonly Guid _ownerToken = Guid.NewGuid();

    private readonly ConcurrentDictionary<string, HeldLock> _owned = new();
    private long _acquisitions;
    private int _acquiring;
    private long _lastReleased;

    // Kept after the stop: a step that ignores its cancellation can end, and release its lock, later.
    private readonly ConcurrentDictionary<string, byte> _abandoned = new();

    private CancellationTokenSource? _renewalCts;
    private Task? _renewalLoop;
    private bool _heartbeatWritten;

    public WorkflowLockProvider(
        IWorkflowLockStore store,
        IWorkflowNodeHeartbeatStore heartbeatStore,
        IExecutionNodeEligibility nodeEligibility,
        IOptions<WorkflowLockOptions> options,
        TimeProvider timeProvider,
        WorkflowEngineShutdown shutdown,
        ILogger<WorkflowLockProvider> logger)
    {
        _store = store;
        _heartbeatStore = heartbeatStore;
        _nodeEligibility = nodeEligibility;
        _options = options;
        _timeProvider = timeProvider;
        _shutdown = shutdown;
        _logger = logger;
    }

    public async Task<bool> AcquireLock(string Id, CancellationToken cancellationToken)
    {
        // Counted before the check, so a shutdown either refuses this one or waits for it.
        Interlocked.Increment(ref _acquiring);
        try
        {
            // Refused as if another node held it, so no pass or poll starts any more. Not for an event:
            // a pass that is finishing locks the events its step now waits for, and would lose them.
            if (_shutdown.HasBegun && !Id.StartsWith(EventLockPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var expiresUtc = now + _options.Value.LeaseDuration;

            var acquired = await _store.TryAcquireAsync(Id, _ownerToken, now, expiresUtc, cancellationToken);
            if (acquired)
            {
                _owned[Id] = new HeldLock(Interlocked.Increment(ref _acquisitions));
            }

            return acquired;
        }
        finally
        {
            Interlocked.Decrement(ref _acquiring);
        }
    }

    public async Task ReleaseLock(string Id)
    {
        if (_abandoned.ContainsKey(Id))
        {
            return;
        }

        // Read before the row is freed: another worker may acquire the lock before the release returns,
        // and its lease must go on being renewed.
        var isOwned = _owned.TryGetValue(Id, out var held);

        try
        {
            await _store.ReleaseAsync(Id, _ownerToken, CancellationToken.None);
        }
        catch when (isOwned)
        {
            _owned.TryUpdate(Id, held with { ReleaseFailed = true }, held);
            throw;
        }

        if (isOwned)
        {
            Interlocked.Exchange(ref _lastReleased, _timeProvider.GetTimestamp());
            _owned.TryRemove(KeyValuePair.Create(Id, held));
        }
    }

    /// <summary>
    /// Waits until no execution pass on this node holds a lock, so every pass has been saved. Returns
    /// at once when none has held one for a moment.
    /// </summary>
    /// <returns><c>false</c> if one still held a lock when the time was up.</returns>
    public async Task<bool> WaitForLocksReleasedAsync(TimeSpan timeout)
    {
        var started = _timeProvider.GetTimestamp();

        // Not as soon as the last lock is released: after that a pass still queues the run's next one
        // and looks for events its step already missed.
        while (!HoldsNoLocks()
            || _timeProvider.GetElapsedTime(Interlocked.Read(ref _lastReleased)) < ReleasePollInterval)
        {
            if (_timeProvider.GetElapsedTime(started) >= timeout)
            {
                return HoldsNoLocks();
            }

            await Task.Delay(ReleasePollInterval, _timeProvider);
        }

        return true;
    }

    // The count first: an acquisition is in _owned before it stops being counted.
    private bool HoldsNoLocks() =>
        Interlocked.CompareExchange(ref _acquiring, 0, 0) == 0 && _owned.Values.All(held => held.ReleaseFailed);

    /// <summary>
    /// Gives up the locks this node holds without releasing them: their passes won't be saved, so the
    /// next node must not carry on from where they started. <see cref="Stop"/> then expires them.
    /// </summary>
    public void AbandonHeldLocks()
    {
        foreach (var id in _owned.Keys)
        {
            // In this order, so a release at the same moment finds it in one or the other.
            _abandoned[id] = 0;
            _owned.TryRemove(id, out _);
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

        // The engine has cancelled its passes by now, so whatever is still held belongs to one that
        // won't be saved, or one whose release failed and whose save may have failed with it.
        AbandonHeldLocks();

        // Best effort, so other nodes don't wait out the full lease.
        try
        {
            await _store.RenewAsync(
                _abandoned.Keys.ToList(), _ownerToken, _timeProvider.GetUtcNow().UtcDateTime, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to expire abandoned workflow locks during shutdown");
        }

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
        // One that is shutting down does until it has stopped: a node starting meanwhile would
        // otherwise fail the runs this one is about to hand over.
        var isHandingOver = _shutdown.HasBegun && _heartbeatWritten;
        if (!isHandingOver && !_nodeEligibility.CanExecuteWorkflows())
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

    /// <param name="Acquisition">Identifies the acquisition, so a release only forgets the one it released.</param>
    /// <param name="ReleaseFailed">Whether its pass has ended but the lock could not be released.</param>
    private readonly record struct HeldLock(long Acquisition, bool ReleaseFailed = false);
}
