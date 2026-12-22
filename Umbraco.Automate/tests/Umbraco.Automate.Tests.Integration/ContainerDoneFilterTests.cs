using System.Text.Json;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// A filter on a container's Done connection decides whether the step after the container runs.
/// Drives a real WorkflowCore engine through the compiler.
/// </summary>
[Collection("WorkflowHost")]
public class ContainerDoneFilterTests : IAsyncLifetime
{
    private ActionRoutingHarness _harness = null!;

    public async Task InitializeAsync() => _harness = await ActionRoutingHarness.StartAsync(_ => []);

    public async Task DisposeAsync() => await _harness.DisposeAsync();

    public enum Container
    {
        SequentialForEach,
        ParallelForEach,
        While,
        Parallel,
    }

    [Theory]
    [InlineData(Container.SequentialForEach)]
    [InlineData(Container.ParallelForEach)]
    [InlineData(Container.While)]
    [InlineData(Container.Parallel)]
    public async Task DoneFilterMet_RunsTheDoneStepOnceAfterTheBody(Container kind)
    {
        var (run, body, done) = await RunWithDoneFilterAsync(kind, expected: "go");

        run.WorkflowStatus.ShouldBe(WorkflowStatus.Complete);
        run.For(body.Id).Count.ShouldBe(BodyRuns(kind));
        var doneRun = run.For(done.Id).ShouldHaveSingleItem();
        doneRun.StartedUtc!.Value.ShouldBeGreaterThanOrEqualTo(run.For(body.Id).Max(s => s.CompletedUtc!.Value));
    }

    [Theory]
    [InlineData(Container.SequentialForEach)]
    [InlineData(Container.ParallelForEach)]
    [InlineData(Container.While)]
    [InlineData(Container.Parallel)]
    public async Task DoneFilterNotMet_SkipsTheDoneStepAndCompletesTheRun(Container kind)
    {
        var (run, body, done) = await RunWithDoneFilterAsync(kind, expected: "stop");

        run.WorkflowStatus.ShouldBe(WorkflowStatus.Complete);
        run.For(body.Id).Count.ShouldBe(BodyRuns(kind));
        run.For(done.Id).ShouldBeEmpty();
    }

    [Fact]
    public async Task DoneFilterOfNestedContainer_ReadsTheOuterLoopItem()
    {
        var outer = ForEachStep("outer", "alpha,beta,gamma");
        var inner = ForEachStep("inner", "x,y");
        var body = LogStep("body", "body");
        var innerDone = LogStep("innerDone", "${ loop.item }");
        var outerDone = LogStep("outerDone", "end");

        var automation = new AutomationBuilder()
            .WithAlias("nested-done-filter")
            .WithManualTrigger()
            .AddStep(outer)
            .AddStep(inner)
            .AddStep(body)
            .AddStep(innerDone)
            .AddStep(outerDone)
            .WithTriggerConnection(outer.Id)
            .WithConnection(outer.Id, inner.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(inner.Id, body.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(inner.Id, innerDone.Id, sourceHandle: ContainerHandles.Done, filter: Filter("${ loop.item }", "beta"))
            .WithConnection(outer.Id, outerDone.Id, sourceHandle: ContainerHandles.Done)
            .Build();

        var run = await _harness.RunToCompletionAsync(automation);

        run.WorkflowStatus.ShouldBe(WorkflowStatus.Complete);
        run.For(body.Id).Count.ShouldBe(6);
        Message(run.For(innerDone.Id).ShouldHaveSingleItem()).ShouldBe("beta");
        run.For(outerDone.Id).Count.ShouldBe(1);
    }

    // A Parallel branches its body once; the loops here go round twice.
    private static int BodyRuns(Container kind) => kind == Container.Parallel ? 1 : 2;

    /// <summary>
    /// Runs trigger -> before -> container -> body, with a Done connection that
    /// passes when the output of the step before the container equals <paramref name="expected"/>.
    /// </summary>
    private async Task<(ActionRoutingRun Run, StepConfiguration Body, StepConfiguration Done)> RunWithDoneFilterAsync(
        Container kind,
        string expected)
    {
        var before = LogStep("before", "go");
        var body = LogStep("body", "body");
        var done = LogStep("done", "done");
        var container = ContainerStep(kind);

        var automation = new AutomationBuilder()
            .WithAlias("container-done-filter")
            .WithManualTrigger()
            .AddStep(before)
            .AddStep(container)
            .AddStep(body)
            .AddStep(done)
            .WithTriggerConnection(before.Id)
            .WithConnection(before.Id, container.Id)
            .WithConnection(container.Id, body.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(container.Id, done.Id, sourceHandle: ContainerHandles.Done, filter: Filter("${ steps.before.message }", expected))
            .Build();

        return (await _harness.RunToCompletionAsync(automation), body, done);
    }

    private static StepConfiguration ContainerStep(Container kind) => kind switch
    {
        Container.SequentialForEach => ForEachStep("container", "alpha,beta"),
        Container.ParallelForEach => ForEachStep("container", "alpha,beta", runParallel: true),
        Container.While => new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.while").WithName("container").WithAlias("container")
            .WithSetting("conditions", Filter("yes", "yes"))
            .WithSetting("maxIterations", 2)
            .Build(),
        _ => new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.parallel").WithName("container").WithAlias("container")
            .Build(),
    };

    private static StepConfiguration ForEachStep(string alias, string collection, bool runParallel = false)
        => new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.forEach").WithName(alias).WithAlias(alias)
            .WithSetting("collection", collection)
            .WithSetting("runParallel", runParallel)
            .Build();

    private static StepConfiguration LogStep(string alias, string message)
        => new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.logMessage").WithName(alias).WithAlias(alias)
            .WithSetting("message", message)
            .WithSetting("logLevel", "Information")
            .Build();

    private static ConditionSet Filter(string left, string right) => new()
    {
        Groups =
        [
            new ConditionGroup
            {
                Conditions = [new Condition { LeftOperand = left, Operator = ConditionOperator.Equals, RightOperand = right }],
            },
        ],
    };

    private static string? Message(StepRun stepRun)
    {
        using var doc = JsonDocument.Parse(stepRun.OutputData!);
        return doc.RootElement.GetProperty("message").GetString();
    }
}
