using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Extensions;
using WorkflowCore.Interface;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Builds and registers the WorkflowCore definition of a workflow instance that this node has not
/// started itself. The caller logs the outcome of a failure, as it knows how often it asks. The
/// compiler still logs each step type that is missing.
/// </summary>
internal sealed class WorkflowDefinitionRegistrar
{
    private static readonly Regex WorkflowIdPattern = new(
        @"^automate-(?<id>[0-9a-f\-]{36})-v(?<version>\d+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly IWorkflowRegistry _registry;
    private readonly IWorkflowCompiler _compiler;
    private readonly IAutomationService _automationService;
    private readonly ILogger<WorkflowDefinitionRegistrar> _logger;

    public WorkflowDefinitionRegistrar(
        IWorkflowRegistry registry,
        IWorkflowCompiler compiler,
        IAutomationService automationService,
        ILogger<WorkflowDefinitionRegistrar> logger)
    {
        _registry = registry;
        _compiler = compiler;
        _automationService = automationService;
        _logger = logger;
    }

    /// <param name="workflowId">The definition ID the instance asks for.</param>
    /// <param name="version">The version the instance asks for.</param>
    /// <param name="requireStepTypes">
    /// Whether a step type that is not installed here means the definition cannot be built. Without it
    /// the definition is registered and that step fails when it runs.
    /// </param>
    /// <param name="cancellationToken">Cancels loading the automation. Errors from loading are thrown.</param>
    public async Task<WorkflowDefinitionRegistration> TryRegisterAsync(
        string workflowId, int version, bool requireStepTypes, CancellationToken cancellationToken)
    {
        var match = WorkflowIdPattern.Match(workflowId);
        if (!match.Success || !Guid.TryParse(match.Groups["id"].Value, out var automationId))
        {
            return CannotBeBuilt("No automation ID can be read from the workflow ID");
        }

        var automation = await _automationService.GetAutomationVersionSnapshotAsync(automationId, version, cancellationToken);
        if (automation is null)
        {
            automation = await _automationService.GetAutomationAsync(automationId, cancellationToken);
            if (automation is null)
            {
                return new WorkflowDefinitionRegistration(WorkflowDefinitionOutcome.AutomationDeleted);
            }

            // Pointers refer to steps by index, so another version could run the wrong step.
            if (automation.Version != version)
            {
                return new WorkflowDefinitionRegistration(WorkflowDefinitionOutcome.VersionGone);
            }
        }

        try
        {
            var definition = _compiler.Compile(automation, workflowId);
            if (requireStepTypes && definition.Steps.Any(s => s.BodyType == typeof(UnavailableStepBody)))
            {
                return CannotBeBuilt("A step type is not installed on this server");
            }

            _registry.RegisterWorkflowIfMissing(definition);
        }
        catch (Exception ex)
        {
            return CannotBeBuilt("Building the definition failed", ex);
        }

        _logger.LogInformation(
            "Recovered workflow definition '{WorkflowId}' for automation '{AutomationName}'",
            workflowId, automation.Name);

        return new WorkflowDefinitionRegistration(WorkflowDefinitionOutcome.Registered);
    }

    private static WorkflowDefinitionRegistration CannotBeBuilt(string reason, Exception? error = null)
        => new(WorkflowDefinitionOutcome.CannotBeBuilt, reason, error);
}
