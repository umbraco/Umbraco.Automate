using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Extensions;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Unit.Execution;

public class ConnectionFilterErrorMiddlewareTests
{
    private const string Message = "The filter on the connection to 'next' (next) failed: boom";

    private static readonly DateTime PointerStarted = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IAutomationRunRepository> _runRepository = new();
    private readonly List<StepRun> _added = [];
    private readonly List<StepRun> _updated = [];
    private readonly StepConfiguration _step = new() { Id = Guid.NewGuid(), ActionAlias = "test.action", Name = "source" };
    private readonly ExecutionPointer _pointer = new() { Id = "pointer", Active = true, StartTime = PointerStarted };
    private readonly AutomationRun _run = new()
    {
        AutomationId = Guid.NewGuid(),
        AutomationVersion = 1,
        WorkspaceId = Guid.NewGuid(),
        ServiceAccountKey = Guid.NewGuid(),
        InitiatedBy = "test",
        Status = AutomationRunStatus.Running,
    };

    public ConnectionFilterErrorMiddlewareTests()
    {
        _runRepository.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(_run);
        _runRepository.Setup(r => r.AddStepRunAsync(Capture.In(_added), It.IsAny<CancellationToken>()));
        _runRepository.Setup(r => r.UpdateStepRunAsync(Capture.In(_updated), It.IsAny<CancellationToken>()));
    }

    // --- What the engine gets ---

    [Theory]
    [InlineData(WorkflowErrorHandling.Retry)]
    [InlineData(null)] // If, Switch and containers.
    public async Task FilterThrowsUnderRetry_IsNotRetried(WorkflowErrorHandling? errorBehavior)
    {
        var error = FilterError();

        var thrown = await Should.ThrowAsync<NonRetryableStepFailureException>(() => HandleAsync(error, errorBehavior));

        thrown.Message.ShouldBe(Message);
        thrown.InnerException.ShouldBeSameAs(error);
    }

    [Theory]
    [InlineData(WorkflowErrorHandling.Terminate)]
    [InlineData(WorkflowErrorHandling.Suspend)]
    [InlineData(WorkflowErrorHandling.Compensate)]
    public async Task FilterThrowsUnderAnotherBehaviour_LetsTheErrorThroughAsItIs(WorkflowErrorHandling errorBehavior)
    {
        var error = FilterError();

        var thrown = await Should.ThrowAsync<ConnectionFilterException>(() => HandleAsync(error, errorBehavior));

        thrown.ShouldBeSameAs(error);
        ConnectionFilterErrorMiddleware.GetError(_pointer).ShouldBe(Message);
    }

    [Fact]
    public async Task DatabaseFailureUnderRetry_IsRetriedAndNotRecorded()
    {
        // EF Core wraps the provider's exception in one of its own.
        var error = FilterError(new InvalidOperationException("boom", new SqliteException("locked", 5)));

        await Should.ThrowAsync<ConnectionFilterException>(() => HandleAsync(error, WorkflowErrorHandling.Retry));

        ShouldNotBeRecorded();
    }

    [Theory]
    [InlineData(2, 1, true)]
    [InlineData(2, 2, false)]
    [InlineData(null, 2, true)] // The default limit is 3 here.
    [InlineData(null, 3, false)]
    public async Task DatabaseFailureUnderRetry_IsRetriedWithinTheStepsLimit(int? maxRetries, int retryCount, bool retried)
    {
        _step.MaxRetries = maxRetries;
        _pointer.RetryCount = retryCount;

        var thrown = await Should.ThrowAsync<Exception>(() => HandleAsync(DatabaseError(), WorkflowErrorHandling.Retry));

        (thrown is ConnectionFilterException).ShouldBe(retried);
        (ConnectionFilterErrorMiddleware.GetError(_pointer) is null).ShouldBe(retried);
    }

    [Fact]
    public async Task DatabaseFailureUnderTerminate_IsRecorded()
    {
        await Should.ThrowAsync<ConnectionFilterException>(() => HandleAsync(DatabaseError(), WorkflowErrorHandling.Terminate));

        ConnectionFilterErrorMiddleware.GetError(_pointer).ShouldBe(Message);
    }

    [Fact]
    public async Task Cancelled_LetsTheCancellationThroughAndRecordsNothing()
    {
        await Should.ThrowAsync<OperationCanceledException>(
            () => HandleAsync(new OperationCanceledException(), WorkflowErrorHandling.Retry));

        ShouldNotBeRecorded();
    }

    [Fact]
    public async Task StepItselfFails_LetsTheErrorThroughAndRecordsNothing()
    {
        await Should.ThrowAsync<HttpRequestException>(
            () => HandleAsync(new HttpRequestException("unavailable"), WorkflowErrorHandling.Retry));

        ShouldNotBeRecorded();
    }

    // --- The error on the pointer ---

    [Fact]
    public async Task FilterPassesAfterAnEarlierError_ForgetsTheError()
    {
        await Should.ThrowAsync<ConnectionFilterException>(() => HandleAsync(FilterError(), WorkflowErrorHandling.Suspend));

        await HandleAsync(error: null, WorkflowErrorHandling.Suspend);

        ConnectionFilterErrorMiddleware.GetError(_pointer).ShouldBeNull();
    }

    [Fact]
    public async Task AnotherStepStoppedTheRunAfterAResume_ForgetsTheErrorFromBeforeIt()
    {
        // The engine still walks this pointer in the pass that ended the run, and the step is skipped.
        // Its old error must not become the run's.
        await Should.ThrowAsync<ConnectionFilterException>(() => HandleAsync(FilterError(), WorkflowErrorHandling.Suspend));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        services.AddSingleton(_runRepository.Object);
        services.AddAutomateStepMiddleware();
        await using var provider = services.BuildServiceProvider();
        var body = new Mock<IStepBody>();
        var context = Context(WorkflowErrorHandling.Suspend);
        context.Workflow.Status = WorkflowStatus.Terminated;

        await provider.GetRequiredService<IStepExecutor>().ExecuteStep(context, body.Object);

        body.Verify(b => b.RunAsync(It.IsAny<IStepExecutionContext>()), Times.Never);
        ConnectionFilterErrorMiddleware.GetError(_pointer).ShouldBeNull();
    }

    // --- The error in the step's log ---

    [Fact]
    public async Task FilterThrows_AddsTheErrorToTheStepRunsLogAndLeavesItsStatus()
    {
        // An approval that was refused: that is what the step run says, whatever happens after it.
        var existing = new ActionLogEntry(PointerStarted, ActionLogLevel.Info, "asked");
        var stepRun = GivenStepRun(startedAfter: 1, completedAfter: 2, StepRunStatus.Rejected);
        stepRun.LogEntries = [existing];

        await Should.ThrowAsync<Exception>(() => HandleAsync(FilterError(), WorkflowErrorHandling.Retry));

        var updated = _updated.ShouldHaveSingleItem();
        updated.ShouldBeSameAs(stepRun);
        updated.Status.ShouldBe(StepRunStatus.Rejected);
        updated.Error.ShouldBeNull();
        updated.LogEntries.Select(e => (e.Level, e.Message))
            .ShouldBe([(ActionLogLevel.Info, "asked"), (ActionLogLevel.Error, Message)]);
        _added.ShouldBeEmpty();
    }

    [Fact]
    public async Task StepRetriedBeforeItFinished_LogsOnTheAttemptThatFinished()
    {
        GivenStepRun(startedAfter: 1, completedAfter: 2, StepRunStatus.Failed);
        var finished = GivenStepRun(startedAfter: 3, completedAfter: 4);

        await Should.ThrowAsync<Exception>(() => HandleAsync(FilterError(), WorkflowErrorHandling.Retry));

        _updated.ShouldHaveSingleItem().ShouldBeSameAs(finished);
    }

    [Fact]
    public async Task AnotherIterationFinishedTheStepLater_LogsOnThisIterationsStepRun()
    {
        var mine = GivenStepRun(startedAfter: 1, completedAfter: 2);
        GivenStepRun(startedAfter: 3, completedAfter: 4);
        _pointer.PersistenceData = new FinishedStepPersistenceData { FinishedUtc = mine.CompletedUtc!.Value };

        await Should.ThrowAsync<Exception>(() => HandleAsync(FilterError(), WorkflowErrorHandling.Retry));

        _updated.ShouldHaveSingleItem().ShouldBeSameAs(mine);
    }

    [Fact]
    public async Task StepHasNoStepRunYet_AddsACompletedOneWithTheError()
    {
        GivenStepRun(startedAfter: -2, completedAfter: -1); // The same step, in an earlier iteration of an outer loop.

        await Should.ThrowAsync<Exception>(() => HandleAsync(FilterError(), errorBehavior: null));

        _updated.ShouldBeEmpty();
        var added = _added.ShouldHaveSingleItem();
        added.StepId.ShouldBe(_step.Id);
        added.ActionAlias.ShouldBe(_step.ActionAlias);
        added.Status.ShouldBe(StepRunStatus.Completed);
        added.CompletedUtc.ShouldNotBeNull();
        added.LogEntries.ShouldHaveSingleItem().Message.ShouldBe(Message);
    }

    [Fact]
    public async Task LogCannotBeWritten_StillThrowsTheFiltersError()
    {
        _runRepository
            .Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SqliteException("gone", 10));

        var thrown = await Should.ThrowAsync<NonRetryableStepFailureException>(
            () => HandleAsync(FilterError(), WorkflowErrorHandling.Retry));

        thrown.Message.ShouldBe(Message);
        ConnectionFilterErrorMiddleware.GetError(_pointer).ShouldBe(Message);
    }

    private static ConnectionFilterException FilterError(Exception? error = null)
        => new("'next' (next)", error ?? new InvalidOperationException("boom"));

    private static ConnectionFilterException DatabaseError() => FilterError(new SqliteException("boom", 5));

    /// <summary>Handles a step whose execution throws <paramref name="error"/>, or finishes when it is null.</summary>
    private Task<ExecutionResult> HandleAsync(Exception? error, WorkflowErrorHandling? errorBehavior)
    {
        var middleware = new ConnectionFilterErrorMiddleware(
            _runRepository.Object,
            Options.Create(new ExecutionOptions { DefaultMaxRetries = 3 }),
            NullLogger<ConnectionFilterErrorMiddleware>.Instance);

        return middleware.HandleAsync(
            Context(errorBehavior),
            Mock.Of<IStepBody>(),
            () => error is null ? Task.FromResult(ExecutionResult.Next()) : Task.FromException<ExecutionResult>(error));
    }

    private StepExecutionContext Context(WorkflowErrorHandling? errorBehavior) => new()
    {
        Workflow = new WorkflowInstance { Id = "workflow", Data = new AutomationWorkflowData { RunId = _run.Id } },
        // The step body is never invoked, so none of its collaborators matter.
        Step = new ActionWorkflowStep(_step, null!) { ErrorBehavior = errorBehavior },
        ExecutionPointer = _pointer,
        PersistenceData = _pointer.PersistenceData,
        CancellationToken = CancellationToken.None,
    };

    /// <summary>A step run of the step, with times in seconds after the pointer started.</summary>
    private StepRun GivenStepRun(int startedAfter, int completedAfter, StepRunStatus status = StepRunStatus.Completed)
    {
        var stepRun = new StepRun
        {
            Id = Guid.NewGuid(),
            RunId = _run.Id,
            StepId = _step.Id,
            ActionAlias = _step.ActionAlias,
            Status = status,
            StartedUtc = PointerStarted.AddSeconds(startedAfter),
            CompletedUtc = PointerStarted.AddSeconds(completedAfter),
        };
        _run.StepRuns.Add(stepRun);
        return stepRun;
    }

    private void ShouldNotBeRecorded()
    {
        ConnectionFilterErrorMiddleware.GetError(_pointer).ShouldBeNull();
        _added.ShouldBeEmpty();
        _updated.ShouldBeEmpty();
    }
}
