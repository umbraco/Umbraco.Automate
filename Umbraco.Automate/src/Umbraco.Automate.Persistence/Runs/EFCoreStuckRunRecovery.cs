using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Persistence.Workflows;
using Umbraco.Cms.Core.Sync;
using static Umbraco.Automate.Persistence.Runs.InterruptedRuns;

namespace Umbraco.Automate.Persistence.Runs;

/// <summary>
/// On application startup, marks any automation runs left in <see cref="AutomationRunStatus.Running"/>
/// or <see cref="AutomationRunStatus.Pending"/> as <see cref="AutomationRunStatus.Failed"/>, and
/// terminates their WorkflowCore instances. So is a <see cref="AutomationRunStatus.Suspended"/> run
/// with a step cut short in one branch while another waited for an approval.
/// These represent workflows that were in-flight when the previous process stopped.
/// <para>
/// Terminating the instance is what makes the Failed status true. Left Runnable, the engine resumes
/// it as soon as the host starts and re-executes the interrupted step — repeating any side effect
/// that step already had (an AI call, an HTTP request, an email) behind a run the backoffice shows as
/// failed and will not let a user terminate. For the same reason this runs before the host starts
/// (see <see cref="WorkflowHostLifecycle"/>) rather than on <c>UmbracoApplicationStartedNotification</c>,
/// by which point the engine may already have picked the instance up.
/// </para>
/// <para>
/// A run whose last pass was saved and its lock released has no interrupted step to repeat, so it is
/// left for the engine to carry on. A clean shutdown leaves the runs it was executing this way. A run
/// that waits for an approval or a delay, and has no step Pending or Running, is left to go on waiting.
/// </para>
/// <para>
/// This process can already create runs while recovery is going: the outbox waits for migrations, not
/// for recovery. Those runs are left for the engine too. They are told apart by ID (see
/// <see cref="StartupRunTracker"/>) and not by start time, because a previous process that is still
/// shutting down can start a run after this one has begun.
/// </para>
/// Skipped on <see cref="ServerRole.Subscriber"/> nodes — subscribers must not mark runs
/// as failed that may still be executing elsewhere. Runs on all other roles including
/// <see cref="ServerRole.Unknown"/> (role election may not have completed at startup), so the server
/// role alone cannot tell a run this node abandoned from one another node is executing.
/// <para>
/// What can is the node heartbeat (see <see cref="IWorkflowNodeHeartbeatStore"/>). A workflow lock is
/// only held while a node is inside an execution pass, so a run that is queued, between steps or
/// waiting to retry holds none — but any node consuming workflow work will run its next pass, and such
/// a node keeps heartbeating. So if any other node is live, recovery leaves every in-flight run to it
/// except those whose instance has already ended, which no node will move on; only when no other node
/// is live does it fail them all. A node counts as live
/// when its beat counter changes within <see cref="WorkflowLockOptions.LeaseDuration"/>, which needs no
/// comparison between clocks; recovery stops waiting as soon as it sees a beat, or once every other
/// node's row has gone.
/// </para>
/// <para>
/// A node that joins while recovery is failing runs is still protected: an instance is only terminated
/// when no lease on it is held, other than a lease owned by a node recovery has just seen stop.
/// </para>
/// <para>
/// A node that dies while others stay up is caught elsewhere, when one of them takes over its lease
/// (see <see cref="EFCoreWorkflowLockStore"/>). Both follow <see cref="InterruptedRuns"/>.
/// </para>
/// </summary>
internal sealed class EFCoreStuckRunRecovery : IStuckRunRecovery
{
    private readonly IDbContextFactory<UmbracoAutomateDbContext> _dbContextFactory;
    private readonly IServerRoleAccessor _serverRoleAccessor;
    private readonly IOptions<WorkflowLockOptions> _lockOptions;
    private readonly StartupRunTracker _startupRuns;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<EFCoreStuckRunRecovery> _logger;

    public EFCoreStuckRunRecovery(
        IDbContextFactory<UmbracoAutomateDbContext> dbContextFactory,
        IServerRoleAccessor serverRoleAccessor,
        IOptions<WorkflowLockOptions> lockOptions,
        StartupRunTracker startupRuns,
        TimeProvider timeProvider,
        ILogger<EFCoreStuckRunRecovery> logger)
    {
        _dbContextFactory = dbContextFactory;
        _serverRoleAccessor = serverRoleAccessor;
        _lockOptions = lockOptions;
        _startupRuns = startupRuns;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task RecoverStuckRunsAsync(CancellationToken cancellationToken)
    {
        if (_serverRoleAccessor.CurrentServerRole is ServerRole.Subscriber)
        {
            _logger.LogDebug(
                "Stuck run recovery skipped — this node ({ServerRole}) is a subscriber",
                _serverRoleAccessor.CurrentServerRole);
            return;
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // 1. Recover stuck runs and their step runs — but only when no other node is live to carry
        //    them on (see class remarks).
        var stuckRuns = await ReadCandidateRunsAsync(db, cancellationToken);
        var stoppedNodeIds = new List<Guid>();

        if (stuckRuns.Count > 0)
        {
            var liveness = await WatchOtherNodesAsync(db, cancellationToken);
            stoppedNodeIds = liveness.StoppedNodeIds;

            if (liveness.AnyLive)
            {
                // A live node only carries on a run whose instance it can still execute. One whose
                // instance has already ended (its run update was lost in a crash) is moved on by no
                // one, so it is still recovered. A run with no instance yet is left alone: it may be
                // queued in the outbox for the live node to start. The grace period (the same one used
                // for long-gone heartbeats, which also absorbs clock skew between nodes) leaves a run
                // its live node is still finalising.
                var endedBefore = _timeProvider.GetUtcNow().UtcDateTime
                    - _lockOptions.Value.LeaseDuration * WorkflowNodeHeartbeat.StaleLeaseMultiple;
                var endedRuns = await ReadRunsWithEndedInstancesAsync(db, stuckRuns, endedBefore, cancellationToken);

                _logger.LogInformation(
                    "Leaving {Count} in-flight run(s) alone — another node is live and will continue them",
                    stuckRuns.Count - endedRuns.Count);
                stuckRuns = endedRuns;
            }
            else if (liveness.Waited)
            {
                // Runs finish while we wait, so the candidates read before it are stale: read them again.
                stuckRuns = await ReadCandidateRunsAsync(db, cancellationToken);
            }
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var stuckRunIds = stuckRuns.Select(r => r.Id).ToList();

        var recoveredSteps = 0;
        var recoveredRuns = 0;
        var terminatedInstances = 0;

        if (stuckRunIds.Count > 0)
        {
            var instanceIds = stuckRuns
                .Where(r => !string.IsNullOrEmpty(r.WorkflowInstanceId))
                .Select(r => r.WorkflowInstanceId!)
                .ToList();

            // Leases owned by a node just seen to stop are not held by anyone, so they don't count.
            (recoveredRuns, recoveredSteps, terminatedInstances) = await FailRunsAsync(
                db,
                stuckRunIds,
                instanceIds,
                stoppedNodeIds,
                now,
                _timeProvider.GetUtcNow().UtcDateTime,
                cancellationToken);
        }

        // 2. Recover orphaned step runs whose parent run already reached a terminal state
        //    but the steps were left in Running/Pending (e.g. from retries that threw before
        //    updating step status).
        var terminalRunStatuses = new[]
        {
            (int)AutomationRunStatus.Completed,
            (int)AutomationRunStatus.Failed,
            (int)AutomationRunStatus.Cancelled,
            (int)AutomationRunStatus.Rejected,
        };

        var orphanedSteps = await db.StepRuns
            .Where(sr => InterruptedStepStatuses.Contains(sr.Status)
                && db.AutomationRuns.Any(r => r.Id == sr.RunId && terminalRunStatuses.Contains(r.Status)))
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(sr => sr.Status, (int)StepRunStatus.Failed)
                    .SetProperty(sr => sr.CompletedUtc, now)
                    .SetProperty(sr => sr.Error, OrphanedStepError),
                cancellationToken);

        recoveredSteps += orphanedSteps;

        if (stoppedNodeIds.Count > 0)
        {
            // Those nodes are gone; drop their rows so the next startup does not wait on them.
            await db.WorkflowNodeHeartbeats
                .Where(h => stoppedNodeIds.Contains(h.NodeId))
                .ExecuteDeleteAsync(cancellationToken);
        }

        if (recoveredRuns > 0 || recoveredSteps > 0)
        {
            _logger.LogWarning(
                "Recovered {RunCount} stuck automation run(s), {StepCount} stuck step run(s) and terminated " +
                "{InstanceCount} workflow instance(s) from previous process",
                recoveredRuns, recoveredSteps, terminatedInstances);
        }
    }

    private async Task<List<StuckRun>> ReadCandidateRunsAsync(
        UmbracoAutomateDbContext db, CancellationToken cancellationToken)
    {
        var durableRunIds = await ReadRunsWithWaitingStepsAsync(db, cancellationToken);

        var unroutedEventRunIds = await ReadRunsWithUnroutedEventsAsync(db, cancellationToken);

        var betweenPassesRunIds = await RunsBetweenPasses(db).ToListAsync(cancellationToken);

        var candidates = await PossiblyInterruptedRuns(db)
            .Where(r => !durableRunIds.Contains(r.Id)
                && !unroutedEventRunIds.Contains(r.Id)
                && !betweenPassesRunIds.Contains(r.Id))
            .Select(r => new StuckRun(r.Id, r.WorkflowInstanceId))
            .ToListAsync(cancellationToken);

        // After the query, not in it: a run is tracked before it is saved, so every run of this process
        // that the query could see is tracked by now.
        return candidates.Where(r => !_startupRuns.IsTracked(r.Id)).ToList();
    }

    /// <summary>
    /// Reads the runs whose instance ended at least <paramref name="endedBeforeUtc"/>. A live node saves
    /// a finished instance before <c>RunFinalizer</c> updates its run, so an instance that has only just
    /// ended may belong to a run about to be finalised normally; failing it here would stick, because
    /// the finalizer leaves a run that is already terminal alone.
    /// </summary>
    private static async Task<List<StuckRun>> ReadRunsWithEndedInstancesAsync(
        UmbracoAutomateDbContext db, List<StuckRun> runs, DateTime endedBeforeUtc, CancellationToken cancellationToken)
    {
        var instanceIds = runs
            .Where(r => !string.IsNullOrEmpty(r.WorkflowInstanceId))
            .Select(r => r.WorkflowInstanceId!)
            .ToList();

        if (instanceIds.Count == 0)
        {
            return [];
        }

        var endedInstanceIds = await db.WorkflowInstances
            .Where(wi => instanceIds.Contains(wi.Id)
                && !LiveInstanceStatuses.Contains(wi.Status)
                && wi.CompleteTime != null
                && wi.CompleteTime < endedBeforeUtc)
            .Select(wi => wi.Id)
            .ToListAsync(cancellationToken);

        return runs
            .Where(r => r.WorkflowInstanceId is not null && endedInstanceIds.Contains(r.WorkflowInstanceId))
            .ToList();
    }

    /// <summary>
    /// Decides whether any other node is live by watching the heartbeat rows' beat counters for up to
    /// <see cref="WorkflowLockOptions.LeaseDuration"/>. Returns as soon as one changes (or a new node
    /// appears), or as soon as no other node is left to watch.
    /// </summary>
    private async Task<NodeLiveness> WatchOtherNodesAsync(
        UmbracoAutomateDbContext db, CancellationToken cancellationToken)
    {
        var options = _lockOptions.Value;
        var started = _timeProvider.GetUtcNow();
        var staleBefore = started.UtcDateTime - options.LeaseDuration * WorkflowNodeHeartbeat.StaleLeaseMultiple;

        var stopped = new List<Guid>();
        var watched = new Dictionary<Guid, long>();

        foreach (var heartbeat in await ReadHeartbeatsAsync(db, cancellationToken))
        {
            if (heartbeat.HeartbeatUtc < staleBefore)
            {
                stopped.Add(heartbeat.NodeId);
            }
            else
            {
                watched[heartbeat.NodeId] = heartbeat.Beat;
            }
        }

        if (watched.Count == 0)
        {
            return new NodeLiveness(false, stopped, Waited: false);
        }

        _logger.LogInformation(
            "Waiting up to {LeaseDuration} for a heartbeat from {Count} other node(s) before recovering stuck runs",
            options.LeaseDuration, watched.Count);

        var deadline = started + options.LeaseDuration;
        var pollInterval = options.RenewalInterval < TimeSpan.FromSeconds(1)
            ? options.RenewalInterval
            : TimeSpan.FromSeconds(1);

        while (true)
        {
            var remaining = deadline - _timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            await Task.Delay(remaining < pollInterval ? remaining : pollInterval, _timeProvider, cancellationToken);

            var current = await ReadHeartbeatsAsync(db, cancellationToken);

            foreach (var heartbeat in current)
            {
                var isNew = !watched.TryGetValue(heartbeat.NodeId, out var beat) && !stopped.Contains(heartbeat.NodeId);
                if (isNew || (watched.ContainsKey(heartbeat.NodeId) && beat != heartbeat.Beat))
                {
                    return new NodeLiveness(true, stopped, Waited: true);
                }
            }

            // A node that shut down cleanly removed its row: nothing left to wait for from it.
            var present = current.Select(h => h.NodeId).ToHashSet();
            foreach (var nodeId in watched.Keys.Where(id => !present.Contains(id)).ToList())
            {
                watched.Remove(nodeId);
            }

            if (watched.Count == 0)
            {
                return new NodeLiveness(false, stopped, Waited: true);
            }
        }

        stopped.AddRange(watched.Keys);
        return new NodeLiveness(false, stopped, Waited: true);
    }

    private static Task<List<WorkflowNodeHeartbeatEntity>> ReadHeartbeatsAsync(
        UmbracoAutomateDbContext db, CancellationToken cancellationToken) =>
        // AsNoTracking + a fresh query each call: every look must see new beats, not cached rows.
        db.WorkflowNodeHeartbeats.AsNoTracking().ToListAsync(cancellationToken);

    private sealed record NodeLiveness(bool AnyLive, List<Guid> StoppedNodeIds, bool Waited);

    private sealed record StuckRun(Guid Id, string? WorkflowInstanceId);
}
