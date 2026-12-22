using Shouldly;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Execution.ControlFlow;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Unit.Execution.ControlFlow;

public class WhileContainerStepBodyTests
{
    private readonly ForEachCollectionCache _collectionCache;
    private readonly StepOutputHydrationCache _hydrationCache;
    private readonly ConditionEvaluator _conditionEvaluator;
    private readonly Mock<IAutomationRunRepository> _runRepo = new();

    public WhileContainerStepBodyTests()
    {
        var evaluator = new BindingEvaluator(new BindingFilterCollection(Array.Empty<IBindingFilter>));
        _hydrationCache = new StepOutputHydrationCache(_runRepo.Object);
        _collectionCache = new ForEachCollectionCache(evaluator, _hydrationCache);
        _conditionEvaluator = new ConditionEvaluator(evaluator);
        _runRepo.Setup(r => r.AddStepRunAsync(It.IsAny<StepRun>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StepRun sr, CancellationToken _) => sr);
    }

    [Fact]
    public void Run_ConditionsTrue_BranchesChildren()
    {
        var body = CreateBody(AlwaysTrueSettings());
        var result = body.Run(CreateContext());

        result.BranchValues.ShouldNotBeNull();
        result.BranchValues.Count.ShouldBe(1);
    }

    [Fact]
    public void Run_ConditionsFalse_ReturnsNext()
    {
        var body = CreateBody(AlwaysFalseSettings());
        var result = body.Run(CreateContext());

        result.BranchValues.ShouldBeEmpty();
        result.Proceed.ShouldBeTrue();
    }

    [Fact]
    public void Run_MaxIterationsReached_ReturnsNext()
    {
        var settings = AlwaysTrueSettings();
        settings.MaxIterations = 5;

        var body = CreateBody(settings);
        var persistence = new IteratorPersistenceData { ChildrenActive = true, Index = 5 };
        var result = body.Run(CreateContext(persistenceData: persistence));

        result.BranchValues.ShouldBeEmpty();
        result.Proceed.ShouldBeTrue();
    }

    [Fact]
    public void Run_TracksIterationCount_InPersistenceData()
    {
        var body = CreateBody(AlwaysTrueSettings());
        var result = body.Run(CreateContext());

        var persistence = result.PersistenceData as IteratorPersistenceData;
        persistence.ShouldNotBeNull();
        persistence.ChildrenActive.ShouldBeTrue();
        persistence.Index.ShouldBe(1);
    }

    [Fact]
    public void Run_UnrecognisedPersistenceData_TreatsAsFirstIteration()
    {
        var body = CreateBody(AlwaysTrueSettings());
        var result = body.Run(CreateContext(persistenceData: new object()));

        // Should not throw, treats as iteration 0.
        result.BranchValues.ShouldNotBeNull();
    }

    [Fact]
    public void Run_AllEdgeFiltersFail_TerminatesLoop()
    {
        // While does not expose a per-item value, so a filter that doesn't reference
        // workflow data can never become true on a later iteration. Terminating is
        // safer than spinning forever.
        var alwaysFalse = new ConditionSet
        {
            Groups =
            [
                new ConditionGroup { Conditions = [new Condition { LeftOperand = "a", Operator = ConditionOperator.Equals, RightOperand = "b" }] },
            ],
        };

        var body = CreateBody(
            AlwaysTrueSettings(),
            branchEdges: [new ContainerBranchEdge(Guid.NewGuid(), alwaysFalse, "'next' (next)")]);

        var result = body.Run(CreateContext());

        result.Proceed.ShouldBeTrue();
        result.BranchValues.ShouldBeEmpty();
    }

    [Fact]
    public void Run_AnyEdgeFilterPasses_BranchesChildren()
    {
        var alwaysTrue = new ConditionSet
        {
            Groups =
            [
                new ConditionGroup { Conditions = [new Condition { LeftOperand = "a", Operator = ConditionOperator.Equals, RightOperand = "a" }] },
            ],
        };

        var body = CreateBody(
            AlwaysTrueSettings(),
            branchEdges: [new ContainerBranchEdge(Guid.NewGuid(), alwaysTrue, "'next' (next)")]);

        var result = body.Run(CreateContext());

        result.BranchValues.ShouldNotBeNull();
        result.BranchValues.Count.ShouldBe(1);
    }

    [Fact]
    public void Run_TracksStepRunOnExit()
    {
        StepRun? saved = null;
        _runRepo.Setup(r => r.AddStepRunAsync(It.IsAny<StepRun>(), It.IsAny<CancellationToken>()))
            .Callback<StepRun, CancellationToken>((sr, _) => saved = sr)
            .ReturnsAsync((StepRun sr, CancellationToken _) => sr);

        var body = CreateBody(AlwaysFalseSettings());
        body.Run(CreateContext());

        saved.ShouldNotBeNull();
        saved.IterationTotal.ShouldBe(0);
        saved.Status.ShouldBe(StepRunStatus.Completed);
    }

    [Fact]
    public void Run_ReEntry_PrunesCompletedIterationScope()
    {
        StepConfiguration stepConfig = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.while").WithName("While");
        var completedScope = $"{stepConfig.Id:N}:0";
        var nestedScope = $"{completedScope}/{Guid.NewGuid():N}:1";

        var data = CreateData();
        data.IterationStepOutputs[completedScope] = new() { [Guid.NewGuid()] = new() { ["message"] = "iter-0" } };
        data.IterationStepOutputs[nestedScope] = new() { [Guid.NewGuid()] = new() { ["message"] = "nested" } };
        data.IterationLastCompletedStepId[completedScope] = Guid.NewGuid();

        var body = CreateBody(AlwaysTrueSettings(), stepConfig: stepConfig);
        var persistence = new IteratorPersistenceData { ChildrenActive = true, Index = 1 };
        var result = body.Run(CreateContext(persistenceData: persistence, data: data));

        // Loops again (iteration 1) and the drained iteration 0's scope is gone.
        result.BranchValues.ShouldNotBeNull();
        data.IterationStepOutputs.ShouldBeEmpty();
        data.IterationLastCompletedStepId.ShouldBeEmpty();
    }

    [Fact]
    public void Run_ReEntry_MaxIterationsReached_PrunesFinalIterationScope()
    {
        // Pruning of the just-drained iteration happens before the MaxIterations check,
        // so the final iteration's scope must not survive loop termination either.
        StepConfiguration stepConfig = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.while").WithName("While");
        var completedScope = $"{stepConfig.Id:N}:0";

        var data = CreateData();
        data.IterationStepOutputs[completedScope] = new() { [Guid.NewGuid()] = new() { ["message"] = "iter-0" } };
        data.IterationLastCompletedStepId[completedScope] = Guid.NewGuid();

        var settings = AlwaysTrueSettings();
        settings.MaxIterations = 1;

        var body = CreateBody(settings, stepConfig: stepConfig);
        var persistence = new IteratorPersistenceData { ChildrenActive = true, Index = 1 };
        var result = body.Run(CreateContext(persistenceData: persistence, data: data));

        result.BranchValues.ShouldBeEmpty();
        result.Proceed.ShouldBeTrue();
        data.IterationStepOutputs.ShouldNotContainKey(completedScope);
        data.IterationLastCompletedStepId.ShouldNotContainKey(completedScope);
    }

    [Fact]
    public void Run_ReEntry_ConditionBecomesFalse_PrunesFinalIterationScope()
    {
        // Same pruning-before-termination guarantee, but reached via the condition
        // evaluating false rather than the MaxIterations guard.
        StepConfiguration stepConfig = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.while").WithName("While");
        var completedScope = $"{stepConfig.Id:N}:0";

        var data = CreateData();
        data.IterationStepOutputs[completedScope] = new() { [Guid.NewGuid()] = new() { ["message"] = "iter-0" } };
        data.IterationLastCompletedStepId[completedScope] = Guid.NewGuid();

        var body = CreateBody(AlwaysFalseSettings(), stepConfig: stepConfig);
        var persistence = new IteratorPersistenceData { ChildrenActive = true, Index = 1 };
        var result = body.Run(CreateContext(persistenceData: persistence, data: data));

        result.BranchValues.ShouldBeEmpty();
        result.Proceed.ShouldBeTrue();
        data.IterationStepOutputs.ShouldNotContainKey(completedScope);
        data.IterationLastCompletedStepId.ShouldNotContainKey(completedScope);
    }

    private WhileContainerStepBody CreateBody(
        WhileControlFlowSettings settings,
        IReadOnlyList<ContainerBranchEdge>? branchEdges = null,
        StepConfiguration? stepConfig = null)
    {
        stepConfig ??= new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.while").WithName("While");
        return new WhileContainerStepBody(
            stepConfig,
            settings,
            _collectionCache,
            _hydrationCache,
            _conditionEvaluator,
            _runRepo.Object,
            branchEdges ?? Array.Empty<ContainerBranchEdge>());
    }

    private static WhileControlFlowSettings AlwaysTrueSettings() => new()
    {
        Conditions = new ConditionSet
        {
            Groups = [new ConditionGroup { Conditions = [new Condition { LeftOperand = "a", Operator = ConditionOperator.Equals, RightOperand = "a" }] }],
        },
    };

    private static WhileControlFlowSettings AlwaysFalseSettings() => new()
    {
        Conditions = new ConditionSet
        {
            Groups = [new ConditionGroup { Conditions = [new Condition { LeftOperand = "a", Operator = ConditionOperator.Equals, RightOperand = "b" }] }],
        },
    };

    private static AutomationWorkflowData CreateData() => new()
    {
        RunId = Guid.NewGuid(),
        AutomationId = Guid.NewGuid(),
        TriggerOutput = [],
    };

    private static IStepExecutionContext CreateContext(object? persistenceData = null, AutomationWorkflowData? data = null)
    {
        var context = new Mock<IStepExecutionContext>();
        var workflow = new Mock<WorkflowInstance>();
        workflow.Object.Data = data ?? CreateData();
        context.Setup(c => c.Workflow).Returns(workflow.Object);
        context.Setup(c => c.CancellationToken).Returns(CancellationToken.None);
        context.Setup(c => c.PersistenceData).Returns(persistenceData!);
        context.Setup(c => c.ExecutionPointer).Returns(new ExecutionPointer { Id = Guid.NewGuid().ToString() });
        return context.Object;
    }
}
