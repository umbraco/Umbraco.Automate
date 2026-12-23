using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Execution.ControlFlow;
using Umbraco.Automate.Core.Notifications;
using Umbraco.Automate.Core.Runs;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Scoping;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Unit.Execution;

public class RunFinalizerTests
{
    private readonly Mock<IAutomationRunRepository> _runRepo = new();
    private readonly Mock<IScopedNotificationPublisher> _notifications = new();
    private readonly RunFinalizer _finalizer;

    public RunFinalizerTests()
    {
        GivenStatusUpdateReturns(true);

        var meterFactory = new Mock<IMeterFactory>();
        meterFactory
            .Setup(f => f.Create(It.IsAny<MeterOptions>()))
            .Returns((MeterOptions opts) => new Meter(opts.Name));
        var metrics = new AutomateMetrics(meterFactory.Object);

        var scope = new Mock<ICoreScope>();
        scope.Setup(s => s.Notifications).Returns(_notifications.Object);

        var scopeProvider = new Mock<ICoreScopeProvider>();
        scopeProvider
            .Setup(s => s.CreateCoreScope(
                It.IsAny<System.Data.IsolationLevel>(),
                It.IsAny<Umbraco.Cms.Core.Scoping.RepositoryCacheMode>(),
                It.IsAny<Umbraco.Cms.Core.Events.IEventDispatcher?>(),
                It.IsAny<Umbraco.Cms.Core.Events.IScopedNotificationPublisher?>(),
                It.IsAny<bool?>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()))
            .Returns(scope.Object);

        var eventMessagesFactory = new Mock<IEventMessagesFactory>();
        eventMessagesFactory.Setup(f => f.Get()).Returns(new EventMessages());

        var collectionCache = new ForEachCollectionCache(new BindingEvaluator(new BindingFilterCollection(Array.Empty<IBindingFilter>)), new StepOutputHydrationCache(_runRepo.Object));

        _finalizer = new RunFinalizer(
            _runRepo.Object,
            new StepOutputHydrationCache(_runRepo.Object),
            scopeProvider.Object,
            eventMessagesFactory.Object,
            metrics,
            collectionCache,
            NullLogger<RunFinalizer>.Instance);
    }

    private static WorkflowInstance BuildWorkflow(WorkflowStatus status, Guid runId)
    {
        return new WorkflowInstance
        {
            Status = status,
            Data = new AutomationWorkflowData
            {
                RunId = runId,
                AutomationId = Guid.NewGuid(),
                AutomationAlias = "test",
            },
        };
    }

    private static AutomationRun BuildRun(AutomationRunStatus status)
    {
        return new AutomationRun
        {
            AutomationId = Guid.NewGuid(),
            AutomationVersion = 1,
            WorkspaceId = Guid.NewGuid(),
            ServiceAccountKey = Guid.NewGuid(),
            InitiatedBy = "test",
            Status = status,
            StartedUtc = DateTime.UtcNow,
        };
    }

    [Fact]
    public async Task Suspended_TransitionsRunningToSuspended()
    {
        var run = BuildRun(AutomationRunStatus.Running);
        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(run);

        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Suspended, Guid.NewGuid()), CancellationToken.None);

        run.Status.ShouldBe(AutomationRunStatus.Suspended);
        run.CompletedUtc.ShouldBeNull();
        _runRepo.Verify(r => r.TryUpdateStatusAsync(run, It.IsAny<IReadOnlyCollection<AutomationRunStatus>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Suspended_NoOpWhenAlreadySuspended()
    {
        var run = BuildRun(AutomationRunStatus.Suspended);
        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(run);

        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Suspended, Guid.NewGuid()), CancellationToken.None);

        _runRepo.Verify(r => r.TryUpdateStatusAsync(It.IsAny<AutomationRun>(), It.IsAny<IReadOnlyCollection<AutomationRunStatus>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Suspended_NoOpWhenRunNotFound()
    {
        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((AutomationRun?)null);

        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Suspended, Guid.NewGuid()), CancellationToken.None);

        _runRepo.Verify(r => r.TryUpdateStatusAsync(It.IsAny<AutomationRun>(), It.IsAny<IReadOnlyCollection<AutomationRunStatus>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Complete_FinalizesSuspendedRunAsCompleted()
    {
        // A suspended run whose workflow completes (e.g. after approval) should reach Completed.
        var run = BuildRun(AutomationRunStatus.Suspended);
        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(run);

        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Complete, Guid.NewGuid()), CancellationToken.None);

        run.Status.ShouldBe(AutomationRunStatus.Completed);
        run.CompletedUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task Runnable_NoOp()
    {
        // Runnable persists happen constantly during normal execution — finalizer must
        // not do any DB work on them.
        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Runnable, Guid.NewGuid()), CancellationToken.None);

        _runRepo.Verify(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Complete_FinalizesRunningRunAsCompleted()
    {
        var run = BuildRun(AutomationRunStatus.Running);
        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(run);

        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Complete, Guid.NewGuid()), CancellationToken.None);

        run.Status.ShouldBe(AutomationRunStatus.Completed);
        run.CompletedUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task Terminated_FinalizesAsFailed()
    {
        var run = BuildRun(AutomationRunStatus.Running);
        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(run);

        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Terminated, Guid.NewGuid()), CancellationToken.None);

        run.Status.ShouldBe(AutomationRunStatus.Failed);
        run.Error.ShouldBe("Workflow terminated");
    }

    [Fact]
    public async Task Terminated_ReportsTheFailedStepsError()
    {
        // A step failing with the Terminate error behaviour terminates the workflow. The run's
        // error, shown in the runs list and run summary, should say what went wrong.
        var run = BuildRun(AutomationRunStatus.Running);
        run.StepRuns.Add(new StepRun
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            StepId = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.httpRequest",
            Status = StepRunStatus.Failed,
            StartedUtc = DateTime.UtcNow,
            Error = "Request to '127.0.0.1' blocked: resolved to a private or reserved address.",
        });
        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(run);

        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Terminated, Guid.NewGuid()), CancellationToken.None);

        run.Status.ShouldBe(AutomationRunStatus.Failed);
        run.Error.ShouldBe("Request to '127.0.0.1' blocked: resolved to a private or reserved address.");
    }

    [Fact]
    public async Task Terminated_CancelsStepsWaitingForInput()
    {
        // An approval in one branch must not stay on the pending approvals list after a step in
        // another branch ended the run.
        var run = BuildRun(AutomationRunStatus.Suspended);
        var waiting = new StepRun
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            StepId = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.requestApproval",
            Status = StepRunStatus.WaitingForInput,
            StartedUtc = DateTime.UtcNow,
        };
        run.StepRuns.Add(waiting);
        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(run);

        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Terminated, Guid.NewGuid()), CancellationToken.None);

        waiting.Status.ShouldBe(StepRunStatus.Cancelled);
        waiting.CompletedUtc.ShouldBe(run.CompletedUtc);
        _runRepo.Verify(r => r.UpdateStepRunAsync(waiting, It.IsAny<CancellationToken>()), Times.Once);
        run.Error.ShouldBe("Workflow terminated");
    }

    [Fact]
    public async Task Terminated_FallsBackWhenTheFailedStepHasNoError()
    {
        var run = BuildRun(AutomationRunStatus.Running);
        run.StepRuns.Add(new StepRun
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            StepId = Guid.NewGuid(),
            ActionAlias = "test.action",
            Status = StepRunStatus.Failed,
            StartedUtc = DateTime.UtcNow,
        });
        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(run);

        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Terminated, Guid.NewGuid()), CancellationToken.None);

        run.Error.ShouldBe("Workflow terminated");
    }

    [Fact]
    public async Task Terminated_PersistsFailedStatusForStuckRunningStepRun()
    {
        // FinalizeTerminalAsync mutates stepRun.Status in memory for steps stuck in Running
        // (e.g. from retries that threw before the step status could be updated), then only
        // updates the run itself. That does not cascade to StepRuns — so
        // without an explicit per-step persist call, this mutation is silently dropped.
        var run = BuildRun(AutomationRunStatus.Running);
        var stepRun = new StepRun
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            StepId = Guid.NewGuid(),
            ActionAlias = "test.action",
            Status = StepRunStatus.Running,
            StartedUtc = DateTime.UtcNow,
        };
        run.StepRuns.Add(stepRun);

        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _runRepo
            .Setup(r => r.UpdateStepRunAsync(It.IsAny<StepRun>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StepRun sr, CancellationToken _) => sr);

        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Terminated, Guid.NewGuid()), CancellationToken.None);

        stepRun.Status.ShouldBe(StepRunStatus.Failed);
        _runRepo.Verify(
            r => r.UpdateStepRunAsync(
                It.Is<StepRun>(s => s.Id == stepRun.Id && s.Status == StepRunStatus.Failed),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // --- A connection's filter threw ---

    [Fact]
    public async Task Terminated_ByAFilterError_ReportsItAheadOfAFailedStepsError()
    {
        // The step failed, was retried and succeeded, and then the filter on its connection threw.
        var run = GivenRun(AutomationRunStatus.Running);
        run.StepRuns.Add(new StepRun
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            StepId = Guid.NewGuid(),
            ActionAlias = "test.action",
            Status = StepRunStatus.Failed,
            Error = "Service unavailable",
        });

        await FinalizeAsync(WorkflowStatus.Terminated, FilterError("filter failed"));

        run.Status.ShouldBe(AutomationRunStatus.Failed);
        run.Error.ShouldBe("filter failed");
        ShouldHaveNotified(Times.Once());
    }

    [Fact]
    public async Task Complete_AfterAFilterErrorUnderCompensate_IsFailedWithTheFirstError()
    {
        // Two parallel branches, each ended by the filter on a connection of a step set to Compensate.
        var run = GivenRun(AutomationRunStatus.Running);
        var now = DateTime.UtcNow;

        await FinalizeAsync(
            WorkflowStatus.Complete,
            FilterError("second", endTime: now),
            FilterError("first", endTime: now.AddSeconds(-1)));

        run.Status.ShouldBe(AutomationRunStatus.Failed);
        run.Error.ShouldBe("first");
        ShouldHaveNotified(Times.Once());
    }

    [Fact]
    public async Task Suspended_ByAFilterError_SetsItOnTheRun()
    {
        var run = GivenRun(AutomationRunStatus.Running);

        await FinalizeAsync(WorkflowStatus.Suspended, FilterError("filter failed"));

        run.Status.ShouldBe(AutomationRunStatus.Suspended);
        run.Error.ShouldBe("filter failed");
    }

    [Fact]
    public async Task Suspended_AfterACompensateStepEndedItsOwnBranch_HasNoError()
    {
        // The other branch suspended the run, not the one whose filter threw.
        var run = GivenRun(AutomationRunStatus.Running);

        await FinalizeAsync(WorkflowStatus.Suspended, FilterError("filter failed", endTime: DateTime.UtcNow));

        run.Error.ShouldBeNull();
    }

    [Fact]
    public async Task Suspended_ByAFilterErrorWhileAnotherStepWaitsForInput_AddsTheErrorWithoutNotifyingAgain()
    {
        var run = GivenRun(AutomationRunStatus.Suspended);

        await FinalizeAsync(WorkflowStatus.Suspended, FilterError("filter failed"));

        run.Error.ShouldBe("filter failed");
        _runRepo.Verify(r => r.TryUpdateStatusAsync(run, It.IsAny<IReadOnlyCollection<AutomationRunStatus>>(), It.IsAny<CancellationToken>()), Times.Once);
        ShouldHaveNotified(Times.Never());
    }

    [Theory]
    [InlineData(WorkflowStatus.Complete)]
    [InlineData(WorkflowStatus.Terminated)]
    [InlineData(WorkflowStatus.Suspended)]
    public async Task RunTerminatedAfterItWasRead_IsNotReported(WorkflowStatus status)
    {
        GivenRun(AutomationRunStatus.Running);
        GivenStatusUpdateReturns(false);

        await FinalizeAsync(status);

        ShouldHaveNotified(Times.Never());
    }

    private void GivenStatusUpdateReturns(bool updated)
        => _runRepo
            .Setup(r => r.TryUpdateStatusAsync(It.IsAny<AutomationRun>(), It.IsAny<IReadOnlyCollection<AutomationRunStatus>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(updated);

    private AutomationRun GivenRun(AutomationRunStatus status)
    {
        var run = BuildRun(status);
        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(run);
        return run;
    }

    /// <summary>A pointer a filter error stopped at. It has an end time only when Compensate ended it.</summary>
    private static ExecutionPointer FilterError(string error, DateTime? endTime = null)
    {
        var pointer = new ExecutionPointer { Id = Guid.NewGuid().ToString(), Active = endTime is null, EndTime = endTime };
        pointer.ExtensionAttributes[ConnectionFilterErrorMiddleware.ErrorAttribute] = error;
        return pointer;
    }

    private Task FinalizeAsync(WorkflowStatus status, params ExecutionPointer[] pointers)
    {
        var workflow = BuildWorkflow(status, Guid.NewGuid());
        foreach (var pointer in pointers)
        {
            workflow.ExecutionPointers.Add(pointer);
        }

        return _finalizer.TryFinalizeAsync(workflow, CancellationToken.None);
    }

    private void ShouldHaveNotified(Times times)
        => _notifications.Verify(n => n.Publish(It.IsAny<AutomationRunCompletedNotification>()), times);

    [Fact]
    public async Task Complete_NoOpWhenAlreadyCompleted()
    {
        var run = BuildRun(AutomationRunStatus.Completed);
        _runRepo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(run);

        await _finalizer.TryFinalizeAsync(BuildWorkflow(WorkflowStatus.Complete, Guid.NewGuid()), CancellationToken.None);

        _runRepo.Verify(r => r.TryUpdateStatusAsync(It.IsAny<AutomationRun>(), It.IsAny<IReadOnlyCollection<AutomationRunStatus>>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
