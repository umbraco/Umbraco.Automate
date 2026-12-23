using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Persistence.Scoping;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Extensions;
using Umbraco.Automate.Persistence;
using Umbraco.Automate.Persistence.Workflows;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;
using Umbraco.Automate.Tests.Common.Fixtures;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Scoping;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Services;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Two real WorkflowCore hosts on one database, wired as production wires a node: the lease-backed
/// lock provider, the EF persistence provider and the cancellation middleware. Node B starts a run
/// and then fails in different ways while it is in the first step; node A is the survivor (#670).
/// Node A never ran the automation, so it has to build the definition itself (#799).
/// </summary>
[Collection("WorkflowHost")]
public sealed class TwoNodeTakeoverTests : IAsyncLifetime
{
    private const string GatedStepAlias = "test.gatedStep";
    private const string FollowingStepAlias = "test.followingStep";

    // Long enough that a live node's renewals are never late on a busy agent.
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RenewalInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    private static readonly TimeSpan EnginePollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(500);

    private readonly SharedSqliteDatabase _database = new(busyTimeoutSeconds: 30);
    private readonly Probe _probe = new();
    private readonly List<Node> _nodes = [];
    private readonly Automation _automation;
    private volatile bool _automationDeleted;
    private int _failingLoads;

    public TwoNodeTakeoverTests()
    {
        var first = Step(GatedStepAlias, "first");
        first.ErrorBehavior = StepErrorBehavior.Suspend;
        var second = Step(FollowingStepAlias, "second");

        _automation = new AutomationBuilder()
            .WithAlias("test-two-node-takeover")
            .WithName("Test Two Node Takeover")
            .WithManualTrigger()
            .AddStep(first)
            .AddStep(second)
            .WithTriggerConnection(first.Id)
            .WithConnection(first.Id, second.Id)
            .Build();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // A step still waiting would keep its host from stopping.
        _probe.OpenGate();

        foreach (var node in Enumerable.Reverse(_nodes))
        {
            await node.Host.DisposeAsync();
        }

        await DeleteDatabaseAsync();
    }

    // A host's stop does not wait for a poll already under way, which holds the file open a moment.
    private async Task DeleteDatabaseAsync()
    {
        var deadline = DateTime.UtcNow + TestTimeouts.WorkflowWait;
        using var poll = new PeriodicTimer(PollInterval);
        while (true)
        {
            try
            {
                _database.Dispose();
                return;
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await poll.WaitForNextTickAsync();
            }
        }
    }

    [Fact]
    public async Task NodeDiesMidStep_TheSurvivorFailsTheRunInsteadOfRepeatingTheStep()
    {
        var (b, a, instanceId) = await StartRunOnBAsync();

        b.Locks.Die();
        b.Heartbeats.Die();
        await WaitForAsync(() => a.Locks.ReleaseCount(instanceId) > 0, "node A to take the lease and release it");

        _probe.Executions.ShouldBe(["B:first"]);

        await using var db = _database.CreateContext();
        var run = await db.AutomationRuns.SingleAsync();
        run.Status.ShouldBe((int)AutomationRunStatus.Failed);
        run.Error.ShouldBe("Recovered after application restart — workflow was interrupted");
        (await db.StepRuns.SingleAsync()).Status.ShouldBe((int)StepRunStatus.Failed);
        (await db.WorkflowInstances.SingleAsync()).Status.ShouldBe((int)WorkflowStatus.Terminated);
        (await db.OutboxMessages.SingleAsync(m => m.Topic == InterruptedRunMessage.TopicName))
            .IdempotencyKey.ShouldBe(run.Id.ToString());
    }

    [Fact]
    public async Task NodeStopsBetweenPasses_TheSurvivorCompletesTheRun()
    {
        // Nothing here waits for a lease to expire, so one long enough that a stall cannot expire it.
        var (b, _, instanceId) = await StartRunOnBAsync(TimeSpan.FromSeconds(30));

        await StopBetweenPassesAsync(b, instanceId);

        await WaitForRunToFinishAsync();

        _probe.Executions.ShouldBe(["B:first", "A:second"]);

        await using var db = _database.CreateContext();
        (await db.AutomationRuns.SingleAsync()).Status.ShouldBe((int)AutomationRunStatus.Completed);
    }

    [Fact]
    public async Task AutomationDeletedBeforeTheTakeover_TheSurvivorTerminatesTheWorkflowAndFailsTheRun()
    {
        var (b, _, instanceId) = await StartRunOnBAsync(TimeSpan.FromSeconds(30));

        _automationDeleted = true;
        await StopBetweenPassesAsync(b, instanceId);

        await WaitForRunToFinishAsync();

        _probe.Executions.ShouldBe(["B:first"]);

        await using var db = _database.CreateContext();
        (await db.AutomationRuns.SingleAsync()).Status.ShouldBe((int)AutomationRunStatus.Failed);
        (await db.WorkflowInstances.SingleAsync()).Status.ShouldBe((int)WorkflowStatus.Terminated);
    }

    [Fact]
    public async Task SurvivorLacksTheStepType_TheRunWaitsForANodeThatHasIt()
    {
        var (b, a, instanceId) = await StartRunOnBAsync(TimeSpan.FromSeconds(30), survivorHasEveryStep: false);
        await StopBetweenPassesAsync(b, instanceId);

        // A loads the automation once a retry round, so its loads count the rounds.
        await WaitForAsync(() => a.Loads.Count >= 8, "node A to try the workflow over several rounds");
        var messages = a.Queue.WorkflowMessages(instanceId);
        var problems = a.Logs.WarningsAndErrors;
        var rounds = a.Loads.Count;

        _probe.Executions.ShouldBe(["B:first"]);

        // About two a round: the scheduled wake-up, and the poller finding the instance due. Without
        // postponing it is over seven, so the limit leaves room for a slow agent.
        messages.ShouldBeLessThanOrEqualTo(5 * rounds);

        // The compiler's warning about the missing step and the one about postponing.
        problems.ShouldBeLessThanOrEqualTo(3 * rounds);

        await using (var db = _database.CreateContext())
        {
            (await db.AutomationRuns.SingleAsync()).Status.ShouldBe((int)AutomationRunStatus.Running);
            (await db.WorkflowInstances.SingleAsync()).Status.ShouldBe((int)WorkflowStatus.Runnable);
        }

        await StartNodeAsync("C", TimeSpan.FromSeconds(30));
        await WaitForRunToFinishAsync();

        _probe.Executions.ShouldBe(["B:first", "C:second"]);

        await using var after = _database.CreateContext();
        (await after.AutomationRuns.SingleAsync()).Status.ShouldBe((int)AutomationRunStatus.Completed);
    }

    [Fact]
    public async Task LoadingTheAutomationFailsOnce_TheSurvivorCompletesTheRunLater()
    {
        var (b, a, instanceId) = await StartRunOnBAsync(TimeSpan.FromSeconds(30));

        _failingLoads = 1;
        await StopBetweenPassesAsync(b, instanceId);

        await WaitForRunToFinishAsync();

        _probe.Executions.ShouldBe(["B:first", "A:second"]);
        a.Loads.Count.ShouldBeGreaterThan(1);
        a.Logs.WarningsAndErrors.ShouldBeGreaterThan(0);

        await using var db = _database.CreateContext();
        (await db.AutomationRuns.SingleAsync()).Status.ShouldBe((int)AutomationRunStatus.Completed);
    }

    [Fact]
    public async Task LiveNodeLosesItsLease_TheStepRunsOnceAndNothingRunsAfterIt()
    {
        var (b, a, instanceId) = await StartRunOnBAsync();

        b.Locks.FailRenewals();
        await WaitForAsync(() => a.Locks.ReleaseCount(instanceId) > 0, "node A to take the lease and release it");

        // B is still in its step. Let it finish, save its own copy of the instance and carry on.
        _probe.OpenGate();
        await WaitForAsync(() => b.Locks.ReleaseCount(instanceId) > 0, "node B to finish its pass");
        await WaitForAsync(
            async db => (await db.WorkflowInstances.SingleAsync()).Status != (int)WorkflowStatus.Runnable,
            "the instance to stop being runnable");

        _probe.Executions.ShouldBe(["B:first"]);

        await using var db = _database.CreateContext();
        (await db.AutomationRuns.SingleAsync()).Status.ShouldBe((int)AutomationRunStatus.Failed);
        (await db.WorkflowInstances.SingleAsync()).Status.ShouldBe((int)WorkflowStatus.Terminated);

        // B saves the outcome of the step it was in over the failure A recorded for it.
        var step = await db.StepRuns.SingleAsync();
        step.Status.ShouldBe((int)StepRunStatus.Completed);
        step.Error.ShouldBeNull();
    }

    [Fact]
    public async Task NodeDiesAfterSuspendingTheWorkflow_TheRunCanBeResumedOnTheSurvivor()
    {
        var (b, a, _) = await StartRunOnBAsync();

        // B suspends the workflow because its step failed, but never releases the lease.
        b.Locks.Die();
        b.Heartbeats.Die();
        _probe.FailGatedStep = true;
        _probe.OpenGate();
        await WaitForAsync(
            async db => (await db.AutomationRuns.SingleAsync()).Status == (int)AutomationRunStatus.Suspended,
            "the run to be suspended");
        await WaitForAsync(
            async db => (await db.WorkflowLocks.SingleAsync(l => l.LockId == db.AutomationRuns.Single().WorkflowInstanceId))
                .ExpiresUtc < DateTime.UtcNow,
            "node B's lease to expire");

        _probe.FailGatedStep = false;
        var runId = (await a.Host.RunRepository.GetPagedByAutomationAsync(_automation.Id)).Items.Single().Id;
        (await a.Host.CreateRunService().ResumeRunAsync(runId)).ShouldBe(RunLifecycleResult.Success);

        await WaitForAsync(() => _probe.Executions.Count == 3, "node A to finish the run");
        _probe.Executions.ShouldBe(["B:first", "A:first", "A:second"]);
    }

    /// <summary>Starts node B, has it start the run and waits in its first step, then starts node A.</summary>
    private async Task<(Node B, Node A, string InstanceId)> StartRunOnBAsync(
        TimeSpan? leaseDuration = null, bool survivorHasEveryStep = true)
    {
        var lease = leaseDuration ?? LeaseDuration;
        var b = await StartNodeAsync("B", lease);
        await b.Host.TriggerAsync(_automation);
        await WaitForAsync(() => _probe.Executions.Count > 0, "node B to enter the first step");

        string instanceId = null!;
        await WaitForAsync(
            async db => (instanceId = (await db.AutomationRuns.SingleAsync()).WorkflowInstanceId!) is not null,
            "the run to get its workflow instance");

        // Started only now, so it cannot be the node that picks the run up first.
        var a = await StartNodeAsync("A", lease, survivorHasEveryStep);

        return (b, a, instanceId);
    }

    /// <summary>B finishes the pass it is in and releases the lease, but takes no new one before stopping.</summary>
    private async Task StopBetweenPassesAsync(Node b, string instanceId)
    {
        b.Locks.StopAcquiring();
        _probe.OpenGate();
        await WaitForAsync(() => b.Locks.ReleaseCount(instanceId) > 0, "node B to release the lease");
        _nodes.Remove(b);
        await b.Host.DisposeAsync();
    }

    private Task WaitForRunToFinishAsync()
        => WaitForAsync(
            async db => (await db.AutomationRuns.SingleAsync()).Status != (int)AutomationRunStatus.Running,
            "the run to finish");

    private async Task<Node> StartNodeAsync(string name, TimeSpan leaseDuration, bool hasEveryStep = true)
    {
        var queue = new CountingQueueProvider(new SingleNodeQueueProvider());
        var logs = new CountingLoggerProvider();
        var loads = new Counter();

        var host = await WorkflowEngineHost.StartAsync(
            deps => hasEveryStep
                ? [new GatedStepAction(deps, _probe, name), new FollowingStepAction(deps, _probe, name)]
                : [new GatedStepAction(deps, _probe, name)],
            configureWorkflow: options =>
            {
                options.UsePollInterval(EnginePollInterval);
                options.UseDistributedLockManager(sp => sp.GetRequiredService<WorkflowLockProvider>());
                options.UseQueueProvider(_ => queue);
            },
            configureServices: (services, dbContextFactory) =>
            {
                ConfigureServices(services, dbContextFactory, leaseDuration);
                services.AddLogging(b => b.AddProvider(logs));
                services.AddSingleton(AutomationStore(loads, queue));
                services.Configure<ExecutionOptions>(o =>
                {
                    o.PollInterval = EnginePollInterval;
                    o.DefaultRetryInterval = RetryInterval;
                });
            },
            createContext: _database.CreateContext);

        var node = new Node(
            host,
            host.Services.GetRequiredService<MortalLockStore>(),
            host.Services.GetRequiredService<MortalHeartbeatStore>(),
            queue,
            logs,
            loads);
        _nodes.Add(node);

        return node;
    }

    /// <summary>
    /// What a node reads the automation from. Each read of the version snapshot is counted, and the
    /// first one starts the node's queue count afresh.
    /// </summary>
    private IAutomationService AutomationStore(Counter loads, CountingQueueProvider queue)
    {
        Automation? Read() => _automationDeleted ? null : _automation;

        var service = new Mock<IAutomationService>();
        service.Setup(s => s.GetAutomationVersionSnapshotAsync(
                _automation.Id, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                // What the poller queued while another node still held the run says nothing about retries.
                if (loads.Increment() == 1)
                {
                    queue.ResetCount();
                }

                return Interlocked.Decrement(ref _failingLoads) >= 0
                    ? throw new InvalidOperationException("The database is not there.")
                    : Read();
            });
        service.Setup(s => s.GetAutomationAsync(_automation.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Read);

        return service.Object;
    }

    private static void ConfigureServices(
        IServiceCollection services, TestDbContextFactory dbContextFactory, TimeSpan leaseDuration)
    {
        // Without this a node that found the instance locked would not look at it again for minutes.
        services.AddSingleton<IGreyList, NoGreyList>();

        services.AddSingleton<IDetachedDbContextFactory<UmbracoAutomateDbContext>>(dbContextFactory);
        services.AddSingleton<EFCoreWorkflowLockStore>();
        services.AddSingleton<EFCoreWorkflowNodeHeartbeatStore>();
        services.AddSingleton(sp => new MortalLockStore(sp.GetRequiredService<EFCoreWorkflowLockStore>()));
        services.AddSingleton(sp => new MortalHeartbeatStore(sp.GetRequiredService<EFCoreWorkflowNodeHeartbeatStore>()));
        services.AddSingleton<IWorkflowLockStore>(sp => sp.GetRequiredService<MortalLockStore>());
        services.AddSingleton<IWorkflowNodeHeartbeatStore>(sp => sp.GetRequiredService<MortalHeartbeatStore>());
        services.AddSingleton(Mock.Of<IExecutionNodeEligibility>(e => e.CanExecuteWorkflows() == true));
        services.AddSingleton(Options.Create(
            new WorkflowLockOptions { LeaseDuration = leaseDuration, RenewalInterval = RenewalInterval }));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<WorkflowEngineShutdown>();
        services.AddSingleton<WorkflowLockProvider>();

        services.AddSingleton<EFCoreWorkflowPersistenceProvider>();
        services.AddSingleton<IPersistenceProvider>(sp => sp.GetRequiredService<EFCoreWorkflowPersistenceProvider>());
        services.AddSingleton<IWorkflowRepository>(sp => sp.GetRequiredService<EFCoreWorkflowPersistenceProvider>());
        services.AddSingleton<ISubscriptionRepository>(sp => sp.GetRequiredService<EFCoreWorkflowPersistenceProvider>());
        services.AddSingleton<IEventRepository>(sp => sp.GetRequiredService<EFCoreWorkflowPersistenceProvider>());

        services.AddMemoryCache();
        services.AddWorkflowStepMiddleware<RunCancellationStepMiddleware>();
        services.ReplaceWorkflowExecutor();

        var scopeProvider = new Mock<ICoreScopeProvider> { DefaultValue = DefaultValue.Mock };
        services.AddSingleton(scopeProvider.Object);
        services.AddSingleton(Mock.Of<IEventMessagesFactory>(f => f.Get() == new EventMessages()));
        services.AddSingleton<RunFinalizer>();
    }

    private Task WaitForAsync(Func<bool> condition, string what)
        => WaitForAsync(_ => Task.FromResult(condition()), what);

    private async Task WaitForAsync(Func<UmbracoAutomateDbContext, Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.WorkflowWait;
        using var poll = new PeriodicTimer(PollInterval);
        while (DateTime.UtcNow < deadline)
        {
            await using (var db = _database.CreateContext())
            {
                if (await condition(db))
                {
                    return;
                }
            }

            await poll.WaitForNextTickAsync();
        }

        throw new TimeoutException($"Timed out after {TestTimeouts.WorkflowWait} waiting for {what}.");
    }

    private static StepConfiguration Step(string actionAlias, string alias) => new()
    {
        Id = Guid.NewGuid(),
        ActionAlias = actionAlias,
        Name = alias,
        Alias = alias,
        Settings = new Dictionary<string, object?>(),
    };

    private sealed record Node(
        WorkflowEngineHost Host,
        MortalLockStore Locks,
        MortalHeartbeatStore Heartbeats,
        CountingQueueProvider Queue,
        CountingLoggerProvider Logs,
        Counter Loads);

    private sealed class Counter
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public int Increment() => Interlocked.Increment(ref _count);
    }

    /// <summary>A node's queue, counting how often each workflow goes into it.</summary>
    private sealed class CountingQueueProvider(IQueueProvider inner) : IQueueProvider
    {
        private readonly ConcurrentDictionary<string, int> _workflowMessages = new();

        public bool IsDequeueBlocking => inner.IsDequeueBlocking;

        public int WorkflowMessages(string instanceId) => _workflowMessages.GetValueOrDefault(instanceId);

        public void ResetCount() => _workflowMessages.Clear();

        public Task QueueWork(string id, QueueType queue)
        {
            if (queue == QueueType.Workflow)
            {
                _workflowMessages.AddOrUpdate(id, 1, (_, count) => count + 1);
            }

            return inner.QueueWork(id, queue);
        }

        public Task<string> DequeueWork(QueueType queue, CancellationToken cancellationToken)
            => inner.DequeueWork(queue, cancellationToken);

        public Task Start() => inner.Start();

        public Task Stop() => inner.Stop();

        public void Dispose() => inner.Dispose();
    }

    /// <summary>Counts the warnings and errors a node logs.</summary>
    private sealed class CountingLoggerProvider : ILoggerProvider, ILogger
    {
        private readonly Counter _warningsAndErrors = new();

        public int WarningsAndErrors => _warningsAndErrors.Count;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                _warningsAndErrors.Increment();
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>What the steps of both nodes did, and the gate the first execution waits at.</summary>
    private sealed class Probe
    {
        private readonly ConcurrentQueue<string> _executions = new();
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _gatedEntries;

        public volatile bool FailGatedStep;

        public IReadOnlyList<string> Executions => [.. _executions];

        public void Record(string node, string step) => _executions.Enqueue($"{node}:{step}");

        // Only the first entry waits, so a repeat of the step shows up as a second execution.
        public Task WaitAtGateAsync() => Interlocked.Increment(ref _gatedEntries) == 1 ? _gate.Task : Task.CompletedTask;

        public void OpenGate() => _gate.TrySetResult();
    }

    /// <summary>A node's lock store, which can be made to fail the ways a node fails.</summary>
    private sealed class MortalLockStore(IWorkflowLockStore inner) : IWorkflowLockStore
    {
        private readonly ConcurrentDictionary<string, int> _releases = new();
        private volatile bool _dead;
        private volatile bool _acquiringStopped;
        private volatile bool _renewalsFail;

        /// <summary>Stops every write, as a killed process would.</summary>
        public void Die() => _dead = true;

        public void StopAcquiring() => _acquiringStopped = true;

        public void FailRenewals() => _renewalsFail = true;

        public int ReleaseCount(string lockId) => _releases.GetValueOrDefault(lockId);

        public async Task<bool> TryAcquireAsync(
            string lockId, Guid ownerToken, DateTime nowUtc, DateTime expiresUtc, CancellationToken cancellationToken)
            => !_dead
                && !_acquiringStopped
                && await inner.TryAcquireAsync(lockId, ownerToken, nowUtc, expiresUtc, cancellationToken);

        public async Task ReleaseAsync(string lockId, Guid ownerToken, CancellationToken cancellationToken)
        {
            if (_dead)
            {
                return;
            }

            await inner.ReleaseAsync(lockId, ownerToken, cancellationToken);
            _releases.AddOrUpdate(lockId, 1, (_, count) => count + 1);
        }

        public Task RenewAsync(
            IReadOnlyCollection<string> lockIds, Guid ownerToken, DateTime expiresUtc, CancellationToken cancellationToken)
        {
            if (_renewalsFail)
            {
                throw new InvalidOperationException("Renewal failed.");
            }

            return _dead ? Task.CompletedTask : inner.RenewAsync(lockIds, ownerToken, expiresUtc, cancellationToken);
        }
    }

    private sealed class MortalHeartbeatStore(IWorkflowNodeHeartbeatStore inner) : IWorkflowNodeHeartbeatStore
    {
        private volatile bool _dead;

        public void Die() => _dead = true;

        public Task BeatAsync(Guid nodeId, DateTime nowUtc, CancellationToken cancellationToken)
            => _dead ? Task.CompletedTask : inner.BeatAsync(nodeId, nowUtc, cancellationToken);

        public Task RemoveAsync(Guid nodeId, CancellationToken cancellationToken)
            => _dead ? Task.CompletedTask : inner.RemoveAsync(nodeId, cancellationToken);

        public Task RemoveStaleAsync(DateTime staleBeforeUtc, CancellationToken cancellationToken)
            => _dead ? Task.CompletedTask : inner.RemoveStaleAsync(staleBeforeUtc, cancellationToken);
    }

    [Action(GatedStepAlias, "Gated Step", Description = "Waits at a gate.", Group = "Test")]
    private sealed class GatedStepAction(ActionInfrastructure infrastructure, Probe probe, string node)
        : ActionBase<NoSettings>(infrastructure)
    {
        public override async Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
        {
            probe.Record(node, "first");
            await probe.WaitAtGateAsync();
            return probe.FailGatedStep
                ? ActionResult.Failed(new InvalidOperationException("The step failed"), StepRunErrorCategory.Validation)
                : ActionResult.Success();
        }
    }

    [Action(FollowingStepAlias, "Following Step", Description = "Records that it ran.", Group = "Test")]
    private sealed class FollowingStepAction(ActionInfrastructure infrastructure, Probe probe, string node)
        : ActionBase<NoSettings>(infrastructure)
    {
        public override Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
        {
            probe.Record(node, "second");
            return Task.FromResult(ActionResult.Success());
        }
    }

    private sealed class NoSettings;
}
