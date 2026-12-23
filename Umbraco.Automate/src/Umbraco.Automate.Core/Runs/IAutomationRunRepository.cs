namespace Umbraco.Automate.Core.Runs;

/// <summary>
/// Repository for automation run persistence. Internal implementation detail of <c>IAutomationService</c>.
/// </summary>
internal interface IAutomationRunRepository
{
    /// <summary>
    /// Gets a run by its unique ID, including step runs.
    /// </summary>
    Task<AutomationRun?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets only the status of a run. Lightweight status probe used on the execution
    /// hot path (per-step cancellation checks) where loading step runs would be wasteful.
    /// </summary>
    Task<AutomationRunStatus?> GetRunStatusAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets paged runs for a specific automation.
    /// </summary>
    Task<(IEnumerable<AutomationRun> Items, int Total)> GetPagedByAutomationAsync(
        Guid automationId,
        int skip = 0,
        int take = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets paged runs across all automations, newest first, optionally scoped to the given
    /// workspaces. Scoping is matched on each run's automation's <em>current</em> workspace
    /// (not the run's execution-time snapshot). Pass <c>null</c> for
    /// <paramref name="workspaceIds"/> to return runs from all workspaces.
    /// </summary>
    Task<(IReadOnlyList<AutomationRunListItem> Items, int Total)> GetPagedAsync(
        IReadOnlySet<Guid>? workspaceIds,
        int skip = 0,
        int take = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves a run (insert or update). Does not cascade to step runs.
    /// An update without a <see cref="AutomationRun.WorkflowInstanceId"/> keeps the stored one.
    /// </summary>
    Task<AutomationRun> SaveAsync(AutomationRun run, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a run's status, error and completion time, but only while its stored status is still one
    /// of <paramref name="expected"/>. The check and the write are one statement, so a copy of the run
    /// read earlier cannot overwrite a status it reached since.
    /// </summary>
    /// <returns><c>false</c> when the stored status was another one, or the run is gone. Nothing is written then.</returns>
    Task<bool> TryUpdateStatusAsync(
        AutomationRun run,
        IReadOnlyCollection<AutomationRunStatus> expected,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the WorkflowCore instance ID for a run. Scoped update — writes only that
    /// column so it cannot clobber a concurrent <see cref="RunFinalizer"/> write that
    /// may have happened between <c>StartWorkflow</c> returning and this call.
    /// </summary>
    Task SetWorkflowInstanceIdAsync(
        Guid runId,
        string workflowInstanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts a new step run. Callers know when a step run is new (the first write of a
    /// freshly-created <see cref="StepRun"/>), so this skips the existence check a blind upsert
    /// would need — a single INSERT round-trip.
    /// </summary>
    Task<StepRun> AddStepRunAsync(StepRun stepRun, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates an existing step run. Writes all columns in a single UPDATE round-trip without a
    /// preceding read; the caller is expected to hold a step run that was already inserted (or
    /// loaded from the database).
    /// </summary>
    Task<StepRun> UpdateStepRunAsync(StepRun stepRun, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the serialized output data of a single step run, or <c>null</c> when the step run
    /// no longer exists (e.g. removed by retention cleanup), does not belong to the given run,
    /// or produced no output. Lightweight single-column primary-key read used to hydrate
    /// offloaded step outputs at binding time. The <paramref name="runId"/> filter is
    /// defence-in-depth alongside the <see cref="Umbraco.Automate.Core.Execution.StepOutputHydrationCache"/>'s
    /// <c>(RunId, StepRunId)</c> cache key — <paramref name="stepRunId"/> is always
    /// server-generated, never user-derived, so this never changes observable behaviour today.
    /// </summary>
    Task<string?> GetStepRunOutputAsync(Guid stepRunId, Guid runId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the serialized trigger data of a single run, or <c>null</c> when the run no longer
    /// exists (e.g. removed by retention cleanup) or was started without trigger data.
    /// Lightweight single-column primary-key read, the trigger-output counterpart of
    /// <see cref="GetStepRunOutputAsync"/>, used to hydrate an offloaded trigger output at
    /// binding time.
    /// </summary>
    Task<string?> GetRunTriggerDataAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the recorded input and output payloads of a single step run, with its parent run's
    /// automation ID for authorization, or <c>null</c> when the step run does not exist or does not
    /// belong to <paramref name="runId"/>. A projection of only the columns needed, so the backoffice
    /// can load one step's payloads on demand without materialising the whole run.
    /// </summary>
    Task<StoredStepRunData?> GetStepRunDataAsync(Guid runId, Guid stepRunId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the recorded trigger payload of a run, with its automation ID for authorization,
    /// or <c>null</c> when the run does not exist.
    /// </summary>
    Task<StoredRunTriggerData?> GetTriggerDataAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes all runs for an automation (cascade deletes step runs).
    /// </summary>
    Task<int> DeleteByAutomationAsync(Guid automationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes all completed runs older than the specified threshold (cascade deletes step runs).
    /// Running or pending runs are never deleted.
    /// </summary>
    /// <returns>The number of runs deleted.</returns>
    Task<int> DeleteRunsOlderThanAsync(DateTime threshold, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes excess completed runs per automation, keeping only the most recent N runs.
    /// Running or pending runs are never deleted.
    /// </summary>
    /// <returns>The number of runs deleted.</returns>
    Task<int> DeleteExcessRunsAsync(int maxRunsPerAutomation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the status of the most recent terminal run before the specified run for the same automation.
    /// </summary>
    Task<AutomationRunStatus?> GetPreviousTerminalRunStatusAsync(
        Guid automationId,
        Guid currentRunId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the most recent terminal run statuses for an automation, newest first, capped at
    /// <paramref name="windowSize"/> and only including runs that started after <paramref name="since"/>.
    /// Used by the circuit breaker to derive consecutive-failure count and error rate without a
    /// persisted counter; <paramref name="since"/> is the per-automation window floor that
    /// advances on re-enable / re-publish so stale failures don't re-trip the breaker. Runs that
    /// failed because their server stopped are left out, and don't use up the window.
    /// </summary>
    Task<IReadOnlyList<AutomationRunStatus>> GetRecentTerminalStatusesAsync(
        Guid automationId,
        int windowSize,
        DateTime since,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets step runs matching the given action alias and status, along with their parent runs.
    /// </summary>
    Task<IReadOnlyList<(AutomationRun Run, StepRun StepRun)>> GetStepRunsByActionAndStatusAsync(
        string actionAlias,
        StepRunStatus status,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets run counts grouped by status, scoped to the given workspaces (matched on each run's
    /// automation's current workspace). Pass <c>null</c> for <paramref name="workspaceIds"/> to
    /// count across all workspaces.
    /// </summary>
    Task<Dictionary<AutomationRunStatus, int>> GetRunCountsByStatusAsync(
        IReadOnlySet<Guid>? workspaceIds = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets run counts grouped by automation, scoped to the given workspaces (matched on each run's
    /// automation's current workspace). Pass <c>null</c> for <paramref name="workspaceIds"/> to
    /// count across all workspaces.
    /// </summary>
    Task<IReadOnlyList<AutomationRunCount>> GetRunCountsByAutomationAsync(
        IReadOnlySet<Guid>? workspaceIds = null,
        DateTime? from = null,
        DateTime? to = null,
        int take = 10,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets each automation version that a run in one of the given statuses uses, once. The version is
    /// the one of the run's workflow instance, or the run's own when it has no instance.
    /// </summary>
    Task<IReadOnlyCollection<(Guid AutomationId, int Version)>> GetRunVersionReferencesByStatusAsync(
        IReadOnlyCollection<AutomationRunStatus> statuses,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the number of runs started since the specified time for an automation.
    /// </summary>
    Task<int> GetRecentRunCountAsync(
        Guid automationId,
        DateTime since,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the number of currently running or pending runs for an automation.
    /// </summary>
    Task<int> GetConcurrentRunCountAsync(
        Guid automationId,
        CancellationToken cancellationToken = default);
}
