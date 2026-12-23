using Umbraco.Automate.Core.Messaging;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Thrown when the outbox has no room to queue a workflow. It names the workflow, because WorkflowCore
/// has already saved it by then, but a start that throws never returns its instance ID.
/// </summary>
internal sealed class WorkflowNotQueuedException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="WorkflowNotQueuedException"/> class.
    /// </summary>
    public WorkflowNotQueuedException(string workflowInstanceId, OutboxBackpressureException innerException)
        : base($"Workflow instance {workflowInstanceId} could not be queued: {innerException.Message}", innerException)
    {
        WorkflowInstanceId = workflowInstanceId;
    }

    /// <summary>
    /// Gets the ID of the workflow instance that was not queued.
    /// </summary>
    public string WorkflowInstanceId { get; }
}
