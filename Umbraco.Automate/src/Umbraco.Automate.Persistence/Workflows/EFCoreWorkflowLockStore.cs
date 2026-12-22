using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Persistence.Scoping;
using Umbraco.Automate.Persistence.Runs;

namespace Umbraco.Automate.Persistence.Workflows;

/// <summary>
/// EF Core implementation of <see cref="IWorkflowLockStore"/>, backing
/// <see cref="WorkflowLockProvider"/>'s WorkflowCore <c>IDistributedLockProvider</c>.
/// <para>
/// <see cref="ReleaseAsync"/> marks a <see cref="WorkflowLockEntity"/> row free, with an
/// <c>ExpiresUtc</c> of <see cref="DateTime.MinValue"/>, rather than deleting it, so re-acquiring a
/// previously-seen id is a single round trip instead of an insert-after-delete cycle.
/// </para>
/// <para>
/// A lease that expired without being released is different: its owner stopped partway through a
/// pass. Another owner taking it over fails the run of that instance first, because the engine would
/// otherwise run the interrupted step again and repeat its side effects (#670).
/// </para>
/// </summary>
internal sealed class EFCoreWorkflowLockStore : IWorkflowLockStore
{
    private readonly IDetachedDbContextFactory<UmbracoAutomateDbContext> _dbContextFactory;

    private readonly ILogger<EFCoreWorkflowLockStore> _logger;

    /// <param name="dbContextFactory">
    /// Deliberately the detached factory: a lease taken inside a caller's transaction would be
    /// invisible to every other holder until that caller commits, and would vanish on rollback while
    /// this process still believed it held the lock.
    /// </param>
    /// <param name="logger">The logger.</param>
    public EFCoreWorkflowLockStore(
        IDetachedDbContextFactory<UmbracoAutomateDbContext> dbContextFactory,
        ILogger<EFCoreWorkflowLockStore> logger)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    public async Task<bool> TryAcquireAsync(
        string lockId, Guid ownerToken, DateTime nowUtc, DateTime expiresUtc, CancellationToken cancellationToken)
    {
        // Cancellation is honoured only here. A lease written but not reported is one nobody renews or
        // releases, which would later look abandoned and fail a healthy run.
        cancellationToken.ThrowIfCancellationRequested();

        await using var db = await _dbContextFactory.CreateDbContextAsync(CancellationToken.None);

        // Steady-state path: a released lease, or this owner's own that lapsed. Neither leaves
        // anyone else's work half done.
        var acquired = await db.WorkflowLocks
            .Where(l => l.LockId == lockId
                && (l.ExpiresUtc == DateTime.MinValue || (l.ExpiresUtc < nowUtc && l.OwnerToken == ownerToken)))
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(l => l.OwnerToken, ownerToken)
                    .SetProperty(l => l.AcquiredUtc, nowUtc)
                    .SetProperty(l => l.ExpiresUtc, expiresUtc),
                CancellationToken.None);

        if (acquired > 0)
        {
            return true;
        }

        var existing = await db.WorkflowLocks
            .AsNoTracking()
            .Where(l => l.LockId == lockId)
            .Select(l => new { l.ExpiresUtc, l.OwnerToken })
            .FirstOrDefaultAsync(CancellationToken.None);

        if (existing is not null)
        {
            // A statement retried after its acknowledgement was lost finds its own work already done.
            if (existing.OwnerToken == ownerToken && existing.ExpiresUtc == expiresUtc)
            {
                return true;
            }

            var abandoned = existing.ExpiresUtc < nowUtc
                && existing.ExpiresUtc != DateTime.MinValue
                && existing.OwnerToken != ownerToken;

            return abandoned
                && await TryTakeOverAsync(db, lockId, ownerToken, nowUtc, expiresUtc);
        }

        // The id has never been seen before. Two processes can reach this point for the same
        // never-seen id at once, so the insert is conditional on the row still being
        // absent rather than a plain INSERT relying on the PK to reject the loser — an EF Core
        // SaveChangesAsync failure logs at Error before the caller ever sees the exception, which
        // would turn this ordinary, expected race into a false-alarm error log on every occurrence.
        var sql = BuildConditionalInsertSql(db);
        // EF does not run raw SQL under the execution strategy by itself.
        var inserted = await db.Database.CreateExecutionStrategy().ExecuteAsync(
            () => db.Database.ExecuteSqlRawAsync(
                sql, [lockId, nowUtc, expiresUtc, ownerToken], CancellationToken.None));

        return inserted > 0 || await HoldsAsync(db, lockId, ownerToken, expiresUtc);
    }

    /// <summary>
    /// Whether the row already carries exactly the lease being asked for, which only this call (or
    /// another on this node asking in the same clock tick) can have written.
    /// </summary>
    private static Task<bool> HoldsAsync(
        UmbracoAutomateDbContext db, string lockId, Guid ownerToken, DateTime expiresUtc) =>
        db.WorkflowLocks.AnyAsync(
            l => l.LockId == lockId && l.OwnerToken == ownerToken && l.ExpiresUtc == expiresUtc,
            CancellationToken.None);

    /// <summary>
    /// Takes over an abandoned lease and fails the run it belongs to, if any, in one transaction: a
    /// failure partway leaves the lease abandoned for the next attempt, and only one node can win.
    /// Still returns <c>true</c> after failing a run: the engine loads the instance once it holds the
    /// lock, finds it Terminated, skips it and releases.
    /// </summary>
    private async Task<bool> TryTakeOverAsync(
        UmbracoAutomateDbContext db,
        string lockId,
        Guid ownerToken,
        DateTime nowUtc,
        DateTime expiresUtc)
    {
        Guid? failedRunId = null;

        // SQL Server retries on failure, which EF only allows for a transaction run by its strategy.
        var taken = await db.Database.CreateExecutionStrategy().ExecuteAsync(
            async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);

                // The condition is in the statement itself: another node may have taken it since the read.
                var updated = await db.WorkflowLocks
                    .Where(l => l.LockId == lockId
                        && l.ExpiresUtc < nowUtc
                        && l.ExpiresUtc != DateTime.MinValue
                        && l.OwnerToken != ownerToken)
                    .ExecuteUpdateAsync(
                        s => s
                            .SetProperty(l => l.OwnerToken, ownerToken)
                            .SetProperty(l => l.AcquiredUtc, nowUtc)
                            .SetProperty(l => l.ExpiresUtc, expiresUtc),
                        CancellationToken.None);

                if (updated == 0)
                {
                    // Either another node won, or an earlier attempt committed and its answer was lost.
                    return await HoldsAsync(db, lockId, ownerToken, expiresUtc);
                }

                failedRunId = await InterruptedRuns.FailAbandonedRunAsync(
                    db, lockId, ownerToken, nowUtc, CancellationToken.None);
                await transaction.CommitAsync(CancellationToken.None);

                return true;
            });

        if (taken && failedRunId is not null)
        {
            _logger.LogWarning(
                "Failed automation run {RunId} (workflow instance {InstanceId}): the node executing it stopped partway through",
                failedRunId,
                lockId);
        }

        return taken;
    }

    /// <summary>
    /// Builds the conditional insert against <see cref="WorkflowLockEntity"/>'s table/column names as
    /// EF's model currently maps them (rather than hard-coded literals), so a future rename of the
    /// entity or its mapping cannot silently desync this raw SQL from the schema it targets. Only
    /// identifiers are spliced into the SQL text; the four values are passed as provider parameters
    /// via the numbered placeholders that <see cref="DatabaseFacade.ExecuteSqlRawAsync(string, object[], CancellationToken)"/> substitutes.
    /// </summary>
    private static string BuildConditionalInsertSql(UmbracoAutomateDbContext db)
    {
        var entityType = db.Model.FindEntityType(typeof(WorkflowLockEntity))!;
        var storeObject = StoreObjectIdentifier.Create(entityType, StoreObjectType.Table)!.Value;
        var sqlHelper = db.GetService<ISqlGenerationHelper>();

        string Column(string propertyName) =>
            sqlHelper.DelimitIdentifier(entityType.FindProperty(propertyName)!.GetColumnName(storeObject)!);

        var table = sqlHelper.DelimitIdentifier(entityType.GetTableName()!, entityType.GetSchema());
        var lockIdColumn = Column(nameof(WorkflowLockEntity.LockId));
        var acquiredColumn = Column(nameof(WorkflowLockEntity.AcquiredUtc));
        var expiresColumn = Column(nameof(WorkflowLockEntity.ExpiresUtc));
        var ownerColumn = Column(nameof(WorkflowLockEntity.OwnerToken));

        return $$"""
            INSERT INTO {{table}} ({{lockIdColumn}}, {{acquiredColumn}}, {{expiresColumn}}, {{ownerColumn}})
            SELECT {0}, {1}, {2}, {3}
            WHERE NOT EXISTS (SELECT 1 FROM {{table}} WHERE {{lockIdColumn}} = {0})
            """;
    }

    public async Task ReleaseAsync(string lockId, Guid ownerToken, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        await db.WorkflowLocks
            .Where(l => l.LockId == lockId && l.OwnerToken == ownerToken)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresUtc, DateTime.MinValue), cancellationToken);
    }

    public async Task RenewAsync(
        IReadOnlyCollection<string> lockIds, Guid ownerToken, DateTime expiresUtc, CancellationToken cancellationToken)
    {
        if (lockIds.Count == 0)
        {
            return;
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // A release can land after the caller listed its locks. Renewing that row would leave a lease
        // nobody holds, which would expire looking abandoned and fail a healthy run.
        await db.WorkflowLocks
            .Where(l => l.OwnerToken == ownerToken
                && lockIds.Contains(l.LockId)
                && l.ExpiresUtc != DateTime.MinValue)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresUtc, expiresUtc), cancellationToken);
    }
}
