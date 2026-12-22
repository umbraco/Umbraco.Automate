using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// An error thrown by a connection's filter names the connection, and retrying it behaves as
/// retrying the step does. Drives a real WorkflowCore engine through the compiler.
/// </summary>
[Collection("WorkflowHost")]
public class ConnectionFilterErrorTests : IAsyncLifetime
{
    private ActionRoutingHarness _harness = null!;

    public async Task InitializeAsync() => _harness = await ActionRoutingHarness.StartAsync(
        _ => [],
        bindingFilters: [new ThrowingBindingFilter(failures: 1)],
        retryInterval: TimeSpan.FromMilliseconds(100));

    public async Task DisposeAsync() => await _harness.DisposeAsync();

    [Fact]
    public async Task StepConnectionFilterThrows_ErrorNamesThatConnectionByNameAndAlias()
    {
        var source = LogStep("source", "go");
        var first = LogStep("sendMail1", "first", name: "Send mail");
        var second = LogStep("sendMail2", "second", name: "Send mail");

        var automation = Automation(source, first, second)
            .WithConnection(source.Id, first.Id, filter: Filter("yes"))
            .WithConnection(source.Id, second.Id, filter: Filter("${ steps.source.message | explode }"))
            .Build();

        await _harness.RunToCompletionAsync(automation);

        _harness.StepErrors.ShouldBe(["The filter on the connection to 'Send mail' (sendMail2) failed: boom"]);
    }

    [Fact]
    public async Task IfExitFilterThrows_ErrorNamesTheConnection()
    {
        var decide = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.if").WithName("decide").WithAlias("decide")
            .WithSetting("conditions", Filter("yes"))
            .Build();
        var onTrue = LogStep("onTrue", "true");

        var automation = Automation(decide, onTrue)
            .WithConnection(decide.Id, onTrue.Id, outcome: "true", filter: Filter("${ 'yes' | explode }"))
            .Build();

        await _harness.RunToCompletionAsync(automation);

        _harness.StepErrors.ShouldBe(["The filter on the connection to 'onTrue' (onTrue) failed: boom"]);
    }

    [Fact]
    public async Task DoneFilterThrows_ErrorNamesTheConnection()
    {
        var loop = ForEachStep();
        var body = LogStep("body", "body");
        var done = LogStep("done", "done");

        var automation = Automation(loop, body, done)
            .WithConnection(loop.Id, body.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(loop.Id, done.Id, sourceHandle: ContainerHandles.Done, filter: Filter("${ 'yes' | explode }"))
            .Build();

        await _harness.RunToCompletionAsync(automation);

        _harness.StepErrors.ShouldBe(["The filter on the connection to 'done' (done) failed: boom"]);
    }

    [Fact]
    public async Task BodyConnectionFilterThrows_ErrorNamesTheConnection()
    {
        var loop = ForEachStep();
        var body = LogStep("body", "body");

        var automation = Automation(loop, body)
            .WithConnection(loop.Id, body.Id, sourceHandle: ContainerHandles.Body, filter: Filter("${ 'yes' | explode }"))
            .Build();

        await _harness.RunToCompletionAsync(automation);

        _harness.StepErrors.ShouldBe(["The filter on the connection to 'body' (body) failed: boom"]);
    }

    [Theory]
    [InlineData("umbracoAutomate.forEach")]
    [InlineData("umbracoAutomate.while")]
    public async Task DoneFilterThrowsOnce_RunsTheDoneStepOnceWithoutRunningTheBodyAgain(string containerType)
    {
        var loop = containerType == "umbracoAutomate.forEach" ? ForEachStep() : WhileStep();
        var body = LogStep("body", "body");
        var done = LogStep("done", "done");

        var automation = Automation(loop, body, done)
            .WithConnection(loop.Id, body.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(loop.Id, done.Id, sourceHandle: ContainerHandles.Done, filter: Filter("${ 'yes' | explode }"))
            .Build();

        var run = await _harness.RunToCompletionAsync(automation);

        run.WorkflowStatus.ShouldBe(WorkflowStatus.Complete);
        _harness.StepErrors.Count.ShouldBe(1);
        run.For(body.Id).Count.ShouldBe(2);
        var doneRun = run.For(done.Id).ShouldHaveSingleItem();
        doneRun.StartedUtc!.Value.ShouldBeGreaterThanOrEqualTo(run.For(body.Id).Max(s => s.CompletedUtc!.Value));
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

    private static StepConfiguration ForEachStep()
        => new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.forEach").WithName("loop").WithAlias("loop")
            .WithSetting("collection", "alpha,beta")
            .Build();

    private static StepConfiguration WhileStep()
        => new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.while").WithName("loop").WithAlias("loop")
            .WithSetting("conditions", Filter("yes"))
            .WithSetting("maxIterations", 2)
            .Build();

    private static StepConfiguration LogStep(string alias, string message, string? name = null)
        => new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.logMessage").WithName(name ?? alias).WithAlias(alias)
            .WithSetting("message", message)
            .WithSetting("logLevel", "Information")
            .Build();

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
