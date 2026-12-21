using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.BuiltIn;
using Umbraco.Automate.Core.Actions.Middleware;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Core.ControlFlow;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Dispatch.Authorization;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Execution.ControlFlow;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.BuiltIn;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Automate.Core.Workspaces;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;
using Umbraco.Automate.Tests.Common.Fixtures;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;
/// <summary>
/// A filter on a connection between two For Each body steps must see the iteration context:
/// <c>loop.item</c>, <c>loop.index</c> and the outputs of earlier steps in the same iteration.
/// Drives a real WorkflowCore engine through <see cref="WorkflowCompiler"/>.
/// </summary>
[Collection("WorkflowHost")]
public class LoopConnectionFilterTests : IAsyncLifetime
{
    private ServiceProvider _provider = null!;
    private IWorkflowHost _workflowHost = null!;
    private EfCoreTestFixture _fixture = null!;
    private TriggerEventHandler _handler = null!;
    private IAutomationRunRepository _runRepository = null!;
    private Automation _automation = null!;
    private Workspace _workspace = null!;
    private Mock<IAutomationService> _automationServiceMock = null!;

    public async Task InitializeAsync()
    {
        _fixture = new EfCoreTestFixture();
        var dbContextFactory = new TestDbContextFactory(_fixture.CreateContext);
        var configuration = new ConfigurationBuilder().Build();

        var modelResolver = new EditableModelResolver(new ConfigurationReferenceResolver(configuration));

        var actions = new ActionCollection(() =>
        {
            var deps = new ActionInfrastructure(modelResolver);
            return new IAction[]
            {
                new LogMessageAction(deps, LoggerFactory.Create(b => b.AddDebug()).CreateLogger<LogMessageAction>()),
            };
        });

        var triggers = new TriggerCollection(() =>
        {
            var deps = new TriggerInfrastructure(modelResolver);
            return new ITrigger[] { new ManualTrigger(deps) };
        });

        var controlFlow = new ControlFlowCollection(() =>
        {
            var deps = new ControlFlowInfrastructure(modelResolver);
            return new IControlFlow[] { new ForEachControlFlow(deps) };
        });

        var middlewareCollection = new ActionMiddlewareCollection(Array.Empty<IActionMiddleware>);

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddDebug());
        services.AddWorkflow();

        _runRepository = new EFCoreAutomationRunRepository(dbContextFactory);
        services.AddSingleton(_runRepository);

        services.AddSingleton(actions);
        services.AddSingleton(triggers);
        services.AddSingleton(controlFlow);
        services.AddSingleton(middlewareCollection);
        services.AddSingleton(new BindingEvaluator(new BindingFilterCollection(Array.Empty<IBindingFilter>)));
        services.AddSingleton<ForEachCollectionCache>();
        services.AddSingleton<StepOutputHydrationCache>();
        services.AddSingleton<SettingsBindingResolver>();
        services.AddSingleton<ConditionEvaluator>();
        services.AddSingleton<ActionMiddlewarePipeline>();
        services.AddMetrics();
        services.AddSingleton<AutomateMetrics>();

        _workspace = new WorkspaceBuilder().WithName("Loop Filter Workspace").Build();
        var workspaceService = new Mock<IWorkspaceService>();
        workspaceService.Setup(w => w.GetWorkspaceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_workspace);
        services.AddSingleton(workspaceService.Object);

        var serviceAccountResolver = new Mock<IWorkspaceServiceAccountResolver>();
        serviceAccountResolver.Setup(r => r.GetServiceAccountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUser>(u => u.AllowedSections == new[] { "content", "media", "members", "users" }));
        services.AddSingleton(serviceAccountResolver.Object);
        services.AddSingleton<ISectionAccessChecker, SectionAccessChecker>();

        services.AddSingleton(new TriggerDispatchAuthorizerCollection(Array.Empty<ITriggerDispatchAuthorizer>));

        services.AddSingleton(Mock.Of<IConnectionService>());

        services.Configure<RateLimitingOptions>(o => o.Enabled = false);
        services.AddSingleton<IRateLimitService, RateLimitService>();

        services.AddSingleton<IStepErrorClassifier, DefaultStepErrorClassifier>();
        services.AddSingleton<IWorkflowCompiler, WorkflowCompiler>();
        services.AddSingleton<ICircuitBreakerService, StubCircuitBreakerService>();
        services.AddSingleton<IEventAggregator>(Mock.Of<IEventAggregator>());
        services.AddSingleton<AutomateReadinessSignal>();
        services.AddSingleton<IAutomationExecutor, AutomationExecutor>();

        _provider = services.BuildServiceProvider();

        _workflowHost = _provider.GetRequiredService<IWorkflowHost>();
        await _workflowHost.StartAsync(CancellationToken.None);

        // ManualTrigger -> ForEach(alpha,beta,gamma) -> A, with three filtered edges A -> B*.
        // Each filter reads a different part of the iteration context.
        var forEachStep = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.forEach",
            Name = "ForEach",
            Alias = "forEach",
            Settings = new Dictionary<string, object?>
            {
                ["collection"] = "alpha,beta,gamma",
                ["runParallel"] = false,
            },
        };
        var stepA = LogStep("a", "msg-${ loop.item }");
        var onItem = LogStep("onItem", "item:${ loop.item }");
        var onIndex = LogStep("onIndex", "index:${ loop.index }");
        var onOutput = LogStep("onOutput", "output:${ loop.item }");

        _automation = new AutomationBuilder()
            .WithAlias("test-loop-connection-filter")
            .WithName("Test Loop Connection Filter")
            .WithManualTrigger()
            .AddStep(forEachStep)
            .AddStep(stepA)
            .AddStep(onItem)
            .AddStep(onIndex)
            .AddStep(onOutput)
            .WithTriggerConnection(forEachStep.Id)
            .WithConnection(forEachStep.Id, stepA.Id)
            .WithConnection(stepA.Id, onItem.Id, filter: Filter("${ loop.item }", "beta"))
            .WithConnection(stepA.Id, onIndex.Id, filter: Filter("${ loop.index }", "2"))
            .WithConnection(stepA.Id, onOutput.Id, filter: Filter("${ steps.a.message }", "msg-alpha"))
            .Build();


        _automationServiceMock = new Mock<IAutomationService>();
        _automationServiceMock.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { _automation });

        var versionService = new Mock<IEntityVersionService>();

        var nodeEligibility = new Mock<IExecutionNodeEligibility>();
        nodeEligibility.Setup(e => e.CanExecuteWorkflows()).Returns(true);

        _handler = new TriggerEventHandler(
            _automationServiceMock.Object,
            versionService.Object,
            _provider.GetRequiredService<IAutomationExecutor>(),
            nodeEligibility.Object,
            triggers,
            _provider.GetRequiredService<IWorkspaceServiceAccountResolver>(),
            _provider.GetRequiredService<ISectionAccessChecker>(),
            _provider.GetRequiredService<TriggerDispatchAuthorizerCollection>(),
            _provider.GetRequiredService<IOptionsMonitor<ExecutionOptions>>(),
            _provider.GetRequiredService<ILogger<TriggerEventHandler>>());
    }

    [Fact]
    public async Task ForEachBodyConnectionFilters_SeeLoopItemIndexAndIterationStepOutput()
    {
        var triggerMessage = new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.manual",
            InitiatorType = "system",
        };
        await _handler.HandleAsync(JsonSerializer.Serialize(triggerMessage, JsonOptions.Default), CancellationToken.None);

        var completed = await WaitForCompletedWorkflowAsync(_automation.Id, TestTimeouts.WorkflowWait);
        var run = (await _runRepository.GetAsync(completed.Id))!;

        var messages = LogStepRuns(run)
            .Select(ExtractMessage)
            .Where(m => !m.StartsWith("msg-", StringComparison.Ordinal))
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToList();

        // Each filtered step runs only for the iteration whose item, index or step output matches.
        messages.ShouldBe(new[] { "index:2", "item:beta", "output:alpha" });
    }

    private static StepConfiguration LogStep(string alias, string message) => new()
    {
        Id = Guid.NewGuid(),
        ActionAlias = "umbracoAutomate.logMessage",
        Name = alias,
        Alias = alias,
        Settings = new Dictionary<string, object?>
        {
            ["message"] = message,
            ["logLevel"] = "Information",
        },
    };

    private static ConditionSet Filter(string left, string right) => new()
    {
        Groups =
        [
            new ConditionGroup
            {
                Conditions = [new Condition { LeftOperand = left, Operator = ConditionOperator.Equals, RightOperand = right }],
            },
        ],
    };

    private static string ExtractMessage(StepRun stepRun)
    {
        if (string.IsNullOrEmpty(stepRun.OutputData))
        {
            return string.Empty;
        }

        using var doc = JsonDocument.Parse(stepRun.OutputData);
        return doc.RootElement.TryGetProperty("message", out var msg) ? msg.GetString() ?? string.Empty : string.Empty;
    }

    private async Task<AutomationRun> WaitForCompletedWorkflowAsync(Guid automationId, TimeSpan timeout)
    {
        var persistence = _provider.GetRequiredService<IPersistenceProvider>();
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var result = await _runRepository.GetPagedByAutomationAsync(automationId);
            var summary = result.Items.FirstOrDefault();
            if (summary is not null)
            {
                var run = await _runRepository.GetAsync(summary.Id);
                if (!string.IsNullOrEmpty(run?.WorkflowInstanceId))
                {
                    var instance = await persistence.GetWorkflowInstance(run.WorkflowInstanceId);
                    if (instance?.Status == WorkflowStatus.Complete)
                    {
                        return run;
                    }
                }
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Workflow for automation {automationId} did not complete within {timeout}.");
    }

    private static IEnumerable<StepRun> LogStepRuns(AutomationRun run)
        => run.StepRuns.Where(s => s.ActionAlias == "umbracoAutomate.logMessage");

    public async Task DisposeAsync()
    {
        await _workflowHost.StopAsync(CancellationToken.None);
        await _provider.DisposeAsync();
        _fixture.Dispose();
    }
}
