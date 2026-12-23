using Umbraco.Automate.Core.Conditions;

namespace Umbraco.Automate.Core.Execution.ControlFlow;

/// <summary>
/// Describes one outgoing edge from a container step (ForEach, While, Parallel) into
/// a body branch entry, together with any filter that gates the edge.
/// </summary>
/// <remarks>
/// Container outgoing edges can carry <see cref="ConditionSet"/> filters that the user
/// configures in the UI (e.g. "only iterate items where loop.item.x is not empty").
/// WorkflowCore's outcome wiring lives at the step level and runs without iteration
/// context, so these filters cannot be encoded as plain <see cref="WorkflowCore.Models.ValueOutcome"/>
/// values; the container step body evaluates them itself, with iteration context where
/// available, and decides whether to branch.
/// </remarks>
/// <param name="TargetStepId">The body branch entry step ID.</param>
/// <param name="Filter">Optional filter — if all filters across outgoing edges fail, the container suppresses the branch.</param>
/// <param name="Target">The body branch entry step, as an error message names it.</param>
internal sealed record ContainerBranchEdge(Guid TargetStepId, ConditionSet? Filter, string Target)
{
    /// <summary>
    /// Returns true if at least one edge carries a filter. Useful for skipping
    /// expensive per-item binding-data construction when no edge gates the branch.
    /// </summary>
    public static bool AnyHaveFilter(IReadOnlyList<ContainerBranchEdge> edges)
    {
        foreach (var edge in edges)
        {
            if (edge.Filter is not null)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns true when the container should branch — at least one outgoing edge
    /// either has no filter or has a filter that evaluates true against
    /// <paramref name="bindingData"/>. With no edges recorded, defers to the legacy
    /// "always branch" behaviour.
    /// </summary>
    public static bool AnyEdgePasses(
        IReadOnlyList<ContainerBranchEdge> edges,
        ConditionEvaluator evaluator,
        IReadOnlyDictionary<string, object?> bindingData,
        CancellationToken cancellationToken)
    {
        if (edges.Count == 0 || !AnyHaveFilter(edges))
        {
            return true;
        }

        foreach (var edge in edges)
        {
            if (edge.Filter is null
                || ConnectionFilterException.Evaluate(
                    edge.Target,
                    () => evaluator.Evaluate(edge.Filter, bindingData),
                    cancellationToken))
            {
                return true;
            }
        }

        return false;
    }
}
