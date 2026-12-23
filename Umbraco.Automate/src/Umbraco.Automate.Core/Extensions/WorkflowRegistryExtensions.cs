using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Extensions;

internal static class WorkflowRegistryExtensions
{
    /// <summary>
    /// Registers a definition, unless its version is registered by someone else first.
    /// </summary>
    public static void RegisterWorkflowIfMissing(this IWorkflowRegistry registry, WorkflowDefinition definition)
    {
        try
        {
            registry.RegisterWorkflow(definition);
        }
        catch (InvalidOperationException) when (registry.GetDefinition(definition.Id, definition.Version) is not null)
        {
            // Someone else registered it since the caller looked. Use that one.
        }
    }
}
