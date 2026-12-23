using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Umbraco.Automate.Core.Execution;

namespace Umbraco.Automate.Extensions;

/// <summary>
/// Registration for Automate's WorkflowCore step middleware.
/// </summary>
internal static class WorkflowStepMiddlewareServiceCollectionExtensions
{
    /// <summary>
    /// Adds the middleware that runs around every step. The first one added is the outermost, and the
    /// order matters: <see cref="ShutdownStepMiddleware"/> leaves a step to be run later, so none of the
    /// others may act on the step first. <see cref="ConnectionFilterErrorMiddleware"/> clears a step's filter error from
    /// before a resume, which has to happen even when <see cref="RunCancellationStepMiddleware"/> skips
    /// the step because another one has just stopped the run. Otherwise the run would show the old error.
    /// </summary>
    internal static IServiceCollection AddAutomateStepMiddleware(this IServiceCollection services)
    {
        services.TryAddSingleton<WorkflowEngineShutdown>();
        services.AddWorkflowStepMiddleware<ShutdownStepMiddleware>();
        services.AddWorkflowStepMiddleware<ConnectionFilterErrorMiddleware>();

        // Per-step cooperative cancellation: TerminateWorkflow alone races the executor's
        // workflow lock and silently fails while a run is actively executing. AddMemoryCache
        // is idempotent (TryAdd) — this backs the short-TTL run-status cache the middleware
        // uses to avoid a DB read on every step of every run.
        services.AddMemoryCache();
        services.AddWorkflowStepMiddleware<RunCancellationStepMiddleware>();

        return services;
    }
}
