using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Runs;
using Umbraco.Cms.Core.DependencyInjection;

namespace Umbraco.Automate.Tests.Unit.Runs;

/// <summary>
/// Covers the default interface implementation of
/// <see cref="IAutomationRunService.GetUnfinishedRunVersionReferencesAsync"/>, which keeps implementations
/// written before that member existed compiling and working. The default resolves its dependency
/// through the process-wide <see cref="StaticServiceProvider"/>, so this test swaps it and runs in
/// a non-parallel collection.
/// </summary>
[Collection(StaticServiceProviderCollection.Name)]
public sealed class AutomationRunServiceDefaultImplementationTests : IDisposable
{
    private readonly Mock<IAutomationRunRepository> _runRepo = new();
    private readonly IServiceProvider? _originalServiceProvider;
    private readonly IAutomationRunService _service = new LegacyAutomationRunService();

    public AutomationRunServiceDefaultImplementationTests()
    {
        _originalServiceProvider = StaticServiceProvider.Instance;

        var services = new ServiceCollection();
        services.AddSingleton(_runRepo.Object);
        StaticServiceProvider.Instance = services.BuildServiceProvider();
    }

    public void Dispose() => StaticServiceProvider.Instance = _originalServiceProvider!;

    [Fact]
    public async Task GetUnfinishedRunVersionReferences_Default_AsksTheRepositoryForUnfinishedRuns()
    {
        var automationId = Guid.NewGuid();
        _runRepo
            .Setup(r => r.GetRunVersionReferencesByStatusAsync(
                It.Is<IReadOnlyCollection<AutomationRunStatus>>(s => s.SequenceEqual(new[]
                {
                    AutomationRunStatus.Pending, AutomationRunStatus.Running, AutomationRunStatus.Suspended,
                })),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([(automationId, 4)]);

        var references = await _service.GetUnfinishedRunVersionReferencesAsync();

        references.ShouldBe([(automationId, 4)]);
    }

    /// <summary>
    /// An implementation written against the interface before the member under test was added, which is
    /// left to the default. The rest are never called.
    /// </summary>
    private sealed class LegacyAutomationRunService : IAutomationRunService
    {
        public Task<AutomationRun?> GetRunAsync(Guid id, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<StepRunData?> GetStepRunDataAsync(
            Guid runId, Guid stepRunId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<RunTriggerData?> GetTriggerDataAsync(Guid runId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<(IEnumerable<AutomationRun> Items, int Total)> GetRunsByAutomationPagedAsync(
            Guid automationId, int skip = 0, int take = 100, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<(IReadOnlyList<AutomationRunListItem> Items, int Total)> GetRunsPagedAsync(
            IReadOnlySet<Guid>? workspaceIds, int skip = 0, int take = 100, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<AutomationRunStatus?> GetPreviousTerminalRunStatusAsync(
            Guid automationId, Guid currentRunId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<AutomationRunStatus>> GetRecentTerminalStatusesAsync(
            Guid automationId, int windowSize, DateTime since, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<(AutomationRun Run, StepRun StepRun)>> GetStepRunsByStatusAsync(
            string actionAlias, StepRunStatus status, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<RunSummary> GetRunSummaryAsync(
            IReadOnlySet<Guid>? workspaceIds = null, DateTime? from = null, DateTime? to = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<AutomationRunCount>> GetRunCountsByAutomationAsync(
            IReadOnlySet<Guid>? workspaceIds = null, DateTime? from = null, DateTime? to = null, int take = 10, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<RunLifecycleResult> SuspendRunAsync(Guid runId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<RunLifecycleResult> ResumeRunAsync(Guid runId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<RunLifecycleResult> TerminateRunAsync(Guid runId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}

/// <summary>
/// Serialises tests that replace the process-wide <see cref="StaticServiceProvider"/>.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StaticServiceProviderCollection
{
    public const string Name = "StaticServiceProvider";
}
