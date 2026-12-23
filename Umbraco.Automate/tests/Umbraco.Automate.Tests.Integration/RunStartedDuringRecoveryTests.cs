using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Persistence;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;
using Umbraco.Cms.Core.Sync;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// A run started by the real <see cref="AutomationExecutor"/> before startup recovery reads the runs
/// and before the engine starts, as the outbox can do after a restart (#613).
/// </summary>
[Collection("WorkflowHost")]
public sealed class RunStartedDuringRecoveryTests
{
    [Fact]
    public async Task RunStartedBeforeTheEngine_IsExecutedOnceRecoveryIsDone()
    {
        await using var host = await WorkflowEngineHost.StartAsync(
            deps => [WorkflowEngineHost.LogMessage(deps)],
            configureWorkflow: options => options.UsePollInterval(TimeSpan.FromMilliseconds(100)),
            configureServices: (services, dbContextFactory) =>
            {
                WorkflowEngineHost.AddProductionEngineServices(services, dbContextFactory);
                services.AddSingleton<IDbContextFactory<UmbracoAutomateDbContext>>(dbContextFactory);
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton(Mock.Of<IServerRoleAccessor>(a => a.CurrentServerRole == ServerRole.Single));
                services.AddSingleton<IStuckRunRecovery, EFCoreStuckRunRecovery>();
            },
            startEngine: false);
        var step = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.logMessage",
            Name = "Log",
            Alias = "log",
            Settings = new Dictionary<string, object?> { ["message"] = "Started during recovery" },
        };
        var automation = new AutomationBuilder()
            .WithManualTrigger()
            .AddStep(step)
            .WithTriggerConnection(step.Id)
            .Build();

        await host.TriggerAsync(automation);
        await host.Services.GetRequiredService<IStuckRunRecovery>().RecoverStuckRunsAsync(CancellationToken.None);
        await host.WorkflowHost.StartAsync(CancellationToken.None);
        try
        {
            (await WaitForRunToEndAsync(host)).ShouldBe(AutomationRunStatus.Completed);
        }
        finally
        {
            await host.WorkflowHost.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<AutomationRunStatus> WaitForRunToEndAsync(WorkflowEngineHost host)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.WorkflowWait;
        while (true)
        {
            await using var db = host.DbContextFactory.CreateDbContext();
            var status = (AutomationRunStatus)(await db.AutomationRuns.AsNoTracking().SingleAsync()).Status;
            if (status != AutomationRunStatus.Running || DateTime.UtcNow > deadline)
            {
                return status;
            }

            await Task.Delay(50);
        }
    }
}
