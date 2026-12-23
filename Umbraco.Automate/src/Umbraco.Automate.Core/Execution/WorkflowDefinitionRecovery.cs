using Microsoft.Extensions.Logging;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Re-registers WorkflowCore definitions for in-flight workflow instances after app restart.
/// WorkflowCore stores definitions in an in-memory registry that is lost on restart, but
/// persisted instances still reference them. A definition missed here is built when its instance is
/// next executed, by <see cref="DefinitionBuildingWorkflowExecutor"/>.
/// </summary>
internal sealed class WorkflowDefinitionRecovery
{
    private readonly IPersistenceProvider _persistence;
    private readonly IWorkflowRegistry _registry;
    private readonly WorkflowDefinitionRegistrar _registrar;
    private readonly ILogger<WorkflowDefinitionRecovery> _logger;

    public WorkflowDefinitionRecovery(
        IPersistenceProvider persistence,
        IWorkflowRegistry registry,
        WorkflowDefinitionRegistrar registrar,
        ILogger<WorkflowDefinitionRecovery> logger)
    {
        _persistence = persistence;
        _registry = registry;
        _registrar = registrar;
        _logger = logger;
    }

    /// <summary>
    /// Finds all in-flight workflow instances and registers their definitions.
    /// Instances of a deleted automation, or of one that cannot be compiled, are terminated.
    /// </summary>
    public async Task RecoverAsync(CancellationToken cancellationToken)
    {
        var instancesByDefinition = await GetInFlightInstancesByDefinitionAsync(cancellationToken);
        if (instancesByDefinition.Count == 0)
        {
            return;
        }

        _logger.LogInformation("Recovering {Count} workflow definition(s) for in-flight instances", instancesByDefinition.Count);

        foreach (var (key, instances) in instancesByDefinition)
        {
            if (_registry.IsRegistered(key.WorkflowId, key.Version))
            {
                continue;
            }

            var recoverable = await TryRecoverDefinitionAsync(key.WorkflowId, key.Version, cancellationToken);
            if (!recoverable)
            {
                await TerminateOrphanedInstancesAsync(instances, key.WorkflowId, cancellationToken);
            }
        }
    }

    private async Task<Dictionary<(string WorkflowId, int Version), List<WorkflowInstance>>> GetInFlightInstancesByDefinitionAsync(
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<(string, int), List<WorkflowInstance>>();

        // Query runnable and suspended instances — these are the ones WorkflowCore's poller will try to process.
        foreach (var status in new[] { WorkflowStatus.Runnable, WorkflowStatus.Suspended })
        {
            var instances = await _persistence.GetWorkflowInstances(
                status, type: null!, createdFrom: null, createdTo: null, skip: 0, take: int.MaxValue);

            foreach (var instance in instances)
            {
                var key = (instance.WorkflowDefinitionId, instance.Version);
                if (!result.TryGetValue(key, out var list))
                {
                    list = [];
                    result[key] = list;
                }

                list.Add(instance);
            }
        }

        return result;
    }

    /// <returns><c>false</c> if the instances of this definition should be terminated.</returns>
    private async Task<bool> TryRecoverDefinitionAsync(string workflowId, int version, CancellationToken cancellationToken)
    {
        var registration = await _registrar.TryRegisterAsync(
            workflowId, version, requireStepTypes: false, cancellationToken);

        switch (registration.Outcome)
        {
            case WorkflowDefinitionOutcome.AutomationDeleted:
                _logger.LogWarning(
                    "Automation not found, cannot recover workflow definition '{WorkflowId}'", workflowId);
                return false;

            case WorkflowDefinitionOutcome.VersionGone:
                // Not terminated: a node still running may have this version registered.
                _logger.LogWarning(
                    "The automation version of workflow definition '{WorkflowId}' is gone, cannot recover it", workflowId);
                return true;

            case WorkflowDefinitionOutcome.CannotBeBuilt:
                _logger.LogError(
                    registration.Error,
                    "Failed to recover workflow definition '{WorkflowId}': {Reason}",
                    workflowId, registration.Reason);
                return false;

            default:
                return true;
        }
    }

    private async Task TerminateOrphanedInstancesAsync(
        List<WorkflowInstance> instances, string workflowId, CancellationToken cancellationToken)
    {
        foreach (var instance in instances)
        {
            try
            {
                instance.Status = WorkflowStatus.Terminated;
                instance.CompleteTime = DateTime.UtcNow;
                await _persistence.PersistWorkflow(instance, cancellationToken);

                _logger.LogWarning(
                    "Terminated orphaned workflow instance '{InstanceId}' for unrecoverable definition '{WorkflowId}'",
                    instance.Id, workflowId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to terminate orphaned workflow instance '{InstanceId}' for definition '{WorkflowId}'",
                    instance.Id, workflowId);
            }
        }
    }
}
