using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Unit.Execution;

public class WorkflowDefinitionRecoveryTests
{
    private readonly Mock<IPersistenceProvider> _persistence = new();
    private readonly Mock<IWorkflowRegistry> _registry = new();
    private readonly Mock<IWorkflowCompiler> _compiler = new();
    private readonly Mock<IAutomationService> _automationService = new();
    private readonly Automation _automation = new AutomationBuilder().WithManualTrigger().Build();
    private readonly WorkflowDefinition _definition;
    private readonly WorkflowInstance _instance;

    public WorkflowDefinitionRecoveryTests()
    {
        var workflowId = $"automate-{_automation.Id}-v{_automation.Version}";
        _definition = new WorkflowDefinition { Id = workflowId, Version = _automation.Version };
        _instance = new WorkflowInstance
        {
            Id = Guid.NewGuid().ToString(),
            WorkflowDefinitionId = workflowId,
            Version = _automation.Version,
            Status = WorkflowStatus.Runnable,
        };

        _compiler.Setup(c => c.Compile(_automation, It.IsAny<string>())).Returns(_definition);
        _automationService.Setup(s => s.GetAutomationAsync(_automation.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_automation);
    }

    [Fact]
    public async Task RecoverAsync_Recoverable_RegistersItAndLeavesTheInstance()
    {
        await RecoverAsync();

        VerifyRegistered();
        VerifyUntouched();
    }

    [Fact]
    public async Task RecoverAsync_MissingStepType_RegistersItAndLeavesTheInstance()
    {
        _definition.Steps.Add(new WorkflowStep<UnavailableStepBody>());

        await RecoverAsync();

        VerifyRegistered();
        VerifyUntouched();
    }

    [Fact]
    public async Task RecoverAsync_VersionGone_NeitherRegistersNorTerminates()
    {
        _instance.Version = _automation.Version + 1;

        await RecoverAsync();

        _registry.Verify(r => r.RegisterWorkflow(It.IsAny<WorkflowDefinition>()), Times.Never);
        VerifyUntouched();
    }

    [Fact]
    public async Task RecoverAsync_AutomationDeleted_TerminatesTheInstance()
    {
        _automationService.Setup(s => s.GetAutomationAsync(_automation.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Automation?)null);

        await RecoverAsync();

        VerifyTerminated();
    }

    [Fact]
    public async Task RecoverAsync_CompileFails_TerminatesTheInstance()
    {
        _compiler.Setup(c => c.Compile(_automation, It.IsAny<string>())).Throws(new InvalidOperationException("Broken."));

        await RecoverAsync();

        VerifyTerminated();
    }

    [Fact]
    public async Task RecoverAsync_UnreadableWorkflowId_TerminatesTheInstance()
    {
        _instance.WorkflowDefinitionId = "someone-elses-workflow";

        await RecoverAsync();

        VerifyTerminated();
    }

    private Task RecoverAsync()
    {
#pragma warning disable CS0612 // WorkflowDefinitionRecovery calls this obsolete overload
        _persistence.Setup(p => p.GetWorkflowInstances(
                WorkflowStatus.Runnable, It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync([_instance]);
#pragma warning restore CS0612

        var registrar = new WorkflowDefinitionRegistrar(
            _registry.Object,
            _compiler.Object,
            _automationService.Object,
            NullLogger<WorkflowDefinitionRegistrar>.Instance);

        return new WorkflowDefinitionRecovery(
                _persistence.Object,
                _registry.Object,
                registrar,
                NullLogger<WorkflowDefinitionRecovery>.Instance)
            .RecoverAsync(CancellationToken.None);
    }

    private void VerifyRegistered() => _registry.Verify(r => r.RegisterWorkflow(_definition), Times.Once);

    private void VerifyUntouched()
    {
        _instance.Status.ShouldBe(WorkflowStatus.Runnable);
        _persistence.Verify(
            p => p.PersistWorkflow(It.IsAny<WorkflowInstance>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void VerifyTerminated()
    {
        _instance.Status.ShouldBe(WorkflowStatus.Terminated);
        _persistence.Verify(p => p.PersistWorkflow(_instance, It.IsAny<CancellationToken>()), Times.Once);
    }
}
