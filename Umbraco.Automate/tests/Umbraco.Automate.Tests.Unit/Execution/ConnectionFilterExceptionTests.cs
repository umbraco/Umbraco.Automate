using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Execution.ControlFlow;

namespace Umbraco.Automate.Tests.Unit.Execution;

public class ConnectionFilterExceptionTests
{
    [Fact]
    public void Message_NamesTheConnectionAndKeepsTheFiltersMessage()
        => new ConnectionFilterException("'Send mail' (sendMail2)", new InvalidOperationException("boom")).Message
            .ShouldBe("The filter on the connection to 'Send mail' (sendMail2) failed: boom");

    [Fact]
    public void Evaluate_FilterThrows_KeepsTheFiltersExceptionAsInner()
    {
        var error = new InvalidOperationException("boom");

        var exception = Should.Throw<ConnectionFilterException>(
            () => ConnectionFilterException.Evaluate("'next'", () => throw error, CancellationToken.None));

        exception.InnerException.ShouldBeSameAs(error);
    }

    [Fact]
    public void AnyEdgePasses_FilterThrows_NamesTheEdgesTarget()
        => Should.Throw<ConnectionFilterException>(() => EvaluateEdge(new InvalidOperationException("boom")))
            .Message.ShouldBe("The filter on the connection to 'next' (next) failed: boom");

    [Fact]
    public void AnyEdgePasses_FilterIsCancelled_LetsTheCancellationThroughUnwrapped()
        => Should.Throw<OperationCanceledException>(
            () => EvaluateEdge(new OperationCanceledException(), new CancellationToken(canceled: true)));

    [Fact]
    public void AnyEdgePasses_FiltersOwnCallTimesOut_IsTheFiltersError()
        => Should.Throw<ConnectionFilterException>(() => EvaluateEdge(new TaskCanceledException("timed out")))
            .Message.ShouldBe("The filter on the connection to 'next' (next) failed: timed out");

    /// <summary>Evaluates one branch edge whose filter's binding filter throws <paramref name="error"/>.</summary>
    private static bool EvaluateEdge(Exception error, CancellationToken cancellationToken = default)
    {
        var filter = new Mock<IBindingFilter>();
        filter.Setup(f => f.Alias).Returns("explode");
        filter.Setup(f => f.Apply(It.IsAny<object?>(), It.IsAny<string[]>())).Throws(error);
        var evaluator = new ConditionEvaluator(new BindingEvaluator(new BindingFilterCollection(() => [filter.Object])));
        var condition = new Condition { LeftOperand = "${ 'x' | explode }", Operator = ConditionOperator.Equals, RightOperand = "x" };

        return ContainerBranchEdge.AnyEdgePasses(
            [new ContainerBranchEdge(Guid.NewGuid(), new ConditionSet { Groups = [new ConditionGroup { Conditions = [condition] }] }, "'next' (next)")],
            evaluator,
            new Dictionary<string, object?>(),
            cancellationToken);
    }
}
