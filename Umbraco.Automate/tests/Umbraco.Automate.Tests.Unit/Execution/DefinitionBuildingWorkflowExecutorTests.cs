using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Unit.Execution;

public class DefinitionBuildingWorkflowExecutorTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SlowLoad = TimeSpan.FromSeconds(40);

    private readonly Mock<IWorkflowExecutor> _inner = new();
    private readonly Mock<IWorkflowRegistry> _registry = new();
    private readonly Mock<IWorkflowCompiler> _compiler = new();
    private readonly Mock<IAutomationService> _automationService = new();
    private readonly Mock<ILogger<DefinitionBuildingWorkflowExecutor>> _logger = new();
    private readonly ManualTimeProvider _time = new();
    private readonly ExecutionOptions _options = new();
    private readonly WorkflowExecutorResult _innerResult = new();
    private readonly Automation _automation = new AutomationBuilder().WithManualTrigger().Build();

    public DefinitionBuildingWorkflowExecutorTests()
    {
        _inner.Setup(i => i.Execute(It.IsAny<WorkflowInstance>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_innerResult);
        _compiler.Setup(c => c.Compile(It.IsAny<Automation>(), It.IsAny<string>()))
            .Returns((Automation a, string id) => new WorkflowDefinition { Id = id, Version = a.Version });
        SetupAutomation(_automation);
    }

    [Fact]
    public async Task Execute_KnownDefinition_GoesStraightToTheEngine()
    {
        var instance = Instance();
        _registry.Setup(r => r.IsRegistered(instance.WorkflowDefinitionId, instance.Version)).Returns(true);
        var serviceProvider = new Mock<IServiceProvider>(MockBehavior.Strict);

        var result = await CreateExecutor(serviceProvider.Object).Execute(instance);

        result.ShouldBeSameAs(_innerResult);
        serviceProvider.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task Execute_UnknownDefinition_RegistersItAndRuns()
    {
        var instance = Instance();

        var result = await CreateExecutor().Execute(instance);

        result.ShouldBeSameAs(_innerResult);
        _registry.Verify(r => r.RegisterWorkflow(It.IsAny<WorkflowDefinition>()), Times.Once);
    }

    [Fact]
    public async Task Execute_AutomationDeleted_TerminatesTheInstance()
    {
        SetupAutomation(null);
        var instance = Instance();

        var result = await CreateExecutor().Execute(instance);

        result.ShouldNotBeNull();
        instance.Status.ShouldBe(WorkflowStatus.Terminated);
        instance.CompleteTime.ShouldBe(_time.GetUtcNow().UtcDateTime);
        VerifyInnerNeverRan();
    }

    [Fact]
    public async Task Execute_VersionGone_PostponesWithoutBuildingAnything()
    {
        var instance = Instance(version: _automation.Version + 1);

        await CreateExecutor().Execute(instance);

        VerifyPostponed(instance, Interval);
        _compiler.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Execute_CompileThrows_PostponesTheInstance()
    {
        _compiler.Setup(c => c.Compile(It.IsAny<Automation>(), It.IsAny<string>()))
            .Throws(new InvalidOperationException("Broken."));
        var instance = Instance();

        await CreateExecutor().Execute(instance);

        VerifyPostponed(instance, Interval);
    }

    [Fact]
    public async Task Execute_CannotBeBuilt_TriesOnceAndWarnsOncePerIntervalForTheWholeDefinition()
    {
        _compiler.Setup(c => c.Compile(It.IsAny<Automation>(), It.IsAny<string>()))
            .Throws(new InvalidOperationException("Broken."));
        var executor = CreateExecutor();
        await executor.Execute(Instance());
        _time.Advance(Interval - TimeSpan.FromSeconds(1));
        var other = Instance();

        await executor.Execute(other);

        VerifyPostponed(other, Interval);
        _compiler.Verify(c => c.Compile(It.IsAny<Automation>(), It.IsAny<string>()), Times.Once);
        VerifyLogged(LogLevel.Warning, Times.Once());
    }

    [Fact]
    public async Task Execute_CannotBeBuilt_TriesAndWarnsAgainAfterTheInterval()
    {
        _compiler.Setup(c => c.Compile(It.IsAny<Automation>(), It.IsAny<string>()))
            .Throws(new InvalidOperationException("Broken."));
        var executor = CreateExecutor();
        await executor.Execute(Instance());
        _time.Advance(Interval);

        await executor.Execute(Instance());

        _compiler.Verify(c => c.Compile(It.IsAny<Automation>(), It.IsAny<string>()), Times.Exactly(2));
        VerifyLogged(LogLevel.Warning, Times.Exactly(2));
    }

    [Fact]
    public async Task Execute_CannotBeBuiltForTwoInstancesAtOnce_WarnsOnce()
    {
        var load = new TaskCompletionSource<Automation?>();
        _automationService.Setup(s => s.GetAutomationVersionSnapshotAsync(
                _automation.Id, _automation.Version, It.IsAny<CancellationToken>()))
            .Returns(load.Task);
        _compiler.Setup(c => c.Compile(It.IsAny<Automation>(), It.IsAny<string>()))
            .Throws(new InvalidOperationException("Broken."));
        var executor = CreateExecutor();

        var both = Task.WhenAll(executor.Execute(Instance()), executor.Execute(Instance()));
        load.SetResult(_automation);
        await both;

        VerifyLogged(LogLevel.Warning, Times.Once());
    }

    [Fact]
    public async Task Execute_SlowLoadThatCannotBeBuilt_WaitsAndSkipsFromWhenTheLoadEnded()
    {
        SetupSlowLoad(_automation);
        _compiler.Setup(c => c.Compile(It.IsAny<Automation>(), It.IsAny<string>()))
            .Throws(new InvalidOperationException("Broken."));
        var executor = CreateExecutor();
        var first = Instance();

        await executor.Execute(first);

        VerifyPostponed(first, Interval);
        await executor.Execute(Instance());
        _compiler.Verify(c => c.Compile(It.IsAny<Automation>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task Execute_SlowLoadThatThrows_WaitsFromWhenItFailed()
    {
        _automationService.Setup(s => s.GetAutomationVersionSnapshotAsync(
                _automation.Id, _automation.Version, It.IsAny<CancellationToken>()))
            .Callback(() => _time.Advance(SlowLoad))
            .ThrowsAsync(new InvalidOperationException("No database."));
        var instance = Instance();

        await CreateExecutor().Execute(instance);

        VerifyPostponed(instance, Interval);
    }

    [Fact]
    public async Task Execute_SlowLoadOfADeletedAutomation_CompletesTheInstanceWhenTheLoadEnded()
    {
        SetupSlowLoad(null);
        var instance = Instance();

        await CreateExecutor().Execute(instance);

        instance.CompleteTime.ShouldBe(_time.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task Execute_LoadingThrows_LogsAnErrorPostponesAndTriesTheNextOneAtOnce()
    {
        _automationService.SetupSequence(s => s.GetAutomationVersionSnapshotAsync(
                _automation.Id, _automation.Version, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("No database."))
            .ReturnsAsync(_automation);
        var executor = CreateExecutor();
        var first = Instance();

        await executor.Execute(first);

        VerifyPostponed(first, Interval);
        VerifyLogged(LogLevel.Error, Times.Once());
        (await executor.Execute(Instance())).ShouldBeSameAs(_innerResult);
    }

    [Fact]
    public async Task Execute_Cancelled_LeavesTheInstanceAsItWas()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        _automationService.Setup(s => s.GetAutomationVersionSnapshotAsync(
                _automation.Id, _automation.Version, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cancellation.Token));
        var instance = Instance();

        var result = await CreateExecutor().Execute(instance, cancellation.Token);

        result.ShouldNotBeNull();
        instance.Status.ShouldBe(WorkflowStatus.Runnable);
        instance.NextExecution.ShouldBe(0L);
        VerifyInnerNeverRan();
        VerifyLogged(LogLevel.Error, Times.Never());
    }

    [Theory]
    [InlineData(30, 5, 30)]
    [InlineData(1, 10, 20)]
    [InlineData(1, 0, 20)]
    public async Task Execute_Postponing_WaitsAtLeastTwoPolls(int retrySeconds, int pollSeconds, int expectedSeconds)
    {
        _options.DefaultRetryInterval = TimeSpan.FromSeconds(retrySeconds);
        _options.PollInterval = TimeSpan.FromSeconds(pollSeconds);
        var instance = Instance(version: _automation.Version + 1);

        await CreateExecutor().Execute(instance);

        VerifyPostponed(instance, TimeSpan.FromSeconds(expectedSeconds));
    }

    private void SetupAutomation(Automation? automation)
    {
        _automationService.Setup(s => s.GetAutomationVersionSnapshotAsync(
                _automation.Id, _automation.Version, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);
        _automationService.Setup(s => s.GetAutomationAsync(_automation.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);
    }

    private void SetupSlowLoad(Automation? automation)
    {
        SetupAutomation(automation);
        _automationService.Setup(s => s.GetAutomationVersionSnapshotAsync(
                _automation.Id, _automation.Version, It.IsAny<CancellationToken>()))
            .Callback(() => _time.Advance(SlowLoad))
            .ReturnsAsync(automation);
    }

    private DefinitionBuildingWorkflowExecutor CreateExecutor(IServiceProvider? serviceProvider = null)
    {
        var registrar = new WorkflowDefinitionRegistrar(
            _registry.Object,
            _compiler.Object,
            _automationService.Object,
            NullLogger<WorkflowDefinitionRegistrar>.Instance);

        return new DefinitionBuildingWorkflowExecutor(
            _inner.Object,
            _registry.Object,
            serviceProvider ?? new ServiceCollection().AddSingleton(registrar).BuildServiceProvider(),
            Options.Create(_options),
            _time,
            new WorkflowEngineShutdown(),
            _logger.Object);
    }

    private WorkflowInstance Instance(int? version = null) => new()
    {
        Id = Guid.NewGuid().ToString(),
        WorkflowDefinitionId = $"automate-{_automation.Id}-v{version ?? _automation.Version}",
        Version = version ?? _automation.Version,
        Status = WorkflowStatus.Runnable,
        NextExecution = 0L,
    };

    private void VerifyPostponed(WorkflowInstance instance, TimeSpan interval)
    {
        instance.Status.ShouldBe(WorkflowStatus.Runnable);
        instance.NextExecution.ShouldBe((_time.GetUtcNow() + interval).UtcTicks);
        VerifyInnerNeverRan();
    }

    private void VerifyInnerNeverRan()
        => _inner.Verify(i => i.Execute(It.IsAny<WorkflowInstance>(), It.IsAny<CancellationToken>()), Times.Never);

    private void VerifyLogged(LogLevel level, Times times)
        => _logger.Verify(
            l => l.Log(
                level,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
