using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Persistence.Workflows;
using Umbraco.Automate.Tests.Common.Fixtures;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Which lease acquisitions fail the run behind the lock ID: only the takeover of a lease another
/// owner let expire without releasing it, and only for a run that cannot resume (#670).
/// </summary>
public class EFCoreWorkflowLockTakeoverTests : IDisposable
{
    private static readonly Guid PreviousOwner = Guid.NewGuid();
    private static readonly Guid NewOwner = Guid.NewGuid();

    private readonly EfCoreTestFixture _fixture = new();

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(AutomationRunStatus.Running)]
    [InlineData(AutomationRunStatus.Pending)]
    [InlineData(AutomationRunStatus.Suspended)]
    public async Task TryAcquireAsync_AbandonedLease_FailsTheRunItsStepsAndItsInstance(AutomationRunStatus status)
    {
        var instanceId = await SeedRunAsync(status, StepRunStatus.Running);
        await SeedExpiredLeaseAsync(instanceId, PreviousOwner);

        (await AcquireAsync(Store(), instanceId, NewOwner)).ShouldBeTrue();

        await ShouldBeFailedAsync();
        await ShouldBeOwnedByAsync(instanceId, NewOwner);
    }

    [Fact]
    public async Task TryAcquireAsync_OwnLapsedLease_LeavesTheRunAlone()
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await SeedExpiredLeaseAsync(instanceId, NewOwner);

        (await AcquireAsync(Store(), instanceId, NewOwner)).ShouldBeTrue();

        await ShouldBeUntouchedAsync(AutomationRunStatus.Running, StepRunStatus.Running);
    }

    [Fact]
    public async Task TryAcquireAsync_ReleasedLease_LeavesTheRunAlone()
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await SeedLeaseAsync(instanceId, PreviousOwner, DateTime.MinValue);

        (await AcquireAsync(Store(), instanceId, NewOwner)).ShouldBeTrue();

        await ShouldBeUntouchedAsync(AutomationRunStatus.Running, StepRunStatus.Running);
    }

    [Fact]
    public async Task TryAcquireAsync_AfterARenewalThatLostTheRaceWithTheRelease_LeavesTheRunAlone()
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        var store = Store();
        await AcquireAsync(store, instanceId, PreviousOwner);
        await store.ReleaseAsync(instanceId, PreviousOwner, CancellationToken.None);

        // The renewal loop listed this lock before it was released, and writes only now.
        await store.RenewAsync([instanceId], PreviousOwner, DateTime.UtcNow.AddSeconds(-1), CancellationToken.None);

        (await AcquireAsync(store, instanceId, NewOwner)).ShouldBeTrue();

        await ShouldBeUntouchedAsync(AutomationRunStatus.Running, StepRunStatus.Running);
    }

    [Fact]
    public async Task TryAcquireAsync_LiveLease_IsRefusedAndLeavesTheRunAlone()
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await SeedLeaseAsync(instanceId, PreviousOwner, DateTime.UtcNow.AddHours(1));

        (await AcquireAsync(Store(), instanceId, NewOwner)).ShouldBeFalse();

        await ShouldBeUntouchedAsync(AutomationRunStatus.Running, StepRunStatus.Running);
    }

    [Theory]
    [InlineData(StepRunStatus.Sleeping)]
    [InlineData(StepRunStatus.WaitingForInput)]
    public async Task TryAcquireAsync_AbandonedLeaseOfAWaitingRun_LeavesTheRunAlone(StepRunStatus stepStatus)
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, stepStatus);
        await SeedExpiredLeaseAsync(instanceId, PreviousOwner);

        (await AcquireAsync(Store(), instanceId, NewOwner)).ShouldBeTrue();

        await ShouldBeUntouchedAsync(AutomationRunStatus.Running, stepStatus);
    }

    [Fact]
    public async Task TryAcquireAsync_AbandonedLeaseWithAnEventNotYetActedOn_LeavesTheRunAlone()
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Completed);
        await using (var db = _fixture.CreateContext())
        {
            db.WorkflowExecutionPointers.Add(new WorkflowExecutionPointerEntity
            {
                WorkflowInstanceId = instanceId,
                PointerId = Guid.NewGuid().ToString(),
                Active = true,
                EventPublished = true,
            });
            await db.SaveChangesAsync();
        }

        await SeedExpiredLeaseAsync(instanceId, PreviousOwner);

        (await AcquireAsync(Store(), instanceId, NewOwner)).ShouldBeTrue();

        await ShouldBeUntouchedAsync(AutomationRunStatus.Running, StepRunStatus.Completed);
    }

    [Theory]
    [InlineData(AutomationRunStatus.Cancelled)]
    [InlineData(AutomationRunStatus.Completed)]
    public async Task TryAcquireAsync_AbandonedLeaseOfARunNoLongerInFlight_LeavesItAlone(AutomationRunStatus status)
    {
        var instanceId = await SeedRunAsync(status, StepRunStatus.Running);
        await SeedExpiredLeaseAsync(instanceId, PreviousOwner);

        (await AcquireAsync(Store(), instanceId, NewOwner)).ShouldBeTrue();

        await ShouldBeUntouchedAsync(status, StepRunStatus.Running);
    }

    /// <summary>
    /// A node can stop after it suspended a workflow but before it released the lease. The run is Running
    /// again when it is resumed, and the resume is what takes the lease over (#796).
    /// </summary>
    [Theory]
    [InlineData(AutomationRunStatus.Running, StepRunStatus.Failed)]
    [InlineData(AutomationRunStatus.Suspended, StepRunStatus.Running)]
    public async Task TryAcquireAsync_AbandonedLeaseOfASuspendedInstance_LeavesTheRunAlone(
        AutomationRunStatus runStatus, StepRunStatus stepStatus)
    {
        var instanceId = await SeedRunAsync(runStatus, stepStatus);
        await using (var db = _fixture.CreateContext())
        {
            (await db.WorkflowInstances.SingleAsync()).Status = (int)WorkflowStatus.Suspended;
            await db.SaveChangesAsync();
        }

        await SeedExpiredLeaseAsync(instanceId, PreviousOwner);

        (await AcquireAsync(Store(), instanceId, NewOwner)).ShouldBeTrue();

        await using var saved = _fixture.CreateContext();
        (await saved.AutomationRuns.SingleAsync()).Status.ShouldBe((int)runStatus);
        (await saved.StepRuns.SingleAsync()).Status.ShouldBe((int)stepStatus);
        (await saved.WorkflowInstances.SingleAsync()).Status.ShouldBe((int)WorkflowStatus.Suspended);
    }

    [Theory]
    [InlineData("evt:x")]
    [InlineData("poll runnables")]
    public async Task TryAcquireAsync_AbandonedLeaseThatIsNotAnInstance_IsAcquiredAndLeavesRunsAlone(string lockId)
    {
        await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await SeedExpiredLeaseAsync(lockId, PreviousOwner);

        (await AcquireAsync(Store(), lockId, NewOwner)).ShouldBeTrue();

        await ShouldBeUntouchedAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await ShouldBeOwnedByAsync(lockId, NewOwner);
    }

    [Fact]
    public async Task TryAcquireAsync_TwoNodesRacingForAnAbandonedLease_OneWinsAndTheRunIsFailedOnce()
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await SeedExpiredLeaseAsync(instanceId, PreviousOwner);
        var winnerNow = DateTime.UtcNow;
        var winnerAcquired = false;

        // The winner takes over after the loser has read the lease as abandoned, before it can act.
        var interceptor = new BeforeFirstTransactionInterceptor(async () =>
            winnerAcquired = await AcquireAsync(Store(), instanceId, Guid.NewGuid(), winnerNow));
        var loser = Store(interceptor);

        var loserAcquired = await AcquireAsync(loser, instanceId, NewOwner, winnerNow.AddSeconds(1));

        interceptor.Fired.ShouldBeTrue();
        winnerAcquired.ShouldBeTrue();
        loserAcquired.ShouldBeFalse();

        await using var db = _fixture.CreateContext();
        (await db.AutomationRuns.SingleAsync()).CompletedUtc.ShouldBe(winnerNow);
        (await db.OutboxMessages.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task TryAcquireAsync_FailingTheRunThrows_LeavesTheLeaseAbandonedForTheNextAttempt()
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await SeedExpiredLeaseAsync(instanceId, PreviousOwner);
        var interceptor = new FailFirstRunUpdateInterceptor(new InvalidOperationException("The database went away."));
        var store = Store(interceptor);

        await Should.ThrowAsync<InvalidOperationException>(() => AcquireAsync(store, instanceId, NewOwner));

        await ShouldBeUntouchedAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await ShouldBeOwnedByAsync(instanceId, PreviousOwner);

        (await AcquireAsync(store, instanceId, NewOwner)).ShouldBeTrue();

        await ShouldBeFailedAsync();
    }

    [Fact]
    public async Task TryAcquireAsync_CancelledBeforeTheCall_ThrowsAndTakesNothing()
    {
        await SeedLeaseAsync("lock", PreviousOwner, DateTime.MinValue);
        var now = DateTime.UtcNow;

        await Should.ThrowAsync<OperationCanceledException>(() => Store().TryAcquireAsync(
            "lock", NewOwner, now, now.AddSeconds(30), new CancellationToken(canceled: true)));

        await ShouldBeOwnedByAsync("lock", PreviousOwner);
    }

    // A lease written but not reported is one nobody renews or releases.
    [Theory]
    [InlineData(LeaseState.Released)]
    [InlineData(LeaseState.NeverSeen)]
    [InlineData(LeaseState.Abandoned)]
    public async Task TryAcquireAsync_CancelledWhileAcquiring_StillReportsTheLease(LeaseState state)
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await SeedStateAsync(instanceId, state);
        using var cancellation = new CancellationTokenSource();
        var now = DateTime.UtcNow;

        var acquired = await Store(new CancelOnFirstWriteInterceptor(cancellation))
            .TryAcquireAsync(instanceId, NewOwner, now, now.AddSeconds(30), cancellation.Token);

        cancellation.IsCancellationRequested.ShouldBeTrue();
        acquired.ShouldBeTrue();
        await ShouldBeOwnedByAsync(instanceId, NewOwner);
    }

    [Theory]
    [InlineData(LeaseState.Released)]
    [InlineData(LeaseState.NeverSeen)]
    [InlineData(LeaseState.OwnLapsed)]
    public async Task TryAcquireAsync_RetriedAfterALostAcknowledgement_ReportsTheLease(LeaseState state)
    {
        await SeedStateAsync("lock", state);
        var interceptor = new LoseFirstAcknowledgementInterceptor();

        var acquired = await AcquireAsync(RetryingStore(interceptor), "lock", NewOwner);

        interceptor.Fired.ShouldBeTrue();
        acquired.ShouldBeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_TakeoverRetriedAfterItsCommitWasNotAcknowledged_ReportsTheLease()
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await SeedStateAsync(instanceId, LeaseState.Abandoned);
        var interceptor = new LoseFirstCommitAcknowledgementInterceptor();

        var acquired = await AcquireAsync(RetryingStore(interceptor), instanceId, NewOwner);

        interceptor.Fired.ShouldBeTrue();
        acquired.ShouldBeTrue();
        await ShouldBeFailedAsync();
    }

    [Fact]
    public async Task TryAcquireAsync_TakeoverThatFailsOnce_IsRetriedFromTheStart()
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await SeedStateAsync(instanceId, LeaseState.Abandoned);
        var interceptor = new FailFirstRunUpdateInterceptor(new TransientException());
        var now = DateTime.UtcNow;

        var acquired = await AcquireAsync(RetryingStore(interceptor), instanceId, NewOwner, now);

        interceptor.Fired.ShouldBeTrue();
        acquired.ShouldBeTrue();
        await ShouldBeFailedAsync();
        await ShouldBeOwnedByAsync(instanceId, NewOwner);
    }

    [Fact]
    public async Task TryAcquireAsync_TakeoverThatFailsToCommitOnce_QueuesOneMessageWhenRetried()
    {
        var instanceId = await SeedRunAsync(AutomationRunStatus.Running, StepRunStatus.Running);
        await SeedStateAsync(instanceId, LeaseState.Abandoned);
        var interceptor = new FailFirstCommitInterceptor();

        var acquired = await AcquireAsync(RetryingStore(interceptor), instanceId, NewOwner);

        interceptor.Fired.ShouldBeTrue();
        acquired.ShouldBeTrue();
        await ShouldBeFailedAsync();
    }

    /// <summary>A store on a context that retries, as SQL Server's does in production.</summary>
    private EFCoreWorkflowLockStore RetryingStore(params IInterceptor[] interceptors) => new(
        new TestDbContextFactory(() => _fixture.CreateContext(b =>
        {
            b.UseSqlite(o => o.ExecutionStrategy(dependencies => new RetryOnceStrategy(dependencies)));
            b.AddInterceptors(interceptors);
        })),
        NullLogger<EFCoreWorkflowLockStore>.Instance);

    private Task SeedStateAsync(string lockId, LeaseState state) => state switch
    {
        LeaseState.Released => SeedLeaseAsync(lockId, PreviousOwner, DateTime.MinValue),
        LeaseState.OwnLapsed => SeedExpiredLeaseAsync(lockId, NewOwner),
        LeaseState.Abandoned => SeedExpiredLeaseAsync(lockId, PreviousOwner),
        _ => Task.CompletedTask,
    };

    private EFCoreWorkflowLockStore Store(params IInterceptor[] interceptors) => new(
        new TestDbContextFactory(() => _fixture.CreateContext(b => b.AddInterceptors(interceptors))),
        NullLogger<EFCoreWorkflowLockStore>.Instance);

    private static Task<bool> AcquireAsync(
        EFCoreWorkflowLockStore store, string lockId, Guid ownerToken, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        return store.TryAcquireAsync(lockId, ownerToken, now, now.AddSeconds(30), CancellationToken.None);
    }

    private async Task<string> SeedRunAsync(AutomationRunStatus runStatus, StepRunStatus stepStatus)
    {
        var runId = Guid.NewGuid();
        var instanceId = Guid.NewGuid().ToString();

        await using var db = _fixture.CreateContext();
        db.WorkflowInstances.Add(new WorkflowInstanceEntity
        {
            Id = instanceId,
            WorkflowDefinitionId = $"automate-{Guid.NewGuid()}-v1",
            Version = 1,
            Status = (int)WorkflowStatus.Runnable,
            CreateTime = DateTime.UtcNow,
            NextExecution = 0,
            SchemaVersion = 1,
            Data = "{}",
        });
        db.AutomationRuns.Add(new AutomationRunEntity
        {
            Id = runId,
            AutomationId = Guid.NewGuid(),
            AutomationVersion = 1,
            Status = (int)runStatus,
            StartedUtc = DateTime.UtcNow,
            InitiatedBy = "system",
            WorkflowInstanceId = instanceId,
        });
        db.StepRuns.Add(new StepRunEntity
        {
            Id = Guid.NewGuid(),
            RunId = runId,
            StepId = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.logMessage",
            Status = (int)stepStatus,
            StartedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        return instanceId;
    }

    private Task SeedExpiredLeaseAsync(string lockId, Guid ownerToken)
        => SeedLeaseAsync(lockId, ownerToken, DateTime.UtcNow.AddSeconds(-1));

    private async Task SeedLeaseAsync(string lockId, Guid ownerToken, DateTime expiresUtc)
    {
        await using var db = _fixture.CreateContext();
        db.WorkflowLocks.Add(new WorkflowLockEntity
        {
            LockId = lockId,
            OwnerToken = ownerToken,
            AcquiredUtc = DateTime.UtcNow.AddMinutes(-1),
            ExpiresUtc = expiresUtc,
        });
        await db.SaveChangesAsync();
    }

    private async Task ShouldBeFailedAsync()
    {
        await using var db = _fixture.CreateContext();
        var run = await db.AutomationRuns.SingleAsync();
        run.Status.ShouldBe((int)AutomationRunStatus.Failed);
        run.Error.ShouldBe(AutomationRun.InterruptedError);
        (await db.StepRuns.SingleAsync()).Status.ShouldBe((int)StepRunStatus.Failed);
        (await db.WorkflowInstances.SingleAsync()).Status.ShouldBe((int)WorkflowStatus.Terminated);
        (await db.OutboxMessages.SingleAsync()).IdempotencyKey.ShouldBe(run.Id.ToString());
    }

    private async Task ShouldBeUntouchedAsync(AutomationRunStatus runStatus, StepRunStatus stepStatus)
    {
        await using var db = _fixture.CreateContext();
        var run = await db.AutomationRuns.SingleAsync();
        run.Status.ShouldBe((int)runStatus);
        run.Error.ShouldBeNull();
        (await db.StepRuns.SingleAsync()).Status.ShouldBe((int)stepStatus);
        (await db.WorkflowInstances.SingleAsync()).Status.ShouldBe((int)WorkflowStatus.Runnable);
        (await db.OutboxMessages.AnyAsync()).ShouldBeFalse();
    }

    private async Task ShouldBeOwnedByAsync(string lockId, Guid ownerToken)
    {
        await using var db = _fixture.CreateContext();
        (await db.WorkflowLocks.SingleAsync(l => l.LockId == lockId)).OwnerToken.ShouldBe(ownerToken);
    }

    private sealed class BeforeFirstTransactionInterceptor(Func<Task> before) : DbTransactionInterceptor
    {
        private int _fired;

        public bool Fired => _fired != 0;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await before();
            }

            return result;
        }
    }

    // The run is written after the lease, the instance and the steps, which have to be rolled back with it.
    private sealed class FailFirstRunUpdateInterceptor(Exception failure) : DbCommandInterceptor
    {
        private int _fired;

        public bool Fired => _fired != 0;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE \"umbracoAutomateRun\"", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                throw failure;
            }

            return ValueTask.FromResult(result);
        }
    }

    public enum LeaseState
    {
        NeverSeen,
        Released,
        OwnLapsed,
        Abandoned,
    }

    private sealed class TransientException : Exception;

    private sealed class RetryOnceStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientException;
    }

    private sealed class CancelOnFirstWriteInterceptor(CancellationTokenSource cancellation) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return ValueTask.FromResult(result);
        }
    }

    // The statement has run and committed; only the answer is lost.
    private sealed class LoseFirstAcknowledgementInterceptor : DbCommandInterceptor
    {
        private int _fired;

        public bool Fired => _fired != 0;

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (result > 0 && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                throw new TransientException();
            }

            return ValueTask.FromResult(result);
        }
    }

    // Nothing is committed, so the whole transaction has to be done again.
    private sealed class FailFirstCommitInterceptor : DbTransactionInterceptor
    {
        private int _fired;

        public bool Fired => _fired != 0;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
            => Interlocked.Exchange(ref _fired, 1) == 0
                ? throw new TransientException()
                : ValueTask.FromResult(result);
    }

    private sealed class LoseFirstCommitAcknowledgementInterceptor : DbTransactionInterceptor
    {
        private int _fired;

        public bool Fired => _fired != 0;

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
            => Interlocked.Exchange(ref _fired, 1) == 0 ? throw new TransientException() : Task.CompletedTask;
    }
}
