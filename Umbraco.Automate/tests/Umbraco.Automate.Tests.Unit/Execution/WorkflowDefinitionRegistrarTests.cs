using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Unit.Execution;

public class WorkflowDefinitionRegistrarTests
{
    private readonly Mock<IWorkflowRegistry> _registry = new();
    private readonly Mock<IWorkflowCompiler> _compiler = new();
    private readonly Mock<IAutomationService> _automationService = new();
    private readonly Automation _automation = new AutomationBuilder().WithManualTrigger().Build();
    private readonly WorkflowDefinition _definition;
    private readonly string _workflowId;

    public WorkflowDefinitionRegistrarTests()
    {
        _workflowId = $"automate-{_automation.Id}-v{_automation.Version}";
        _definition = new WorkflowDefinition { Id = _workflowId, Version = _automation.Version };
        _compiler.Setup(c => c.Compile(_automation, _workflowId)).Returns(_definition);
        _automationService.Setup(s => s.GetAutomationAsync(_automation.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_automation);
    }

    [Fact]
    public async Task TryRegisterAsync_NoSnapshotButTheSameVersion_RegistersTheCurrentAutomation()
    {
        var result = await TryRegisterAsync();

        result.Outcome.ShouldBe(WorkflowDefinitionOutcome.Registered);
        _registry.Verify(r => r.RegisterWorkflow(_definition), Times.Once);
    }

    [Fact]
    public async Task TryRegisterAsync_RegisteredMeanwhile_CountsAsRegistered()
    {
        _registry.Setup(r => r.RegisterWorkflow(_definition)).Throws(new InvalidOperationException("Already there."));
        _registry.Setup(r => r.GetDefinition(_workflowId, _automation.Version)).Returns(_definition);

        var result = await TryRegisterAsync();

        result.Outcome.ShouldBe(WorkflowDefinitionOutcome.Registered);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task TryRegisterAsync_MissingStepType_IsRegisteredOnlyWhenNotRequired(
        bool requireStepTypes, int registrations)
    {
        _definition.Steps.Add(new WorkflowStep<UnavailableStepBody>());

        var result = await TryRegisterAsync(requireStepTypes);

        result.Outcome.ShouldBe(registrations == 1
            ? WorkflowDefinitionOutcome.Registered
            : WorkflowDefinitionOutcome.CannotBeBuilt);
        _registry.Verify(r => r.RegisterWorkflow(_definition), Times.Exactly(registrations));
    }

    [Fact]
    public async Task TryRegisterAsync_UnreadableId_CannotBeBuilt()
    {
        var result = await CreateRegistrar().TryRegisterAsync("someone-elses-workflow", 1, false, CancellationToken.None);

        result.Outcome.ShouldBe(WorkflowDefinitionOutcome.CannotBeBuilt);
        result.Reason.ShouldNotBeNull();
        _automationService.VerifyNoOtherCalls();
    }

    private Task<WorkflowDefinitionRegistration> TryRegisterAsync(bool requireStepTypes = true)
        => CreateRegistrar().TryRegisterAsync(_workflowId, _automation.Version, requireStepTypes, CancellationToken.None);

    private WorkflowDefinitionRegistrar CreateRegistrar() => new(
        _registry.Object,
        _compiler.Object,
        _automationService.Object,
        NullLogger<WorkflowDefinitionRegistrar>.Instance);
}
