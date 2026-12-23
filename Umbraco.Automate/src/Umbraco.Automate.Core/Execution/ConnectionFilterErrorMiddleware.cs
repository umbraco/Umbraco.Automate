using System.Data.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Runs;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Decides what an error thrown by a connection's filter does to the run, and records it. Every
/// connection goes through here: an ordinary one, an If or Switch exit, a container's Done connection
/// and one into a container's body.
/// <para>
/// Checking the same filter against the same data again gives the same error, so under Retry the run
/// ends, through the <see cref="NonRetryableStepFailureException"/> that <see cref="AutomateRetryHandler"/>
/// ends it on. Terminate, Suspend and Compensate get the error as it is and behave as chosen.
/// The exception is a database failure while a filter loads a large step output: that isn't the
/// filter's fault, so under Retry it is checked again within the step's retry limit.
/// </para>
/// <para>
/// The step's own work succeeded, so its step run keeps its status and only gets the error in its log.
/// The error also goes on the execution pointer, where <see cref="RunFinalizer"/> reads it as the
/// run's error, because no step run says Failed.
/// </para>
/// </summary>
internal sealed class ConnectionFilterErrorMiddleware : IWorkflowStepMiddleware
{
    /// <summary>The key of the filter's error in <see cref="ExecutionPointer.ExtensionAttributes"/>, which is persisted.</summary>
    internal const string ErrorAttribute = "Umbraco.Automate.ConnectionFilterError";

    private readonly IAutomationRunRepository _runRepository;
    private readonly IOptions<ExecutionOptions> _executionOptions;
    private readonly ILogger<ConnectionFilterErrorMiddleware> _logger;

    public ConnectionFilterErrorMiddleware(
        IAutomationRunRepository runRepository,
        IOptions<ExecutionOptions> executionOptions,
        ILogger<ConnectionFilterErrorMiddleware> logger)
    {
        _runRepository = runRepository;
        _executionOptions = executionOptions;
        _logger = logger;
    }

    /// <summary>The filter error that stopped at this pointer, or null when there is none.</summary>
    public static string? GetError(ExecutionPointer pointer)
        => pointer.ExtensionAttributes.TryGetValue(ErrorAttribute, out var error) ? error as string : null;

    public async Task<ExecutionResult> HandleAsync(
        IStepExecutionContext context,
        IStepBody body,
        WorkflowStepDelegate next)
    {
        if (context.Workflow.Data is not AutomationWorkflowData data
            || context.Step is not ConnectionFilteringWorkflowStep step)
        {
            return await next();
        }

        // An error from before the run was resumed says nothing about this attempt.
        context.ExecutionPointer.ExtensionAttributes.Remove(ErrorAttribute);

        try
        {
            return await next();
        }
        catch (ConnectionFilterException ex)
        {
            // If, Switch and containers have no error behaviour, which WorkflowCore treats as Retry.
            var retries = step.ErrorBehavior is null or WorkflowErrorHandling.Retry;
            if (retries && IsDatabaseFailure(ex) && HasRetriesLeft(context.ExecutionPointer, step))
            {
                throw;
            }

            context.ExecutionPointer.ExtensionAttributes[ErrorAttribute] = ex.Message;
            await LogOnStepRunAsync(ex.Message, data.RunId, step, context);

            if (retries)
            {
                throw new NonRetryableStepFailureException(ex);
            }

            throw;
        }
    }

    private static bool IsDatabaseFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException)
            {
                return true;
            }
        }

        return false;
    }

    private bool HasRetriesLeft(ExecutionPointer pointer, ConnectionFilteringWorkflowStep step)
        => pointer.RetryCount < (step.Configuration.MaxRetries ?? _executionOptions.Value.DefaultMaxRetries);

    /// <summary>
    /// Adds the error to the log of the step the connection leaves from. Showing it there is not worth
    /// losing the error over, so a failure to write it is only logged.
    /// </summary>
    private async Task LogOnStepRunAsync(
        string error,
        Guid runId,
        ConnectionFilteringWorkflowStep step,
        IStepExecutionContext context)
    {
        try
        {
            var run = await _runRepository.GetAsync(runId, context.CancellationToken);
            if (run is null)
            {
                return;
            }

            var now = DateTime.UtcNow;
            var logEntry = new ActionLogEntry(now, ActionLogLevel.Error, error);

            if (FindStepRun(run, step.Configuration.Id, context.ExecutionPointer) is { } stepRun)
            {
                stepRun.LogEntries = [.. stepRun.LogEntries, logEntry];
                await _runRepository.UpdateStepRunAsync(stepRun, context.CancellationToken);
                return;
            }

            // A While or For Each writes its step run later than it checks the connections into its
            // body, and a Parallel never writes one.
            await _runRepository.AddStepRunAsync(
                new StepRun
                {
                    Id = Guid.NewGuid(),
                    RunId = runId,
                    StepId = step.Configuration.Id,
                    ActionAlias = step.Configuration.ActionAlias,
                    Status = StepRunStatus.Completed,
                    StartedUtc = now,
                    CompletedUtc = now,
                    LogEntries = [logEntry],
                },
                context.CancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Could not log a connection filter's error on step {StepId} in run {RunId}: {Error}",
                step.Configuration.Id, runId, error);
        }
    }

    /// <summary>
    /// Finds the step run this execution of the step wrote. A step in a loop has one for each iteration
    /// and they don't say which, but this pointer's was started after the pointer, and is the last
    /// one completed when the step's work finished.
    /// </summary>
    private static StepRun? FindStepRun(AutomationRun run, Guid stepId, ExecutionPointer pointer)
    {
        var finishedUtc = (pointer.PersistenceData as FinishedStepPersistenceData)?.FinishedUtc ?? DateTime.MaxValue;

        return run.StepRuns
            .Where(sr => sr.StepId == stepId && sr.StartedUtc >= pointer.StartTime && sr.CompletedUtc <= finishedUtc)
            .MaxBy(sr => sr.CompletedUtc);
    }
}
