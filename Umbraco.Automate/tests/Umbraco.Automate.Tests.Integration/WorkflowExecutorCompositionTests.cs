using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Extensions;
using WorkflowCore.Interface;
using WorkflowCore.Services;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Composition guard for <see cref="DefinitionBuildingWorkflowExecutor"/>: without it a node cannot
/// carry on a run of an automation it has not run itself, and only a second node would notice.
/// </summary>
public class WorkflowExecutorCompositionTests
{
    [Fact]
    public void AddUmbracoAutomateCore_PutsTheDefinitionBuildingExecutorAroundWorkflowCoresOwn()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        new WorkflowErrorHandlerCompositionTests.CompositionOnlyUmbracoBuilder(services).AddUmbracoAutomateCore();

        using var provider = services.BuildServiceProvider();
        var executor = provider.GetRequiredService<IWorkflowExecutor>()
            .ShouldBeOfType<DefinitionBuildingWorkflowExecutor>();
        executor.Inner.ShouldBeOfType<WorkflowExecutor>();
    }

    [Fact]
    public void ReplaceWorkflowExecutor_BeforeAddWorkflow_Throws()
        => Should.Throw<InvalidOperationException>(() => new ServiceCollection().ReplaceWorkflowExecutor())
            .Message.ShouldContain("AddWorkflow");
}
