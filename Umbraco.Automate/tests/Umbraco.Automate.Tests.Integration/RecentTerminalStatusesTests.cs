using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common.Fixtures;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// The circuit breaker's look-back at recent runs, against in-memory SQLite: runs that failed because
/// their server stopped don't count (#798).
/// </summary>
public class RecentTerminalStatusesTests : IDisposable
{
    private readonly EfCoreTestFixture _fixture = new();
    private readonly EFCoreAutomationRunRepository _runs;
    private readonly Guid _automationId = Guid.NewGuid();
    private DateTime _nextStart = DateTime.UtcNow.AddHours(-1);

    public RecentTerminalStatusesTests()
        => _runs = new EFCoreAutomationRunRepository(new TestDbContextFactory(_fixture.CreateContext));

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task GetRecentTerminalStatusesAsync_RunsFailedByRecovery_AreLeftOut()
    {
        await SaveRunAsync(AutomationRunStatus.Completed);
        await SaveRunAsync(AutomationRunStatus.Failed, "The step failed.");
        await SaveRunAsync(AutomationRunStatus.Failed, AutomationRun.InterruptedError);

        (await ReadAsync(windowSize: 10)).ShouldBe([AutomationRunStatus.Failed, AutomationRunStatus.Completed]);
    }

    [Fact]
    public async Task GetRecentTerminalStatusesAsync_RunsFailedByRecovery_DoNotUseUpTheWindow()
    {
        await SaveRunAsync(AutomationRunStatus.Completed);
        await SaveRunAsync(AutomationRunStatus.Failed, "The step failed.");
        await SaveRunAsync(AutomationRunStatus.Failed, AutomationRun.InterruptedError);
        await SaveRunAsync(AutomationRunStatus.Failed, AutomationRun.InterruptedError);

        (await ReadAsync(windowSize: 2)).ShouldBe([AutomationRunStatus.Failed, AutomationRunStatus.Completed]);
    }

    [Fact]
    public async Task GetRecentTerminalStatusesAsync_FailedRunWithoutAnError_StillCounts()
    {
        await SaveRunAsync(AutomationRunStatus.Failed);

        (await ReadAsync(windowSize: 10)).ShouldBe([AutomationRunStatus.Failed]);
    }

    private Task<IReadOnlyList<AutomationRunStatus>> ReadAsync(int windowSize)
        => _runs.GetRecentTerminalStatusesAsync(_automationId, windowSize, DateTime.MinValue);

    /// <summary>Saves a run that started after the ones saved before it.</summary>
    private Task SaveRunAsync(AutomationRunStatus status, string? error = null)
    {
        _nextStart = _nextStart.AddMinutes(1);
        return _runs.SaveAsync(new AutomationRunBuilder()
            .WithAutomationId(_automationId)
            .WithStatus(status)
            .WithStartedUtc(_nextStart)
            .WithError(error)
            .Build());
    }
}
