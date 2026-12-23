using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Execution.ControlFlow;
using Umbraco.Automate.Core.Runs;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Unit.Execution;

public class FilteredOutcomeStepBodyTests
{
    private readonly ConnectionFilterEvaluator _evaluator;

    public FilteredOutcomeStepBodyTests()
    {
        var hydrationCache = new StepOutputHydrationCache(Mock.Of<IAutomationRunRepository>());
        var cancel = new Mock<IBindingFilter>();
        cancel.Setup(f => f.Alias).Returns("cancel");
        cancel.Setup(f => f.Apply(It.IsAny<object?>(), It.IsAny<string[]>())).Throws(new OperationCanceledException());
        var bindingEvaluator = new BindingEvaluator(new BindingFilterCollection(() => [cancel.Object]));
        _evaluator = new ConnectionFilterEvaluator(
            new ConditionEvaluator(bindingEvaluator),
            new ForEachCollectionCache(bindingEvaluator, hydrationCache),
            hydrationCache);
    }

    [Fact]
    public async Task RunAsync_BodyDoesNotProceed_ReturnsResultUnchanged()
    {
        var outcome = Outcome(filter: Filter("DK"));
        var inner = InnerReturning(new ExecutionResult { Proceed = false, OutcomeValue = "kept" });
        var body = new FilteredOutcomeStepBody(inner, [outcome]);

        var result = await body.RunAsync(Context(country: "DK"));

        result.Proceed.ShouldBeFalse();
        result.OutcomeValue.ShouldBe("kept");
    }

    [Fact]
    public async Task RunAsync_NoIterationContext_EvaluatesFiltersAsOutsideALoop()
    {
        var passing = Outcome(filter: Filter("DK"));
        var failing = Outcome(filter: Filter("SE"));
        var unfiltered = Outcome(filter: null);
        var inner = InnerReturning(ExecutionResult.Outcome("true"));
        var body = new FilteredOutcomeStepBody(inner, [passing, failing, unfiltered]);

        var result = await body.RunAsync(Context(country: "DK", item: null));

        var value = result.OutcomeValue.ShouldBeOfType<FilteredOutcomeValue>();
        value.Original.ShouldBe("true");
        value.Passed.ShouldBe([passing, unfiltered], ignoreOrder: true);
    }

    [Fact]
    public async Task RunAsync_FilterEvaluationIsCancelled_LetsTheCancellationThroughUnwrapped()
    {
        var body = new FilteredOutcomeStepBody(
            InnerReturning(ExecutionResult.Next()),
            [Outcome(filter: Filter("DK", "${ trigger.country | cancel }"))]);

        await Should.ThrowAsync<OperationCanceledException>(
            () => body.RunAsync(Context(country: "DK", cancellationToken: new CancellationToken(canceled: true))));
    }

    [Fact]
    public async Task RunAsync_FiltersOwnCallIsCancelled_IsTheFiltersError()
    {
        var body = new FilteredOutcomeStepBody(
            InnerReturning(ExecutionResult.Next()),
            [Outcome(filter: Filter("DK", "${ trigger.country | cancel }"))]);

        await Should.ThrowAsync<ConnectionFilterException>(() => body.RunAsync(Context(country: "DK")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_FilterDoesNotFinish_LeavesOnThePointerThatTheBodyDid(bool cancelled)
    {
        var body = new FilteredOutcomeStepBody(
            InnerReturning(ExecutionResult.Outcome("true")),
            [Outcome(filter: Filter("DK", "${ trigger.country | cancel }"))]);
        var context = Context(country: "DK", cancellationToken: new CancellationToken(cancelled));
        context.ExecutionPointer.RetryCount = 2;
        var before = DateTime.UtcNow;

        await Should.ThrowAsync<Exception>(() => body.RunAsync(context));

        var finished = context.ExecutionPointer.PersistenceData.ShouldBeOfType<FinishedStepPersistenceData>();
        finished.Outcome.ShouldBe("true");
        finished.FinishedUtc.ShouldBeInRange(before, DateTime.UtcNow);
        context.ExecutionPointer.RetryCount.ShouldBe(0);
    }

    [Fact]
    public async Task RunAsync_BodyAlreadyFinished_OnlyChecksTheFilters()
    {
        var passing = Outcome(filter: Filter("DK"));
        var failing = Outcome(filter: Filter("SE"));
        var inner = new Mock<IStepBody>();
        var body = new FilteredOutcomeStepBody(inner.Object, [passing, failing]);
        var context = Context(country: "DK", persistenceData: new FinishedStepPersistenceData { Outcome = "true" });
        context.ExecutionPointer.RetryCount = 2;

        var result = await body.RunAsync(context);

        inner.Verify(b => b.RunAsync(It.IsAny<IStepExecutionContext>()), Times.Never);
        result.Proceed.ShouldBeTrue();
        var value = result.OutcomeValue.ShouldBeOfType<FilteredOutcomeValue>();
        value.Original.ShouldBe("true");
        value.Passed.ShouldBe([passing]);
        context.ExecutionPointer.RetryCount.ShouldBe(2); // The checks made so far still count.
    }

    private FilteredConnectionOutcome Outcome(ConditionSet? filter)
        => new(nextStep: 1, value: null, filter, _evaluator, "'next' (next)");

    private static IStepBody InnerReturning(ExecutionResult result)
    {
        var inner = new Mock<IStepBody>();
        inner.Setup(b => b.RunAsync(It.IsAny<IStepExecutionContext>())).ReturnsAsync(result);
        return inner.Object;
    }

    private static ConditionSet Filter(string country, string left = "${ trigger.country }") => new()
    {
        Groups =
        [
            new ConditionGroup
            {
                Conditions =
                [
                    new Condition { LeftOperand = left, Operator = ConditionOperator.Equals, RightOperand = country },
                ],
            },
        ],
    };

    private static IStepExecutionContext Context(
        string country,
        object? item = null,
        object? persistenceData = null,
        CancellationToken cancellationToken = default)
    {
        var context = new Mock<IStepExecutionContext>();
        var workflow = new WorkflowInstance
        {
            Data = new AutomationWorkflowData { TriggerOutput = new Dictionary<string, object?> { ["country"] = country } },
        };
        context.Setup(c => c.Workflow).Returns(workflow);
        context.Setup(c => c.Item).Returns(item);
        context.Setup(c => c.PersistenceData).Returns(persistenceData!);
        context.Setup(c => c.ExecutionPointer).Returns(new ExecutionPointer { PersistenceData = persistenceData! });
        context.Setup(c => c.CancellationToken).Returns(cancellationToken);
        return context.Object;
    }
}
