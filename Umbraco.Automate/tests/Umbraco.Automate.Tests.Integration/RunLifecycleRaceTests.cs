using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Notifications;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Services;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Resuming, suspending and terminating a run while the engine changes that same run. Drives a real
/// WorkflowCore engine with production's persistence and run finalization; hooks around the engine and
/// the run repository make one side wait for the other, so each race happens every time (#796).
/// </summary>
[Collection("WorkflowHost")]
public class RunLifecycleRaceTests : IAsyncLifetime
{
    private const string FailureMessage = "The step failed";

    // Not Completed, although the step succeeds the second time: its first attempt counts as a failed step.
    private const AutomationRunStatus EndedAfterResume = AutomationRunStatus.Failed;

    private readonly StepScript _script = new();
    private readonly ConcurrentQueue<AutomationRunStatus> _completedNotifications = new();
    private readonly Mock<IEventAggregator> _eventAggregator = new();
    private readonly FillableQueue _queue = new();
    private readonly HookProxy _hostHooks;
    private readonly HookProxy _repositoryHooks;
    private readonly HookProxy _engineRepositoryHooks;
    private readonly IWorkflowHost _hookedHost;
    private readonly IAutomationRunRepository _hookedRepository;
    private readonly IAutomationRunRepository _hookedEngineRepository;

    private WorkflowEngineHost _host = null!;
    private AutomationRunService _runService = null!;

    public RunLifecycleRaceTests()
    {
        _hookedHost = DispatchProxy.Create<IWorkflowHost, HookProxy>();
        _hostHooks = (HookProxy)(object)_hookedHost;
        _hookedRepository = DispatchProxy.Create<IAutomationRunRepository, HookProxy>();
        _repositoryHooks = (HookProxy)(object)_hookedRepository;
        _hookedEngineRepository = DispatchProxy.Create<IAutomationRunRepository, HookProxy>();
        _engineRepositoryHooks = (HookProxy)(object)_hookedEngineRepository;
    }

    public async Task InitializeAsync()
    {
        var publisher = new Mock<IScopedNotificationPublisher>();
        publisher
            .Setup(p => p.Publish(It.IsAny<AutomationRunCompletedNotification>()))
            .Callback((INotification notification) =>
                _completedNotifications.Enqueue(((AutomationRunCompletedNotification)notification).Run.Status));

        _host = await WorkflowEngineHost.StartAsync(
            deps => [new ScriptedAction(deps, _script)],
            configureWorkflow: options =>
            {
                options.UsePollInterval(TestTimeouts.EventPollInterval);
                options.UseQueueProvider(_ => _queue);
            },
            configureServices: (services, dbContextFactory) =>
            {
                WorkflowEngineHost.AddProductionEngineServices(services, dbContextFactory, publisher.Object);
                services.AddSingleton(_eventAggregator.Object);
            },
            wrapRunRepository: repository =>
            {
                _engineRepositoryHooks.Inner = repository;
                return _hookedEngineRepository;
            });

        _hostHooks.Inner = _host.WorkflowHost;
        _repositoryHooks.Inner = _host.RunRepository;

        _runService = new AutomationRunService(
            _hookedRepository,
            Mock.Of<IRunDataSanitizer>(),
            _hookedHost,
            _eventAggregator.Object,
            NullLogger<AutomationRunService>.Instance);
    }

    public async Task DisposeAsync()
    {
        _script.OpenGate();
        await _host.DisposeAsync();
    }

    // --- Resume ---

    [Fact]
    public async Task Resume_WorkflowSuspendsAgainBeforeItReturns_LeavesTheRunSuspended()
    {
        _script.Failures = int.MaxValue;
        var run = await StartUntilSuspendedAsync();
        _hostHooks.After(nameof(IWorkflowHost.ResumeWorkflow), () => WaitForPassAsync(run, 2, WorkflowStatus.Suspended));

        (await _runService.ResumeRunAsync(run.Id)).ShouldBe(RunLifecycleResult.Success);

        (await GetRunAsync(run.Id)).Status.ShouldBe(AutomationRunStatus.Suspended);
    }

    [Fact]
    public async Task Resume_WorkflowFinishesBeforeItReturns_LeavesTheRunEnded()
    {
        _script.Failures = 1;
        var run = await StartUntilSuspendedAsync();
        _hostHooks.After(nameof(IWorkflowHost.ResumeWorkflow), () => WaitForPassAsync(run, 2, WorkflowStatus.Complete));

        (await _runService.ResumeRunAsync(run.Id)).ShouldBe(RunLifecycleResult.Success);

        (await GetRunAsync(run.Id)).Status.ShouldBe(EndedAfterResume);
    }

    [Fact]
    public async Task Resume_PublishesOneNotification()
    {
        _script.Failures = 1;
        var run = await StartUntilSuspendedAsync();

        await _runService.ResumeRunAsync(run.Id);

        ShouldHavePublishedResumed(Times.Once());
    }

    [Fact]
    public async Task Resume_TwiceAtOnce_OneWinsAndTheOtherIsRefused()
    {
        _script.Failures = 1;
        var run = await StartUntilSuspendedAsync();
        var bothRead = new Barrier(2);
        _repositoryHooks.After(nameof(IAutomationRunRepository.GetAsync), () => Task.Run(
            () => bothRead.SignalAndWait(TestTimeouts.WorkflowWait).ShouldBeTrue()));

        var results = await Task.WhenAll(_runService.ResumeRunAsync(run.Id), _runService.ResumeRunAsync(run.Id));

        results.ShouldBe([RunLifecycleResult.Success, RunLifecycleResult.InvalidState], ignoreOrder: true);
        _hostHooks.Calls.Count(c => c == nameof(IWorkflowHost.ResumeWorkflow)).ShouldBe(1);
        ShouldHavePublishedResumed(Times.Once());
        await WaitForStatusAsync(run, EndedAfterResume);
    }

    [Fact]
    public async Task Resume_EngineIsBusyWithTheWorkflow_IsRefusedAndKeepsTheError()
    {
        _script.Failures = 1;
        var run = await StartUntilSuspendedAsync();
        await _host.WorkflowHost.LockProvider.AcquireLock(run.WorkflowInstanceId!, CancellationToken.None);

        var refused = await _runService.ResumeRunAsync(run.Id);

        refused.ShouldBe(RunLifecycleResult.InvalidState);
        var saved = await GetRunAsync(run.Id);
        saved.Status.ShouldBe(AutomationRunStatus.Suspended);
        saved.Error.ShouldBe(run.Error);
        ShouldHavePublishedResumed(Times.Never());

        await _host.WorkflowHost.LockProvider.ReleaseLock(run.WorkflowInstanceId!);
        (await _runService.ResumeRunAsync(run.Id)).ShouldBe(RunLifecycleResult.Success);
        await WaitForStatusAsync(run, EndedAfterResume);
    }

    [Fact]
    public async Task Resume_OutboxIsFull_CountsAsResumedAndThePollerCarriesOn()
    {
        _script.Failures = 1;
        var run = await StartUntilSuspendedAsync();
        _queue.IsFull = true;

        (await _runService.ResumeRunAsync(run.Id)).ShouldBe(RunLifecycleResult.Success);

        (await GetRunAsync(run.Id)).Status.ShouldBe(AutomationRunStatus.Running);
        ShouldHavePublishedResumed(Times.Once());

        _queue.IsFull = false;
        await WaitForStatusAsync(run, EndedAfterResume);
    }

    [Fact]
    public async Task Resume_EngineThrowsBeforeTheWorkflowIsResumed_PassesItOnAndStaysSuspended()
    {
        _script.Failures = 1;
        var run = await StartUntilSuspendedAsync();
        _hostHooks.Before(nameof(IWorkflowHost.ResumeWorkflow), () => throw new TimeoutException("The database is busy."));

        await Should.ThrowAsync<TimeoutException>(() => _runService.ResumeRunAsync(run.Id));

        var saved = await GetRunAsync(run.Id);
        saved.Status.ShouldBe(AutomationRunStatus.Suspended);
        saved.Error.ShouldBe(run.Error);
        ShouldHavePublishedResumed(Times.Never());
    }

    [Fact]
    public async Task Resume_EngineThrowsAfterTheWorkflowIsResumed_CountsAsResumed()
    {
        _script.Failures = 1;
        var run = await StartUntilSuspendedAsync();
        _hostHooks.After(nameof(IWorkflowHost.ResumeWorkflow), () => throw new TimeoutException("The database is busy."));

        (await _runService.ResumeRunAsync(run.Id)).ShouldBe(RunLifecycleResult.Success);

        ShouldHavePublishedResumed(Times.Once());
        await WaitForStatusAsync(run, EndedAfterResume);
    }

    // --- Suspend ---

    [Fact]
    public async Task Suspend_RunFinishesBeforeTheEngineIsAsked_KeepsItsFinalStatus()
    {
        _script.HoldAtGate = true;
        var run = await StartUntilInStepAsync();
        _hostHooks.Before(nameof(IWorkflowHost.SuspendWorkflow), () => FinishAsync(run));

        (await _runService.SuspendRunAsync(run.Id)).ShouldBe(RunLifecycleResult.InvalidState);

        (await GetRunAsync(run.Id)).Status.ShouldBe(AutomationRunStatus.Completed);
    }

    [Fact]
    public async Task Suspend_RunFinishesAfterTheEngineRefused_KeepsItsFinalStatus()
    {
        _script.HoldAtGate = true;
        var run = await StartUntilInStepAsync();
        _hostHooks.After(nameof(IWorkflowHost.SuspendWorkflow), () => FinishAsync(run));

        (await _runService.SuspendRunAsync(run.Id)).ShouldBe(RunLifecycleResult.InvalidState);

        (await GetRunAsync(run.Id)).Status.ShouldBe(AutomationRunStatus.Completed);
    }

    [Fact]
    public async Task Suspend_BetweenPasses_SuspendsTheRunAndItCanBeResumed()
    {
        _script.SleepFirst = true;
        var run = await StartAsync();
        await WaitForPassAsync(run, 1, WorkflowStatus.Runnable);

        (await _runService.SuspendRunAsync(run.Id)).ShouldBe(RunLifecycleResult.Success);

        (await GetRunAsync(run.Id)).Status.ShouldBe(AutomationRunStatus.Suspended);
        (await _runService.ResumeRunAsync(run.Id)).ShouldBe(RunLifecycleResult.Success);
        (await GetRunAsync(run.Id)).Status.ShouldBe(AutomationRunStatus.Running);
    }

    [Fact]
    public async Task Suspend_EngineCouldNotUpdateTheRun_SuspendsItAnyway()
    {
        _script.SleepFirst = true;
        var run = await StartAsync();
        await WaitForPassAsync(run, 1, WorkflowStatus.Runnable);
        _engineRepositoryHooks.Before(
            nameof(IAutomationRunRepository.TryUpdateStatusAsync), () => throw new TimeoutException("The database is busy."));

        (await _runService.SuspendRunAsync(run.Id)).ShouldBe(RunLifecycleResult.Success);

        _engineRepositoryHooks.Calls.ShouldContain(nameof(IAutomationRunRepository.TryUpdateStatusAsync));
        (await GetRunAsync(run.Id)).Status.ShouldBe(AutomationRunStatus.Suspended);
    }

    // --- Terminate ---

    [Fact]
    public async Task Terminate_RunFinishesAfterItWasRead_KeepsItsFinalStatus()
    {
        _script.HoldAtGate = true;
        var run = await StartUntilInStepAsync();
        _repositoryHooks.After(nameof(IAutomationRunRepository.GetAsync), () => FinishAsync(run));

        var result = await _runService.TerminateRunAsync(run.Id);

        (await GetRunAsync(run.Id)).Status.ShouldBe(AutomationRunStatus.Completed);
        result.ShouldBe(RunLifecycleResult.InvalidState);
    }

    /// <summary>The engine read the run before the terminate, and saves what it made of it after.</summary>
    [Theory]
    [InlineData(EngineChange.Completes)]
    [InlineData(EngineChange.Suspends)]
    [InlineData(EngineChange.WaitsForInput)]
    public async Task Terminate_WhileTheEngineChangesTheRun_KeepsItCancelled(EngineChange change)
    {
        _script.HoldAtGate = true;
        _script.Failures = change is EngineChange.Suspends ? 1 : 0;
        _script.WaitForInput = change is EngineChange.WaitsForInput;
        var run = await StartUntilInStepAsync();
        var terminated = new TaskCompletionSource<RunLifecycleResult>();
        _engineRepositoryHooks.AfterOnce(nameof(IAutomationRunRepository.GetAsync), async () =>
            terminated.SetResult(await _runService.TerminateRunAsync(run.Id)));

        _script.OpenGate();

        (await terminated.Task.WaitAsync(TestTimeouts.WorkflowWait)).ShouldBe(RunLifecycleResult.Success);
        await WaitUntilEngineIsDoneAsync(run);
        (await GetRunAsync(run.Id)).Status.ShouldBe(AutomationRunStatus.Cancelled);
        _completedNotifications.ShouldBeEmpty();
        _eventAggregator.Verify(
            e => e.PublishAsync(It.IsAny<AutomationRunCompletedNotification>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    public enum EngineChange
    {
        Completes,
        Suspends,
        WaitsForInput,
    }

    // --- Helpers ---

    private async Task<AutomationRun> StartUntilSuspendedAsync()
    {
        var run = await StartAsync();
        await WaitForPassAsync(run, 1, WorkflowStatus.Suspended);

        run = await GetRunAsync(run.Id);
        run.Status.ShouldBe(AutomationRunStatus.Suspended);
        return run;
    }

    private async Task<AutomationRun> StartUntilInStepAsync()
    {
        var run = await StartAsync();
        await PollAsync(() => Task.FromResult(_script.Executions == 1), "The step did not start");
        return run;
    }

    private async Task FinishAsync(AutomationRun run)
    {
        _script.OpenGate();
        await WaitForPassAsync(run, 1, WorkflowStatus.Complete);
    }

    private async Task<AutomationRun> StartAsync()
    {
        var step = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = ScriptedAction.StepAlias,
            Name = "Scripted",
            Alias = "scripted",
            Settings = new Dictionary<string, object?>(),
            ErrorBehavior = StepErrorBehavior.Suspend,
        };
        var automation = new AutomationBuilder()
            .WithAlias("test-run-lifecycle-race")
            .WithName("Test Run Lifecycle Race")
            .WithManualTrigger()
            .AddStep(step)
            .WithTriggerConnection(step.Id)
            .Build();

        await _host.TriggerAsync(automation);
        return (await _host.RunRepository.GetPagedByAutomationAsync(automation.Id)).Items.Single();
    }

    private Task WaitForStatusAsync(AutomationRun run, AutomationRunStatus status)
        => PollAsync(async () => (await GetRunAsync(run.Id)).Status == status, $"The run was not {status}");

    private void ShouldHavePublishedResumed(Times times)
        => _eventAggregator.Verify(
            e => e.PublishAsync(It.IsAny<AutomationRunResumedNotification>(), It.IsAny<CancellationToken>()), times);

    private async Task<AutomationRun> GetRunAsync(Guid runId) => (await _host.RunRepository.GetAsync(runId))!;

    /// <summary>
    /// Waits until the step has run <paramref name="executions"/> times and the engine is done with the
    /// pass that left the workflow in <paramref name="status"/>, which includes updating the run.
    /// </summary>
    private async Task WaitForPassAsync(AutomationRun run, int executions, WorkflowStatus status)
    {
        await PollAsync(
            async () => _script.Executions == executions
                && (await _host.Persistence.GetWorkflowInstance(run.WorkflowInstanceId!)).Status == status,
            $"The workflow was not {status} after {executions} execution(s)");

        await WaitUntilEngineIsDoneAsync(run);
    }

    /// <summary>The engine holds the workflow's lock until after it has updated the run.</summary>
    private async Task WaitUntilEngineIsDoneAsync(AutomationRun run)
    {
        await PollAsync(
            () => _host.WorkflowHost.LockProvider.AcquireLock(run.WorkflowInstanceId!, CancellationToken.None),
            "The engine did not finish its pass");
        await _host.WorkflowHost.LockProvider.ReleaseLock(run.WorkflowInstanceId!);
    }

    private static async Task PollAsync(Func<Task<bool>> condition, string failure)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.WorkflowWait;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"{failure} within {TestTimeouts.WorkflowWait}.");
            }

            await Task.Delay(20);
        }
    }

    /// <summary>What the step does, and how often it ran.</summary>
    private sealed class StepScript
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _executions;

        /// <summary>How many executions fail before one succeeds.</summary>
        public int Failures { get; set; }

        public bool HoldAtGate { get; set; }

        /// <summary>Makes the step wait an hour, which leaves its workflow Runnable with nothing to do.</summary>
        public bool SleepFirst { get; set; }

        public bool WaitForInput { get; set; }

        public int Executions => Volatile.Read(ref _executions);

        public void OpenGate() => _gate.TrySetResult();

        public async Task<ActionResult> RunAsync()
        {
            var execution = Interlocked.Increment(ref _executions);
            if (HoldAtGate)
            {
                await _gate.Task;
            }

            if (SleepFirst)
            {
                return ActionResult.Sleep(TimeSpan.FromHours(1));
            }

            if (WaitForInput)
            {
                return ActionResult.WaitForInput("test.input", "key");
            }

            return execution <= Failures
                ? ActionResult.Failed(new InvalidOperationException(FailureMessage), StepRunErrorCategory.Validation)
                : ActionResult.Success();
        }
    }

    [Action(StepAlias, "Scripted Step", Description = "Does what the test says.", Group = "Test")]
    private sealed class ScriptedAction(ActionInfrastructure infrastructure, StepScript script)
        : ActionBase<ScriptedSettings>(infrastructure)
    {
        public const string StepAlias = "test.scripted";

        public override Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
            => script.RunAsync();
    }

    private sealed class ScriptedSettings;

    /// <summary>WorkflowCore's own queue, which can refuse workflows as <see cref="OutboxQueueProvider"/> does.</summary>
    private sealed class FillableQueue : IQueueProvider
    {
        private readonly SingleNodeQueueProvider _inner = new();

        public bool IsFull { get; set; }

        public bool IsDequeueBlocking => _inner.IsDequeueBlocking;

        public Task QueueWork(string id, QueueType queue)
            => IsFull && queue == QueueType.Workflow
                ? throw new WorkflowNotQueuedException(id, new OutboxBackpressureException(1, 1))
                : _inner.QueueWork(id, queue);

        public Task<string> DequeueWork(QueueType queue, CancellationToken cancellationToken)
            => _inner.DequeueWork(queue, cancellationToken);

        public Task Start() => _inner.Start();

        public Task Stop() => _inner.Stop();

        public void Dispose() => _inner.Dispose();
    }

    /// <summary>Passes every call through, and runs what a test hooked in before or after a method.</summary>
    internal class HookProxy : DispatchProxy
    {
        private static readonly MethodInfo HookResultMethod =
            typeof(HookProxy).GetMethod(nameof(InvokeHookedAsync), BindingFlags.Instance | BindingFlags.NonPublic)!;

        private readonly ConcurrentDictionary<string, Func<Task>> _before = new();
        private readonly ConcurrentDictionary<string, Func<Task>> _after = new();

        public object Inner { get; set; } = null!;

        public ConcurrentQueue<string> Calls { get; } = new();

        public void Before(string method, Func<Task> hook) => _before[method] = hook;

        public void After(string method, Func<Task> hook) => _after[method] = hook;

        public void AfterOnce(string method, Func<Task> hook)
            => _after[method] = () => _after.TryRemove(method, out _) ? hook() : Task.CompletedTask;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod!.Name;
            Calls.Enqueue(name);

            var before = _before.GetValueOrDefault(name);
            var after = _after.GetValueOrDefault(name);
            if (before is null && after is null)
            {
                return InvokeInner(targetMethod, args);
            }

            return HookResultMethod
                .MakeGenericMethod(targetMethod.ReturnType.GetGenericArguments().Single())
                .Invoke(this, [targetMethod, args, before, after]);
        }

        private async Task<T> InvokeHookedAsync<T>(MethodInfo method, object?[]? args, Func<Task>? before, Func<Task>? after)
        {
            await (before?.Invoke() ?? Task.CompletedTask);
            var result = await (Task<T>)InvokeInner(method, args)!;
            await (after?.Invoke() ?? Task.CompletedTask);
            return result;
        }

        private object? InvokeInner(MethodInfo method, object?[]? args)
        {
            try
            {
                return method.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
