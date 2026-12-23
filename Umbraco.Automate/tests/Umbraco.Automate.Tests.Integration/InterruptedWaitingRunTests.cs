using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.BuiltIn;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Persistence.Scoping;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Extensions;
using Umbraco.Automate.Persistence;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Persistence.Workflows;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;
using Umbraco.Automate.Tests.Common.Fixtures;
using Umbraco.Cms.Core.Sync;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Servers on one database whose run has one branch waiting, for an approval or a delay, while a step
/// in another branch is cut short (#824). Each server is started and stopped by the real
/// <see cref="WorkflowHostLifecycle"/>, startup recovery included.
/// </summary>
[Collection("WorkflowHost")]
public sealed class InterruptedWaitingRunTests : IAsyncLifetime
{
    private const string GatedStepAlias = "test.gatedStep";
    private const string FollowingStepAlias = "test.followingStep";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan HostShutdownTimeout = TimeSpan.FromSeconds(30);

    private readonly SharedSqliteDatabase _database = new(busyTimeoutSeconds: 30);
    private readonly List<Node> _nodes = [];
    private readonly StepConfiguration _split = Step(FollowingStepAlias, "split");
    private readonly StepConfiguration _before = Step(FollowingStepAlias, "before");
    private readonly StepConfiguration _long = Step(GatedStepAlias, "long");
    private readonly StepConfiguration _approved = Step(FollowingStepAlias, "approved");
    private readonly StepConfiguration _approval = Step(
        RequestApprovalAction.ApprovalActionAlias, "approval", new() { ["prompt"] = "Please approve" });
    private readonly StepConfiguration _delay = Step(
        "umbracoAutomate.delay", "delay", new() { ["duration"] = "01:00:00" });
    private readonly Probe _probe;
    private Automation _automation = null!;

    public InterruptedWaitingRunTests() => _probe = new Probe([_split, _before, _long, _approved]);

    public enum Waiting
    {
        Approval,
        Delay,
    }

    public enum Stop
    {
        Crash,
        Shutdown,
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _probe.OpenGate();

        foreach (var node in Enumerable.Reverse(_nodes))
        {
            await node.StopAsync();
            await node.Host.DisposeAsync();
        }

        await DeleteDatabaseAsync();
    }

    [Theory]
    [InlineData(Waiting.Approval, Stop.Crash)]
    [InlineData(Waiting.Approval, Stop.Shutdown)]
    [InlineData(Waiting.Delay, Stop.Crash)]
    [InlineData(Waiting.Delay, Stop.Shutdown)]
    public async Task StepCutShort_TheOtherServerFailsTheRunInsteadOfRepeatingTheStep(Waiting waiting, Stop stop)
    {
        var b = await StartRunOnBAsync(waiting);
        await StartNodeAsync("A");

        await StopAsync(b, stop);
        await WaitForRunToFailAsync();

        await ShouldHaveFailedOnceAsync(waiting);
    }

    [Theory]
    [InlineData(Waiting.Approval, Stop.Crash)]
    [InlineData(Waiting.Approval, Stop.Shutdown)]
    [InlineData(Waiting.Delay, Stop.Crash)]
    [InlineData(Waiting.Delay, Stop.Shutdown)]
    public async Task StepCutShort_TheRestartFailsTheRunInsteadOfRepeatingTheStep(Waiting waiting, Stop stop)
    {
        var b = await StartRunOnBAsync(waiting);

        await StopAsync(b, stop);
        await StartNodeAsync("A");
        await WaitForRunToFailAsync();

        await ShouldHaveFailedOnceAsync(waiting);
    }

    // A recovery that stopped halfway has ended the workflow but not yet failed its run.
    [Theory]
    [InlineData(Waiting.Approval)]
    [InlineData(Waiting.Delay)]
    public async Task StepCutShortAndTheWorkflowEnded_TheHourlyCleanupFailsTheRun(Waiting waiting)
    {
        var b = await StartRunOnBAsync(waiting);
        await StopAsync(b, Stop.Crash);
        await EndWorkflowAsync(DateTime.UtcNow.AddHours(-1));

        await CleanUpAsync();

        await ShouldHaveFailedOnceAsync(waiting);
    }

    // The decision can't reach the workflow while the other branch's step holds the lock.
    [Theory]
    [InlineData(Stop.Crash)]
    [InlineData(Stop.Shutdown)]
    public async Task ApprovedWhileTheOtherStepRan_TheStepIsNotRepeatedAndNothingFollows(Stop stop)
    {
        var b = await StartRunOnBAsync(Waiting.Approval);
        await ApproveAsync(b);

        await StopAsync(b, stop);
        await StartNodeAsync("A");
        await WaitForRunToFailAsync();
        await WaitForDecisionToBeHandledAsync();

        await ShouldHaveFailedOnceAsync(Waiting.Approval);
    }

    [Fact]
    public async Task ApprovedAfterTheRunFailed_StartsNothing()
    {
        var b = await StartRunOnBAsync(Waiting.Approval);
        await StopAsync(b, Stop.Crash);
        var a = await StartNodeAsync("A");
        await WaitForRunToFailAsync();

        await ApproveAsync(a);
        await WaitForDecisionToBeHandledAsync();

        await ShouldHaveFailedOnceAsync(Waiting.Approval);
    }

    [Theory]
    [InlineData(Stop.Crash)]
    [InlineData(Stop.Shutdown)]
    public async Task NothingCutShort_TheRunStillWaitsAndCompletesAfterTheApproval(Stop stop)
    {
        var b = await StartRunOnBAsync(Waiting.Approval);
        _probe.OpenGate();
        await WaitForAsync(
            async db => await db.StepRuns.AnyAsync(s => s.StepId == _long.Id && s.Status == (int)StepRunStatus.Completed)
                && await db.WorkflowInstances.AnyAsync(w => w.NextExecution == null),
            "only the approval to be left");

        await StopAsync(b, stop);
        var a = await StartNodeAsync("A");
        await CleanUpAsync();
        await ShouldStillWaitAsync();

        await ApproveAsync(a);
        await WaitForRunStatusAsync(AutomationRunStatus.Completed);

        _probe.Executions.ShouldBe(["B:split", "B:before", "B:long", "A:approved"]);
    }

    [Fact]
    public async Task StepStillRunningOnALiveServer_IsLeftAlone()
    {
        var b = await StartRunOnBAsync(Waiting.Approval);

        await StartNodeAsync("A");
        await CleanUpAsync();

        await ShouldStillWaitAsync();
        await using (var db = _database.CreateContext())
        {
            (await db.StepRuns.SingleAsync(s => s.StepId == _long.Id)).Status.ShouldBe((int)StepRunStatus.Running);
        }

        _probe.OpenGate();
        await ApproveAsync(b);
        await WaitForRunStatusAsync(AutomationRunStatus.Completed);

        _probe.Executions.Count(e => e.EndsWith(":long", StringComparison.Ordinal)).ShouldBe(1);
    }

    /// <summary>
    /// Starts server B and has it start the run, until one branch waits and the step in the other is at
    /// the gate. The step before it makes that a later pass, so the waiting is saved.
    /// </summary>
    private async Task<Node> StartRunOnBAsync(Waiting waiting)
    {
        var waitingStep = waiting == Waiting.Approval ? _approval : _delay;
        _automation = new AutomationBuilder()
            .WithAlias("test-interrupted-waiting-run")
            .WithName("Test Interrupted Waiting Run")
            .WithManualTrigger()
            .AddStep(_split)
            .AddStep(waitingStep)
            .AddStep(_before)
            .AddStep(_long)
            .AddStep(_approved)
            .WithTriggerConnection(_split.Id)
            .WithConnection(_split.Id, waitingStep.Id)
            .WithConnection(_split.Id, _before.Id)
            .WithConnection(_before.Id, _long.Id)
            .WithConnection(waitingStep.Id, _approved.Id)
            .Build();

        var b = await StartNodeAsync("B");
        await b.Host.TriggerAsync(_automation);
        await WaitForAsync(_ => Task.FromResult(_probe.IsGateReached), "server B to reach the gate");
        await WaitForAsync(
            async db => (await db.AutomationRuns.SingleAsync()).WorkflowInstanceId is not null,
            "the run to get its workflow instance");

        await using var saved = _database.CreateContext();
        (await saved.AutomationRuns.SingleAsync()).Status.ShouldBe(
            (int)(waiting == Waiting.Approval ? AutomationRunStatus.Suspended : AutomationRunStatus.Running));
        (await saved.StepRuns.SingleAsync(s => s.StepId == waitingStep.Id)).Status.ShouldBe(
            (int)(waiting == Waiting.Approval ? StepRunStatus.WaitingForInput : StepRunStatus.Sleeping));

        return b;
    }

    private static Task StopAsync(Node node, Stop stop)
    {
        if (stop == Stop.Shutdown)
        {
            return node.StopAsync();
        }

        node.Host.Services.GetRequiredService<MortalLockStore>().Die();
        node.Host.Services.GetRequiredService<MortalHeartbeatStore>().Die();
        return Task.CompletedTask;
    }

    private async Task<Node> StartNodeAsync(string name)
    {
        var host = await WorkflowEngineHost.StartAsync(
            deps =>
            [
                new GatedStepAction(deps, _probe, name),
                new FollowingStepAction(deps, _probe, name),
                new RequestApprovalAction(deps),
                new DelayAction(deps, NullLogger<DelayAction>.Instance),
            ],
            configureWorkflow: options =>
            {
                options.UsePollInterval(TimeSpan.FromMilliseconds(100));
                options.UseDistributedLockManager(sp => sp.GetRequiredService<WorkflowLockProvider>());
            },
            configureServices: ConfigureServices,
            createContext: _database.CreateContext,
            startEngine: false);

        var node = new Node(host);
        _nodes.Add(node);

        var earlierNodes = await ReadHeartbeatNodesAsync();
        host.Services.GetRequiredService<AutomateReadinessSignal>().Signal();
        await node.Lifecycle.StartAsync(CancellationToken.None);

        // The first heartbeat is written once recovery is done and the engine runs.
        await WaitForAsync(
            async db => await db.WorkflowNodeHeartbeats.AnyAsync(h => !earlierNodes.Contains(h.NodeId)),
            $"server {name} to start");

        return node;
    }

    private async Task<List<Guid>> ReadHeartbeatNodesAsync()
    {
        await using var db = _database.CreateContext();
        return await db.WorkflowNodeHeartbeats.Select(h => h.NodeId).ToListAsync();
    }

    private void ConfigureServices(IServiceCollection services, TestDbContextFactory dbContextFactory)
    {
        WorkflowEngineHost.AddProductionEngineServices(services, dbContextFactory);

        // Without this a node that found the instance locked would not look at it again for minutes.
        services.AddSingleton<IGreyList, NoGreyList>();

        services.AddSingleton<IDetachedDbContextFactory<UmbracoAutomateDbContext>>(dbContextFactory);
        services.AddSingleton<IDbContextFactory<UmbracoAutomateDbContext>>(dbContextFactory);
        services.AddSingleton<EFCoreWorkflowLockStore>();
        services.AddSingleton<EFCoreWorkflowNodeHeartbeatStore>();
        services.AddSingleton(sp => new MortalLockStore(sp.GetRequiredService<EFCoreWorkflowLockStore>()));
        services.AddSingleton(sp => new MortalHeartbeatStore(sp.GetRequiredService<EFCoreWorkflowNodeHeartbeatStore>()));
        services.AddSingleton<IWorkflowLockStore>(sp => sp.GetRequiredService<MortalLockStore>());
        services.AddSingleton<IWorkflowNodeHeartbeatStore>(sp => sp.GetRequiredService<MortalHeartbeatStore>());
        services.AddSingleton(Mock.Of<IExecutionNodeEligibility>(e => e.CanExecuteWorkflows() == true));
        services.AddSingleton(Options.Create(new WorkflowLockOptions
        {
            // Long enough that a live server's renewals are never late on a busy agent.
            LeaseDuration = TimeSpan.FromSeconds(3),
            RenewalInterval = TimeSpan.FromMilliseconds(200),
        }));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new WorkflowEngineShutdown { GracePeriod = TimeSpan.FromMilliseconds(500) });
        services.AddSingleton<WorkflowLockProvider>();

        services.AddSingleton(Mock.Of<IAutomationService>(s =>
            s.GetAutomationVersionSnapshotAsync(_automation.Id, It.IsAny<int>(), It.IsAny<CancellationToken>())
                == Task.FromResult<Automation?>(_automation)
            && s.GetAutomationAsync(_automation.Id, It.IsAny<CancellationToken>())
                == Task.FromResult<Automation?>(_automation)));
        services.ReplaceWorkflowExecutor();
        services.Configure<ExecutionOptions>(o =>
        {
            o.PollInterval = TimeSpan.FromMilliseconds(100);
            o.DefaultRetryInterval = TimeSpan.FromMilliseconds(500);
        });
        services.AddSingleton(Mock.Of<IServerRoleAccessor>(a => a.CurrentServerRole == ServerRole.Single));
        services.AddSingleton<IStuckRunRecovery, EFCoreStuckRunRecovery>();
        services.AddSingleton<WorkflowDefinitionRecovery>();
        services.AddSingleton<IHostApplicationLifetime, ApplicationLifetime>();
        services.AddSingleton<WorkflowHostLifecycle>();
    }

    private Task CleanUpAsync() => new EFCoreAbandonedRunCleanup(
            new TestDbContextFactory(_database.CreateContext),
            Options.Create(new WorkflowLockOptions()),
            TimeProvider.System,
            NullLogger<EFCoreAbandonedRunCleanup>.Instance)
        .CleanupAbandonedRunsAsync(CancellationToken.None);

    private async Task EndWorkflowAsync(DateTime endedUtc)
    {
        await using var db = _database.CreateContext();
        await db.WorkflowInstances.ExecuteUpdateAsync(s => s
            .SetProperty(w => w.Status, (int)WorkflowStatus.Terminated)
            .SetProperty(w => w.CompleteTime, endedUtc)
            .SetProperty(w => w.NextExecution, (long?)null));
    }

    private async Task ApproveAsync(Node node)
    {
        await using var db = _database.CreateContext();
        var runId = (await db.AutomationRuns.SingleAsync()).Id;
        await node.Host.WorkflowHost.PublishEvent(
            RequestApprovalAction.ApprovalEventName,
            $"{runId}:{_approval.Id}",
            new ApprovalDecision { Outcome = ApprovalOutcome.Approved, DecisionUtc = DateTime.UtcNow });
    }

    private Task WaitForDecisionToBeHandledAsync() => WaitForAsync(
        async db => await db.Events.AnyAsync(e => e.IsProcessed), "the decision to be handled");

    private async Task ShouldHaveFailedOnceAsync(Waiting waiting)
    {
        _probe.Executions.ShouldBe(["B:split", "B:before", "B:long"]);

        await using var db = _database.CreateContext();
        var run = await db.AutomationRuns.SingleAsync();
        run.Status.ShouldBe((int)AutomationRunStatus.Failed);
        run.Error.ShouldBe(AutomationRun.InterruptedError);
        (await db.WorkflowInstances.SingleAsync()).Status.ShouldBe((int)WorkflowStatus.Terminated);

        var interrupted = await db.StepRuns.SingleAsync(s => s.StepId == _long.Id);
        interrupted.Status.ShouldBe((int)StepRunStatus.Failed);
        interrupted.Error.ShouldBe(AutomationRun.InterruptedError);

        var waitingStepId = waiting == Waiting.Approval ? _approval.Id : _delay.Id;
        var waitingStep = await db.StepRuns.SingleAsync(s => s.StepId == waitingStepId);
        waitingStep.Status.ShouldBe((int)StepRunStatus.Cancelled);
        waitingStep.CompletedUtc.ShouldNotBeNull();
        waitingStep.Error.ShouldBe(waiting == Waiting.Approval
            ? "Step was awaiting input when the run ended"
            : "Step was sleeping when the run ended");

        (await db.OutboxMessages.SingleAsync(m => m.Topic == InterruptedRunMessage.TopicName))
            .IdempotencyKey.ShouldBe(run.Id.ToString());
    }

    private async Task ShouldStillWaitAsync()
    {
        await using var db = _database.CreateContext();
        (await db.AutomationRuns.SingleAsync()).Status.ShouldBe((int)AutomationRunStatus.Suspended);
        (await db.StepRuns.SingleAsync(s => s.StepId == _approval.Id)).Status.ShouldBe((int)StepRunStatus.WaitingForInput);
        (await db.WorkflowInstances.SingleAsync()).Status.ShouldBe((int)WorkflowStatus.Runnable);
        (await db.OutboxMessages.CountAsync()).ShouldBe(0);
    }

    private Task WaitForRunToFailAsync() => WaitForRunStatusAsync(AutomationRunStatus.Failed);

    private Task WaitForRunStatusAsync(AutomationRunStatus status) => WaitForAsync(
        async db => (await db.AutomationRuns.SingleAsync()).Status == (int)status, $"the run to be {status}");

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

        throw new TimeoutException(
            $"Timed out after {TestTimeouts.WorkflowWait} waiting for {what}. Steps run: {string.Join(", ", _probe.Executions)}.");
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

    private static StepConfiguration Step(string actionAlias, string alias, Dictionary<string, object?>? settings = null) => new()
    {
        Id = Guid.NewGuid(),
        ActionAlias = actionAlias,
        Name = alias,
        Alias = alias,
        Settings = settings ?? [],
    };

    private sealed class Node(WorkflowEngineHost host)
    {
        private Task? _stopping;

        public WorkflowEngineHost Host { get; } = host;

        public WorkflowHostLifecycle Lifecycle { get; } = host.Services.GetRequiredService<WorkflowHostLifecycle>();

        public Task StopAsync() => _stopping ??= StopCoreAsync();

        private async Task StopCoreAsync()
        {
            Host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            using var timeout = new CancellationTokenSource(HostShutdownTimeout);
            await Lifecycle.StopAsync(timeout.Token);
        }
    }

    /// <summary>What the steps of every server did, and the gate the first execution waits at.</summary>
    private sealed class Probe(IReadOnlyList<StepConfiguration> steps)
    {
        private readonly ConcurrentQueue<string> _executions = new();
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _gatedEntries;

        public IReadOnlyList<string> Executions => [.. _executions];

        public bool IsGateReached => Volatile.Read(ref _gatedEntries) > 0;

        public void Record(string node, Guid stepId)
            => _executions.Enqueue($"{node}:{steps.Single(s => s.Id == stepId).Alias}");

        // Only the first entry waits, so a repeat of the step shows up as a second execution.
        public Task WaitAtGateAsync(CancellationToken cancellationToken)
            => Interlocked.Increment(ref _gatedEntries) == 1 ? _gate.Task.WaitAsync(cancellationToken) : Task.CompletedTask;

        public void OpenGate() => _gate.TrySetResult();
    }

    [Action(GatedStepAlias, "Gated Step", Description = "Waits at a gate.", Group = "Test")]
    private sealed class GatedStepAction(ActionInfrastructure infrastructure, Probe probe, string node)
        : ActionBase<NoSettings>(infrastructure)
    {
        public override async Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
        {
            probe.Record(node, context.StepId);
            await probe.WaitAtGateAsync(cancellationToken);
            return ActionResult.Success();
        }
    }

    [Action(FollowingStepAlias, "Following Step", Description = "Records that it ran.", Group = "Test")]
    private sealed class FollowingStepAction(ActionInfrastructure infrastructure, Probe probe, string node)
        : ActionBase<NoSettings>(infrastructure)
    {
        public override Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
        {
            probe.Record(node, context.StepId);
            return Task.FromResult(ActionResult.Success());
        }
    }

    private sealed class NoSettings;
}
