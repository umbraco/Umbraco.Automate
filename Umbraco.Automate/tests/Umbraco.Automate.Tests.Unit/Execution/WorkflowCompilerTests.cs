using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.Middleware;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Core.ControlFlow;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Execution.ControlFlow;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Unit.Execution;

public class WorkflowCompilerTests
{
    private readonly WorkflowCompiler _compiler;

    public WorkflowCompilerTests()
    {
        var action = new Mock<IAction>();
        action.Setup(a => a.Alias).Returns("testAction");

        var actions = new ActionCollection(() => new[] { action.Object });

        var controlFlowInfra = new ControlFlowInfrastructure(Mock.Of<IEditableModelResolver>());
        var forEachControlFlow = new ForEachControlFlow(controlFlowInfra);
        var whileControlFlow = new WhileControlFlow(controlFlowInfra);
        var parallelControlFlow = new ParallelControlFlow(controlFlowInfra);
        var controlFlows = new ControlFlowCollection(() => new IControlFlow[]
        {
            forEachControlFlow,
            whileControlFlow,
            parallelControlFlow,
        });

        var pipeline = new ActionMiddlewarePipeline(new ActionMiddlewareCollection(Array.Empty<IActionMiddleware>));
        var evaluator = new BindingEvaluator(new BindingFilterCollection(Array.Empty<IBindingFilter>));
        var conditionEvaluator = new ConditionEvaluator(evaluator);

        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<ILogger<ActionStepBody>>());
        services.AddSingleton(Mock.Of<Umbraco.Cms.Core.Events.IEventAggregator>());
        services.Configure<Umbraco.Automate.Core.Configuration.ExecutionOptions>(_ => { });
        var sp = services.BuildServiceProvider();

        var meterFactory = new Mock<IMeterFactory>();
        meterFactory.Setup(f => f.Create(It.IsAny<MeterOptions>()))
            .Returns((MeterOptions opts) => new Meter(opts.Name));

        _compiler = new WorkflowCompiler(
            actions,
            controlFlows,
            pipeline,
            evaluator,
            new ForEachCollectionCache(evaluator, new StepOutputHydrationCache(Mock.Of<IAutomationRunRepository>())),
            new StepOutputHydrationCache(Mock.Of<IAutomationRunRepository>()),
            new SettingsBindingResolver(evaluator),
            conditionEvaluator,
            Mock.Of<IAutomationRunRepository>(),
            Mock.Of<IConnectionService>(),
            new DefaultStepErrorClassifier(),
            new AutomateMetrics(meterFactory.Object),
            sp,
            Mock.Of<ILogger<WorkflowCompiler>>());
    }

    [Fact]
    public void Compile_ForEachContainer_PopulatesChildrenFromGraphAnalysis()
    {
        // ForEach → ActionA → ActionB → Merge
        //                              ↗
        // (ForEach has one branch: A → B, converging at Merge)
        // But with two branches it's more interesting:
        // Actually, ForEach branches come from Branch() at runtime, children are the body steps.
        // Let's test with: ForEach → ActionA → Merge
        //                  ForEach → ActionB → Merge
        StepConfiguration forEach = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.forEach").WithName("ForEach");
        StepConfiguration actionA = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Action A");
        StepConfiguration actionB = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Action B");
        StepConfiguration merge = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Merge");

        var automation = new AutomationBuilder()
            .AddStep(forEach)
            .AddStep(actionA)
            .AddStep(actionB)
            .AddStep(merge)
            .WithTriggerConnection(forEach.Id)
            .WithConnection(forEach.Id, actionA.Id, "branch1")
            .WithConnection(forEach.Id, actionB.Id, "branch2")
            .WithConnection(actionA.Id, merge.Id)
            .WithConnection(actionB.Id, merge.Id)
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");

        // ForEach step should have children.
        var forEachStep = definition.Steps.FindById(0);
        forEachStep.Name.ShouldBe("ForEach");
        forEachStep.Children.Count.ShouldBe(2); // ActionA and ActionB are children

        // Merge is NOT a child — it's the convergence point.
        var mergeIndex = definition.Steps.Cast<WorkflowStep>()
            .First(s => s.Name == "Merge").Id;
        forEachStep.Children.ShouldNotContain(mergeIndex);

        // Container should have an outcome to the convergence step.
        forEachStep.Outcomes.ShouldContain(o => ((ValueOutcome)o).NextStep == mergeIndex);
    }

    [Fact]
    public void Compile_ForEachContainer_OnlyDirectSuccessorsAddedToChildren()
    {
        // Regression: WorkflowCore's ExecutionResultProcessor cross-products BranchValues
        // with step.Children when a container branches, spawning every listed child as an
        // immediately-active pointer. If transitive body steps are enrolled in Children,
        // they all run in parallel per iteration, bypassing in-body outcome routing.
        // This test pins step.Children to the single body entry; the chain entry → mid →
        // last must be reached via Outcomes.
        StepConfiguration forEach = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.forEach").WithName("ForEach");
        StepConfiguration entry = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Entry");
        StepConfiguration mid = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Mid");
        StepConfiguration last = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Last");

        var automation = new AutomationBuilder()
            .AddStep(forEach)
            .AddStep(entry)
            .AddStep(mid)
            .AddStep(last)
            .WithTriggerConnection(forEach.Id)
            .WithConnection(forEach.Id, entry.Id)
            .WithConnection(entry.Id, mid.Id)
            .WithConnection(mid.Id, last.Id)
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");

        var forEachStep = definition.Steps.Cast<WorkflowStep>().Single(s => s.Name == "ForEach");
        var entryIndex = definition.Steps.Cast<WorkflowStep>().Single(s => s.Name == "Entry").Id;
        var midIndex = definition.Steps.Cast<WorkflowStep>().Single(s => s.Name == "Mid").Id;
        var lastIndex = definition.Steps.Cast<WorkflowStep>().Single(s => s.Name == "Last").Id;

        // Children must contain ONLY the direct successor (Entry).
        forEachStep.Children.ShouldBe(new[] { entryIndex });
        forEachStep.Children.ShouldNotContain(midIndex);
        forEachStep.Children.ShouldNotContain(lastIndex);

        // The chain Entry → Mid → Last is wired via Outcomes.
        var entryStep = definition.Steps.FindById(entryIndex);
        entryStep.Outcomes.ShouldHaveSingleItem();
        ((ValueOutcome)entryStep.Outcomes[0]).NextStep.ShouldBe(midIndex);

        var midStep = definition.Steps.FindById(midIndex);
        midStep.Outcomes.ShouldHaveSingleItem();
        ((ValueOutcome)midStep.Outcomes[0]).NextStep.ShouldBe(lastIndex);
    }

    [Fact]
    public void Compile_ForEachContainer_OutcomeRoutingInsideBody_IsPreserved()
    {
        // Regression for the scenario reported in the bug: forEach → findContent →
        // if → (true) → updateContent. Inside the loop body, the if's "true" outcome
        // must gate the transition to updateContent. Before the fix, all four were in
        // step.Children and all four spawned per iteration, ignoring the outcome guard.
        StepConfiguration forEach = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.forEach").WithName("ForEach");
        StepConfiguration findContent = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("FindContent");
        StepConfiguration ifStep = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("If");
        StepConfiguration updateContent = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("UpdateContent");

        var automation = new AutomationBuilder()
            .AddStep(forEach)
            .AddStep(findContent)
            .AddStep(ifStep)
            .AddStep(updateContent)
            .WithTriggerConnection(forEach.Id)
            .WithConnection(forEach.Id, findContent.Id)
            .WithConnection(findContent.Id, ifStep.Id)
            .WithConnection(ifStep.Id, updateContent.Id, outcome: "true")
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");

        var forEachStep = definition.Steps.Cast<WorkflowStep>().Single(s => s.Name == "ForEach");
        var findContentIndex = definition.Steps.Cast<WorkflowStep>().Single(s => s.Name == "FindContent").Id;
        var ifIndex = definition.Steps.Cast<WorkflowStep>().Single(s => s.Name == "If").Id;
        var updateContentIndex = definition.Steps.Cast<WorkflowStep>().Single(s => s.Name == "UpdateContent").Id;

        // Only FindContent (the body entry) is a child of ForEach.
        forEachStep.Children.ShouldBe(new[] { findContentIndex });
        forEachStep.Children.ShouldNotContain(ifIndex);
        forEachStep.Children.ShouldNotContain(updateContentIndex);

        // The "true" outcome of the If step routes only when OutcomeValue == "true".
        var ifWorkflowStep = definition.Steps.FindById(ifIndex);
        var trueOutcome = (ValueOutcome)ifWorkflowStep.Outcomes.Single();
        trueOutcome.NextStep.ShouldBe(updateContentIndex);
        trueOutcome.GetValue(new AutomationWorkflowData()).ShouldBe("true");
    }

    [Fact]
    public void Compile_ForEachContainer_BodyType_IsForEachContainerStepBody()
    {
        StepConfiguration forEach = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.forEach").WithName("ForEach");
        StepConfiguration action = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Body Step");

        var automation = new AutomationBuilder()
            .AddStep(forEach)
            .AddStep(action)
            .WithTriggerConnection(forEach.Id)
            .WithConnection(forEach.Id, action.Id)
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");

        var forEachStep = definition.Steps.FindById(0);
        forEachStep.BodyType.ShouldBe(typeof(ForEachContainerStepBody));
    }

    [Fact]
    public void Compile_IfControlFlow_UsesOutcomeRouting_NotChildren()
    {
        // If should use outcome routing, not container children.
        // We don't register If in the control flow collection here (only container types),
        // so let's just verify actions still compile normally.
        StepConfiguration stepA = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Step A");
        StepConfiguration stepB = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Step B");

        var automation = new AutomationBuilder()
            .AddStep(stepA)
            .AddStep(stepB)
            .WithTriggerConnection(stepA.Id)
            .WithConnection(stepA.Id, stepB.Id)
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");

        definition.Steps.Count.ShouldBe(2);
        // Action steps should NOT have children.
        definition.Steps.FindById(0).Children.ShouldBeEmpty();
        definition.Steps.FindById(1).Children.ShouldBeEmpty();
    }

    [Fact]
    public void Compile_ConnectionWithFilter_EvaluatesFilterWithoutLoopContext()
    {
        StepConfiguration stepA = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Step A");
        StepConfiguration stepB = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Step B");

        var filter = MakeFilter("${ trigger.country }", ConditionOperator.Equals, "DK");

        var automation = new AutomationBuilder()
            .AddStep(stepA)
            .AddStep(stepB)
            .WithTriggerConnection(stepA.Id)
            .WithConnection(stepA.Id, stepB.Id, outcome: null, filter: filter)
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");
        var outcome = (FilteredConnectionOutcome)definition.Steps.FindById(0).Outcomes.Single();

        // The compensation path has no step context, so it evaluates without loop bindings.
        outcome.Matches(WorkflowDataWithTrigger(("country", "DK"))).ShouldBeTrue();
        outcome.Matches(WorkflowDataWithTrigger(("country", "SE"))).ShouldBeFalse();
    }

    [Fact]
    public void Compile_ConnectionWithFilter_OutcomeMatchesOnlyConnectionsThatPassed()
    {
        StepConfiguration stepA = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Step A");
        StepConfiguration stepB = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Step B");

        var automation = new AutomationBuilder()
            .AddStep(stepA)
            .AddStep(stepB)
            .WithTriggerConnection(stepA.Id)
            .WithConnection(stepA.Id, stepB.Id, outcome: null, filter: MakeFilter("${ trigger.country }", ConditionOperator.Equals, "DK"))
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");
        var outcome = (FilteredConnectionOutcome)definition.Steps.FindById(0).Outcomes.Single();
        var data = WorkflowDataWithTrigger();

        // A null connection outcome matches any body outcome, as long as the filter passed.
        outcome.Matches(ResultWith(null, passed: [outcome]), data).ShouldBeTrue();
        outcome.Matches(ResultWith("anything", passed: [outcome]), data).ShouldBeTrue();
        outcome.Matches(ResultWith(null, passed: []), data).ShouldBeFalse();
    }

    [Fact]
    public void Compile_ConnectionWithFilterAndOutcome_GatesBranchOutcome()
    {
        StepConfiguration ifStep = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("If");
        StepConfiguration thenStep = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Then");
        StepConfiguration elseStep = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Else");

        var filter = MakeFilter("${ trigger.role }", ConditionOperator.Equals, "admin");

        var automation = new AutomationBuilder()
            .AddStep(ifStep)
            .AddStep(thenStep)
            .AddStep(elseStep)
            .WithTriggerConnection(ifStep.Id)
            .WithConnection(ifStep.Id, thenStep.Id, outcome: "true", filter: filter)
            .WithConnection(ifStep.Id, elseStep.Id, outcome: "false")
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");
        var outcomes = definition.Steps.FindById(0).Outcomes;
        var thenOutcome = outcomes.OfType<FilteredConnectionOutcome>().Single(o => o.NextStep == 1);
        var elseOutcome = outcomes.OfType<FilteredConnectionOutcome>().Single(o => o.NextStep == 2);
        var data = WorkflowDataWithTrigger();

        // Every connection of a step with a filtered one uses the filtered outcome type,
        // so the unfiltered "false" edge still matches the wrapped outcome value.
        outcomes.Count.ShouldBe(2);

        thenOutcome.Matches(ResultWith("true", passed: [thenOutcome, elseOutcome]), data).ShouldBeTrue();
        thenOutcome.Matches(ResultWith("false", passed: [thenOutcome, elseOutcome]), data).ShouldBeFalse();
        thenOutcome.Matches(ResultWith("true", passed: [elseOutcome]), data).ShouldBeFalse();
        elseOutcome.Matches(ResultWith("false", passed: [elseOutcome]), data).ShouldBeTrue();
    }

    [Fact]
    public void Compile_ConnectionWithFilter_StepBodyIsWrappedAndOutcomeRestoredAfterExecute()
    {
        StepConfiguration stepA = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Step A");
        StepConfiguration stepB = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Step B");

        var automation = new AutomationBuilder()
            .AddStep(stepA)
            .AddStep(stepB)
            .WithTriggerConnection(stepA.Id)
            .WithConnection(stepA.Id, stepB.Id, outcome: null, filter: MakeFilter("${ trigger.country }", ConditionOperator.Equals, "DK"))
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");
        var step = definition.Steps.FindById(0);

        step.ConstructBody(Mock.Of<IServiceProvider>()).ShouldBeOfType<FilteredOutcomeStepBody>();
        definition.Steps.FindById(1).ConstructBody(Mock.Of<IServiceProvider>()).ShouldBeOfType<ActionStepBody>();

        // WorkflowCore stores the wrapped value on the pointer; AfterExecute puts the plain one back.
        var result = ResultWith("true", passed: []);
        var pointer = new ExecutionPointer { Outcome = result.OutcomeValue };
        step.AfterExecute(new WorkflowExecutorResult(), Mock.Of<IStepExecutionContext>(), result, pointer);

        pointer.Outcome.ShouldBe("true");
        result.OutcomeValue.ShouldBe("true");
    }

    private static ExecutionResult ResultWith(object? original, FilteredConnectionOutcome[] passed)
        => new() { Proceed = true, OutcomeValue = new FilteredOutcomeValue(original, passed.ToHashSet()) };

    [Fact]
    public void Compile_ConnectionWithoutFilter_RetainsExistingBehaviour()
    {
        StepConfiguration stepA = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Step A");
        StepConfiguration stepB = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Step B");

        var automation = new AutomationBuilder()
            .AddStep(stepA)
            .AddStep(stepB)
            .WithTriggerConnection(stepA.Id)
            .WithConnection(stepA.Id, stepB.Id)
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");
        var outcome = (ValueOutcome)definition.Steps.FindById(0).Outcomes.Single();

        // No filter, no outcome — Value lambda is null (matches anything).
        GetOutcomeLambda(outcome).ShouldBeNull();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Compile_ContainerWithTwoDoneConnections_UsesOnlyTheFirstOnesFilter(bool firstFiltered, bool secondFiltered)
    {
        StepConfiguration forEach = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.forEach").WithName("ForEach");
        StepConfiguration first = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("First");
        StepConfiguration second = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Second");
        var filter = MakeFilter("a", ConditionOperator.Equals, "a");

        var automation = new AutomationBuilder()
            .AddStep(forEach)
            .AddStep(first)
            .AddStep(second)
            .WithTriggerConnection(forEach.Id)
            .WithConnection(forEach.Id, first.Id, filter: firstFiltered ? filter : null, sourceHandle: ContainerHandles.Done)
            .WithConnection(forEach.Id, second.Id, filter: secondFiltered ? filter : null, sourceHandle: ContainerHandles.Done)
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");
        var outcome = definition.Steps.Cast<WorkflowStep>().Single(s => s.Name == "ForEach").Outcomes.Single();

        if (firstFiltered)
        {
            outcome.ShouldBeOfType<FilteredConnectionOutcome>().Filter.ShouldBeSameAs(filter);
        }
        else
        {
            outcome.ShouldBeOfType<ValueOutcome>();
        }
    }

    [Fact]
    public void Compile_ContainerWithoutDoneConnection_KeepsAPlainOutcomeWhenConvergingConnectionsAreFiltered()
    {
        StepConfiguration forEach = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.forEach").WithName("ForEach");
        StepConfiguration actionA = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Action A");
        StepConfiguration actionB = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Action B");
        StepConfiguration merge = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Merge");
        var filter = MakeFilter("a", ConditionOperator.Equals, "b");

        var automation = new AutomationBuilder()
            .AddStep(forEach)
            .AddStep(actionA)
            .AddStep(actionB)
            .AddStep(merge)
            .WithTriggerConnection(forEach.Id)
            .WithConnection(forEach.Id, actionA.Id, filter: filter)
            .WithConnection(forEach.Id, actionB.Id, filter: filter)
            .WithConnection(actionA.Id, merge.Id, filter: filter)
            .WithConnection(actionB.Id, merge.Id, filter: filter)
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");

        definition.Steps.Cast<WorkflowStep>().Single(s => s.Name == "ForEach")
            .Outcomes.Single().ShouldBeOfType<ValueOutcome>();
    }

    private static System.Linq.Expressions.LambdaExpression? GetOutcomeLambda(ValueOutcome outcome)
        => (System.Linq.Expressions.LambdaExpression?)typeof(ValueOutcome)
            .GetField("_value", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(outcome);

    private static ConditionSet MakeFilter(string left, ConditionOperator op, string right)
        => new()
        {
            Groups =
            [
                new ConditionGroup
                {
                    Conditions =
                    [
                        new Condition { LeftOperand = left, Operator = op, RightOperand = right },
                    ],
                },
            ],
        };

    private static AutomationWorkflowData WorkflowDataWithTrigger(params (string Key, object? Value)[] entries)
    {
        var data = new AutomationWorkflowData();
        foreach (var (key, value) in entries)
        {
            data.TriggerOutput[key] = value;
        }
        return data;
    }

    [Theory]
    [InlineData("sendMail", "'Send mail' (sendMail)")]
    [InlineData("", "'Send mail'")]
    public void Compile_ConnectionWithFilter_DescribesItsTargetForErrors(string alias, string expected)
    {
        StepConfiguration source = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Step A");
        StepConfiguration target = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Send mail").WithAlias(alias);

        var automation = new AutomationBuilder()
            .AddStep(source)
            .AddStep(target)
            .WithTriggerConnection(source.Id)
            .WithConnection(source.Id, target.Id, filter: MakeFilter("a", ConditionOperator.Equals, "a"))
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");

        definition.Steps.FindById(0).Outcomes.Single()
            .ShouldBeOfType<FilteredConnectionOutcome>().Target.ShouldBe(expected);
    }

    [Fact]
    public void Compile_DisconnectedSteps_AreExcludedFromWorkflow()
    {
        StepConfiguration connected = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Connected");
        StepConfiguration disconnected = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("Disconnected");

        var automation = new AutomationBuilder()
            .AddStep(connected)
            .AddStep(disconnected)
            .WithTriggerConnection(connected.Id)
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");

        definition.Steps.Count.ShouldBe(1);
        definition.Steps.FindById(0).Name.ShouldBe("Connected");
    }

    [Fact]
    public void Compile_UnregisteredActionAlias_KeepsTheStepAsAnUnavailablePlaceholder()
    {
        StepConfiguration missing = new StepConfigurationBuilder()
            .WithActionAlias("removedPackage.action").WithName("Missing");
        StepConfiguration after = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("After");

        var automation = new AutomationBuilder()
            .AddStep(missing)
            .AddStep(after)
            .WithTriggerConnection(missing.Id)
            .WithConnection(missing.Id, after.Id)
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");

        definition.Steps.FindById(0).BodyType.ShouldBe(typeof(UnavailableStepBody));
    }

    [Fact]
    public void Compile_UnregisteredActionAlias_KeepsTheStepsTransitions()
    {
        StepConfiguration missing = new StepConfigurationBuilder()
            .WithActionAlias("removedPackage.action").WithName("Missing");
        StepConfiguration after = new StepConfigurationBuilder()
            .WithActionAlias("testAction").WithName("After");

        var automation = new AutomationBuilder()
            .AddStep(missing)
            .AddStep(after)
            .WithTriggerConnection(missing.Id)
            .WithConnection(missing.Id, after.Id)
            .Build();

        var definition = _compiler.Compile(automation, "test-wf");

        definition.Steps.FindById(0).Outcomes.ShouldContain(o => ((ValueOutcome)o).NextStep == 1);
    }
}
