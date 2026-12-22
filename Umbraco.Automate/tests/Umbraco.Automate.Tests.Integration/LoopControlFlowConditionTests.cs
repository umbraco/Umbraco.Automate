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
/// An If or Switch step inside a For Each body must evaluate its conditions with the iteration
/// context (<c>loop.item</c>). Drives a real WorkflowCore engine through <see cref="WorkflowCompiler"/>.
/// </summary>
[Collection("WorkflowHost")]
public class LoopControlFlowConditionTests : IAsyncLifetime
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
            return new IControlFlow[] { new ForEachControlFlow(deps), new IfControlFlow(deps), new SwitchControlFlow(deps) };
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

        _workspace = new WorkspaceBuilder().WithName("Loop Condition Workspace").Build();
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

        _automationServiceMock = new Mock<IAutomationService>();
        _automationServiceMock.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new[] { _automation });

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
    public async Task IfInsideForEach_RoutesEachIterationByLoopItem()
    {
        var forEachStep = ForEachStep();
        var decide = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.if").WithName("decide").WithAlias("decide")
            .WithSetting("conditions", Filter("${ loop.item }", "beta"))
            .Build();
        var onTrue = LogStep("onTrue", "true:${ loop.item }");
        var onFalse = LogStep("onFalse", "false:${ loop.item }");

        _automation = new AutomationBuilder()
            .WithAlias("test-loop-if")
            .WithName("Test Loop If")
            .WithManualTrigger()
            .AddStep(forEachStep)
            .AddStep(decide)
            .AddStep(onTrue)
            .AddStep(onFalse)
            .WithTriggerConnection(forEachStep.Id)
            .WithConnection(forEachStep.Id, decide.Id)
            .WithConnection(decide.Id, onTrue.Id, outcome: "true")
            .WithConnection(decide.Id, onFalse.Id, outcome: "false")
            .Build();

        var messages = await RunAsync();

        messages.ShouldBe(new[] { "false:alpha", "false:gamma", "true:beta" });
    }

    [Fact]
    public async Task SwitchInsideForEach_RoutesEachIterationToTheMatchingCase()
    {
        var forEachStep = ForEachStep();
        var route = new StepConfigurationBuilder()
            .WithActionAlias("umbracoAutomate.switch").WithName("route").WithAlias("route")
            .WithSetting("cases", new List<SwitchCase>
            {
                new() { Name = "first", Conditions = Filter("${ loop.item }", "alpha") },
                new() { Name = "second", Conditions = Filter("${ loop.item }", "beta") },
            })
            .Build();
        var onFirst = LogStep("onFirst", "first:${ loop.item }");
        var onSecond = LogStep("onSecond", "second:${ loop.item }");
        var onDefault = LogStep("onDefault", "default:${ loop.item }");

        _automation = new AutomationBuilder()
            .WithAlias("test-loop-switch")
            .WithName("Test Loop Switch")
            .WithManualTrigger()
            .AddStep(forEachStep)
            .AddStep(route)
            .AddStep(onFirst)
            .AddStep(onSecond)
            .AddStep(onDefault)
            .WithTriggerConnection(forEachStep.Id)
            .WithConnection(forEachStep.Id, route.Id)
            .WithConnection(route.Id, onFirst.Id, outcome: "first")
            .WithConnection(route.Id, onSecond.Id, outcome: "second")
            .WithConnection(route.Id, onDefault.Id, outcome: "default")
            .Build();

        var messages = await RunAsync();

        messages.ShouldBe(new[] { "default:gamma", "first:alpha", "second:beta" });
    }

    private async Task<List<string>> RunAsync()
    {
        var triggerMessage = new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.manual",
            InitiatorType = "system",
        };
        await _handler.HandleAsync(JsonSerializer.Serialize(triggerMessage, JsonOptions.Default), CancellationToken.None);

        var completed = await WaitForCompletedWorkflowAsync(_automation.Id, TestTimeouts.WorkflowWait);
        var run = (await _runRepository.GetAsync(completed.Id))!;

        return LogStepRuns(run)
            .Select(ExtractMessage)
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToList();
    }

    private static StepConfiguration ForEachStep() => new()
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
                    if (instance?.Status == WorkflowStatus.Terminated)
                    {
                        throw new InvalidOperationException($"Workflow for automation {automationId} terminated.");
                    }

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
