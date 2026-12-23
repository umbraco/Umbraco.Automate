using System.Text.Json;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Dispatch.Authorization;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Execution.ControlFlow;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Scripting;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.BuiltIn;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Automate.Core.Workspaces;
using Umbraco.Automate.Extensions;
using Umbraco.Automate.Persistence;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Persistence.Workflows;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common;
using Umbraco.Automate.Tests.Common.Fixtures;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Scoping;

using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// A real WorkflowCore host and compiler on its own in-memory database, with a manual trigger to
/// start runs. Everything around the engine (workspaces, connections, permissions) is a stand-in.
/// Each test starts its own, says what it needs on top, and disposes it.
/// </summary>
/// <remarks>
/// It uses WorkflowCore's defaults: in-memory workflow persistence, the stock retry handler and a
/// 10-second poll. A test that needs what production registers instead adds it in
/// <c>configureServices</c>, with <see cref="AddProductionEngineServices"/>. A test that publishes events also needs
/// <see cref="TestTimeouts.EventPollInterval"/> and <see cref="NoGreyList"/>.
/// </remarks>
internal sealed class WorkflowEngineHost : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly EfCoreTestFixture? _fixture;
    private readonly TriggerEventHandler _triggerHandler;
    private readonly bool _startedEngine;

    private WorkflowEngineHost(
        ServiceProvider provider,
        EfCoreTestFixture? fixture,
        TestDbContextFactory dbContextFactory,
        IAutomationRunRepository runRepository,
        Workspace workspace,
        bool startedEngine)
    {
        _provider = provider;
        _fixture = fixture;
        DbContextFactory = dbContextFactory;
        RunRepository = runRepository;
        Workspace = workspace;
        _startedEngine = startedEngine;
        WorkflowHost = provider.GetRequiredService<IWorkflowHost>();
        Persistence = provider.GetRequiredService<IPersistenceProvider>();

        var nodeEligibility = new Mock<IExecutionNodeEligibility>();
        nodeEligibility.Setup(e => e.CanExecuteWorkflows()).Returns(true);

        _triggerHandler = new TriggerEventHandler(
            AutomationService.Object,
            Mock.Of<IEntityVersionService>(),
            provider.GetRequiredService<IAutomationExecutor>(),
            nodeEligibility.Object,
            provider.GetRequiredService<TriggerCollection>(),
            provider.GetRequiredService<IWorkspaceServiceAccountResolver>(),
            provider.GetRequiredService<ISectionAccessChecker>(),
            provider.GetRequiredService<TriggerDispatchAuthorizerCollection>(),
            provider.GetRequiredService<IOptionsMonitor<ExecutionOptions>>(),
            Mock.Of<IOutboxStore>(),
            provider.GetRequiredService<AutomateMetrics>(),
            provider.GetRequiredService<ILogger<TriggerEventHandler>>());
    }

    public IServiceProvider Services => _provider;

    public IWorkflowHost WorkflowHost { get; }

    public IPersistenceProvider Persistence { get; }

    public TestDbContextFactory DbContextFactory { get; }

    /// <summary>The real run repository, without what <c>wrapRunRepository</c> put around it for the engine.</summary>
    public IAutomationRunRepository RunRepository { get; }

    /// <summary>The workspace every automation runs in.</summary>
    public Workspace Workspace { get; }

    /// <summary>Where the trigger handler reads the published automations from. Triggering sets it up.</summary>
    public Mock<IAutomationService> AutomationService { get; } = new();

    /// <param name="actions">The actions automations can use. Resolved on first use, after the host has started.</param>
    /// <param name="controlFlows">The control-flow steps automations can use. None by default.</param>
    /// <param name="bindingFilters">The binding filters. None by default.</param>
    /// <param name="configureWorkflow">Engine options.</param>
    /// <param name="configureServices">
    /// Services to add. Runs last, so a service the engine takes one of replaces the default. Error
    /// handlers and step middleware run alongside the ones already there.
    /// </param>
    /// <param name="wrapRunRepository">Puts something around the run repository the engine uses, to observe or delay its saves.</param>
    /// <param name="createContext">
    /// A database to use instead of the host's own, so that two hosts can share one as two nodes do.
    /// The caller disposes it.
    /// </param>
    /// <param name="startEngine">False when the test starts and stops the engine itself, through <see cref="WorkflowHostLifecycle"/>.</param>
    public static async Task<WorkflowEngineHost> StartAsync(
        Func<ActionInfrastructure, IEnumerable<IAction>> actions,
        Func<ControlFlowInfrastructure, IEnumerable<IControlFlow>>? controlFlows = null,
        IReadOnlyList<IBindingFilter>? bindingFilters = null,
        Action<WorkflowOptions>? configureWorkflow = null,
        Action<IServiceCollection, TestDbContextFactory>? configureServices = null,
        Func<IAutomationRunRepository, IAutomationRunRepository>? wrapRunRepository = null,
        Func<UmbracoAutomateDbContext>? createContext = null,
        bool startEngine = true)
    {
        var fixture = createContext is null ? new EfCoreTestFixture() : null;
        var dbContextFactory = new TestDbContextFactory(createContext ?? fixture!.CreateContext);
        var modelResolver = new EditableModelResolver(new ConfigurationReferenceResolver(new ConfigurationBuilder().Build()));

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddDebug());
        services.AddWorkflow(options => configureWorkflow?.Invoke(options));

        var runRepository = new EFCoreAutomationRunRepository(dbContextFactory);
        services.AddSingleton(wrapRunRepository?.Invoke(runRepository) ?? runRepository);

        // Collections, built by hand because there is no Umbraco type loader here.
        services.AddSingleton(new ActionCollection(() => actions(new ActionInfrastructure(modelResolver))));
        services.AddSingleton(new TriggerCollection(() => [new ManualTrigger(new TriggerInfrastructure(modelResolver))]));
        services.AddSingleton(new ControlFlowCollection(
            () => controlFlows?.Invoke(new ControlFlowInfrastructure(modelResolver)) ?? []));
        services.AddSingleton(new ActionMiddlewareCollection(Array.Empty<IActionMiddleware>));
        services.AddSingleton(new TriggerDispatchAuthorizerCollection(Array.Empty<ITriggerDispatchAuthorizer>));

        services.AddSingleton(new BindingEvaluator(new BindingFilterCollection(() => bindingFilters ?? [])));
        services.AddSingleton<ForEachCollectionCache>();
        services.AddSingleton<StepOutputHydrationCache>();
        services.AddSingleton<SettingsBindingResolver>();
        services.AddSingleton<ConditionEvaluator>();
        services.AddSingleton<ActionMiddlewarePipeline>();
        services.AddMetrics();
        services.AddSingleton<AutomateMetrics>();

        var workspace = new WorkspaceBuilder().WithName("Engine Test Workspace").Build();
        var workspaceService = new Mock<IWorkspaceService>();
        workspaceService.Setup(w => w.GetWorkspaceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(workspace);
        services.AddSingleton(workspaceService.Object);

        // The dispatch-time section guard needs these, even though the manual trigger asks for no section.
        var serviceAccountResolver = new Mock<IWorkspaceServiceAccountResolver>();
        serviceAccountResolver.Setup(r => r.GetServiceAccountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUser>(u => u.AllowedSections == new[] { "content", "media", "members", "users" }));
        services.AddSingleton(serviceAccountResolver.Object);
        services.AddSingleton<ISectionAccessChecker, SectionAccessChecker>();

        services.AddSingleton(Mock.Of<IConnectionService>());
        services.Configure<RateLimitingOptions>(o => o.Enabled = false);
        services.AddSingleton<IRateLimitService, RateLimitService>();

        services.AddSingleton<IStepErrorClassifier, DefaultStepErrorClassifier>();
        services.AddSingleton<IWorkflowCompiler, WorkflowCompiler>();
        services.AddSingleton<ICircuitBreakerService, StubCircuitBreakerService>();
        services.AddSingleton(Mock.Of<IEventAggregator>());
        services.AddSingleton<AutomateReadinessSignal>();
        services.AddSingleton<StartupRunTracker>();
        services.AddSingleton<IAutomationExecutor, AutomationExecutor>();

        configureServices?.Invoke(services, dbContextFactory);

        var provider = services.BuildServiceProvider();
        if (startEngine)
        {
            await provider.GetRequiredService<IWorkflowHost>().StartAsync(CancellationToken.None);
        }

        return new WorkflowEngineHost(provider, fixture, dbContextFactory, runRepository, workspace, startEngine);
    }

    /// <summary>
    /// Registers around the engine what production does: the retry handler, the step middleware, and
    /// the EF Core persistence whose every save goes through <see cref="RunFinalizer"/>. Without it the
    /// run row never reaches a final status. For use in <c>configureServices</c>.
    /// </summary>
    /// <param name="notifications">Receives the notifications <see cref="RunFinalizer"/> publishes. Ignored by default.</param>
    public static void AddProductionEngineServices(
        IServiceCollection services,
        TestDbContextFactory dbContextFactory,
        IScopedNotificationPublisher? notifications = null)
    {
        services.ReplaceWorkflowRetryHandler();
        services.AddAutomateStepMiddleware();

        // WorkflowCore's consumers inject the sub-interfaces directly, so each is registered, as the
        // Persistence composer does.
        services.AddSingleton(sp => new EFCoreWorkflowPersistenceProvider(
            dbContextFactory,
            sp.GetRequiredService<RunFinalizer>(),
            sp.GetRequiredService<ILogger<EFCoreWorkflowPersistenceProvider>>()));
        services.AddSingleton<IPersistenceProvider>(sp => sp.GetRequiredService<EFCoreWorkflowPersistenceProvider>());
        services.AddSingleton<IWorkflowRepository>(sp => sp.GetRequiredService<EFCoreWorkflowPersistenceProvider>());
        services.AddSingleton<ISubscriptionRepository>(sp => sp.GetRequiredService<EFCoreWorkflowPersistenceProvider>());
        services.AddSingleton<IEventRepository>(sp => sp.GetRequiredService<EFCoreWorkflowPersistenceProvider>());

        var scope = Mock.Of<ICoreScope>(s => s.Notifications == (notifications ?? Mock.Of<IScopedNotificationPublisher>()));
        var scopeProvider = new Mock<ICoreScopeProvider>();
        scopeProvider.SetReturnsDefault(scope);
        services.AddSingleton(scopeProvider.Object);
        services.AddSingleton(Mock.Of<IEventMessagesFactory>(f => f.Get() == new EventMessages()));
        services.AddSingleton<RunFinalizer>();
    }

    /// <summary>The run service the backoffice uses, for suspending, resuming and terminating a run.</summary>
    public IAutomationRunService CreateRunService()
        => new AutomationRunService(
            RunRepository,
            Mock.Of<IRunDataSanitizer>(),
            WorkflowHost,
            _provider.GetRequiredService<IEventAggregator>(),
            _provider.GetRequiredService<ILogger<AutomationRunService>>());

    /// <summary>The built-in Log Message action.</summary>
    public static LogMessageAction LogMessage(ActionInfrastructure infrastructure)
        => new(infrastructure, CreateLogger<LogMessageAction>());

    /// <summary>The built-in Run Script action, with default options and no HTTP client.</summary>
    public static RunScriptAction RunScript(ActionInfrastructure infrastructure)
        => new(
            infrastructure,
            new ScriptExecutor(Mock.Of<IHttpClientFactory>(), CreateLogger<ScriptExecutor>()),
            new ScriptValidator(),
            Options.Create(new ScriptingOptions()),
            Options.Create(new ExecutionOptions()),
            CreateLogger<RunScriptAction>());

    /// <inheritdoc cref="TriggerAsync(IReadOnlyList{Automation}, Dictionary{string, object?}?, string)"/>
    public Task TriggerAsync(
        Automation automation,
        Dictionary<string, object?>? triggerOutput = null,
        string initiatorType = "system")
        => TriggerAsync([automation], triggerOutput, initiatorType);

    /// <summary>
    /// Fires the manual trigger with only these automations published, as the outbox dispatcher
    /// would deliver it. Returns once the runs are started, not when they finish.
    /// </summary>
    public async Task TriggerAsync(
        IReadOnlyList<Automation> automations,
        Dictionary<string, object?>? triggerOutput = null,
        string initiatorType = "system")
    {
        AutomationService
            .Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(automations);

        var message = new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.manual",
            InitiatorType = initiatorType,
            OutputData = triggerOutput is null ? null : JsonSerializer.Serialize(triggerOutput, JsonOptions.Default),
        };
        await _triggerHandler.HandleAsync(JsonSerializer.Serialize(message, JsonOptions.Default), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        if (_startedEngine)
        {
            await WorkflowHost.StopAsync(CancellationToken.None);
        }

        await _provider.DisposeAsync();
        _fixture?.Dispose();
    }

    private static ILogger<T> CreateLogger<T>() => LoggerFactory.Create(b => b.AddDebug()).CreateLogger<T>();
}
