using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.Middleware;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Core.ControlFlow;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Execution.ControlFlow;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Bindings.Filters;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Notifications;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Workspaces;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Cms.Core.Events;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Unit.Execution;

public class AutomationExecutorTests
{
    /// <summary>A binding whose filter throws.</summary>
    private const string Explode = "${ trigger.country | explode }";

    private readonly Mock<IWorkflowHost> _workflowHost = new();
    private readonly Mock<IWorkflowRegistry> _workflowRegistry = new();
    private readonly Mock<IAutomationRunRepository> _runRepo = new();
    private readonly Mock<IWorkspaceService> _workspaceService = new();
    private readonly Mock<IEventAggregator> _eventAggregator = new();
    private readonly Mock<ILogger<AutomationExecutor>> _logger = new();
    private readonly Mock<IBindingFilter> _explode = new();
    private readonly Umbraco.Automate.Core.Configuration.ExecutionOptions _executionOptions = new();
    private readonly Umbraco.Automate.Core.AutomateReadinessSignal _readinessSignal = new();
    private readonly StartupRunTracker _startupRuns = new();
    private readonly AutomationExecutor _executor;

    private readonly Workspace _defaultWorkspace;
    private readonly List<WorkflowDefinition> _registeredDefinitions = [];
    private AutomationWorkflowData? _capturedWorkflowData;

    public AutomationExecutorTests()
    {
        var action = new Mock<IAction>();
        action.Setup(a => a.Alias).Returns("testAction");

        var actions = CreateActionCollection(action.Object);
        var controlFlow = new ControlFlowCollection(Enumerable.Empty<IControlFlow>);
        var pipeline = new ActionMiddlewarePipeline(new ActionMiddlewareCollection(Array.Empty<IActionMiddleware>));
        _explode.Setup(f => f.Alias).Returns("explode");
        ExplodeWith(new InvalidOperationException("boom"));
        var evaluator = new BindingEvaluator(new BindingFilterCollection(() => [new LowercaseFilter(), _explode.Object]));
        var conditionEvaluator = new ConditionEvaluator(evaluator);

        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<ILogger<ActionStepBody>>());
        services.AddSingleton(Mock.Of<Umbraco.Cms.Core.Events.IEventAggregator>());
        services.Configure<Umbraco.Automate.Core.Configuration.ExecutionOptions>(_ => { });
        var sp = services.BuildServiceProvider();

        var meterFactory = new Mock<IMeterFactory>();
        meterFactory.Setup(f => f.Create(It.IsAny<MeterOptions>()))
            .Returns((MeterOptions opts) => new Meter(opts.Name));

        var metrics = new AutomateMetrics(meterFactory.Object);

        var compiler = new WorkflowCompiler(
            actions,
            controlFlow,
            pipeline,
            evaluator,
            new ForEachCollectionCache(evaluator, new StepOutputHydrationCache(_runRepo.Object)),
            new StepOutputHydrationCache(_runRepo.Object),
            new SettingsBindingResolver(evaluator),
            conditionEvaluator,
            _runRepo.Object,
            Mock.Of<IConnectionService>(),
            new DefaultStepErrorClassifier(),
            metrics,
            sp,
            Mock.Of<ILogger<WorkflowCompiler>>());

        _defaultWorkspace = new WorkspaceBuilder().Build();

        _workspaceService.Setup(w => w.GetWorkspaceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_defaultWorkspace);
        _workflowRegistry.Setup(r => r.GetDefinition(It.IsAny<string>(), It.IsAny<int?>()))
            .Returns((WorkflowDefinition?)null);
        _workflowRegistry.Setup(r => r.RegisterWorkflow(It.IsAny<WorkflowDefinition>()))
            .Callback<WorkflowDefinition>(d => _registeredDefinitions.Add(d));
        // AutomationExecutor calls the generic StartWorkflow<AutomationWorkflowData>(id, data).
        // Cover both the 2-arg and 3-arg forms in case overload resolution or default
        // parameters route through either.
        _workflowHost.Setup(h => h.StartWorkflow<AutomationWorkflowData>(
                It.IsAny<string>(),
                It.IsAny<AutomationWorkflowData>()))
            .ReturnsAsync("instance-1");
        _workflowHost.Setup(h => h.StartWorkflow<AutomationWorkflowData>(
                It.IsAny<string>(),
                It.IsAny<AutomationWorkflowData>(),
                It.IsAny<string?>()))
            .ReturnsAsync("instance-1");
        _workflowHost.Setup(h => h.StartWorkflow(
                It.IsAny<string>(),
                It.IsAny<object>(),
                It.IsAny<string>()))
            .ReturnsAsync("instance-1");
        _runRepo.Setup(r => r.SaveAsync(It.IsAny<AutomationRun>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AutomationRun r, CancellationToken _) => r);

        var circuitBreaker = new Mock<ICircuitBreakerService>();
        circuitBreaker
            .Setup(c => c.IsRunAllowedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _executor = new AutomationExecutor(
            _workflowHost.Object,
            _workflowRegistry.Object,
            compiler,
            _runRepo.Object,
            _workspaceService.Object,
            Mock.Of<IRateLimitService>(),
            circuitBreaker.Object,
            conditionEvaluator,
            evaluator,
            Microsoft.Extensions.Options.Options.Create(_executionOptions),
            metrics,
            _readinessSignal,
            _startupRuns,
            _eventAggregator.Object,
            _logger.Object);
    }

    [Fact]
    public async Task ExecuteAsync_Throws_WhenEngineStartFailed()
    {
        _readinessSignal.SignalEngineStartFailed();
        var automation = CreateAutomation("testAction");

        await Should.ThrowAsync<AutomationEngineNotRunningException>(
            () => _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotCreateRunRecord_WhenEngineStartFailed()
    {
        // A run record here would sit in Running forever: nothing on this node will execute it.
        _readinessSignal.SignalEngineStartFailed();
        var automation = CreateAutomation("testAction");

        await Record.ExceptionAsync(
            () => _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None));

        _runRepo.Verify(r => r.SaveAsync(It.IsAny<AutomationRun>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_CreatesRunRecord()
    {
        var automation = CreateAutomation("testAction");

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        _runRepo.Verify(r => r.SaveAsync(
            It.Is<AutomationRun>(run =>
                run.AutomationId == automation.Id &&
                run.Status == AutomationRunStatus.Running &&
                run.WorkspaceId == _defaultWorkspace.Id &&
                run.ServiceAccountKey == _defaultWorkspace.ServiceAccountKey),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // Startup recovery can read the run as soon as it is saved.
    [Fact]
    public async Task ExecuteAsync_TracksTheRun_BeforeSavingIt()
    {
        bool? trackedWhenSaved = null;
        _runRepo.Setup(r => r.SaveAsync(It.IsAny<AutomationRun>(), It.IsAny<CancellationToken>()))
            .Callback((AutomationRun run, CancellationToken _) => trackedWhenSaved ??= _startupRuns.IsTracked(run.Id))
            .ReturnsAsync((AutomationRun run, CancellationToken _) => run);

        await _executor.ExecuteAsync(CreateAutomation("testAction"), "user", null, null, CancellationToken.None);

        trackedWhenSaved.ShouldBe(true);
    }

    [Theory]
    [InlineData(2, 1)] // A trigger: the snapshot of version 2 was saved while version 1 was published.
    [InlineData(2, 2)] // Run now, without unpublished changes.
    [InlineData(3, 2)] // Run now, with unpublished changes.
    [InlineData(1, null)]
    public async Task ExecuteAsync_StoresTheVersionThatRuns(int version, int? publishedVersion)
    {
        var automation = CreateAutomation("testAction");
        automation.Version = version;
        automation.PublishedVersion = publishedVersion;

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        _runRepo.Verify(r => r.SaveAsync(
            It.Is<AutomationRun>(run => run.AutomationVersion == version), It.IsAny<CancellationToken>()), Times.Once);
        _workflowHost.Verify(h => h.StartWorkflow(
            $"automate-{automation.Id}-v{version}", It.IsAny<AutomationWorkflowData>(), It.IsAny<string?>()), Times.Once);
        _registeredDefinitions.Single().Version.ShouldBe(version);
    }

    [Fact]
    public async Task ExecuteAsync_PersistsWorkflowInstanceIdViaScopedUpdate()
    {
        var automation = CreateAutomation("testAction");

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        // Scoped update so a concurrent RunFinalizer write (e.g. first-step WaitForEvent)
        // cannot be clobbered by re-saving the whole run with stale Status = Running.
        _runRepo.Verify(
            r => r.SetWorkflowInstanceIdAsync(It.IsAny<Guid>(), "instance-1", It.IsAny<CancellationToken>()),
            Times.Once);
        _runRepo.Verify(
            r => r.SaveAsync(It.IsAny<AutomationRun>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_RegistersWorkflowDefinition()
    {
        var automation = CreateAutomation("testAction");

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        _registeredDefinitions.Count.ShouldBe(1);
        _registeredDefinitions[0].Steps.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ExecuteAsync_CompilesUnknownActionsAsUnavailableSteps()
    {
        var automation = CreateAutomation("unknownAction");

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        _registeredDefinitions.Count.ShouldBe(1);
        _registeredDefinitions[0].Steps.Single().BodyType.ShouldBe(typeof(UnavailableStepBody));
    }

    [Fact]
    public async Task ExecuteAsync_MultipleSteps_WiresSequentialOutcomes()
    {
        StepConfiguration stepA = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step A");
        StepConfiguration stepB = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step B");
        StepConfiguration stepC = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step C");

        var automation = new AutomationBuilder()
            .AddStep(stepA)
            .AddStep(stepB)
            .AddStep(stepC)
            .Build();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        var def = _registeredDefinitions[0];
        def.Steps.Count.ShouldBe(3);

        // First two steps should have outcome pointing to next
        def.Steps.FindById(0).Outcomes.Count.ShouldBe(1);
        ((ValueOutcome)def.Steps.FindById(0).Outcomes[0]).NextStep.ShouldBe(1);

        def.Steps.FindById(1).Outcomes.Count.ShouldBe(1);
        ((ValueOutcome)def.Steps.FindById(1).Outcomes[0]).NextStep.ShouldBe(2);

        // Last step has no outcomes
        def.Steps.FindById(2).Outcomes.Count.ShouldBe(0);
    }

    [Fact]
    public async Task ExecuteAsync_WithConnections_UsesTopologicalOrder()
    {
        // Define steps in reverse order, but connections dictate A → B → C
        StepConfiguration stepA = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step A");
        StepConfiguration stepB = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step B");
        StepConfiguration stepC = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step C");

        var automation = new AutomationBuilder()
            .AddStep(stepC)  // Deliberately reversed
            .AddStep(stepB)
            .AddStep(stepA)
            .WithTriggerConnection(stepA.Id)
            .WithConnection(stepA.Id, stepB.Id)
            .WithConnection(stepB.Id, stepC.Id)
            .Build();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        var def = _registeredDefinitions[0];
        def.Steps.Count.ShouldBe(3);
        def.Steps.FindById(0).Name.ShouldBe("Step A");
        def.Steps.FindById(1).Name.ShouldBe("Step B");
        def.Steps.FindById(2).Name.ShouldBe("Step C");
    }

    [Fact]
    public async Task ExecuteAsync_StartsWorkflowOnHost()
    {
        var automation = CreateAutomation("testAction");

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        _workflowHost.Verify(h => h.StartWorkflow(
            It.Is<string>(id => id.StartsWith("automate-")),
            It.IsAny<AutomationWorkflowData>(),
            It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsRunId()
    {
        var automation = CreateAutomation("testAction");

        var runId = await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        runId.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task ExecuteAsync_SetsExecutionContextOnWorkflowData()
    {
        var automation = CreateAutomation("testAction");

        _workflowHost.Setup(h => h.StartWorkflow(It.IsAny<string>(), It.IsAny<AutomationWorkflowData>(), It.IsAny<string>()))
            .ReturnsAsync("instance-1")
            .Callback<string, AutomationWorkflowData, string>((_, data, _) => _capturedWorkflowData = data);

        await _executor.ExecuteAsync(automation, "user", "user@test.com", null, CancellationToken.None);

        _capturedWorkflowData.ShouldNotBeNull();
        _capturedWorkflowData.ExecutionContext.ShouldNotBeNull();
        _capturedWorkflowData.ExecutionContext.ServiceAccountKey.ShouldBe(_defaultWorkspace.ServiceAccountKey);
        _capturedWorkflowData.ExecutionContext.WorkspaceId.ShouldBe(_defaultWorkspace.Id);
        _capturedWorkflowData.ExecutionContext.WorkspaceName.ShouldBe(_defaultWorkspace.Name);
        _capturedWorkflowData.ExecutionContext.AutomationId.ShouldBe(automation.Id);
        _capturedWorkflowData.ExecutionContext.AutomationName.ShouldBe(automation.Name);
        _capturedWorkflowData.ExecutionContext.InitiatorType.ShouldBe("user");
        _capturedWorkflowData.ExecutionContext.InitiatorId.ShouldBe("user@test.com");
    }

    [Fact]
    public async Task ExecuteAsync_ThrowsWhenWorkspaceNotFound()
    {
        _workspaceService.Setup(w => w.GetWorkspaceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Workspace?)null);

        var automation = CreateAutomation("testAction");

        await Should.ThrowAsync<InvalidOperationException>(
            () => _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None));

        _runRepo.Verify(r => r.SaveAsync(It.IsAny<AutomationRun>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_FailsTheRun_WhenTheWorkflowCannotBeRegistered()
    {
        var saves = CaptureSaves();
        _workflowRegistry.Setup(r => r.RegisterWorkflow(It.IsAny<WorkflowDefinition>()))
            .Throws(new InvalidOperationException("cannot compile"));

        var runId = await _executor.ExecuteAsync(CreateAutomation("testAction"), "user", null, null, CancellationToken.None);

        AssertFailedRun(saves, runId, "cannot compile");
    }

    [Fact]
    public async Task ExecuteAsync_StartsTheWorkflow_WhenAnotherStartRegisteredItFirst()
    {
        // Two starts at the same moment both find nothing registered, and WorkflowCore refuses the second.
        _workflowRegistry.SetupSequence(r => r.GetDefinition(It.IsAny<string>(), It.IsAny<int?>()))
            .Returns((WorkflowDefinition?)null)
            .Returns(new WorkflowDefinition());
        _workflowRegistry.Setup(r => r.RegisterWorkflow(It.IsAny<WorkflowDefinition>()))
            .Throws(new InvalidOperationException("Workflow is already registered"));

        var runId = await _executor.ExecuteAsync(CreateAutomation("testAction"), "user", null, null, CancellationToken.None);

        _runRepo.Verify(r => r.SetWorkflowInstanceIdAsync(runId, "instance-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_FailsTheRun_WhenTheWorkflowCannotBeStarted()
    {
        var saves = CaptureSaves();
        StartWorkflowThrows(new InvalidOperationException("cannot start"));

        var runId = await _executor.ExecuteAsync(CreateAutomation("testAction"), "user", null, null, CancellationToken.None);

        AssertFailedRun(saves, runId, "cannot start");
    }

    [Fact]
    public async Task ExecuteAsync_FailsTheRun_WhenSomethingElseWasCancelled()
    {
        var saves = CaptureSaves();
        StartWorkflowThrows(new TaskCanceledException("timed out"));

        var runId = await _executor.ExecuteAsync(CreateAutomation("testAction"), "user", null, null, CancellationToken.None);

        AssertFailedRun(saves, runId, "timed out");
    }

    [Fact]
    public async Task ExecuteAsync_LeavesTheRunRunning_WhenTheQueueIsFull()
    {
        var saved = CaptureSavedRuns();
        StartWorkflowThrows(new WorkflowNotQueuedException("instance-1", new OutboxBackpressureException(10, 10)));

        var runId = await _executor.ExecuteAsync(CreateAutomation("testAction"), "user", null, null, CancellationToken.None);

        var run = saved.ShouldHaveSingleItem();
        run.Id.ShouldBe(runId);
        run.Status.ShouldBe(AutomationRunStatus.Running);

        // Without it the run can't be suspended or terminated once it goes ahead.
        _runRepo.Verify(r => r.SetWorkflowInstanceIdAsync(runId, "instance-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_LeavesTheRunRunning_WhenTheInstanceIdCannotBeStored()
    {
        var saved = CaptureSavedRuns();
        _runRepo.Setup(r => r.SetWorkflowInstanceIdAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        var runId = await _executor.ExecuteAsync(CreateAutomation("testAction"), "user", null, null, CancellationToken.None);

        var run = saved.ShouldHaveSingleItem();
        run.Id.ShouldBe(runId);
        run.Status.ShouldBe(AutomationRunStatus.Running);
    }

    [Fact]
    public async Task ExecuteAsync_StoresTheInstanceId_WhenTheCallerHasCancelledSinceTheStart()
    {
        using var cts = new CancellationTokenSource();
        _workflowHost.Setup(h => h.StartWorkflow(It.IsAny<string>(), It.IsAny<AutomationWorkflowData>(), It.IsAny<string>()))
            .Callback(cts.Cancel)
            .ReturnsAsync("instance-1");

        await _executor.ExecuteAsync(CreateAutomation("testAction"), "user", null, null, cts.Token);

        _runRepo.Verify(
            r => r.SetWorkflowInstanceIdAsync(It.IsAny<Guid>(), "instance-1", CancellationToken.None),
            Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsTheFailedRun_WhenANotificationHandlerThrows()
    {
        var saves = CaptureSaves();
        StartWorkflowThrows(new InvalidOperationException("cannot start"));
        _eventAggregator.Setup(e => e.PublishAsync(It.IsAny<AutomationRunCompletedNotification>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("handler broke"));

        var runId = await _executor.ExecuteAsync(CreateAutomation("testAction"), "user", null, null, CancellationToken.None);

        AssertFailedRun(saves, runId, "cannot start");
    }

    [Fact]
    public async Task ExecuteAsync_FailsTheRun_WhenTheStartFailsAfterTheCallerCancelled()
    {
        var saves = CaptureSaves();
        using var cts = new CancellationTokenSource();
        _workflowHost.Setup(h => h.StartWorkflow(It.IsAny<string>(), It.IsAny<AutomationWorkflowData>(), It.IsAny<string>()))
            .Callback(cts.Cancel)
            .ThrowsAsync(new InvalidOperationException("cannot start"));

        var runId = await _executor.ExecuteAsync(CreateAutomation("testAction"), "user", null, null, cts.Token);

        AssertFailedRun(saves, runId, "cannot start");
        saves[^1].Token.ShouldBe(CancellationToken.None);
        _eventAggregator.Verify(
            e => e.PublishAsync(It.IsAny<AutomationRunCompletedNotification>(), CancellationToken.None),
            Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_Throws_WhenTheCallerCancels()
    {
        var saved = CaptureSavedRuns();
        using var cts = new CancellationTokenSource();
        _workflowHost.Setup(h => h.StartWorkflow(It.IsAny<string>(), It.IsAny<AutomationWorkflowData>(), It.IsAny<string>()))
            .Callback(cts.Cancel)
            .ThrowsAsync(new OperationCanceledException());

        await Should.ThrowAsync<OperationCanceledException>(
            () => _executor.ExecuteAsync(CreateAutomation("testAction"), "user", null, null, cts.Token));

        saved.ShouldHaveSingleItem().Status.ShouldBe(AutomationRunStatus.Running);
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotReRegisterExistingWorkflow()
    {
        var automation = CreateAutomation("testAction");
        var workflowId = $"automate-{automation.Id}-v{automation.Version}";

        _workflowRegistry.Setup(r => r.GetDefinition(workflowId, It.IsAny<int?>()))
            .Returns(new WorkflowDefinition());

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        _workflowRegistry.Verify(r => r.RegisterWorkflow(It.IsAny<WorkflowDefinition>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_OutcomeConnections_WiresValueOutcomeWithValue()
    {
        StepConfiguration ifStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("If");
        StepConfiguration trueStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("True Branch");
        StepConfiguration falseStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("False Branch");

        var automation = new AutomationBuilder()
            .AddStep(ifStep)
            .AddStep(trueStep)
            .AddStep(falseStep)
            .WithTriggerConnection(ifStep.Id)
            .WithConnection(ifStep.Id, trueStep.Id, "true")
            .WithConnection(ifStep.Id, falseStep.Id, "false")
            .Build();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        var def = _registeredDefinitions[0];
        def.Steps.Count.ShouldBe(3);

        // If step should have two outcomes with values
        var ifOutcomes = def.Steps.FindById(0).Outcomes;
        ifOutcomes.Count.ShouldBe(2);

        // Both should be ValueOutcome with non-null Value (lambda returning the outcome string)
        var trueOutcome = (ValueOutcome)ifOutcomes[0];
        var falseOutcome = (ValueOutcome)ifOutcomes[1];

        // Verify the outcomes point to correct steps
        trueOutcome.NextStep.ShouldBe(1);
        falseOutcome.NextStep.ShouldBe(2);

        // Verify the outcome values match (GetValue compiles the lambda)
        trueOutcome.GetValue(null!).ShouldBe("true");
        falseOutcome.GetValue(null!).ShouldBe("false");
    }

    [Fact]
    public async Task ExecuteAsync_MixedSequentialAndBranching_WiresCorrectly()
    {
        StepConfiguration stepA = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step A");
        StepConfiguration ifStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("If");
        StepConfiguration trueStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("True Branch");

        var automation = new AutomationBuilder()
            .AddStep(stepA)
            .AddStep(ifStep)
            .AddStep(trueStep)
            .WithTriggerConnection(stepA.Id)
            .WithConnection(stepA.Id, ifStep.Id)         // Sequential (no outcome)
            .WithConnection(ifStep.Id, trueStep.Id, "true")  // Branching
            .Build();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        var def = _registeredDefinitions[0];
        def.Steps.Count.ShouldBe(3);

        // Step A → If (sequential, no outcome value)
        var seqOutcome = (ValueOutcome)def.Steps.FindById(0).Outcomes[0];
        seqOutcome.NextStep.ShouldBe(1);
        seqOutcome.GetValue(null!).ShouldBeNull(); // No Value lambda = sequential

        // If → True Branch (outcome = "true")
        var branchOutcome = (ValueOutcome)def.Steps.FindById(1).Outcomes[0];
        branchOutcome.NextStep.ShouldBe(2);
        branchOutcome.GetValue(null!).ShouldBe("true");
    }

    [Fact]
    public async Task ExecuteAsync_BranchConvergence_BothBranchesPointToSharedStep()
    {
        StepConfiguration ifStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("If");
        StepConfiguration trueStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("True Branch");
        StepConfiguration falseStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("False Branch");
        StepConfiguration sharedEnd = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Shared End");

        var automation = new AutomationBuilder()
            .AddStep(ifStep)
            .AddStep(trueStep)
            .AddStep(falseStep)
            .AddStep(sharedEnd)
            .WithTriggerConnection(ifStep.Id)
            .WithConnection(ifStep.Id, trueStep.Id, "true")
            .WithConnection(ifStep.Id, falseStep.Id, "false")
            .WithConnection(trueStep.Id, sharedEnd.Id)
            .WithConnection(falseStep.Id, sharedEnd.Id)
            .Build();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        var def = _registeredDefinitions[0];
        def.Steps.Count.ShouldBe(4);

        def.Steps.FindById(0).Name.ShouldBe("If");
        def.Steps.FindById(3).Name.ShouldBe("Shared End");

        var ifOutcomes = def.Steps.FindById(0).Outcomes;
        ifOutcomes.Count.ShouldBe(2);
        ifOutcomes.Cast<ValueOutcome>().Select(o => o.GetValue(null!)).ShouldBe(["true", "false"], ignoreOrder: true);

        var trueStepIndex = def.Steps.FindById(0).Outcomes.Cast<ValueOutcome>()
            .First(o => (string)o.GetValue(null!)! == "true").NextStep;
        var falseStepIndex = def.Steps.FindById(0).Outcomes.Cast<ValueOutcome>()
            .First(o => (string)o.GetValue(null!)! == "false").NextStep;

        var trueStepOutcomes = def.Steps.FindById(trueStepIndex).Outcomes;
        trueStepOutcomes.Count.ShouldBe(1);
        ((ValueOutcome)trueStepOutcomes[0]).NextStep.ShouldBe(3);

        var falseStepOutcomes = def.Steps.FindById(falseStepIndex).Outcomes;
        falseStepOutcomes.Count.ShouldBe(1);
        ((ValueOutcome)falseStepOutcomes[0]).NextStep.ShouldBe(3);

        def.Steps.FindById(3).Outcomes.Count.ShouldBe(0);
    }

    [Fact]
    public async Task ExecuteAsync_BranchConvergence_TopologicalOrder_ConvergenceStepIsLast()
    {
        StepConfiguration ifStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("If");
        StepConfiguration trueStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("True Branch");
        StepConfiguration falseStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("False Branch");
        StepConfiguration sharedEnd = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Shared End");

        var automation = new AutomationBuilder()
            .AddStep(sharedEnd)   // Deliberately add convergence step first
            .AddStep(falseStep)
            .AddStep(ifStep)
            .AddStep(trueStep)
            .WithTriggerConnection(ifStep.Id)
            .WithConnection(ifStep.Id, trueStep.Id, "true")
            .WithConnection(ifStep.Id, falseStep.Id, "false")
            .WithConnection(trueStep.Id, sharedEnd.Id)
            .WithConnection(falseStep.Id, sharedEnd.Id)
            .Build();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        var def = _registeredDefinitions[0];
        def.Steps.FindById(0).Name.ShouldBe("If");
        def.Steps.FindById(3).Name.ShouldBe("Shared End");
    }

    [Fact]
    public async Task ExecuteAsync_BranchConvergence_WithTailSteps_WiresDiamondThenSequential()
    {
        StepConfiguration ifStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("If");
        StepConfiguration trueStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("True Branch");
        StepConfiguration falseStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("False Branch");
        StepConfiguration sharedMerge = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Shared Merge");
        StepConfiguration finalStep = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Final Step");

        var automation = new AutomationBuilder()
            .AddStep(ifStep)
            .AddStep(trueStep)
            .AddStep(falseStep)
            .AddStep(sharedMerge)
            .AddStep(finalStep)
            .WithTriggerConnection(ifStep.Id)
            .WithConnection(ifStep.Id, trueStep.Id, "true")
            .WithConnection(ifStep.Id, falseStep.Id, "false")
            .WithConnection(trueStep.Id, sharedMerge.Id)
            .WithConnection(falseStep.Id, sharedMerge.Id)
            .WithConnection(sharedMerge.Id, finalStep.Id)
            .Build();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        var def = _registeredDefinitions[0];
        def.Steps.Count.ShouldBe(5);

        var mergeIndex = Enumerable.Range(0, 5)
            .First(i => def.Steps.FindById(i).Name == "Shared Merge");
        var finalIndex = Enumerable.Range(0, 5)
            .First(i => def.Steps.FindById(i).Name == "Final Step");

        var mergeOutcomes = def.Steps.FindById(mergeIndex).Outcomes;
        mergeOutcomes.Count.ShouldBe(1);
        ((ValueOutcome)mergeOutcomes[0]).NextStep.ShouldBe(finalIndex);

        def.Steps.FindById(finalIndex).Outcomes.Count.ShouldBe(0);
    }

    [Fact]
    public async Task ExecuteAsync_NoConnections_FallsBackToSequential()
    {
        StepConfiguration stepA = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step A");
        StepConfiguration stepB = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step B");

        var automation = new AutomationBuilder()
            .AddStep(stepA)
            .AddStep(stepB)
            .Build();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        var def = _registeredDefinitions[0];
        def.Steps.FindById(0).Outcomes.Count.ShouldBe(1);
        ((ValueOutcome)def.Steps.FindById(0).Outcomes[0]).NextStep.ShouldBe(1);
        ((ValueOutcome)def.Steps.FindById(0).Outcomes[0]).GetValue(null!).ShouldBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterPasses_StartsWorkflowAsNormal()
    {
        StepConfiguration step = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step");
        var filter = MakeEqualsFilter("${ trigger.country }", "DK");

        var automation = new AutomationBuilder()
            .AddStep(step)
            .WithConnection(Guid.Empty, step.Id, outcome: null, filter: filter)
            .Build();

        var triggerData = new Dictionary<string, object?> { ["country"] = "DK" };
        await _executor.ExecuteAsync(automation, "user", null, triggerData, CancellationToken.None);

        _workflowHost.Verify(h => h.StartWorkflow(
            It.IsAny<string>(),
            It.IsAny<AutomationWorkflowData>(),
            It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterFails_SkipsWorkflowAndCompletesRun()
    {
        StepConfiguration step = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step");
        var filter = MakeEqualsFilter("${ trigger.country }", "DK");

        var automation = new AutomationBuilder()
            .AddStep(step)
            .WithConnection(Guid.Empty, step.Id, outcome: null, filter: filter)
            .Build();

        AutomationRun? savedRun = null;
        _runRepo.Setup(r => r.SaveAsync(It.IsAny<AutomationRun>(), It.IsAny<CancellationToken>()))
            .Callback<AutomationRun, CancellationToken>((r, _) => savedRun = r)
            .ReturnsAsync((AutomationRun r, CancellationToken _) => r);

        var triggerData = new Dictionary<string, object?> { ["country"] = "SE" };
        await _executor.ExecuteAsync(automation, "user", null, triggerData, CancellationToken.None);

        // Workflow must NOT have been started.
        _workflowHost.Verify(h => h.StartWorkflow(
            It.IsAny<string>(),
            It.IsAny<AutomationWorkflowData>(),
            It.IsAny<string>()), Times.Never);

        // Run record must have been finalised as Completed (no work to do).
        savedRun.ShouldNotBeNull();
        savedRun.Status.ShouldBe(AutomationRunStatus.Completed);
        savedRun.CompletedUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterWithUnknownBindingFilter_DoesNotStartTheWorkflow()
    {
        var automation = CreateAutomationWithTriggerEdgeFilter("${ trigger.country | lowercse }", "dk");

        await _executor.ExecuteAsync(automation, "user", null, new Dictionary<string, object?> { ["country"] = "DK" }, CancellationToken.None);

        _workflowHost.Verify(h => h.StartWorkflow(
            It.IsAny<string>(),
            It.IsAny<AutomationWorkflowData>(),
            It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterWithUnknownBindingFilter_FailsTheRun()
    {
        var automation = CreateAutomationWithTriggerEdgeFilter("${ trigger.country | lowercse }", "dk");
        var saved = CaptureSavedRuns();

        await _executor.ExecuteAsync(automation, "user", null, new Dictionary<string, object?> { ["country"] = "DK" }, CancellationToken.None);

        saved[^1].Status.ShouldBe(AutomationRunStatus.Failed);
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterWithUnknownBindingFilter_RecordsAnErrorNamingTheFilter()
    {
        var automation = CreateAutomationWithTriggerEdgeFilter("${ trigger.country | lowercse }", "dk");
        var saved = CaptureSavedRuns();

        await _executor.ExecuteAsync(automation, "user", null, new Dictionary<string, object?> { ["country"] = "DK" }, CancellationToken.None);

        saved[^1].Error.ShouldBe("The filter on the connection from the trigger to 'Step' uses the binding filter 'lowercse', which does not exist.");
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterWithUnknownBindingFilter_PublishesRunCompleted()
    {
        // Failure alerts and the circuit breaker both listen for this notification, so a run that
        // fails before its workflow starts must still raise it.
        var automation = CreateAutomationWithTriggerEdgeFilter("${ trigger.country | lowercse }", "dk");

        await _executor.ExecuteAsync(automation, "user", null, new Dictionary<string, object?> { ["country"] = "DK" }, CancellationToken.None);

        _eventAggregator.Verify(p => p.PublishAsync(
            It.Is<AutomationRunCompletedNotification>(n => n.Run.Status == AutomationRunStatus.Failed),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterThrows_FailsTheRunWithAnErrorNamingTheConnection()
    {
        var automation = CreateAutomationWithTriggerEdges(Explode);
        var saved = CaptureSavedRuns();

        var runId = await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        saved[^1].Id.ShouldBe(runId);
        saved[^1].Status.ShouldBe(AutomationRunStatus.Failed);
        saved[^1].Error.ShouldBe("The filter on the connection to 'Step 1' (step1) failed: boom");
        saved[^1].CompletedUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterThrows_DoesNotStartTheWorkflow()
    {
        var automation = CreateAutomationWithTriggerEdges(Explode);

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        VerifyWorkflowStarted(Times.Never());
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterThrows_PublishesRunCompletedOnce()
    {
        var automation = CreateAutomationWithTriggerEdges(Explode);

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        _eventAggregator.Verify(
            p => p.PublishAsync(
                It.Is<AutomationRunCompletedNotification>(n => n.Run.Status == AutomationRunStatus.Failed),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterThrows_LogsTheFiltersException()
    {
        // The run's error is only the message; the log is where the stack trace is found.
        var automation = CreateAutomationWithTriggerEdges(Explode);

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        _logger.Verify(
            l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.Is<Exception>(ex => ex.InnerException is InvalidOperationException),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterThrows_StepIsMissing_NamesItsId()
    {
        var missing = Guid.NewGuid();
        var automation = new AutomationBuilder()
            .AddStep(new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step").Build())
            .WithConnection(Guid.Empty, missing, outcome: null, filter: MakeEqualsFilter(Explode, "dk"))
            .Build();
        var saved = CaptureSavedRuns();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        saved[^1].Error.ShouldBe($"The filter on the connection to '{missing}' failed: boom");
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterThrows_LaterEdgeWouldPass_StillFailsTheRun()
    {
        var automation = CreateAutomationWithTriggerEdges(Explode, "dk");
        var saved = CaptureSavedRuns();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        saved[^1].Status.ShouldBe(AutomationRunStatus.Failed);
    }

    [Fact]
    public async Task ExecuteAsync_EarlierTriggerEdgePasses_DoesNotCheckALaterFilterThatThrows()
    {
        var automation = CreateAutomationWithTriggerEdges("dk", Explode);

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        VerifyWorkflowStarted(Times.Once());
    }

    [Fact]
    public async Task ExecuteAsync_CancelledDuringTheTriggerEdgeFilter_LetsTheCancellationThrough()
    {
        using var cancellation = new CancellationTokenSource();
        _explode
            .Setup(f => f.Apply(It.IsAny<object?>(), It.IsAny<string[]>()))
            .Callback(cancellation.Cancel)
            .Throws(() => new OperationCanceledException(cancellation.Token));
        var automation = CreateAutomationWithTriggerEdges(Explode);

        await Should.ThrowAsync<OperationCanceledException>(
            () => _executor.ExecuteAsync(automation, "user", null, null, cancellation.Token));
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterTimesOutByItself_FailsTheRun()
    {
        // Nobody cancelled the run: the filter's own call did, which is the filter failing.
        ExplodeWith(new TaskCanceledException("timed out"));
        var automation = CreateAutomationWithTriggerEdges(Explode);
        var saved = CaptureSavedRuns();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        saved[^1].Error.ShouldBe("The filter on the connection to 'Step 1' (step1) failed: timed out");
    }

    [Fact]
    public async Task ExecuteAsync_StepConnectionFilterWithUnknownBindingFilter_DoesNotStartTheWorkflow()
    {
        // A filter between two steps runs after the source step has completed, where WorkflowCore
        // can't fail the run, so it is checked before the workflow starts.
        var automation = CreateAutomationWithStepConnectionFilter("${ trigger.country | lowercse }");

        await _executor.ExecuteAsync(automation, "user", null, new Dictionary<string, object?> { ["country"] = "DK" }, CancellationToken.None);

        _workflowHost.Verify(h => h.StartWorkflow(
            It.IsAny<string>(),
            It.IsAny<AutomationWorkflowData>(),
            It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_StepConnectionFilterWithUnknownBindingFilter_RecordsAnErrorNamingTheConnectionAndFilter()
    {
        var automation = CreateAutomationWithStepConnectionFilter("${ trigger.country | lowercse }");
        var saved = CaptureSavedRuns();

        await _executor.ExecuteAsync(automation, "user", null, new Dictionary<string, object?> { ["country"] = "DK" }, CancellationToken.None);

        saved[^1].Error.ShouldBe("The filter on the connection from 'First' to 'Second' uses the binding filter 'lowercse', which does not exist.");
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeSkipsTheRun_UnknownFilterDownstream_StaysAQuietSkip()
    {
        // A run the trigger-edge filter skips never reaches the downstream connection, so it must
        // not turn into a failure alert on every trigger fire.
        StepConfiguration first = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("First");
        StepConfiguration second = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Second");
        var automation = new AutomationBuilder()
            .AddStep(first)
            .AddStep(second)
            .WithConnection(Guid.Empty, first.Id, outcome: null, filter: MakeEqualsFilter("${ trigger.country }", "DK"))
            .WithConnection(first.Id, second.Id, outcome: null, filter: MakeEqualsFilter("${ trigger.country | lowercse }", "dk"))
            .Build();
        var saved = CaptureSavedRuns();

        await _executor.ExecuteAsync(automation, "user", null, new Dictionary<string, object?> { ["country"] = "SE" }, CancellationToken.None);

        saved[^1].Status.ShouldBe(AutomationRunStatus.Completed);
    }

    [Fact]
    public async Task ExecuteAsync_StepConnectionFilterWithKnownBindingFilter_StartsTheWorkflow()
    {
        var automation = CreateAutomationWithStepConnectionFilter("${ trigger.country | lowercase }");

        await _executor.ExecuteAsync(automation, "user", null, new Dictionary<string, object?> { ["country"] = "DK" }, CancellationToken.None);

        _workflowHost.Verify(h => h.StartWorkflow(
            It.IsAny<string>(),
            It.IsAny<AutomationWorkflowData>(),
            It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_TriggerEdgeFilterWithKnownBindingFilter_StartsTheWorkflow()
    {
        var automation = CreateAutomationWithTriggerEdgeFilter("${ trigger.country | lowercase }", "dk");

        await _executor.ExecuteAsync(automation, "user", null, new Dictionary<string, object?> { ["country"] = "DK" }, CancellationToken.None);

        _workflowHost.Verify(h => h.StartWorkflow(
            It.IsAny<string>(),
            It.IsAny<AutomationWorkflowData>(),
            It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_LargeTriggerOutput_PutsOnlyAMarkerInTheWorkflowData()
    {
        // The payload must live once on the run record; the workflow data — re-serialized by
        // WorkflowCore on every execution pass — gets only a reference to it.
        _executionOptions.MaxInlineOutputBytes = 64;
        var automation = CreateAutomation("testAction");
        CaptureWorkflowData();
        var savedRuns = CaptureSavedRuns();

        var triggerData = new Dictionary<string, object?> { ["recordFieldsJson"] = new string('x', 512) };
        var runId = await _executor.ExecuteAsync(automation, "user", null, triggerData, CancellationToken.None);

        _capturedWorkflowData.ShouldNotBeNull();
        _capturedWorkflowData.TriggerOutput.ShouldNotContainKey("recordFieldsJson");
        StepOutputReference.TryGetTriggerRunId(_capturedWorkflowData.TriggerOutput, out var referenced).ShouldBeTrue();
        referenced.ShouldBe(runId);

        // ...and the full payload is still persisted on the run, which is what hydration reads.
        savedRuns.ShouldNotBeEmpty();
        savedRuns[0].TriggerData.ShouldNotBeNull();
        savedRuns[0].TriggerData!.ShouldContain("recordFieldsJson");
    }

    [Fact]
    public async Task ExecuteAsync_SmallTriggerOutput_StaysInlineInTheWorkflowData()
    {
        var automation = CreateAutomation("testAction");
        CaptureWorkflowData();

        var triggerData = new Dictionary<string, object?> { ["country"] = "DK" };
        await _executor.ExecuteAsync(automation, "user", null, triggerData, CancellationToken.None);

        _capturedWorkflowData.ShouldNotBeNull();
        _capturedWorkflowData.TriggerOutput["country"].ShouldBe("DK");
        StepOutputReference.TryGetTriggerRunId(_capturedWorkflowData.TriggerOutput, out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_NoTriggerOutput_LeavesWorkflowDataTriggerOutputEmpty()
    {
        var automation = CreateAutomation("testAction");
        CaptureWorkflowData();

        await _executor.ExecuteAsync(automation, "user", null, null, CancellationToken.None);

        _capturedWorkflowData.ShouldNotBeNull();
        _capturedWorkflowData.TriggerOutput.ShouldBeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_LargeTriggerOutput_TriggerEdgeFilterStillEvaluatesAgainstThePayload()
    {
        // The filter is evaluated before the marker swap, against the in-memory payload, so an
        // oversized trigger output must not turn a passing trigger-edge filter into a skipped run.
        _executionOptions.MaxInlineOutputBytes = 64;
        StepConfiguration step = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step");
        var filter = MakeEqualsFilter("${ trigger.country }", "DK");

        var automation = new AutomationBuilder()
            .AddStep(step)
            .WithConnection(Guid.Empty, step.Id, outcome: null, filter: filter)
            .Build();

        CaptureWorkflowData();

        var triggerData = new Dictionary<string, object?>
        {
            ["country"] = "DK",
            ["recordFieldsJson"] = new string('x', 512),
        };
        await _executor.ExecuteAsync(automation, "user", null, triggerData, CancellationToken.None);

        _workflowHost.Verify(h => h.StartWorkflow(
            It.IsAny<string>(),
            It.IsAny<AutomationWorkflowData>(),
            It.IsAny<string>()), Times.Once);

        // The run started, and what reached WorkflowCore is the marker rather than the payload.
        _capturedWorkflowData.ShouldNotBeNull();
        StepOutputReference.TryGetTriggerRunId(_capturedWorkflowData.TriggerOutput, out _).ShouldBeTrue();
    }

    private void CaptureWorkflowData()
        => _workflowHost.Setup(h => h.StartWorkflow(It.IsAny<string>(), It.IsAny<AutomationWorkflowData>(), It.IsAny<string>()))
            .ReturnsAsync("instance-1")
            .Callback<string, AutomationWorkflowData, string>((_, data, _) => _capturedWorkflowData = data);

    private List<AutomationRun> CaptureSavedRuns()
    {
        var saved = new List<AutomationRun>();
        _runRepo.Setup(r => r.SaveAsync(It.IsAny<AutomationRun>(), It.IsAny<CancellationToken>()))
            .Callback<AutomationRun, CancellationToken>((run, _) => saved.Add(run))
            .ReturnsAsync((AutomationRun run, CancellationToken _) => run);
        return saved;
    }

    private void StartWorkflowThrows(Exception exception)
        => _workflowHost.Setup(h => h.StartWorkflow(It.IsAny<string>(), It.IsAny<AutomationWorkflowData>(), It.IsAny<string>()))
            .ThrowsAsync(exception);

    /// <summary>
    /// Each save with the status the run had then, because every save gets the same run object.
    /// </summary>
    private List<(AutomationRun Run, AutomationRunStatus Status, CancellationToken Token)> CaptureSaves()
    {
        var saves = new List<(AutomationRun Run, AutomationRunStatus Status, CancellationToken Token)>();
        _runRepo.Setup(r => r.SaveAsync(It.IsAny<AutomationRun>(), It.IsAny<CancellationToken>()))
            .Callback<AutomationRun, CancellationToken>((run, token) => saves.Add((run, run.Status, token)))
            .ReturnsAsync((AutomationRun run, CancellationToken _) => run);
        return saves;
    }

    /// <summary>One run, saved as Running and then as Failed with the error, and announced as completed.</summary>
    private void AssertFailedRun(
        List<(AutomationRun Run, AutomationRunStatus Status, CancellationToken Token)> saves,
        Guid runId,
        string error)
    {
        saves.Select(s => s.Status).ShouldBe([AutomationRunStatus.Running, AutomationRunStatus.Failed]);
        var run = saves[^1].Run;
        run.Id.ShouldBe(runId);
        run.Status.ShouldBe(AutomationRunStatus.Failed);
        run.Error.ShouldBe(error);
        run.CompletedUtc.ShouldNotBeNull();
        _eventAggregator.Verify(
            e => e.PublishAsync(It.IsAny<AutomationRunCompletedNotification>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private void ExplodeWith(Exception exception)
        => _explode.Setup(f => f.Apply(It.IsAny<object?>(), It.IsAny<string[]>())).Throws(exception);

    private void VerifyWorkflowStarted(Times times)
        => _workflowHost.Verify(
            h => h.StartWorkflow(It.IsAny<string>(), It.IsAny<AutomationWorkflowData>(), It.IsAny<string>()),
            times);

    private static ConditionSet MakeEqualsFilter(string left, string right)
        => new()
        {
            Groups =
            [
                new ConditionGroup
                {
                    Conditions =
                    [
                        new Condition { LeftOperand = left, Operator = ConditionOperator.Equals, RightOperand = right },
                    ],
                },
            ],
        };

    private static Automation CreateAutomationWithTriggerEdgeFilter(string left, string right)
    {
        StepConfiguration step = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Step");
        return new AutomationBuilder()
            .AddStep(step)
            .WithConnection(Guid.Empty, step.Id, outcome: null, filter: MakeEqualsFilter(left, right))
            .Build();
    }

    /// <summary>A step for each value, connected from the trigger with a filter that checks the value is "dk".</summary>
    private static Automation CreateAutomationWithTriggerEdges(params string[] values)
    {
        var builder = new AutomationBuilder();
        for (var i = 1; i <= values.Length; i++)
        {
            StepConfiguration step = new StepConfigurationBuilder()
                .WithActionAlias("testAction").WithName($"Step {i}").WithAlias($"step{i}");
            builder
                .AddStep(step)
                .WithConnection(Guid.Empty, step.Id, outcome: null, filter: MakeEqualsFilter(values[i - 1], "dk"));
        }

        return builder.Build();
    }

    private static Automation CreateAutomationWithStepConnectionFilter(string left)
    {
        StepConfiguration first = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("First");
        StepConfiguration second = new StepConfigurationBuilder().WithActionAlias("testAction").WithName("Second");
        return new AutomationBuilder()
            .AddStep(first)
            .AddStep(second)
            .WithTriggerConnection(first.Id)
            .WithConnection(first.Id, second.Id, outcome: null, filter: MakeEqualsFilter(left, "dk"))
            .Build();
    }

    private static Automation CreateAutomation(string actionAlias) =>
        new AutomationBuilder()
            .AddStep(new StepConfigurationBuilder().WithActionAlias(actionAlias).WithName("Step 1"))
            .Build();

    private static ActionCollection CreateActionCollection(params IAction[] actions)
    {
        IEnumerable<IAction> items = actions;
        return new ActionCollection(() => items);
    }
}
