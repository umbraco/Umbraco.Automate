using Umbraco.Automate.Core.Automations;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Base for the workflow steps that can leave through filtered connections. Wraps the body with
/// <see cref="FilteredOutcomeStepBody"/> when any of the step's outcomes is a
/// <see cref="FilteredConnectionOutcome"/>, and restores the body's own outcome afterwards.
/// </summary>
internal abstract class ConnectionFilteringWorkflowStep : WorkflowStep
{
    protected ConnectionFilteringWorkflowStep(StepConfiguration configuration)
    {
        Configuration = configuration;
    }

    /// <summary>The automation step this step was compiled from.</summary>
    public StepConfiguration Configuration { get; }

    protected abstract IStepBody ConstructInnerBody(IServiceProvider serviceProvider);

    public sealed override IStepBody ConstructBody(IServiceProvider serviceProvider)
    {
        var body = ConstructInnerBody(serviceProvider);
        var filtered = Outcomes.OfType<FilteredConnectionOutcome>().ToList();

        return filtered.Count == 0 ? body : new FilteredOutcomeStepBody(body, filtered);
    }

    /// <summary>
    /// Runs after WorkflowCore has matched the outcomes and stored the result on the pointer.
    /// Puts the body's plain outcome value back, so the pointer persists what it always did.
    /// </summary>
    public override void AfterExecute(
        WorkflowExecutorResult executorResult,
        IStepExecutionContext context,
        ExecutionResult stepResult,
        ExecutionPointer executionPointer)
    {
        base.AfterExecute(executorResult, context, stepResult, executionPointer);

        if (stepResult.OutcomeValue is FilteredOutcomeValue resultValue)
        {
            stepResult.OutcomeValue = resultValue.Original;
        }

        if (executionPointer.Outcome is FilteredOutcomeValue pointerValue)
        {
            executionPointer.Outcome = pointerValue.Original;
        }
    }
}
