using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Runs;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Runtime;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Which nodes <see cref="AbandonedRunCleanupBackgroundJob"/> runs the cleanup on.
/// </summary>
public class AbandonedRunCleanupBackgroundJobTests
{
    private readonly FakeCleanup _cleanup = new();
    private readonly RecordingLogger _logger = new();

    [Theory]
    [InlineData(ServerRole.Single)]
    [InlineData(ServerRole.SchedulingPublisher)]
    public async Task PerformExecuteAsync_OnAnEligibleNode_RunsTheCleanup(ServerRole role)
    {
        await CreateJob(role: role).PerformExecuteAsync(CancellationToken.None);

        _cleanup.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData(RuntimeLevel.Run, ServerRole.Subscriber, true)]
    [InlineData(RuntimeLevel.Run, ServerRole.Unknown, true)]
    [InlineData(RuntimeLevel.Run, ServerRole.Single, false)]
    [InlineData(RuntimeLevel.Upgrade, ServerRole.Single, true)]
    public async Task PerformExecuteAsync_OnAnIneligibleNode_DoesNothing(
        RuntimeLevel level, ServerRole role, bool isMainDom)
    {
        await CreateJob(level, role, isMainDom).PerformExecuteAsync(CancellationToken.None);

        _cleanup.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task PerformExecuteAsync_CleanupThrows_DoesNotThrow()
    {
        _cleanup.Failure = new InvalidOperationException("The database went away.");

        await CreateJob().PerformExecuteAsync(CancellationToken.None);

        _cleanup.Calls.ShouldBe(1);
        _logger.Levels.ShouldContain(LogLevel.Error);
    }

    [Fact]
    public async Task PerformExecuteAsync_PassesItsTokenToTheCleanup()
    {
        using var cancellation = new CancellationTokenSource();

        await CreateJob().PerformExecuteAsync(cancellation.Token);

        _cleanup.Token.ShouldBe(cancellation.Token);
    }

    [Fact]
    public async Task PerformExecuteAsync_CancelledByShutdown_LogsNoError()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        _cleanup.Failure = new OperationCanceledException(cancellation.Token);

        await Should.ThrowAsync<OperationCanceledException>(() => CreateJob().PerformExecuteAsync(cancellation.Token));

        _logger.Levels.ShouldNotContain(LogLevel.Error);
    }

    private AbandonedRunCleanupBackgroundJob CreateJob(
        RuntimeLevel level = RuntimeLevel.Run, ServerRole role = ServerRole.Single, bool isMainDom = true) => new(
        _cleanup,
        Mock.Of<IRuntimeState>(r => r.Level == level),
        Mock.Of<IServerRoleAccessor>(s => s.CurrentServerRole == role),
        Mock.Of<IMainDom>(m => m.IsMainDom == isMainDom),
        _logger);

    private sealed class RecordingLogger : ILogger<AbandonedRunCleanupBackgroundJob>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }

    private sealed class FakeCleanup : IAbandonedRunCleanup
    {
        public int Calls { get; private set; }

        public Exception? Failure { get; set; }

        public CancellationToken Token { get; private set; }

        public Task CleanupAbandonedRunsAsync(CancellationToken cancellationToken)
        {
            Calls++;
            Token = cancellationToken;
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }
    }
}
