using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core;
using Umbraco.Automate.Core.Actions;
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

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Servers on one database that shut down cleanly while a step is running. Each is started and
/// stopped by the real <see cref="WorkflowHostLifecycle"/>, startup recovery included. Servers that
/// crash are in <see cref="TwoNodeTakeoverTests"/>.
/// </summary>
[Collection("WorkflowHost")]
public sealed class CleanShutdownTests : IAsyncLifetime
{
    private const string GatedStepAlias = "test.gatedStep";
    private const string FollowingStepAlias = "test.followingStep";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    // The .NET host's default, which bounds the whole shutdown.
    private static readonly TimeSpan HostShutdownTimeout = TimeSpan.FromSeconds(30);

    private readonly SharedSqliteDatabase _database = new(busyTimeoutSeconds: 30);
    private readonly Probe _probe;
    private readonly List<Node> _nodes = [];
    private readonly StepConfiguration _first = Step(GatedStepAlias, "first");
    private readonly StepConfiguration _second = Step(FollowingStepAlias, "second");
    private readonly StepConfiguration _branch = Step(GatedStepAlias, "branch");
    private readonly StepConfiguration _split = Step(FollowingStepAlias, "split");
    private Automation _automation;

    public CleanShutdownTests()
    {
        _probe = new Probe([_first, _second, _branch, _split]);
        _automation = NewAutomation()
            .WithTriggerConnection(_first.Id)
            .WithConnection(_first.Id, _second.Id)
            .Build();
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

    [Fact]
    public async Task StepFinishesInTime_TheOtherServerCarriesTheRunOn()
    {
        var b = await StartRunOnBAsync();
        await StartNodeAsync("A");

        var stopping = await BeginStopAsync(b);
        _probe.OpenGate();
        await stopping;
        await WaitForRunToEndAsync();

        _probe.Executions.ShouldBe(["B:first", "A:second"]);
        await ShouldHaveEndedAsync(AutomationRunStatus.Completed);
    }

    [Fact]
    public async Task StepDoesNotFinish_TheOtherServerFailsTheRun()
    {
        var b = await StartRunOnBAsync(TimeSpan.FromMilliseconds(500));
        await StartNodeAsync("A");

        await await BeginStopAsync(b);
        await WaitForRunToEndAsync();

        _probe.Executions.ShouldBe(["B:first"]);
        await ShouldHaveEndedAsync(AutomationRunStatus.Failed);
    }

    [Fact]
    public async Task StepFinishesInTime_TheRunCarriesOnAfterARestart()
    {
        var b = await StartRunOnBAsync();

        var stopping = await BeginStopAsync(b);
        _probe.OpenGate();
        await stopping;
        await StartNodeAsync("A");
        await WaitForRunToEndAsync();

        _probe.Executions.ShouldBe(["B:first", "A:second"]);
        await ShouldHaveEndedAsync(AutomationRunStatus.Completed);
    }

    // Both branches are in the same execution pass, which goes on to the other once one is done. Which
    // comes first varies, so both are gated.
    [Fact]
    public async Task ParallelBranchNotStarted_IsLeftForTheOtherServer()
    {
        _automation = NewAutomation()
            .AddStep(_split)
            .AddStep(_branch)
            .WithTriggerConnection(_split.Id)
            .WithConnection(_split.Id, _first.Id)
            .WithConnection(_split.Id, _branch.Id)
            .Build();
        var b = await StartRunOnBAsync();
        await StartNodeAsync("A");

        var stopping = await BeginStopAsync(b);
        _probe.OpenGate();
        await stopping;
        await WaitForRunToEndAsync();

        string.Join(", ", _probe.Executions)
            .ShouldBeOneOf("B:split, B:first, A:branch", "B:split, B:branch, A:first");
        await ShouldHaveEndedAsync(AutomationRunStatus.Completed);
    }

    [Fact]
    public async Task WorkflowPostponedBecauseItCannotBeBuilt_IsLeftForAServerThatCan()
    {
        var b = await StartRunOnBAsync();
        var a = await StartNodeAsync("A", store: new AutomationStore { HasVersion = false });
        _probe.OpenGate();
        await await BeginStopAsync(b);
        await WaitForAsync(
            async db => (await db.WorkflowInstances.SingleAsync()).NextExecution > DateTime.UtcNow.Ticks,
            "node A to postpone the workflow");

        await await BeginStopAsync(a);
        await StartNodeAsync("C");
        await WaitForRunToEndAsync();

        _probe.Executions.ShouldBe(["B:first", "C:second"]);
        await ShouldHaveEndedAsync(AutomationRunStatus.Completed);
    }

    // No step is running while A loads the automation, so the run must not count as interrupted, however
    // long loading takes.
    [Fact]
    public async Task AutomationStillLoading_TheRunIsLeftForAnotherServer()
    {
        var b = await StartRunOnBAsync();
        var store = new AutomationStore { HasVersion = false };
        var a = await StartNodeAsync("A", TimeSpan.FromSeconds(10), store);
        store.HoldLoads();
        _probe.OpenGate();
        await await BeginStopAsync(b);
        await WaitForAsync(_ => Task.FromResult(store.IsLoading), "node A to load the automation");

        await await BeginStopAsync(a);
        await StartNodeAsync("C");
        await WaitForRunToEndAsync();

        _probe.Executions.ShouldBe(["B:first", "C:second"]);
        await ShouldHaveEndedAsync(AutomationRunStatus.Completed);
    }

    [Fact]
    public async Task NothingRunning_StopsAtOnce()
    {
        var node = await StartNodeAsync("B");

        var elapsed = Stopwatch.StartNew();
        await await BeginStopAsync(node);

        elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3));
    }

    private AutomationBuilder NewAutomation() => new AutomationBuilder()
        .WithAlias("test-clean-shutdown")
        .WithName("Test Clean Shutdown")
        .WithManualTrigger()
        .AddStep(_first)
        .AddStep(_second);

    /// <summary>Starts node B and has it start the run, which waits at the gate.</summary>
    private async Task<Node> StartRunOnBAsync(TimeSpan? gracePeriod = null)
    {
        var b = await StartNodeAsync("B", gracePeriod);
        await b.Host.TriggerAsync(_automation);
        await WaitForAsync(_ => Task.FromResult(_probe.IsGateReached), "node B to reach the gate");
        await WaitForAsync(
            async db => (await db.AutomationRuns.SingleAsync()).WorkflowInstanceId is not null,
            "the run to get its workflow instance");

        return b;
    }

    private async Task<Node> StartNodeAsync(string name, TimeSpan? gracePeriod = null, AutomationStore? store = null)
    {
        var host = await WorkflowEngineHost.StartAsync(
            deps => [new GatedStepAction(deps, _probe, name), new FollowingStepAction(deps, _probe, name)],
            configureWorkflow: options =>
            {
                options.UsePollInterval(TimeSpan.FromMilliseconds(100));
                options.UseDistributedLockManager(sp => sp.GetRequiredService<WorkflowLockProvider>());
            },
            configureServices: (services, dbContextFactory) => ConfigureServices(services, dbContextFactory, gracePeriod, store ?? new AutomationStore()),
            createContext: _database.CreateContext,
            startEngine: false);

        var node = new Node(host);
        _nodes.Add(node);

        host.Services.GetRequiredService<AutomateReadinessSignal>().Signal();
        await node.Lifecycle.StartAsync(CancellationToken.None);

        // The first heartbeat is written once the engine runs.
        var engineRuns = _nodes.Count(n => !n.IsStopping);
        await WaitForAsync(async db => await db.WorkflowNodeHeartbeats.CountAsync() == engineRuns, $"node {name} to start");

        return node;
    }

    private void ConfigureServices(
        IServiceCollection services, TestDbContextFactory dbContextFactory, TimeSpan? gracePeriod, AutomationStore store)
    {
        WorkflowEngineHost.AddProductionEngineServices(services, dbContextFactory);

        // Without this a node that found the instance locked would not look at it again for minutes.
        services.AddSingleton<IGreyList, NoGreyList>();

        services.AddSingleton<IDetachedDbContextFactory<UmbracoAutomateDbContext>>(dbContextFactory);
        services.AddSingleton<IDbContextFactory<UmbracoAutomateDbContext>>(dbContextFactory);
        services.AddSingleton<IWorkflowLockStore, EFCoreWorkflowLockStore>();
        services.AddSingleton<IWorkflowNodeHeartbeatStore, EFCoreWorkflowNodeHeartbeatStore>();
        services.AddSingleton(Mock.Of<IExecutionNodeEligibility>(e => e.CanExecuteWorkflows() == true));
        services.AddSingleton(Options.Create(
            new WorkflowLockOptions { RenewalInterval = TimeSpan.FromMilliseconds(200) }));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(gracePeriod is null
            ? new WorkflowEngineShutdown()
            : new WorkflowEngineShutdown { GracePeriod = gracePeriod.Value });
        services.AddSingleton<WorkflowLockProvider>();

        var automationService = new Mock<IAutomationService>();
        automationService
            .Setup(s => s.GetAutomationVersionSnapshotAsync(_automation.Id, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, int _, CancellationToken cancellationToken) =>
            {
                await store.LoadAsync(cancellationToken);
                return store.HasVersion ? _automation : null;
            });
        automationService
            .Setup(s => s.GetAutomationAsync(_automation.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => NewAutomation().WithVersion(_automation.Version + 1).Build());
        services.AddSingleton(automationService.Object);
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

    /// <summary>
    /// Has the server shut down as the .NET host does, and waits until it has begun to. The returned
    /// task ends when it has stopped.
    /// </summary>
    private async Task<Task> BeginStopAsync(Node node)
    {
        var stopping = node.StopAsync();
        var shutdown = node.Host.Services.GetRequiredService<WorkflowEngineShutdown>();
        await WaitForAsync(_ => Task.FromResult(shutdown.HasBegun), "the shutdown to begin");
        return stopping;
    }

    private Task WaitForRunToEndAsync() => WaitForAsync(
        async db => (await db.AutomationRuns.SingleAsync()).Status != (int)AutomationRunStatus.Running,
        "the run to end");

    private async Task ShouldHaveEndedAsync(AutomationRunStatus status)
    {
        await using var db = _database.CreateContext();
        (await db.AutomationRuns.SingleAsync()).Status.ShouldBe((int)status);
    }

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

    private static StepConfiguration Step(string actionAlias, string alias) => new()
    {
        Id = Guid.NewGuid(),
        ActionAlias = actionAlias,
        Name = alias,
        Alias = alias,
        Settings = new Dictionary<string, object?>(),
    };

    private sealed class Node(WorkflowEngineHost host)
    {
        private Task? _stopping;

        public WorkflowEngineHost Host { get; } = host;

        public WorkflowHostLifecycle Lifecycle { get; } = host.Services.GetRequiredService<WorkflowHostLifecycle>();

        public bool IsStopping => _stopping is not null;

        public Task StopAsync() => _stopping ??= StopCoreAsync();

        private async Task StopCoreAsync()
        {
            Host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            using var timeout = new CancellationTokenSource(HostShutdownTimeout);
            await Lifecycle.StopAsync(timeout.Token);
        }
    }

    /// <summary>What a node can load of the automation, and whether loading ever ends.</summary>
    private sealed class AutomationStore
    {
        private TaskCompletionSource? _hold;
        private volatile bool _isLoading;

        public bool HasVersion { get; init; } = true;

        public bool IsLoading => _isLoading;

        public void HoldLoads() => _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task LoadAsync(CancellationToken cancellationToken)
        {
            if (_hold is null)
            {
                return;
            }

            _isLoading = true;
            await _hold.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>What the steps of every node did, and the gate the first execution waits at.</summary>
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
