using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;
using static Umbraco.Automate.Persistence.Runs.InterruptedRuns;

namespace Umbraco.Automate.Persistence.Runs;

/// <summary>
/// The part of <see cref="EFCoreStuckRunRecovery"/> that is safe while nodes are running, repeated
/// so it doesn't wait for a restart. A grace period leaves alone whatever a live node is still
/// finalising.
/// <para>
/// IDs are read first and updated by ID, with the conditions checked again in the update, so no
/// update locks are held across the scan.
/// </para>
/// </summary>
internal sealed class EFCoreAbandonedRunCleanup : IAbandonedRunCleanup
{
    private const int BatchSize = 500;

    private static readonly int[] TerminalRunStatuses =
    [
        (int)AutomationRunStatus.Completed,
        (int)AutomationRunStatus.Failed,
        (int)AutomationRunStatus.Cancelled,
        (int)AutomationRunStatus.Rejected,
    ];

    private readonly IDbContextFactory<UmbracoAutomateDbContext> _dbContextFactory;
    private readonly IOptions<WorkflowLockOptions> _lockOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<EFCoreAbandonedRunCleanup> _logger;

    public EFCoreAbandonedRunCleanup(
        IDbContextFactory<UmbracoAutomateDbContext> dbContextFactory,
        IOptions<WorkflowLockOptions> lockOptions,
        TimeProvider timeProvider,
        ILogger<EFCoreAbandonedRunCleanup> logger)
    {
        _dbContextFactory = dbContextFactory;
        _lockOptions = lockOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task CleanupAbandonedRunsAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var endedBefore = now - _lockOptions.Value.LeaseDuration * WorkflowNodeHeartbeat.StaleLeaseMultiple;

        // Runs first: any step of theirs that is left over then waits out its run's own grace period.
        var (runs, stepsOfRuns) = await FailRunsWithEndedInstancesAsync(db, now, endedBefore, cancellationToken);
        var orphanedSteps = await FailOrphanedStepsAsync(db, now, endedBefore, cancellationToken);
        var steps = stepsOfRuns + orphanedSteps;

        if (runs > 0 || steps > 0)
        {
            _logger.LogWarning(
                "Failed {RunCount} abandoned automation run(s) and {StepCount} abandoned step run(s)",
                runs, steps);
        }
    }

    private static async Task<(int Runs, int Steps)> FailRunsWithEndedInstancesAsync(
        UmbracoAutomateDbContext db, DateTime now, DateTime endedBefore, CancellationToken cancellationToken)
    {
        var candidates = await db.AutomationRuns
            .Where(r => NonTerminalStatuses.Contains(r.Status)
                && db.WorkflowInstances.Any(wi => wi.Id == r.WorkflowInstanceId
                    && !LiveInstanceStatuses.Contains(wi.Status)
                    && wi.CompleteTime != null
                    && wi.CompleteTime < endedBefore))
            .Select(r => r.Id)
            .ToListAsync(cancellationToken);

        var runs = 0;
        var steps = 0;

        foreach (var batch in candidates.Chunk(BatchSize))
        {
            var runIds = await ExceptResumableAsync(db, batch.ToList(), cancellationToken);

            if (runIds.Count == 0)
            {
                continue;
            }

            // No instances to terminate: every one of these has already ended.
            var failed = await FailRunsAsync(db, runIds, [], [], now, now, cancellationToken);
            runs += failed.Runs;
            steps += failed.Steps;
        }

        return (runs, steps);
    }

    private static async Task<int> FailOrphanedStepsAsync(
        UmbracoAutomateDbContext db, DateTime now, DateTime endedBefore, CancellationToken cancellationToken)
    {
        // A cancelled run's step can still be executing, for longer than the grace period, on a node
        // that holds the lease on the run's instance. A run with no completion time is aged from its
        // start, so its steps aren't left unfinished for good.
        var orphaned = db.StepRuns
            .Where(sr => InterruptedStepStatuses.Contains(sr.Status)
                && db.AutomationRuns.Any(r => r.Id == sr.RunId
                    && TerminalRunStatuses.Contains(r.Status)
                    && (r.CompletedUtc ?? r.StartedUtc) < endedBefore
                    && !db.WorkflowLocks.Any(l => l.LockId == r.WorkflowInstanceId && l.ExpiresUtc >= now)));

        var candidates = await orphaned.Select(sr => sr.Id).ToListAsync(cancellationToken);
        var steps = 0;

        foreach (var batch in candidates.Chunk(BatchSize))
        {
            var stepIds = batch.ToList();
            steps += await orphaned
                .Where(sr => stepIds.Contains(sr.Id))
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(sr => sr.Status, (int)StepRunStatus.Failed)
                        .SetProperty(sr => sr.CompletedUtc, now)
                        .SetProperty(sr => sr.Error, OrphanedStepError),
                    cancellationToken);
        }

        return steps;
    }
}
