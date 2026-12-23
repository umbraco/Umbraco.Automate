using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Testing;

namespace Umbraco.Automate.Tests.Unit.Actions;

public class ActionTestHarnessConnectionTests
{
    [Fact]
    public async Task WithConnection_ConnectionType_GivesTheActionThatConnectionType()
    {
        var connectionType = Mock.Of<IConnectionType>(ct => ct.Alias == "test.crm");

        var result = await ActionTestHarness.For<ReadsConnectionAction>()
            .WithConnection(connectionType, new ConnectionSettings())
            .ExecuteAsync();

        var connection = result.OutputData.ShouldBeOfType<ConfiguredConnection>();
        connection.ConnectionType.ShouldBeSameAs(connectionType);
        connection.Type.ShouldBe("test.crm");
    }

    public class ConnectionSettings
    {
    }

    [Action("test.readsConnection", "Reads Connection Action")]
    private class ReadsConnectionAction(ActionInfrastructure infrastructure) : ActionBase<object>(infrastructure)
    {
        public override Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
            => Task.FromResult(ActionResult.Success(context.Connection));
    }
}
