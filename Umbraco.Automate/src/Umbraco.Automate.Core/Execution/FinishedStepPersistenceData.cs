namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Persistence data stored by WorkflowCore for a step whose work is done but whose connections' filters
/// are still to be checked. If the engine comes back to the step, because a filter threw, only the
/// filters are checked and the work isn't repeated.
/// </summary>
internal sealed class FinishedStepPersistenceData
{
    /// <summary>
    /// Gets or sets the outcome the step's work finished with, which its connections leave on.
    /// </summary>
    public object? Outcome { get; set; }

    /// <summary>
    /// Gets or sets the UTC time the step's work finished. The step run it wrote is not completed later
    /// than this, which tells it from the ones other iterations of a loop write for the same step.
    /// </summary>
    public DateTime FinishedUtc { get; set; }
}
