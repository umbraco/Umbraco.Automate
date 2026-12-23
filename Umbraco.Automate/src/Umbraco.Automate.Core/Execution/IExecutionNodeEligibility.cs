using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Cms.Core.Sync;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Determines whether the current node is eligible to consume workflow-execution work
/// (trigger events, workflow queue items, workflow event items) from the outbox.
/// </summary>
/// <remarks>
/// In <see cref="ExecutionMode.SchedulerOnly"/> only the elected <c>Single</c> or
/// <c>SchedulingPublisher</c> role processes workflows. Non-eligible nodes (Subscribers,
/// or any node before role election completes) must not claim outbox messages — otherwise
/// the elected node never sees them.
/// </remarks>
public interface IExecutionNodeEligibility
{
    /// <summary>
    /// Returns <c>true</c> if this node should currently consume workflow-execution work.
    /// </summary>
    bool CanExecuteWorkflows();

    /// <summary>
    /// As <see cref="CanExecuteWorkflows()"/>, but on <c>false</c> also outputs a
    /// human-readable reason and remediation hint explaining why this node is not
    /// consuming workflow work. <paramref name="reason"/> is <c>null</c> when the
    /// method returns <c>true</c>.
    /// </summary>
    bool CanExecuteWorkflows(out string? reason);
}

internal sealed class ExecutionNodeEligibility : IExecutionNodeEligibility
{
    private readonly IServerRoleAccessor _serverRoleAccessor;
    private readonly IOptions<ExecutionOptions> _executionOptions;
    private readonly AutomateReadinessSignal _readinessSignal;
    private readonly WorkflowEngineShutdown _shutdown;

    public ExecutionNodeEligibility(
        IServerRoleAccessor serverRoleAccessor,
        IOptions<ExecutionOptions> executionOptions,
        AutomateReadinessSignal readinessSignal,
        WorkflowEngineShutdown shutdown)
    {
        _serverRoleAccessor = serverRoleAccessor;
        _executionOptions = executionOptions;
        _readinessSignal = readinessSignal;
        _shutdown = shutdown;
    }

    public bool CanExecuteWorkflows() => CanExecuteWorkflows(out _);

    public bool CanExecuteWorkflows(out string? reason)
    {
        // Checked before the execution mode: with the WorkflowCore host stopped, this node runs
        // nothing, so it must leave work pending (for another node, or for itself after a restart).
        if (_readinessSignal.EngineStartFailed)
        {
            reason =
                "The automation engine did not start on this node because startup recovery failed. " +
                "Check the log for the error, resolve the cause and restart the site.";
            return false;
        }

        // Likewise while shutting down: work claimed now would only be lost with this process.
        if (_shutdown.HasBegun)
        {
            reason = "This server is shutting down.";
            return false;
        }

        if (_executionOptions.Value.Mode == ExecutionMode.Distributed)
        {
            reason = null;
            return true;
        }

        // SchedulerOnly: only the elected publisher (or Single in single-instance) processes work.
        // Crucially, ServerRole.Unknown — the transient role during startup before election —
        // returns false, so we don't claim and lose messages while the role is still settling.
        var role = _serverRoleAccessor.CurrentServerRole;
        if (role is ServerRole.Single or ServerRole.SchedulingPublisher)
        {
            reason = null;
            return true;
        }

        reason = role switch
        {
            ServerRole.Unknown =>
                "ServerRole is Unknown — this node has not been elected. This is usually because Umbraco " +
                "cannot determine its application URL (so the server-registration job never runs): set " +
                "Umbraco:CMS:WebRouting:ApplicationUrlDetection to 'FirstRequest', set " +
                "Umbraco:CMS:WebRouting:UmbracoApplicationUrl explicitly, or for a single-instance install set " +
                "Umbraco:CMS:Global:DisableElectionForSingleServer to true.",
            ServerRole.Subscriber =>
                "ServerRole is Subscriber — in SchedulerOnly execution mode only the elected SchedulingPublisher " +
                "(or a Single server) consumes workflow work. This is expected on subscriber nodes.",
            _ =>
                $"ServerRole '{role}' is not eligible to consume workflow work in SchedulerOnly execution mode.",
        };
        return false;
    }
}
