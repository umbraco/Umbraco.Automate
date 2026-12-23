using Microsoft.Data.Sqlite;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.BuiltIn;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// An error thrown by a connection's filter names the connection and ends the run, or suspends it, as
/// the step it leaves from is set to, without running that step's work again. Drives a real
/// WorkflowCore engine through the compiler, with the persistence and run finalization production uses.
/// </summary>
[Collection("WorkflowHost")]
public class ConnectionFilterErrorTests : IAsyncLifetime
{
    private const string NextError = "The filter on the connection to 'next' (next) failed: boom";
    private const string BodyError = "The filter on the connection to 'body' (body) failed: boom";

    private ActionRoutingHarness? _harness;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_harness is not null)
        {
            await _harness.DisposeAsync();
        }
    }

    // --- The error names the connection ---

    [Fact]
    public async Task StepConnectionFilterThrows_ErrorNamesThatConnectionByNameAndAlias()
    {
        var harness = await StartAsync(failures: 1);
        var source = LogStep("source", "go");
        var first = LogStep("sendMail1", "first", name: "Send mail");
        var second = LogStep("sendMail2", "second", name: "Send mail");

        var automation = Automation(source, first, second)
            .WithConnection(source.Id, first.Id, filter: Filter("yes"))
            .WithConnection(source.Id, second.Id, filter: Filter("${ steps.source.message | explode }"))
            .Build();

        await harness.RunToCompletionAsync(automation);

        harness.StepErrors.ShouldBe(["The filter on the connection to 'Send mail' (sendMail2) failed: boom"]);
    }

    [Fact]
    public async Task IfExitFilterThrows_ErrorNamesTheConnection()
    {
        var harness = await StartAsync(failures: 1);
        var decide = IfStep();
        var onTrue = LogStep("onTrue", "true");

        var automation = Automation(decide, onTrue)
            .WithConnection(decide.Id, onTrue.Id, outcome: "true", filter: Explode())
            .Build();

        await harness.RunToCompletionAsync(automation);

        harness.StepErrors.ShouldBe(["The filter on the connection to 'onTrue' (onTrue) failed: boom"]);
    }

    [Fact]
    public async Task DoneFilterThrows_ErrorNamesTheConnection()
    {
        var harness = await StartAsync(failures: 1);
        var loop = ForEachStep();
        var body = LogStep("body", "body");
        var done = LogStep("done", "done");

        var automation = Automation(loop, body, done)
            .WithConnection(loop.Id, body.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(loop.Id, done.Id, sourceHandle: ContainerHandles.Done, filter: Explode())
            .Build();

        await harness.RunToCompletionAsync(automation);

        harness.StepErrors.ShouldBe(["The filter on the connection to 'done' (done) failed: boom"]);
    }

    [Fact]
    public async Task BodyConnectionFilterThrows_ErrorNamesTheConnection()
    {
        var harness = await StartAsync(failures: 1);
        var loop = ForEachStep();
        var body = LogStep("body", "body");

        var automation = Automation(loop, body)
            .WithConnection(loop.Id, body.Id, sourceHandle: ContainerHandles.Body, filter: Explode())
            .Build();

        await harness.RunToCompletionAsync(automation);

        harness.StepErrors.ShouldBe([BodyError]);
    }

    // --- Retry: the run ends at once ---

    [Theory]
    [InlineData(ThrowingBindingFilter.Always)]
    [InlineData(1)] // Would pass if it were checked again.
    public async Task UnderRetry_EndsTheRunWithoutRunningTheStepAgain(int failures)
    {
        var harness = await StartAsync(failures);
        var (automation, source, next) = Linear(StepErrorBehavior.Retry, maxRetries: 1);

        var run = await harness.RunToCompletionAsync(automation);

        ShouldHaveFailedOnce(harness, run, NextError);
        ShouldHaveLoggedOnItsOnlyRow(run, source, NextError);
        run.For(next.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task ARunEndedByAFilterError_IsReportedOnce()
    {
        var harness = await StartAsync(ThrowingBindingFilter.Always);
        var (automation, _, _) = Linear(StepErrorBehavior.Retry);

        await harness.RunToCompletionAsync(automation);

        harness.RunNotifications.ShouldBe([new PublishedRunNotification(AutomationRunStatus.Failed, NextError)]);
    }

    public enum Exit
    {
        If,
        Switch,
        ForEachDone,
        EmptyForEachDone,
        WhileDone,
        ParallelDone,
    }

    [Theory]
    [InlineData(Exit.If, 0)]
    [InlineData(Exit.Switch, 0)]
    [InlineData(Exit.ForEachDone, 2)]
    [InlineData(Exit.EmptyForEachDone, 0)]
    [InlineData(Exit.WhileDone, 2)]
    [InlineData(Exit.ParallelDone, 1)]
    public async Task ControlFlowExitFilterThrows_EndsTheRunWithOneRowForTheStep(Exit exit, int bodyRuns)
    {
        var harness = await StartAsync(ThrowingBindingFilter.Always);
        var (automation, source, body, next) = WithExit(exit);

        var run = await harness.RunToCompletionAsync(automation);

        ShouldHaveFailedOnce(harness, run, NextError);
        ShouldHaveLoggedOnItsOnlyRow(run, source, NextError);
        run.For(body.Id).Count.ShouldBe(bodyRuns);
        run.For(next.Id).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("umbracoAutomate.forEach")]
    [InlineData("umbracoAutomate.while")]
    [InlineData("umbracoAutomate.parallel")]
    public async Task ContainerBodyFilterThrows_EndsTheRunWithOneRowForTheContainer(string containerType)
    {
        var harness = await StartAsync(ThrowingBindingFilter.Always);
        var container = ContainerStep(containerType);
        var body = LogStep("body", "body");
        var automation = Automation(container, body)
            .WithConnection(container.Id, body.Id, sourceHandle: ContainerHandles.Body, filter: Explode())
            .Build();

        var run = await harness.RunToCompletionAsync(automation);

        ShouldHaveFailedOnce(harness, run, BodyError);
        ShouldHaveLoggedOnItsOnlyRow(run, container, BodyError);
        run.For(body.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task OneOfTwoParallelBranchesFails_EndsTheRunOnceWithTheFiltersError()
    {
        var harness = await StartAsync(ThrowingBindingFilter.Always);
        var (automation, source, next) = TwoBranches(StepErrorBehavior.Retry);

        var run = await harness.RunToCompletionAsync(automation);

        ShouldHaveFailedOnce(harness, run, NextError);
        ShouldHaveLoggedOnItsOnlyRow(run, source, NextError);
        run.For(next.Id).ShouldBeEmpty();
        run.StepRuns.GroupBy(s => s.StepId).ShouldAllBe(rows => rows.Count() == 1);
    }

    // --- The other error behaviours ---

    [Fact]
    public async Task UnderTerminate_EndsTheRunWithTheFiltersError()
    {
        var harness = await StartAsync(ThrowingBindingFilter.Always);
        var (automation, source, next) = Linear(StepErrorBehavior.Terminate);

        var run = await harness.RunToCompletionAsync(automation);

        ShouldHaveFailedOnce(harness, run, NextError);
        ShouldHaveLoggedOnItsOnlyRow(run, source, NextError);
        run.For(next.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task UnderCompensate_EndsTheRunFailedWithTheFiltersError()
    {
        var harness = await StartAsync(ThrowingBindingFilter.Always);
        var (automation, source, next) = Linear(StepErrorBehavior.Compensate);

        var run = await harness.RunToCompletionAsync(automation);

        ShouldHaveFailedOnce(harness, run, NextError);
        ShouldHaveLoggedOnItsOnlyRow(run, source, NextError);
        run.For(next.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task UnderSuspend_SuspendsTheRunWithTheFiltersError()
    {
        var harness = await StartAsync(ThrowingBindingFilter.Always);
        var (automation, source, next) = Linear(StepErrorBehavior.Suspend);

        var run = await harness.RunUntilSuspendedAsync(automation);

        run.Error.ShouldBe(NextError);
        ShouldHaveLoggedOnItsOnlyRow(run, source, NextError);
        run.For(next.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task ResumedAndTheFilterPasses_CarriesOnWithoutRunningTheStepAgain()
    {
        var harness = await StartAsync(failures: 1);
        var (automation, source, next) = Linear(StepErrorBehavior.Suspend);

        await harness.ResumeAsync(await harness.RunUntilSuspendedAsync(automation));
        var run = await harness.WaitForEndAsync(automation);

        run.Status.ShouldBe(AutomationRunStatus.Completed);
        run.Error.ShouldBeNull();
        run.For(source.Id).Count.ShouldBe(1);
        run.For(next.Id).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ResumedAndTheFilterStillFails_SuspendsAgainWithoutRunningTheStepAgain()
    {
        var harness = await StartAsync(ThrowingBindingFilter.Always);
        var (automation, source, next) = Linear(StepErrorBehavior.Suspend);

        await harness.ResumeAsync(await harness.RunUntilSuspendedAsync(automation));
        var run = await harness.WaitForSuspensionAsync(automation);

        run.Error.ShouldBe(NextError);
        run.For(source.Id).Count.ShouldBe(1);
        run.For(next.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task ResumedWithAnotherBranchWaiting_RunsEveryStepOnce()
    {
        var harness = await StartAsync(failures: 1);
        var (automation, _, next) = TwoBranches(StepErrorBehavior.Suspend);

        await harness.ResumeAsync(await harness.RunUntilSuspendedAsync(automation));
        var run = await harness.WaitForEndAsync(automation);

        run.Status.ShouldBe(AutomationRunStatus.Completed);
        run.Error.ShouldBeNull();
        run.For(next.Id).Count.ShouldBe(1);
        run.StepRuns.GroupBy(s => s.StepId).ShouldAllBe(rows => rows.Count() == 1);
    }

    [Fact]
    public async Task ResumedAfterAnApprovedConnectionsFilterThrew_DoesNotAskForTheApprovalAgain()
    {
        var harness = await StartAsync(failures: 1);
        var approval = new StepConfigurationBuilder()
            .WithActionAlias(RequestApprovalAction.ApprovalActionAlias).WithName("approval").WithAlias("approval")
            .WithSetting("prompt", "Please approve")
            .WithErrorBehavior(StepErrorBehavior.Suspend)
            .Build();
        var next = LogStep("next", "approved");
        var rejected = LogStep("rejected", "rejected");
        var automation = Automation(approval, next, rejected)
            .WithConnection(approval.Id, next.Id, outcome: RequestApprovalAction.ApprovedOutcome, filter: Explode())
            .WithConnection(approval.Id, rejected.Id, outcome: RequestApprovalAction.RejectedOutcome)
            .Build();

        var suspended = await harness.ApproveAndRunUntilSuspendedAsync(automation, approval);
        suspended.Error.ShouldBe(NextError);
        await harness.ResumeAsync(suspended);
        var run = await harness.WaitForEndAsync(automation);

        run.Status.ShouldBe(AutomationRunStatus.Completed);
        run.Error.ShouldBeNull();
        run.For(approval.Id).ShouldHaveSingleItem().Status.ShouldBe(StepRunStatus.Completed);
        run.For(next.Id).Count.ShouldBe(1);
        run.For(rejected.Id).ShouldBeEmpty();
    }

    // --- A database failure while the filter is checked ---

    [Fact]
    public async Task DatabaseFailsOnce_ChecksTheFilterAgainWithoutRunningTheStepAgain()
    {
        var harness = await StartAsync(failures: 1, DatabaseError);
        var (automation, source, next) = Linear(StepErrorBehavior.Retry, maxRetries: 1);

        var run = await harness.RunToCompletionAsync(automation);

        run.Status.ShouldBe(AutomationRunStatus.Completed);
        run.Error.ShouldBeNull();
        run.For(source.Id).ShouldHaveSingleItem().LogEntries.ShouldNotContain(e => e.Level == ActionLogLevel.Error);
        run.For(next.Id).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("umbracoAutomate.forEach")]
    [InlineData("umbracoAutomate.while")]
    public async Task DatabaseFailsOnceForTheDoneFilter_RunsTheDoneStepOnceWithoutRunningTheBodyAgain(string containerType)
    {
        var harness = await StartAsync(failures: 1, DatabaseError);
        var loop = ContainerStep(containerType);
        var body = LogStep("body", "body");
        var done = LogStep("done", "done");

        var automation = Automation(loop, body, done)
            .WithConnection(loop.Id, body.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(loop.Id, done.Id, sourceHandle: ContainerHandles.Done, filter: Explode())
            .Build();

        var run = await harness.RunToCompletionAsync(automation);

        run.WorkflowStatus.ShouldBe(WorkflowStatus.Complete);
        run.Status.ShouldBe(AutomationRunStatus.Completed);
        harness.StepErrors.Count.ShouldBe(1);
        run.For(loop.Id).Count.ShouldBe(1);
        run.For(body.Id).Count.ShouldBe(2);
        var doneRun = run.For(done.Id).ShouldHaveSingleItem();
        doneRun.StartedUtc!.Value.ShouldBeGreaterThanOrEqualTo(run.For(body.Id).Max(s => s.CompletedUtc!.Value));
    }

    [Fact]
    public async Task DatabaseKeepsFailing_EndsTheRunWithinTheStepsRetryLimit()
    {
        var harness = await StartAsync(ThrowingBindingFilter.Always, DatabaseError);
        var (automation, source, next) = Linear(StepErrorBehavior.Retry, maxRetries: 1);
        const string error = "The filter on the connection to 'next' (next) failed: database is locked";

        var run = await harness.RunToCompletionAsync(automation);

        run.Status.ShouldBe(AutomationRunStatus.Failed);
        run.Error.ShouldBe(error);
        harness.StepErrors.ShouldBe([error, error]); // The first check and one retry.
        ShouldHaveLoggedOnItsOnlyRow(run, source, error);
        run.For(next.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task DatabaseKeepsFailingInOneParallelIteration_LogsOnThatIterationsRow()
    {
        // The iteration whose filter is checked first fails, so the other one's row for the same step is
        // newer by the time the run ends.
        var harness = await StartAsync(ThrowingBindingFilter.Always, DatabaseError, onlyFirstValue: true);
        var loop = ForEachStep(runParallel: true);
        var source = LogStep("source", "source", StepErrorBehavior.Retry, maxRetries: 1);
        var next = LogStep("next", "next");
        var automation = Automation(loop, source, next)
            .WithConnection(loop.Id, source.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(source.Id, next.Id, filter: Filter("${ loop.item | explode }"))
            .Build();

        var run = await harness.RunToCompletionAsync(automation);

        run.Status.ShouldBe(AutomationRunStatus.Failed);
        var rows = run.For(source.Id).OrderBy(s => s.CompletedUtc).ToList();
        rows.Select(s => s.LogEntries.Any(e => e.Level == ActionLogLevel.Error)).ShouldBe([true, false]);
    }

    private static SqliteException DatabaseError() => new("database is locked", 5);

    private static void ShouldHaveFailedOnce(ActionRoutingHarness harness, ActionRoutingRun run, string error)
    {
        run.Status.ShouldBe(AutomationRunStatus.Failed);
        run.Error.ShouldBe(error);
        harness.StepErrors.ShouldBe([error]);
    }

    /// <summary>The step's work was done, so its one row says Completed and only its log says what went wrong.</summary>
    private static void ShouldHaveLoggedOnItsOnlyRow(ActionRoutingRun run, StepConfiguration step, string error)
    {
        var row = run.For(step.Id).ShouldHaveSingleItem();
        row.Status.ShouldBe(StepRunStatus.Completed);
        row.Error.ShouldBeNull();
        row.LogEntries.Where(e => e.Level == ActionLogLevel.Error).Select(e => e.Message).ShouldBe([error]);
    }

    private async Task<ActionRoutingHarness> StartAsync(int failures, Func<Exception>? error = null, bool onlyFirstValue = false)
        => _harness = await ActionRoutingHarness.StartAsync(
            deps => [new RequestApprovalAction(deps)],
            bindingFilters: [new ThrowingBindingFilter(failures, error, onlyFirstValue)],
            retryInterval: TimeSpan.FromMilliseconds(100));

    /// <summary>source → (filter that throws) → next.</summary>
    private static (Automation Automation, StepConfiguration Source, StepConfiguration Next) Linear(
        StepErrorBehavior errorBehavior,
        int? maxRetries = null)
    {
        var source = LogStep("source", "source", errorBehavior, maxRetries);
        var next = LogStep("next", "next");

        return (Automation(source, next).WithConnection(source.Id, next.Id, filter: Explode()).Build(), source, next);
    }

    /// <summary>parallel { source → (filter that throws) → next | other1 → other2 → other3 }.</summary>
    private static (Automation Automation, StepConfiguration Source, StepConfiguration Next) TwoBranches(StepErrorBehavior errorBehavior)
    {
        var parallel = ContainerStep("umbracoAutomate.parallel");
        var source = LogStep("source", "source", errorBehavior);
        var next = LogStep("next", "next");
        var other1 = LogStep("other1", "other");
        var other2 = LogStep("other2", "other");
        var other3 = LogStep("other3", "other");

        var automation = Automation(parallel, source, next, other1, other2, other3)
            .WithConnection(parallel.Id, source.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(parallel.Id, other1.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(source.Id, next.Id, filter: Explode())
            .WithConnection(other1.Id, other2.Id)
            .WithConnection(other2.Id, other3.Id)
            .Build();

        return (automation, source, next);
    }

    /// <summary>A control-flow step whose exit to the "next" step has the filter that throws.</summary>
    private static (Automation Automation, StepConfiguration Source, StepConfiguration Body, StepConfiguration Next) WithExit(Exit exit)
    {
        var source = exit switch
        {
            Exit.If => IfStep(),
            Exit.Switch => new StepConfigurationBuilder()
                .WithActionAlias("umbracoAutomate.switch").WithName("choose").WithAlias("choose")
                .WithSetting("cases", new List<SwitchCase> { new() { Name = "first", Conditions = Filter("yes") } })
                .Build(),
            Exit.ForEachDone => ForEachStep(),
            Exit.EmptyForEachDone => ForEachStep(collection: "[]"),
            Exit.WhileDone => ContainerStep("umbracoAutomate.while"),
            Exit.ParallelDone => ContainerStep("umbracoAutomate.parallel"),
            _ => throw new ArgumentOutOfRangeException(nameof(exit)),
        };
        var body = LogStep("body", "body");
        var next = LogStep("next", "next");

        // If and Switch have no body; the step still exists, on the exit not taken.
        var automation = exit switch
        {
            Exit.If => Automation(source, body, next)
                .WithConnection(source.Id, body.Id, outcome: "false")
                .WithConnection(source.Id, next.Id, outcome: "true", filter: Explode()),
            Exit.Switch => Automation(source, body, next)
                .WithConnection(source.Id, body.Id, outcome: "default")
                .WithConnection(source.Id, next.Id, outcome: "first", filter: Explode()),
            _ => Automation(source, body, next)
                .WithConnection(source.Id, body.Id, sourceHandle: ContainerHandles.Body)
                .WithConnection(source.Id, next.Id, sourceHandle: ContainerHandles.Done, filter: Explode()),
        };

        return (automation.Build(), source, body, next);
    }

    /// <summary>The steps, with a trigger connection to the first of them.</summary>
    private static AutomationBuilder Automation(params StepConfiguration[] steps)
    {
        var builder = new AutomationBuilder()
            .WithAlias("connection-filter-error")
            .WithManualTrigger();

        foreach (var step in steps)
        {
            builder.AddStep(step);
        }

        return builder.WithTriggerConnection(steps[0].Id);
    }

    private static StepConfiguration ContainerStep(string type) => type switch
    {
        "umbracoAutomate.forEach" => ForEachStep(),
        "umbracoAutomate.while" => new StepConfigurationBuilder()
            .WithActionAlias(type).WithName("loop").WithAlias("loop")
            .WithSetting("conditions", Filter("yes"))
            .WithSetting("maxIterations", 2)
            .Build(),
        _ => new StepConfigurationBuilder().WithActionAlias(type).WithName("fanOut").WithAlias("fanOut").Build(),
    };

    private static StepConfiguration ForEachStep(string collection = "alpha,beta", bool runParallel = false)
        => new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.forEach").WithName("loop").WithAlias("loop")
            .WithSetting("collection", collection)
            .WithSetting("runParallel", runParallel)
            .Build();

    private static StepConfiguration IfStep()
        => new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.if").WithName("decide").WithAlias("decide")
            .WithSetting("conditions", Filter("yes"))
            .Build();

    private static StepConfiguration LogStep(
        string alias,
        string message,
        StepErrorBehavior errorBehavior = StepErrorBehavior.Retry,
        int? maxRetries = null,
        string? name = null)
    {
        var step = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.logMessage").WithName(name ?? alias).WithAlias(alias)
            .WithSetting("message", message)
            .WithSetting("logLevel", "Information")
            .WithErrorBehavior(errorBehavior)
            .Build();
        step.MaxRetries = maxRetries;
        return step;
    }

    /// <summary>A condition whose binding filter throws while the harness's <see cref="ThrowingBindingFilter"/> does, and passes after that.</summary>
    private static ConditionSet Explode() => Filter("${ 'yes' | explode }");

    /// <summary>A condition that passes unless <paramref name="left"/> resolves to "no".</summary>
    private static ConditionSet Filter(string left) => new()
    {
        Groups =
        [
            new ConditionGroup
            {
                Conditions = [new Condition { LeftOperand = left, Operator = ConditionOperator.NotEquals, RightOperand = "no" }],
            },
        ],
    };
}
