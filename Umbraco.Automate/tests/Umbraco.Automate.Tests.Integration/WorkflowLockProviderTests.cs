using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Execution;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Unit tests for <see cref="WorkflowLockProvider"/> — WorkflowCore's <c>IDistributedLockProvider</c>
/// backed by <see cref="IWorkflowLockStore"/> — against a mocked store and a hand-rolled fake
/// <see cref="TimeProvider"/> (no <c>Microsoft.Extensions.TimeProvider.Testing</c> package is
/// referenced anywhere in this solution).
/// </summary>
public class WorkflowLockProviderTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public FakeTimeProvider(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static WorkflowLockProvider CreateProvider(
        Mock<IWorkflowLockStore> store,
        FakeTimeProvider timeProvider,
        WorkflowLockOptions? options = null,
        Mock<IWorkflowNodeHeartbeatStore>? heartbeatStore = null,
        bool eligible = true,
        WorkflowEngineShutdown? shutdown = null)
    {
        var eligibility = new Mock<IExecutionNodeEligibility>();
        eligibility.Setup(e => e.CanExecuteWorkflows()).Returns(() => eligible);

        return new WorkflowLockProvider(
            store.Object,
            (heartbeatStore ?? new Mock<IWorkflowNodeHeartbeatStore>()).Object,
            eligibility.Object,
            Options.Create(options ?? new WorkflowLockOptions()),
            timeProvider,
            shutdown ?? new WorkflowEngineShutdown(),
            NullLogger<WorkflowLockProvider>.Instance);
    }

    [Fact]
    public async Task AcquireLock_ReturnsTrue_AndCallsStore_WithOwnerTokenAndComputedExpiry_WhenStoreSucceeds()
    {
        var start = new DateTimeOffset(2026, 7, 8, 10, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var options = new WorkflowLockOptions { LeaseDuration = TimeSpan.FromSeconds(30) };

        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                "lock-1", It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var provider = CreateProvider(store, timeProvider, options);

        var acquired = await provider.AcquireLock("lock-1", CancellationToken.None);

        acquired.ShouldBeTrue();
        store.Verify(s => s.TryAcquireAsync(
            "lock-1",
            It.IsAny<Guid>(),
            start.UtcDateTime,
            start.UtcDateTime + options.LeaseDuration,
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task AcquireLock_ReturnsFalse_WhenStoreFails()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var provider = CreateProvider(store, timeProvider);

        var acquired = await provider.AcquireLock("lock-1", CancellationToken.None);

        acquired.ShouldBeFalse();
    }

    [Fact]
    public async Task AcquireLock_UsesSameOwnerToken_AcrossMultipleCalls()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var capturedTokens = new List<Guid>();

        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<string, Guid, DateTime, DateTime, CancellationToken>((_, token, _, _, _) => capturedTokens.Add(token))
            .ReturnsAsync(true);

        var provider = CreateProvider(store, timeProvider);

        await provider.AcquireLock("lock-1", CancellationToken.None);
        await provider.AcquireLock("lock-2", CancellationToken.None);

        capturedTokens.Count.ShouldBe(2);
        capturedTokens[0].ShouldNotBe(Guid.Empty);
        capturedTokens[0].ShouldBe(capturedTokens[1]);
    }

    [Fact]
    public async Task ReleaseLock_CallsStore_WithSameOwnerTokenUsedToAcquire()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        Guid? acquireToken = null;

        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<string, Guid, DateTime, DateTime, CancellationToken>((_, token, _, _, _) => acquireToken = token)
            .ReturnsAsync(true);
        store.Setup(s => s.ReleaseAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var provider = CreateProvider(store, timeProvider);

        await provider.AcquireLock("lock-1", CancellationToken.None);
        await provider.ReleaseLock("lock-1");

        acquireToken.ShouldNotBeNull();
        store.Verify(s => s.ReleaseAsync("lock-1", acquireToken!.Value, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReleaseLock_StopsRenewingTheReleasedLock()
    {
        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var provider = CreateProvider(
            store,
            new FakeTimeProvider(DateTimeOffset.UtcNow),
            new WorkflowLockOptions { RenewalInterval = TimeSpan.FromMilliseconds(30) });

        await provider.AcquireLock("released", CancellationToken.None);
        await provider.AcquireLock("kept", CancellationToken.None);
        await provider.ReleaseLock("released");

        (await FirstRenewalAsync(provider, store)).ShouldBe(["kept"]);
    }

    [Fact]
    public async Task ReleaseLock_LockAcquiredAgainWhileReleasing_KeepsRenewingTheNewLease()
    {
        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var provider = CreateProvider(
            store,
            new FakeTimeProvider(DateTimeOffset.UtcNow),
            new WorkflowLockOptions { RenewalInterval = TimeSpan.FromMilliseconds(30) });

        // Another worker on this node takes the lock once the row is free, before the release returns.
        var reacquired = false;
        store.Setup(s => s.ReleaseAsync("lock-1", It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (!reacquired)
                {
                    reacquired = true;
                    await provider.AcquireLock("lock-1", CancellationToken.None);
                }
            });

        await provider.AcquireLock("lock-1", CancellationToken.None);
        await provider.ReleaseLock("lock-1");

        reacquired.ShouldBeTrue();
        (await FirstRenewalAsync(provider, store)).ShouldBe(["lock-1"]);
    }

    /// <summary>Runs the provider until it renews, and returns the IDs of that renewal.</summary>
    private static async Task<IReadOnlyCollection<string>?> FirstRenewalAsync(
        WorkflowLockProvider provider, Mock<IWorkflowLockStore> store)
    {
        var renewal = new TaskCompletionSource<IReadOnlyCollection<string>>();
        store.Setup(s => s.RenewAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<string>, Guid, DateTime, CancellationToken>((ids, _, _, _) => renewal.TrySetResult(ids))
            .Returns(Task.CompletedTask);

        await provider.Start();
        try
        {
            // Real time: PeriodicTimer isn't driven by the fake TimeProvider.
            return await Task.WhenAny(renewal.Task, Task.Delay(TimeSpan.FromSeconds(5))) == renewal.Task
                ? await renewal.Task
                : null;
        }
        finally
        {
            await provider.Stop();
        }
    }

    [Fact]
    public async Task Start_PeriodicallyRenews_OnlyIdsCurrentlyOwned()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var options = new WorkflowLockOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(30),
            RenewalInterval = TimeSpan.FromMilliseconds(30),
        };

        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, Guid _, DateTime _, DateTime _, CancellationToken _) => id != "fails-to-acquire");
        store.Setup(s => s.RenewAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        store.Setup(s => s.ReleaseAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var provider = CreateProvider(store, timeProvider, options);

        try
        {
            await provider.AcquireLock("owned-1", CancellationToken.None);
            await provider.AcquireLock("owned-2", CancellationToken.None);
            var failedAcquire = await provider.AcquireLock("fails-to-acquire", CancellationToken.None);
            failedAcquire.ShouldBeFalse();

            await provider.Start();

            // Poll for the background renewal loop to have ticked at least once (real time —
            // PeriodicTimer isn't driven by TimeProvider — see WorkflowLockProviderTests remarks).
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            IReadOnlyCollection<string>? renewedIds = null;
            store.Setup(s => s.RenewAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Callback<IReadOnlyCollection<string>, Guid, DateTime, CancellationToken>((ids, _, _, _) => renewedIds = ids)
                .Returns(Task.CompletedTask);

            while (renewedIds is null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            renewedIds.ShouldNotBeNull();
            renewedIds.ShouldContain("owned-1");
            renewedIds.ShouldContain("owned-2");
            renewedIds.ShouldNotContain("fails-to-acquire");
        }
        finally
        {
            await provider.Stop();
        }
    }

    [Fact]
    public async Task Stop_ExpiresHeldLocksInsteadOfReleasingThem()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var options = new WorkflowLockOptions { RenewalInterval = TimeSpan.FromMilliseconds(50) };

        var store = GrantingStore();
        var expired = new List<string>();
        store.Setup(s => s.RenewAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<Guid>(), timeProvider.GetUtcNow().UtcDateTime, It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<string>, Guid, DateTime, CancellationToken>((ids, _, _, _) => expired.AddRange(ids))
            .Returns(Task.CompletedTask);

        var provider = CreateProvider(store, timeProvider, options);

        await provider.AcquireLock("owned-1", CancellationToken.None);
        await provider.AcquireLock("owned-2", CancellationToken.None);
        await provider.Start();

        await provider.Stop();

        expired.ShouldBe(["owned-1", "owned-2"], ignoreOrder: true);
        VerifyNeverReleased(store);
    }

    // A step that ignores its cancellation ends whenever it likes, and the engine then releases its lock.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseLock_OfAnAbandonedLock_DoesNotReleaseIt(bool afterStop)
    {
        var store = GrantingStore();
        var provider = CreateProvider(store, new FakeTimeProvider(DateTimeOffset.UtcNow));
        await provider.Start();
        await provider.AcquireLock("lock-1", CancellationToken.None);

        provider.AbandonHeldLocks();
        if (afterStop)
        {
            await provider.Stop();
        }

        await provider.ReleaseLock("lock-1");

        VerifyNeverReleased(store);
    }

    [Theory]
    [InlineData("instance", false)]
    [InlineData("poll runnables", false)]
    [InlineData("evt:event", true)]
    public async Task AcquireLock_WhileShuttingDown_IsOnlyGrantedForAnEvent(string lockId, bool granted)
    {
        var shutdown = new WorkflowEngineShutdown();
        var provider = CreateProvider(GrantingStore(), new FakeTimeProvider(DateTimeOffset.UtcNow), shutdown: shutdown);
        shutdown.Begin();

        (await provider.AcquireLock(lockId, CancellationToken.None)).ShouldBe(granted);
    }

    [Fact]
    public async Task WaitForLocksReleasedAsync_NoneHeld_ReturnsAtOnce()
    {
        var provider = CreateProvider(GrantingStore(), new FakeTimeProvider(DateTimeOffset.UtcNow));

        var waiting = provider.WaitForLocksReleasedAsync(TimeSpan.FromMinutes(1));

        waiting.IsCompletedSuccessfully.ShouldBeTrue();
        (await waiting).ShouldBeTrue();
    }

    [Fact]
    public async Task WaitForLocksReleasedAsync_StillHeldAtTheEnd_ReturnsFalse()
    {
        var provider = CreateProvider(GrantingStore(), new FakeTimeProvider(DateTimeOffset.UtcNow));
        await provider.AcquireLock("lock-1", CancellationToken.None);

        (await provider.WaitForLocksReleasedAsync(TimeSpan.FromMilliseconds(50))).ShouldBeFalse();
    }

    // Otherwise the engine would stop with the lock just taken, and leave a run that did nothing wrong
    // to be marked as failed.
    [Fact]
    public async Task WaitForLocksReleasedAsync_LockStillBeingAcquired_WaitsForItToBeReleased()
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(answer.Task);
        var provider = CreateProvider(store, new FakeTimeProvider(DateTimeOffset.UtcNow));
        var acquiring = provider.AcquireLock("lock-1", CancellationToken.None);

        var waiting = provider.WaitForLocksReleasedAsync(TimeSpan.FromMinutes(1));
        waiting.IsCompleted.ShouldBeFalse();

        answer.SetResult(true);
        await acquiring;
        await provider.ReleaseLock("lock-1");

        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
    }

    // A pass still looks for events its step missed after it has released its lock.
    [Fact]
    public async Task WaitForLocksReleasedAsync_LockJustReleased_WaitsAMoment()
    {
        var provider = CreateProvider(GrantingStore(), new FakeTimeProvider(DateTimeOffset.UtcNow));
        await provider.AcquireLock("lock-1", CancellationToken.None);
        await provider.ReleaseLock("lock-1");

        var waiting = provider.WaitForLocksReleasedAsync(TimeSpan.FromMinutes(1));

        waiting.IsCompleted.ShouldBeFalse();
        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
    }

    // Its pass has ended, so there is nothing to wait for. The save just before may have failed too, so
    // the next node must not carry on from it.
    [Fact]
    public async Task ReleaseLock_StoreFails_IsNotWaitedForAndExpiredAtTheStop()
    {
        var store = GrantingStore();
        store.Setup(s => s.ReleaseAsync("lock-1", It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = CreateProvider(store, timeProvider);
        await provider.Start();
        await provider.AcquireLock("lock-1", CancellationToken.None);
        await Should.ThrowAsync<InvalidOperationException>(() => provider.ReleaseLock("lock-1"));

        (await provider.WaitForLocksReleasedAsync(TimeSpan.FromMinutes(1)).WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
        await provider.Stop();

        store.Verify(
            s => s.RenewAsync(
                It.Is<IReadOnlyCollection<string>>(ids => ids.Contains("lock-1")),
                It.IsAny<Guid>(),
                timeProvider.GetUtcNow().UtcDateTime,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ShuttingDown_KeepsTheHeartbeatUntilItStops()
    {
        var beats = 0;
        var heartbeatStore = new Mock<IWorkflowNodeHeartbeatStore>();
        var shutdown = new WorkflowEngineShutdown();
        var beatsWhileShuttingDown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        heartbeatStore.Setup(s => s.BeatAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                // The first beat is what starts the shutdown, so any later one was written during it.
                shutdown.Begin();
                if (Interlocked.Increment(ref beats) == 3)
                {
                    beatsWhileShuttingDown.TrySetResult();
                }
            })
            .Returns(Task.CompletedTask);
        var eligibility = new Mock<IExecutionNodeEligibility>();
        eligibility.Setup(e => e.CanExecuteWorkflows()).Returns(() => !shutdown.HasBegun);
        var provider = new WorkflowLockProvider(
            GrantingStore().Object,
            heartbeatStore.Object,
            eligibility.Object,
            Options.Create(new WorkflowLockOptions { RenewalInterval = TimeSpan.FromMilliseconds(20) }),
            new FakeTimeProvider(DateTimeOffset.UtcNow),
            shutdown,
            NullLogger<WorkflowLockProvider>.Instance);

        await provider.Start();
        await beatsWhileShuttingDown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        heartbeatStore.Verify(s => s.RemoveAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        await provider.Stop();
        heartbeatStore.Verify(s => s.RemoveAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static Mock<IWorkflowLockStore> GrantingStore()
    {
        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return store;
    }

    private static void VerifyNeverReleased(Mock<IWorkflowLockStore> store) => store.Verify(
        s => s.ReleaseAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

    [Fact]
    public async Task Stop_DoesNotThrow_WhenNothingWasEverAcquiredOrStarted()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new Mock<IWorkflowLockStore>();
        var provider = CreateProvider(store, timeProvider);

        await Should.NotThrowAsync(() => provider.Stop());
    }

    [Fact]
    public async Task Stop_CalledTwice_DoesNotThrow()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var options = new WorkflowLockOptions { RenewalInterval = TimeSpan.FromMilliseconds(50) };

        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        store.Setup(s => s.RenewAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        store.Setup(s => s.ReleaseAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var provider = CreateProvider(store, timeProvider, options);

        await provider.AcquireLock("owned-1", CancellationToken.None);
        await provider.Start();
        await provider.Stop();

        await Should.NotThrowAsync(() => provider.Stop());
    }

    [Fact]
    public async Task FailedAcquire_IsNotTrackedAsOwned_SoReleaseIsNotCalledForIt()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var released = new List<string>();

        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        store.Setup(s => s.ReleaseAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback<string, Guid, CancellationToken>((id, _, _) => released.Add(id))
            .Returns(Task.CompletedTask);

        var provider = CreateProvider(store, timeProvider);

        var acquired = await provider.AcquireLock("never-owned", CancellationToken.None);
        acquired.ShouldBeFalse();

        await provider.Start();
        await provider.Stop();

        released.ShouldNotContain("never-owned");
        store.Verify(s => s.ReleaseAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Start_WritesHeartbeat_WithTheLeaseOwnerToken_AndStopRemovesIt()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var options = new WorkflowLockOptions { RenewalInterval = TimeSpan.FromMilliseconds(30) };

        Guid? leaseToken = null;
        var store = new Mock<IWorkflowLockStore>();
        store.Setup(s => s.TryAcquireAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<string, Guid, DateTime, DateTime, CancellationToken>((_, token, _, _, _) => leaseToken = token)
            .ReturnsAsync(true);

        var beats = 0;
        Guid? heartbeatNode = null;
        var heartbeatStore = new Mock<IWorkflowNodeHeartbeatStore>();
        heartbeatStore.Setup(s => s.BeatAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, DateTime, CancellationToken>((node, _, _) =>
            {
                heartbeatNode = node;
                Interlocked.Increment(ref beats);
            })
            .Returns(Task.CompletedTask);

        var provider = CreateProvider(store, timeProvider, options, heartbeatStore);
        await provider.AcquireLock("lock-1", CancellationToken.None);
        await provider.Start();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (Volatile.Read(ref beats) < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        await provider.Stop();

        Volatile.Read(ref beats).ShouldBeGreaterThanOrEqualTo(2);
        heartbeatNode.ShouldBe(leaseToken);
        heartbeatStore.Verify(s => s.RemoveAsync(leaseToken!.Value, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Start_PrunesHeartbeatsOlderThanTheStaleLeaseMultiple_AfterEachBeat()
    {
        var now = new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var options = new WorkflowLockOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(30),
            RenewalInterval = TimeSpan.FromMilliseconds(30),
        };

        var prunes = 0;
        DateTime? staleBefore = null;
        var heartbeatStore = new Mock<IWorkflowNodeHeartbeatStore>();
        heartbeatStore.Setup(s => s.RemoveStaleAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<DateTime, CancellationToken>((cutoff, _) =>
            {
                staleBefore = cutoff;
                Interlocked.Increment(ref prunes);
            })
            .Returns(Task.CompletedTask);

        var provider = CreateProvider(new Mock<IWorkflowLockStore>(), timeProvider, options, heartbeatStore);
        await provider.Start();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (Volatile.Read(ref prunes) < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        await provider.Stop();

        Volatile.Read(ref prunes).ShouldBeGreaterThanOrEqualTo(2);
        staleBefore.ShouldBe(now.UtcDateTime - options.LeaseDuration * WorkflowNodeHeartbeat.StaleLeaseMultiple);
    }

    [Fact]
    public async Task Start_DoesNotWriteHeartbeat_WhenNodeIsNotEligibleToExecuteWorkflows()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var options = new WorkflowLockOptions { RenewalInterval = TimeSpan.FromMilliseconds(20) };
        var store = new Mock<IWorkflowLockStore>();
        var heartbeatStore = new Mock<IWorkflowNodeHeartbeatStore>();

        var provider = CreateProvider(store, timeProvider, options, heartbeatStore, eligible: false);
        await provider.Start();
        await Task.Delay(150);
        await provider.Stop();

        heartbeatStore.Verify(
            s => s.BeatAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
        heartbeatStore.Verify(s => s.RemoveAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
