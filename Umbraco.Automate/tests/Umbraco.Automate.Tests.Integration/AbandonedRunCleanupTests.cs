using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Persistence.Workflows;
using Umbraco.Automate.Tests.Common.Fixtures;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Integration tests for <see cref="EFCoreAbandonedRunCleanup"/> against in-memory SQLite: the
/// leftovers of a dead node that no engine pass will move on are failed once past the grace period,
/// without waiting for a restart (#670).
/// </summary>
public class AbandonedRunCleanupTests : IDisposable
{
    private const string OrphanedStepError = "Recovered after application restart — parent run already completed";

    private readonly EfCoreTestFixture _fixture = new();
    private readonly EFCoreAbandonedRunCleanup _cleanup;

    public AbandonedRunCleanupTests()
    {
        _cleanup = CreateCleanup();
    }

    // The default 30 second lease makes the grace period 5 minutes.
    private EFCoreAbandonedRunCleanup CreateCleanup(params IInterceptor[] interceptors) => new(
        new TestDbContextFactory(() => _fixture.CreateContext(b => b.AddInterceptors(interceptors))),
        Options.Create(new WorkflowLockOptions()),
        TimeProvider.System,
        NullLogger<EFCoreAbandonedRunCleanup>.Instance);

    private static DateTime LongAgo => DateTime.UtcNow.AddHours(-1);

    private static DateTime JustNow => DateTime.UtcNow.AddMinutes(-1);

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(AutomationRunStatus.Running, WorkflowStatus.Terminated)]
    [InlineData(AutomationRunStatus.Pending, WorkflowStatus.Complete)]
    [InlineData(AutomationRunStatus.Suspended, WorkflowStatus.Terminated)]
    public async Task CleanupAbandonedRunsAsync_InstanceEndedPastTheGracePeriod_FailsTheRunAndItsSteps(
        AutomationRunStatus runStatus, WorkflowStatus instanceStatus)
    {
        var seeded = await SeedAsync(runStatus, StepRunStatus.Running, instanceStatus, instanceEnded: LongAgo);

        await CleanupAsync();

        var (run, step) = await ReadAsync(seeded);
        run.Status.ShouldBe((int)AutomationRunStatus.Failed);
        run.Error.ShouldBe(AutomationRun.InterruptedError);
        run.CompletedUtc.ShouldNotBeNull();
        step.Status.ShouldBe((int)StepRunStatus.Failed);
        step.Error.ShouldBe(AutomationRun.InterruptedError);
    }

    [Theory]
    [InlineData(AutomationRunStatus.Running)]
    [InlineData(AutomationRunStatus.Suspended)]
    public async Task CleanupAbandonedRunsAsync_InstanceOnlyJustEnded_LeavesTheRunAlone(AutomationRunStatus runStatus)
    {
        var seeded = await SeedAsync(
            runStatus, StepRunStatus.Running, WorkflowStatus.Complete, instanceEnded: JustNow);

        await CleanupAsync();

        await ShouldBeUntouchedAsync(seeded, runStatus, StepRunStatus.Running);
    }

    [Theory]
    [InlineData(AutomationRunStatus.Running, WorkflowStatus.Runnable)]
    [InlineData(AutomationRunStatus.Running, WorkflowStatus.Suspended)]
    [InlineData(AutomationRunStatus.Suspended, WorkflowStatus.Runnable)]
    [InlineData(AutomationRunStatus.Suspended, WorkflowStatus.Suspended)]
    public async Task CleanupAbandonedRunsAsync_LiveInstance_LeavesTheRunAlone(
        AutomationRunStatus runStatus, WorkflowStatus instanceStatus)
    {
        // A CompleteTime on a live instance is not real, but it proves the status is what protects it.
        var seeded = await SeedAsync(
            runStatus, StepRunStatus.Running, instanceStatus, instanceEnded: LongAgo);

        await CleanupAsync();

        await ShouldBeUntouchedAsync(seeded, runStatus, StepRunStatus.Running);
    }

    [Theory]
    [InlineData(StepRunStatus.Sleeping)]
    [InlineData(StepRunStatus.WaitingForInput)]
    public async Task CleanupAbandonedRunsAsync_WaitingRun_LeavesItAlone(StepRunStatus stepStatus)
    {
        var seeded = await SeedAsync(
            AutomationRunStatus.Running, stepStatus, WorkflowStatus.Terminated, instanceEnded: LongAgo);

        await CleanupAsync();

        await ShouldBeUntouchedAsync(seeded, AutomationRunStatus.Running, stepStatus);
    }

    [Theory]
    [InlineData(AutomationRunStatus.Completed, StepRunStatus.Running)]
    [InlineData(AutomationRunStatus.Failed, StepRunStatus.Pending)]
    [InlineData(AutomationRunStatus.Cancelled, StepRunStatus.Running)]
    [InlineData(AutomationRunStatus.Rejected, StepRunStatus.Pending)]
    public async Task CleanupAbandonedRunsAsync_RunEndedPastTheGracePeriod_FailsItsOrphanedStep(
        AutomationRunStatus runStatus, StepRunStatus stepStatus)
    {
        var seeded = await SeedAsync(runStatus, stepStatus, runEnded: LongAgo);

        await CleanupAsync();

        var (run, step) = await ReadAsync(seeded);
        run.Status.ShouldBe((int)runStatus);
        run.Error.ShouldBeNull();
        step.Status.ShouldBe((int)StepRunStatus.Failed);
        step.Error.ShouldBe(OrphanedStepError);
        step.CompletedUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task CleanupAbandonedRunsAsync_RunOnlyJustEnded_LeavesItsStepAlone()
    {
        var seeded = await SeedAsync(AutomationRunStatus.Cancelled, StepRunStatus.Running, runEnded: JustNow);

        await CleanupAsync();

        await ShouldBeUntouchedAsync(seeded, AutomationRunStatus.Cancelled, StepRunStatus.Running);
    }

    [Fact]
    public async Task CleanupAbandonedRunsAsync_EndedRunWithoutACompletionTime_IsAgedFromItsStart()
    {
        var old = await SeedAsync(AutomationRunStatus.Failed, StepRunStatus.Running, runStarted: LongAgo);
        var recent = await SeedAsync(AutomationRunStatus.Failed, StepRunStatus.Running, runStarted: JustNow);

        await CleanupAsync();

        (await ReadAsync(old)).Step.Status.ShouldBe((int)StepRunStatus.Failed);
        (await ReadAsync(recent)).Step.Status.ShouldBe((int)StepRunStatus.Running);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanupAbandonedRunsAsync_OrphanedStepWhoseInstanceIsLeased_IsCleanedOnlyOnceTheLeaseEnds(
        bool released)
    {
        // A cancelled run's step can still be executing on the node that holds the instance's lease.
        var seeded = await SeedAsync(AutomationRunStatus.Cancelled, StepRunStatus.Running, runEnded: LongAgo);
        await SetLeaseAsync(seeded, DateTime.UtcNow.AddMinutes(1));

        await CleanupAsync();

        await ShouldBeUntouchedAsync(seeded, AutomationRunStatus.Cancelled, StepRunStatus.Running);

        await SetLeaseAsync(seeded, released ? DateTime.MinValue : DateTime.UtcNow.AddSeconds(-1));
        await CleanupAsync();

        (await ReadAsync(seeded)).Step.Status.ShouldBe((int)StepRunStatus.Failed);
    }

    [Fact]
    public async Task CleanupAbandonedRunsAsync_InstanceLeasedAfterTheStepWasRead_LeavesTheStepAlone()
    {
        var seeded = await SeedAsync(AutomationRunStatus.Cancelled, StepRunStatus.Running, runEnded: LongAgo);
        var interceptor = new BeforeFirstUpdateInterceptor(
            () => SetLeaseAsync(seeded, DateTime.UtcNow.AddMinutes(1)));

        await CreateCleanup(interceptor).CleanupAbandonedRunsAsync(CancellationToken.None);

        interceptor.Fired.ShouldBeTrue();
        await ShouldBeUntouchedAsync(seeded, AutomationRunStatus.Cancelled, StepRunStatus.Running);
    }

    [Theory]
    [InlineData(StepRunStatus.Completed)]
    [InlineData(StepRunStatus.Failed)]
    public async Task CleanupAbandonedRunsAsync_FinishedSteps_AreLeftAlone(StepRunStatus stepStatus)
    {
        var endedRun = await SeedAsync(AutomationRunStatus.Completed, stepStatus, runEnded: LongAgo);
        var endedInstance = await SeedAsync(
            AutomationRunStatus.Running, stepStatus, WorkflowStatus.Terminated, instanceEnded: LongAgo);

        await CleanupAsync();

        (await ReadAsync(endedRun)).Step.Error.ShouldBeNull();
        var (run, step) = await ReadAsync(endedInstance);
        run.Status.ShouldBe((int)AutomationRunStatus.Failed);
        step.Status.ShouldBe((int)stepStatus);
        step.Error.ShouldBeNull();
    }

    [Fact]
    public async Task CleanupAbandonedRunsAsync_SecondPass_ChangesNothing()
    {
        var endedRun = await SeedAsync(AutomationRunStatus.Completed, StepRunStatus.Running, runEnded: LongAgo);
        var endedInstance = await SeedAsync(
            AutomationRunStatus.Running, StepRunStatus.Running, WorkflowStatus.Terminated, instanceEnded: LongAgo);
        await CleanupAsync();
        var first = (await ReadAsync(endedRun), await ReadAsync(endedInstance));

        await CleanupAsync();

        var second = (await ReadAsync(endedRun), await ReadAsync(endedInstance));
        second.Item1.Step.CompletedUtc.ShouldBe(first.Item1.Step.CompletedUtc);
        second.Item2.Run.CompletedUtc.ShouldBe(first.Item2.Run.CompletedUtc);
        second.Item2.Step.CompletedUtc.ShouldBe(first.Item2.Step.CompletedUtc);
    }

    [Fact]
    public async Task CleanupAbandonedRunsAsync_MoreThanOneBatch_CleansThemAll()
    {
        await using (var db = _fixture.CreateContext())
        {
            for (var i = 0; i < 501; i++)
            {
                AddRun(db, AutomationRunStatus.Running, StepRunStatus.Running, WorkflowStatus.Terminated, LongAgo);
                AddRun(db, AutomationRunStatus.Completed, StepRunStatus.Running, runEnded: LongAgo);
            }

            await db.SaveChangesAsync();
        }

        await CleanupAsync();

        await using var assert = _fixture.CreateContext();
        (await assert.StepRuns.CountAsync(sr => sr.Status != (int)StepRunStatus.Failed)).ShouldBe(0);
        (await assert.AutomationRuns.CountAsync(r => r.Status == (int)AutomationRunStatus.Running)).ShouldBe(0);
    }

    private Task CleanupAsync() => _cleanup.CleanupAbandonedRunsAsync(CancellationToken.None);

    private async Task<Seeded> SeedAsync(
        AutomationRunStatus runStatus,
        StepRunStatus stepStatus,
        WorkflowStatus instanceStatus = WorkflowStatus.Complete,
        DateTime? instanceEnded = null,
        DateTime? runEnded = null,
        DateTime? runStarted = null)
    {
        await using var db = _fixture.CreateContext();
        var seeded = AddRun(db, runStatus, stepStatus, instanceStatus, instanceEnded, runEnded, runStarted);
        await db.SaveChangesAsync();
        return seeded;
    }

    private static Seeded AddRun(
        Persistence.UmbracoAutomateDbContext db,
        AutomationRunStatus runStatus,
        StepRunStatus stepStatus,
        WorkflowStatus instanceStatus = WorkflowStatus.Complete,
        DateTime? instanceEnded = null,
        DateTime? runEnded = null,
        DateTime? runStarted = null)
    {
        var seeded = new Seeded(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString());

        db.WorkflowInstances.Add(new WorkflowInstanceEntity
        {
            Id = seeded.InstanceId,
            WorkflowDefinitionId = $"automate-{Guid.NewGuid()}-v1",
            Version = 1,
            Status = (int)instanceStatus,
            CreateTime = DateTime.UtcNow.AddHours(-2),
            CompleteTime = instanceEnded,
            SchemaVersion = 1,
            Data = "{}",
        });
        db.AutomationRuns.Add(new AutomationRunEntity
        {
            Id = seeded.RunId,
            AutomationId = Guid.NewGuid(),
            AutomationVersion = 1,
            Status = (int)runStatus,
            StartedUtc = runStarted ?? DateTime.UtcNow.AddHours(-2),
            CompletedUtc = runEnded,
            InitiatedBy = "system",
            WorkflowInstanceId = seeded.InstanceId,
        });
        db.StepRuns.Add(new StepRunEntity
        {
            Id = seeded.StepRunId,
            RunId = seeded.RunId,
            StepId = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.logMessage",
            Status = (int)stepStatus,
            StartedUtc = DateTime.UtcNow.AddHours(-2),
        });

        return seeded;
    }

    private async Task SetLeaseAsync(Seeded seeded, DateTime expiresUtc)
    {
        await using var db = _fixture.CreateContext();
        await db.WorkflowLocks.Where(l => l.LockId == seeded.InstanceId).ExecuteDeleteAsync();
        db.WorkflowLocks.Add(new WorkflowLockEntity
        {
            LockId = seeded.InstanceId,
            OwnerToken = Guid.NewGuid(),
            AcquiredUtc = DateTime.UtcNow.AddMinutes(-10),
            ExpiresUtc = expiresUtc,
        });
        await db.SaveChangesAsync();
    }

    private async Task<(AutomationRunEntity Run, StepRunEntity Step)> ReadAsync(Seeded seeded)
    {
        await using var db = _fixture.CreateContext();
        return (
            await db.AutomationRuns.SingleAsync(r => r.Id == seeded.RunId),
            await db.StepRuns.SingleAsync(sr => sr.Id == seeded.StepRunId));
    }

    private async Task ShouldBeUntouchedAsync(Seeded seeded, AutomationRunStatus runStatus, StepRunStatus stepStatus)
    {
        var (run, step) = await ReadAsync(seeded);
        run.Status.ShouldBe((int)runStatus);
        run.Error.ShouldBeNull();
        step.Status.ShouldBe((int)stepStatus);
        step.Error.ShouldBeNull();
    }

    private sealed record Seeded(Guid RunId, Guid StepRunId, string InstanceId);

    private sealed class BeforeFirstUpdateInterceptor(Func<Task> before) : DbCommandInterceptor
    {
        private int _fired;

        public bool Fired => _fired != 0;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await before();
            }

            return result;
        }
    }
}
