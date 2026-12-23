using Microsoft.Extensions.Logging;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Keeps a step from starting once this server is shutting down. An execution pass can hold several
/// steps, such as the first ones of parallel branches, so a pass that is allowed to finish its running
/// step would otherwise start the next.
/// <para>
/// The step's pointer stays active, so whichever server executes the run next starts the step.
/// Throwing instead would send the step through its error behaviour.
/// </para>
/// </summary>
internal sealed class ShutdownStepMiddleware : IWorkflowStepMiddleware
{
    private readonly WorkflowEngineShutdown _shutdown;
    private readonly ILogger<ShutdownStepMiddleware> _logger;

    public ShutdownStepMiddleware(WorkflowEngineShutdown shutdown, ILogger<ShutdownStepMiddleware> logger)
    {
        _shutdown = shutdown;
        _logger = logger;
    }

    public Task<ExecutionResult> HandleAsync(IStepExecutionContext context, IStepBody body, WorkflowStepDelegate next)
    {
        if (!_shutdown.HasBegun)
        {
            return next();
        }

        _logger.LogInformation(
            "This server is shutting down — leaving step {StepName} of workflow {WorkflowInstanceId} to be run later",
            context.Step.Name,
            context.Workflow.Id);

        return Task.FromResult(ExecutionResult.Persist(context.PersistenceData));
    }
}
