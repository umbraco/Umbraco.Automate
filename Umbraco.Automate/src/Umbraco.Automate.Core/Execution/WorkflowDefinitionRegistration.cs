namespace Umbraco.Automate.Core.Execution;

/// <summary>How an attempt to build and register a workflow definition ended.</summary>
internal enum WorkflowDefinitionOutcome
{
    /// <summary>The definition is in the registry.</summary>
    Registered,

    /// <summary>The automation no longer exists.</summary>
    AutomationDeleted,

    /// <summary>The version's snapshot is gone and the automation has moved on to another version.</summary>
    VersionGone,

    /// <summary>The automation is there, but no definition can be built from it.</summary>
    CannotBeBuilt,
}

/// <param name="Outcome">How the attempt ended.</param>
/// <param name="Reason">Why it cannot be built, for the caller's log.</param>
/// <param name="Error">The exception behind it, if there was one.</param>
internal readonly record struct WorkflowDefinitionRegistration(
    WorkflowDefinitionOutcome Outcome,
    string? Reason = null,
    Exception? Error = null);
