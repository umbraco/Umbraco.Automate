using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common.Fixtures;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// <see cref="EFCoreAutomationRunRepository.TryUpdateStatusAsync"/> against a real database file, so
/// that competing updates come from separate connections as they do from separate servers.
/// </summary>
public sealed class RunStatusUpdateTests : IDisposable
{
    private readonly SharedSqliteDatabase _database = new(busyTimeoutSeconds: 30);
    private readonly EFCoreAutomationRunRepository _repository;

    public RunStatusUpdateTests()
        => _repository = new EFCoreAutomationRunRepository(new TestDbContextFactory(_database.CreateContext));

    public void Dispose() => _database.Dispose();

    [Theory]
    [InlineData(AutomationRunStatus.Running)]
    [InlineData(AutomationRunStatus.Suspended)]
    public async Task ExpectedStatus_WritesStatusErrorAndCompletion(AutomationRunStatus stored)
    {
        var run = await SaveRunAsync(stored);
        var completedUtc = new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);
        run.Status = AutomationRunStatus.Cancelled;
        run.Error = "Stopped";
        run.CompletedUtc = completedUtc;

        var updated = await _repository.TryUpdateStatusAsync(
            run, [AutomationRunStatus.Running, AutomationRunStatus.Suspended]);

        updated.ShouldBeTrue();
        var saved = (await _repository.GetAsync(run.Id))!;
        saved.Status.ShouldBe(AutomationRunStatus.Cancelled);
        saved.Error.ShouldBe("Stopped");
        saved.CompletedUtc.ShouldBe(completedUtc);
    }

    [Fact]
    public async Task NoError_ClearsTheStoredOne()
    {
        var run = await SaveRunAsync(AutomationRunStatus.Suspended, error: "The step failed");
        run.Status = AutomationRunStatus.Running;
        run.Error = null;

        await _repository.TryUpdateStatusAsync(run, [AutomationRunStatus.Suspended]);

        (await _repository.GetAsync(run.Id))!.Error.ShouldBeNull();
    }

    [Fact]
    public async Task AnotherStatus_WritesNothing()
    {
        var run = await SaveRunAsync(AutomationRunStatus.Completed);
        run.Status = AutomationRunStatus.Running;
        run.Error = "Stale";

        var updated = await _repository.TryUpdateStatusAsync(run, [AutomationRunStatus.Suspended]);

        updated.ShouldBeFalse();
        var saved = (await _repository.GetAsync(run.Id))!;
        saved.Status.ShouldBe(AutomationRunStatus.Completed);
        saved.Error.ShouldBeNull();
    }

    [Fact]
    public async Task UnknownRun_ReturnsFalse()
        => (await _repository.TryUpdateStatusAsync(
            new AutomationRunBuilder().WithStatus(AutomationRunStatus.Running).Build(),
            [AutomationRunStatus.Suspended])).ShouldBeFalse();

    [Fact]
    public async Task ManyAtOnce_OnlyOneWins()
    {
        var run = await SaveRunAsync(AutomationRunStatus.Suspended);
        run.Status = AutomationRunStatus.Running;

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(
            () => _repository.TryUpdateStatusAsync(run, [AutomationRunStatus.Suspended]))));

        results.Count(won => won).ShouldBe(1);
    }

    private async Task<AutomationRun> SaveRunAsync(AutomationRunStatus status, string? error = null)
        => await _repository.SaveAsync(new AutomationRunBuilder().WithStatus(status).WithError(error).Build());
}
