using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Execution;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Unit.Execution;

public class WorkflowHostLifecycleTests
{
    private readonly Mock<IWorkflowHost> _workflowHost = new();
    private readonly Mock<IStuckRunRecovery> _stuckRunRecovery = new();
    private readonly Mock<IPersistenceProvider> _persistence = new();
    private readonly AutomateReadinessSignal _readinessSignal = new();
    private readonly StartupRunTracker _startupRuns = new();
    private readonly WorkflowEngineShutdown _shutdown = new();
    private readonly ApplicationLifetime _applicationLifetime = new(NullLogger<ApplicationLifetime>.Instance);

    [Fact]
    public async Task ExecuteAsync_CompletesWithoutThrowing_WhenStuckRunRecoveryFails()
    {
        FailStuckRunRecovery();

        await Should.NotThrowAsync(RunLifecycleAsync);
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotStartHost_WhenStuckRunRecoveryFails()
    {
        FailStuckRunRecovery();

        await RunLifecycleAsync();

        _workflowHost.Verify(h => h.Start(), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_CompletesWithoutThrowing_WhenDefinitionRecoveryFails()
    {
        FailDefinitionRecovery();

        await Should.NotThrowAsync(RunLifecycleAsync);
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotStartHost_WhenDefinitionRecoveryFails()
    {
        FailDefinitionRecovery();

        await RunLifecycleAsync();

        _workflowHost.Verify(h => h.Start(), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_SignalsEngineStartFailed_WhenRecoveryFails()
    {
        FailStuckRunRecovery();

        await RunLifecycleAsync();

        _readinessSignal.EngineStartFailed.ShouldBeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_StartsHost_WhenRecoverySucceeds()
    {
        // Guards the fixture: without it, the DoesNotStartHost tests would also pass on an early return.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workflowHost.Setup(h => h.Start()).Callback(() => started.TrySetResult());
        using var lifecycle = CreateLifecycle();

        await lifecycle.StartAsync(CancellationToken.None);
        try
        {
            await Should.NotThrowAsync(() => started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await lifecycle.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TracksNewRuns_UntilStuckRunRecoveryHasFinished()
    {
        var runId = Guid.NewGuid();
        var trackedDuringRecovery = false;
        _stuckRunRecovery
            .Setup(r => r.RecoverStuckRunsAsync(It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                _startupRuns.Track(runId);
                trackedDuringRecovery = _startupRuns.IsTracked(runId);
            })
            .Returns(Task.CompletedTask);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workflowHost.Setup(h => h.Start()).Callback(() => started.TrySetResult());
        using var lifecycle = CreateLifecycle();

        await lifecycle.StartAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await lifecycle.StopAsync(CancellationToken.None);

        trackedDuringRecovery.ShouldBeTrue();
        _startupRuns.IsTracked(runId).ShouldBeFalse();
        var laterRunId = Guid.NewGuid();
        _startupRuns.Track(laterRunId);
        _startupRuns.IsTracked(laterRunId).ShouldBeFalse();
    }

    // The host stops its services one after another, so this one's turn can come long after shutdown began.
    [Fact]
    public async Task ApplicationStopping_StopsHost_BeforeTheServiceIsAskedToStop()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workflowHost.Setup(h => h.Start()).Callback(() => started.TrySetResult());
        using var lifecycle = CreateLifecycle();
        await lifecycle.StartAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        _applicationLifetime.StopApplication();
        await lifecycle.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        _shutdown.HasBegun.ShouldBeTrue();
        _workflowHost.Verify(h => h.Stop(), Times.Once);
    }

    private void FailStuckRunRecovery()
        => _stuckRunRecovery
            .Setup(r => r.RecoverStuckRunsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated recovery failure"));

    private void FailDefinitionRecovery()
#pragma warning disable CS0612 // WorkflowDefinitionRecovery calls this obsolete overload, so the failure must come from it
        => _persistence
            .Setup(p => p.GetWorkflowInstances(
                It.IsAny<WorkflowStatus?>(),
                It.IsAny<string>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<int>(),
                It.IsAny<int>()))
            .ThrowsAsync(new InvalidOperationException("Simulated recovery failure"));
#pragma warning restore CS0612

    private async Task RunLifecycleAsync()
    {
        using var lifecycle = CreateLifecycle();

        await lifecycle.StartAsync(CancellationToken.None);
        await lifecycle.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private WorkflowHostLifecycle CreateLifecycle()
    {
        _readinessSignal.Signal();

        var definitionRecovery = new WorkflowDefinitionRecovery(
            _persistence.Object,
            Mock.Of<IWorkflowRegistry>(),
            new WorkflowDefinitionRegistrar(
                Mock.Of<IWorkflowRegistry>(),
                Mock.Of<IWorkflowCompiler>(),
                Mock.Of<IAutomationService>(),
                NullLogger<WorkflowDefinitionRegistrar>.Instance),
            NullLogger<WorkflowDefinitionRecovery>.Instance);

        var lockProvider = new WorkflowLockProvider(
            Mock.Of<IWorkflowLockStore>(),
            Mock.Of<IWorkflowNodeHeartbeatStore>(),
            Mock.Of<IExecutionNodeEligibility>(),
            Options.Create(new WorkflowLockOptions()),
            TimeProvider.System,
            _shutdown,
            NullLogger<WorkflowLockProvider>.Instance);

        return new WorkflowHostLifecycle(
            _workflowHost.Object,
            _stuckRunRecovery.Object,
            _startupRuns,
            definitionRecovery,
            _readinessSignal,
            _shutdown,
            lockProvider,
            _applicationLifetime,
            NullLogger<WorkflowHostLifecycle>.Instance);
    }
}
