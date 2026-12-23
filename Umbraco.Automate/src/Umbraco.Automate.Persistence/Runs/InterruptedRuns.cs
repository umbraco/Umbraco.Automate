using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Persistence.Outbox;
using WorkflowCore.Models;

namespace Umbraco.Automate.Persistence.Runs;

/// <summary>
/// What counts as a run whose execution was interrupted, and how such a run is failed. Shared so
/// that startup recovery, the hourly clean-up and a lease takeover cannot come to disagree about either.
/// <para>
/// A run with a step left Pending or Running is failed, also when another branch of it waits for an
/// approval or a delay: resuming it would run that step again and repeat its side effects (#824).
/// </para>
/// </summary>
internal static class InterruptedRuns
{
    /// <summary>How many runs or steps to fail at a time, so no transaction or statement gets too large.</summary>
    public const int BatchSize = 500;

    public const string OrphanedStepError = "Recovered after application restart — parent run already completed";

    public static readonly int[] NonTerminalStatuses =
    [
        (int)AutomationRunStatus.Running,
        (int)AutomationRunStatus.Pending,
    ];

    private static readonly int[] UnfinishedStatuses =
        [.. NonTerminalStatuses, (int)AutomationRunStatus.Suspended];

    /// <summary>
    /// The statuses of a step that counts as cut short. A step can also be left Running because its
    /// result couldn't be saved, and then ran again: its row stays Running until the run ends, and
    /// counts as cut short all the same.
    /// </summary>
    public static readonly int[] InterruptedStepStatuses =
    [
        (int)StepRunStatus.Pending,
        (int)StepRunStatus.Running,
    ];

    public static readonly int[] LiveInstanceStatuses =
    [
        (int)WorkflowStatus.Runnable,
        (int)WorkflowStatus.Suspended,
    ];

    private static readonly int[] WaitingStepStatuses =
    [
        (int)StepRunStatus.Sleeping,
        (int)StepRunStatus.WaitingForInput,
    ];

    /// <summary>
    /// The runs that can turn out to be interrupted: those Running or Pending, and those Suspended with a
    /// step left Pending or Running. A run is Suspended while one of its branches waits for an approval,
    /// and a step in another branch can be running then. When its workflow is suspended too, a user or a
    /// failed step suspended the run, and it stays as it is until someone resumes it.
    /// </summary>
    public static IQueryable<AutomationRunEntity> PossiblyInterruptedRuns(UmbracoAutomateDbContext db) =>
        db.AutomationRuns.Where(r => NonTerminalStatuses.Contains(r.Status)
            || (r.Status == (int)AutomationRunStatus.Suspended
                && db.StepRuns.Any(sr => sr.RunId == r.Id && InterruptedStepStatuses.Contains(sr.Status))
                && !db.WorkflowInstances.Any(wi => wi.Id == r.WorkflowInstanceId
                    && wi.Status == (int)WorkflowStatus.Suspended)));

    /// <summary>
    /// Reads the runs that only have to wait: a step is in a durable status (Sleeping, WaitingForInput),
    /// which WorkflowCore resumes naturally via its persistence mechanism, and none counts as cut short.
    /// </summary>
    public static IQueryable<Guid> RunsWithWaitingSteps(UmbracoAutomateDbContext db) =>
        db.StepRuns
            .Where(sr => WaitingStepStatuses.Contains(sr.Status)
                && !db.StepRuns.Any(other => other.RunId == sr.RunId && InterruptedStepStatuses.Contains(other.Status)))
            .Select(sr => sr.RunId);

    /// <summary>Reads <see cref="RunsWithWaitingSteps"/> across all runs.</summary>
    public static Task<List<Guid>> ReadRunsWithWaitingStepsAsync(
        UmbracoAutomateDbContext db, CancellationToken cancellationToken) =>
        RunsWithWaitingSteps(db).Distinct().ToListAsync(cancellationToken);

    /// <summary>
    /// The runs whose instance holds an event the engine has delivered to a step but no step has
    /// acted on yet, such as an approval decision whose step saved it and moved the run back to Running
    /// before the process stopped (#467). Such a run has no step waiting, yet it is not stuck: the
    /// engine re-runs the step with the event, and the step routes by the decision it recorded.
    /// </summary>
    /// <remarks>
    /// The signal is WorkflowCore's own pointer state. <c>EventConsumer.SeedSubscription</c> sets
    /// <c>EventPublished</c> and <c>Active</c> on the waiting pointer and persists the instance as
    /// runnable before the step runs; only the persist after the step sets <c>EndTime</c>. So an active,
    /// published, unended pointer on a Runnable instance is exactly that window. The event subscription
    /// is no signal: SeedSubscription ends it before the step runs, so it is already gone in the window,
    /// while one still open only means the decision has not arrived. An instance that is not Runnable is
    /// never executed, so its run is still recovered. So is a run with a step left Pending or Running:
    /// re-running its instance would repeat that interrupted step's side effects.
    /// </remarks>
    public static IQueryable<Guid> RunsWithUnroutedEvents(UmbracoAutomateDbContext db)
    {
        return db.AutomationRuns
            .Where(r => NonTerminalStatuses.Contains(r.Status)
                && db.WorkflowInstances.Any(wi => wi.Id == r.WorkflowInstanceId
                    && wi.Status == (int)WorkflowStatus.Runnable)
                && db.WorkflowExecutionPointers.Any(p => p.WorkflowInstanceId == r.WorkflowInstanceId
                    && p.Active
                    && p.EventPublished
                    && p.EndTime == null)
                && !db.StepRuns.Any(sr => sr.RunId == r.Id && InterruptedStepStatuses.Contains(sr.Status)))
            .Select(r => r.Id);
    }

    /// <summary>Reads <see cref="RunsWithUnroutedEvents"/> across all runs.</summary>
    public static Task<List<Guid>> ReadRunsWithUnroutedEventsAsync(
        UmbracoAutomateDbContext db, CancellationToken cancellationToken) =>
        RunsWithUnroutedEvents(db).ToListAsync(cancellationToken);

    /// <summary>
    /// The runs that are between two steps: their last pass was saved and its lock released, as on a
    /// clean shutdown, no step was cut short, and a next pass is scheduled.
    /// </summary>
    public static IQueryable<Guid> RunsBetweenPasses(UmbracoAutomateDbContext db) =>
        db.AutomationRuns
            .Where(r => NonTerminalStatuses.Contains(r.Status)
                && db.WorkflowInstances.Any(wi => wi.Id == r.WorkflowInstanceId
                    && wi.Status == (int)WorkflowStatus.Runnable
                    && wi.NextExecution != null)
                && db.WorkflowLocks.Any(l => l.LockId == r.WorkflowInstanceId
                    && l.ExpiresUtc == DateTime.MinValue)
                && !db.StepRuns.Any(sr => sr.RunId == r.Id && InterruptedStepStatuses.Contains(sr.Status)))
            .Select(r => r.Id);

    /// <summary>
    /// Drops the runs that can still resume: those with a waiting step or an unrouted event, and no step
    /// cut short. Only the given runs are looked at.
    /// </summary>
    public static async Task<List<Guid>> ExceptResumableAsync(
        UmbracoAutomateDbContext db, List<Guid> runIds, CancellationToken cancellationToken)
    {
        var waitingRunIds = await RunsWithWaitingSteps(db)
            .Where(id => runIds.Contains(id))
            .ToListAsync(cancellationToken);
        var unroutedEventRunIds = await RunsWithUnroutedEvents(db)
            .Where(id => runIds.Contains(id))
            .ToListAsync(cancellationToken);

        return runIds.Except(waitingRunIds).Except(unroutedEventRunIds).ToList();
    }

    /// <summary>
    /// Fails the run of a workflow instance whose node stopped partway through a pass, unless the
    /// run can still resume or is no longer in flight. A Suspended instance was saved after its pass, so
    /// no step was interrupted; resuming its run is often what takes the lease over.
    /// </summary>
    /// <param name="db">The context, inside the transaction that takes the lease over.</param>
    /// <param name="instanceId">The workflow instance ID, which is the lock ID.</param>
    /// <param name="ownerToken">The node taking over, whose new lease on the instance doesn't protect it.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The failed run's ID, or <c>null</c> when no run was failed.</returns>
    public static async Task<Guid?> FailAbandonedRunAsync(
        UmbracoAutomateDbContext db,
        string instanceId,
        Guid ownerToken,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        // Most lock IDs that get this far have no run at all, so look for one before the wider reads.
        var runIds = await PossiblyInterruptedRuns(db)
            .Where(r => r.WorkflowInstanceId == instanceId
                && !db.WorkflowInstances.Any(wi => wi.Id == instanceId && wi.Status == (int)WorkflowStatus.Suspended))
            .Select(r => r.Id)
            .ToListAsync(cancellationToken);

        if (runIds.Count == 0)
        {
            return null;
        }

        // Narrowed to these runs: this transaction holds the lock row, so it must not scan the step runs.
        runIds = await ExceptResumableAsync(db, runIds, cancellationToken);

        if (runIds.Count == 0)
        {
            return null;
        }

        var (failedRuns, _, _) = await FailRunsAsync(
            db, runIds, [instanceId], [ownerToken], nowUtc, nowUtc, cancellationToken);

        return failedRuns > 0 ? runIds[0] : null;
    }

    /// <summary>
    /// Terminates the workflow instances of interrupted runs, then fails the runs and their unfinished
    /// steps, cancels their waiting steps, and queues an <see cref="InterruptedRunMessage"/> for each run
    /// this call failed. A run and its message are stored in one transaction: the caller's when it has
    /// one, as a lease takeover does, else one per <see cref="BatchSize"/> runs.
    /// </summary>
    /// <param name="db">The context.</param>
    /// <param name="runIds">The runs to fail.</param>
    /// <param name="instanceIds">The workflow instances of those runs.</param>
    /// <param name="ignoredLeaseOwners">Owners whose leases don't protect an instance.</param>
    /// <param name="completedUtc">When the runs, steps and instances are recorded as ended.</param>
    /// <param name="leaseNowUtc">The time a lease must have expired by to count as free.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    public static async Task<(int Runs, int Steps, int Instances)> FailRunsAsync(
        UmbracoAutomateDbContext db,
        List<Guid> runIds,
        List<string> instanceIds,
        List<Guid> ignoredLeaseOwners,
        DateTime completedUtc,
        DateTime leaseNowUtc,
        CancellationToken cancellationToken)
    {
        // Terminate the engine instances first, and outside the transactions below: if a later update
        // fails, the worst case is an unfinished run over a stopped instance — which the hourly
        // clean-up or the next startup recovers while its step still counts as cut short — rather than
        // a Failed run whose instance the engine is about to resume. Held back until the runs are failed,
        // a termination would leave the instance looking runnable to a node that joins meanwhile.
        var terminatedInstances = 0;

        if (instanceIds.Count > 0)
        {
            // Checked in the statement itself: a node that joined after the liveness check and
            // took the lease must not have its instance terminated mid-pass — it would persist its
            // in-memory copy as Runnable behind a Failed run.
            //
            // Status is a real column for both instance schema versions, and it is what the
            // poller and WorkflowDefinitionRecovery filter on, so updating it is enough to stop
            // the engine. Execution pointers are left as they are, mirroring WorkflowCore's own
            // terminate.
            terminatedInstances = await db.WorkflowInstances
                .Where(wi => instanceIds.Contains(wi.Id)
                    && LiveInstanceStatuses.Contains(wi.Status)
                    && !db.WorkflowLocks.Any(l => l.LockId == wi.Id
                        && l.ExpiresUtc >= leaseNowUtc
                        && !ignoredLeaseOwners.Contains(l.OwnerToken)))
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(wi => wi.Status, (int)WorkflowStatus.Terminated)
                        .SetProperty(wi => wi.CompleteTime, completedUtc)
                        .SetProperty(wi => wi.NextExecution, (long?)null),
                    cancellationToken);
        }

        if (db.Database.CurrentTransaction is not null)
        {
            var (runs, steps) = await FailRunsAndQueueMessagesAsync(db, runIds, completedUtc, cancellationToken);
            return (runs, steps, terminatedInstances);
        }

        var failedRuns = 0;
        var failedSteps = 0;

        foreach (var batch in runIds.Chunk(BatchSize))
        {
            // SQL Server retries on failure, which EF only allows for a transaction run by its strategy.
            var (runs, steps) = await db.Database.CreateExecutionStrategy().ExecuteAsync(
                async ct =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(ct);
                    var failed = await FailRunsAndQueueMessagesAsync(db, batch.ToList(), completedUtc, ct);
                    await transaction.CommitAsync(ct);

                    return failed;
                },
                cancellationToken);
            failedRuns += runs;
            failedSteps += steps;
        }

        return (failedRuns, failedSteps, terminatedInstances);
    }

    private static async Task<(int Runs, int Steps)> FailRunsAndQueueMessagesAsync(
        UmbracoAutomateDbContext db,
        List<Guid> runIds,
        DateTime completedUtc,
        CancellationToken cancellationToken)
    {
        // The run and step updates re-check status and instance state so they only touch runs that
        // are still in flight and whose instance is no longer live: a run that finished meanwhile,
        // or whose instance was skipped above because a node just leased it, is left alone. That the
        // instance has ended is enough for a Suspended run: no pass will move it on any more.
        var endedRuns = db.AutomationRuns
            .Where(r => UnfinishedStatuses.Contains(r.Status)
                && (r.WorkflowInstanceId == null
                    || !db.WorkflowInstances.Any(wi => wi.Id == r.WorkflowInstanceId
                        && LiveInstanceStatuses.Contains(wi.Status))));

        var failedSteps = await EndStepsAsync(
            InterruptedStepStatuses, StepRunStatus.Failed, AutomationRun.InterruptedError);

        // Nobody can answer a waiting approval any more, so it must leave the pending approvals list.
        await EndStepsAsync(
            [(int)StepRunStatus.WaitingForInput], StepRunStatus.Cancelled, StepRun.AwaitingInputWhenRunEndedError);
        await EndStepsAsync(
            [(int)StepRunStatus.Sleeping], StepRunStatus.Cancelled, StepRun.SleepingWhenRunEndedError);

        // One run per statement: an update only returns a count, and another server may be failing the
        // same runs, so this is what tells which of them were failed here. Always in ID order, so two
        // servers doing this at once wait for each other instead of deadlocking.
        var failedRunIds = new List<Guid>();

        foreach (var runId in runIds.Order())
        {
            var updated = await endedRuns
                .Where(r => r.Id == runId)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(r => r.Status, (int)AutomationRunStatus.Failed)
                        .SetProperty(r => r.CompletedUtc, completedUtc)
                        .SetProperty(r => r.Error, AutomationRun.InterruptedError),
                    cancellationToken);

            if (updated > 0)
            {
                failedRunIds.Add(runId);
            }
        }

        await QueueMessagesAsync(db, failedRunIds, cancellationToken);

        return (failedRunIds.Count, failedSteps);

        Task<int> EndStepsAsync(int[] from, StepRunStatus to, string error) => db.StepRuns
            .Where(sr => runIds.Contains(sr.RunId)
                && from.Contains(sr.Status)
                && endedRuns.Any(r => r.Id == sr.RunId))
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(sr => sr.Status, (int)to)
                    .SetProperty(sr => sr.CompletedUtc, completedUtc)
                    .SetProperty(sr => sr.Error, error),
                cancellationToken);
    }

    /// <summary>
    /// Stores the messages straight in the outbox table rather than through <see cref="IOutbox"/>,
    /// which writes on a connection of its own and refuses messages when the outbox is over its limit.
    /// </summary>
    private static async Task QueueMessagesAsync(
        UmbracoAutomateDbContext db, List<Guid> runIds, CancellationToken cancellationToken)
    {
        if (runIds.Count == 0)
        {
            return;
        }

        // An attempt that was rolled back and is now retried leaves its messages tracked.
        db.ChangeTracker.Clear();

        db.OutboxMessages.AddRange(runIds.Select(runId => new OutboxMessageEntity
        {
            Topic = InterruptedRunMessage.TopicName,
            Body = JsonSerializer.Serialize(new InterruptedRunMessage { RunId = runId }, JsonOptions.Default),
            IdempotencyKey = runId.ToString(),
            CreatedUtc = DateTime.UtcNow,
            Status = (int)MessageStatus.Pending,
        }));

        await db.SaveChangesAsync(cancellationToken);
    }
}
