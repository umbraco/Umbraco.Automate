using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Execution.ControlFlow;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// The outcome of a step whose body proceeded, as seen by the outcomes of a step that has filtered
/// connections: the body's own outcome value plus the connections whose filter passed.
/// Only lives between the step body and <see cref="ConnectionFilteringWorkflowStep.AfterExecute"/>,
/// which puts <see cref="Original"/> back so nothing new is persisted.
/// </summary>
internal sealed record FilteredOutcomeValue(object? Original, IReadOnlySet<FilteredConnectionOutcome> Passed);

/// <summary>
/// A connection leaving a step that has at least one filtered connection. WorkflowCore's
/// outcome lambdas only see the workflow data, so they can't resolve <c>loop.*</c>; instead
/// <see cref="FilteredOutcomeStepBody"/> evaluates <see cref="Filter"/> while the step still has its
/// execution context and this outcome matches on the result.
/// </summary>
internal sealed class FilteredConnectionOutcome : IStepOutcome
{
    private readonly ConnectionFilterEvaluator _evaluator;

    public FilteredConnectionOutcome(
        int nextStep,
        object? value,
        ConditionSet? filter,
        ConnectionFilterEvaluator evaluator,
        string target)
    {
        NextStep = nextStep;
        Value = value;
        Filter = filter;
        _evaluator = evaluator;
        Target = target;
    }

    /// <summary>The step this connection goes to, as an error message names it.</summary>
    public string Target { get; }

    /// <summary>The branch outcome this connection leaves on, or null to leave on any outcome.</summary>
    public object? Value { get; }

    public ConditionSet? Filter { get; }

    public int NextStep { get; set; }

    public string ExternalNextStepId { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public bool Passes(AutomationWorkflowData data, ForEachIterationContext? iterationContext, CancellationToken cancellationToken)
        => Filter is null || ConnectionFilterException.Evaluate(
            Target,
            () => _evaluator.Passes(Filter, data, iterationContext, cancellationToken),
            cancellationToken);

    public bool Matches(ExecutionResult executionResult, object data)
        => executionResult.OutcomeValue is FilteredOutcomeValue filtered
           && filtered.Passed.Contains(this)
           && (Value is null || Equals(Value, filtered.Original));

    /// <summary>
    /// Only WorkflowCore's compensation handler calls this, with no execution context: matches a
    /// connection that leaves on any outcome and whose filter passes without loop bindings.
    /// </summary>
    public bool Matches(object data)
        => Value is null
           && data is AutomationWorkflowData workflowData
           && Passes(workflowData, null, CancellationToken.None);
}

/// <summary>
/// Wraps a step body so that, when it proceeds, the filters of the step's connections are
/// evaluated with the iteration context from <see cref="IStepExecutionContext.Item"/>. The body runs
/// once: when a filter throws and the engine comes back to the step, only the filters are evaluated.
/// </summary>
internal sealed class FilteredOutcomeStepBody : IStepBody
{
    private readonly IStepBody _inner;
    private readonly IReadOnlyList<FilteredConnectionOutcome> _outcomes;

    public FilteredOutcomeStepBody(IStepBody inner, IReadOnlyList<FilteredConnectionOutcome> outcomes)
    {
        _inner = inner;
        _outcomes = outcomes;
    }

    public async Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        var finished = context.PersistenceData as FinishedStepPersistenceData;
        var result = finished is null ? await _inner.RunAsync(context) : ExecutionResult.Outcome(finished.Outcome);
        if (!result.Proceed || context.Workflow.Data is not AutomationWorkflowData data)
        {
            return result;
        }

        if (finished is null)
        {
            // Set on the pointer rather than on the result, because WorkflowCore ignores the result of
            // a step that throws but keeps what its pointer holds. When nothing throws, the result's
            // own persistence data replaces it. The retries the body used up are not the filters'.
            context.ExecutionPointer.PersistenceData = new FinishedStepPersistenceData
            {
                Outcome = result.OutcomeValue,
                FinishedUtc = DateTime.UtcNow,
            };
            context.ExecutionPointer.RetryCount = 0;
        }

        var iterationContext = context.Item as ForEachIterationContext;
        var passed = _outcomes
            .Where(o => o.Passes(data, iterationContext, context.CancellationToken))
            .ToHashSet();

        result.OutcomeValue = new FilteredOutcomeValue(result.OutcomeValue, passed);
        return result;
    }
}
