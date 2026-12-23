using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Umbraco.Automate.Core.Execution;
using WorkflowCore.Interface;
using WorkflowCore.Services;

namespace Umbraco.Automate.Extensions;

/// <summary>
/// Registration for Automate's WorkflowCore executor.
/// </summary>
internal static class WorkflowExecutorServiceCollectionExtensions
{
    /// <summary>
    /// Puts <see cref="DefinitionBuildingWorkflowExecutor"/> around WorkflowCore's
    /// <see cref="WorkflowExecutor"/>, so a node can execute instances it did not start. Must be called
    /// after <c>AddWorkflow</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">WorkflowCore's executor has not been registered yet.</exception>
    internal static IServiceCollection ReplaceWorkflowExecutor(this IServiceCollection services)
    {
        var stockExecutors = services
            .Where(d => d.ServiceType == typeof(IWorkflowExecutor) && d.ImplementationType == typeof(WorkflowExecutor))
            .ToList();

        if (stockExecutors.Count == 0)
        {
            throw new InvalidOperationException(
                $"WorkflowCore's {nameof(WorkflowExecutor)} is not registered. Call AddWorkflow before {nameof(ReplaceWorkflowExecutor)}.");
        }

        foreach (var descriptor in stockExecutors)
        {
            services.Remove(descriptor);
        }

        services.TryAddTransient<WorkflowExecutor>();
        services.TryAddSingleton<WorkflowDefinitionRegistrar>();
        services.TryAddSingleton<WorkflowEngineShutdown>();

        // A singleton, unlike WorkflowCore's own registration: it remembers what it could not build.
        services.AddSingleton<IWorkflowExecutor>(sp => ActivatorUtilities.CreateInstance<DefinitionBuildingWorkflowExecutor>(
            sp, sp.GetRequiredService<WorkflowExecutor>()));

        return services;
    }
}
