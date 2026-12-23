namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Thrown when a run is requested for an automation whose workspace no longer exists. The workspace
/// holds the service account the run would use, so no run is created.
/// </summary>
internal sealed class AutomationWorkspaceNotFoundException : InvalidOperationException
{
    public AutomationWorkspaceNotFoundException(Guid workspaceId, string automationName)
        : base($"Workspace '{workspaceId}' not found for automation '{automationName}'.")
    {
    }
}
