using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Execution.ControlFlow;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Evaluates the filter on a connection leaving a step. Inside a loop body the step's execution
/// context carries the iteration context, so <c>loop.*</c> and the iteration's own step outputs
/// resolve; elsewhere the iteration context is null and only the workflow-wide bindings do.
/// </summary>
internal sealed class ConnectionFilterEvaluator
{
    private readonly ConditionEvaluator _conditionEvaluator;
    private readonly ForEachCollectionCache _collectionCache;
    private readonly StepOutputHydrationCache _hydrationCache;

    public ConnectionFilterEvaluator(
        ConditionEvaluator conditionEvaluator,
        ForEachCollectionCache collectionCache,
        StepOutputHydrationCache hydrationCache)
    {
        _conditionEvaluator = conditionEvaluator;
        _collectionCache = collectionCache;
        _hydrationCache = hydrationCache;
    }

    public bool Passes(
        ConditionSet filter,
        AutomationWorkflowData data,
        ForEachIterationContext? iterationContext,
        CancellationToken cancellationToken)
        => _conditionEvaluator.Evaluate(
            filter,
            BindingDataBuilder.Build(data, iterationContext, _collectionCache, _hydrationCache, cancellationToken));
}
