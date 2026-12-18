using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Persistence.Outbox;
using Umbraco.Automate.Tests.Common.Fixtures;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Runtime;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Integration tests for <see cref="OutboxCleanupBackgroundJob"/> against <see cref="EFCoreOutboxStore"/>
/// on in-memory SQLite: completed and dead-lettered messages are removed once they pass their retention.
/// </summary>
public class OutboxCleanupBackgroundJobTests : IDisposable
{
    private const string Topic = "test.topic";

    private readonly EfCoreTestFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task PerformExecuteAsync_RemovesOnlyMessagesPastTheirRetention()
    {
        var now = DateTime.UtcNow;
        await SeedAsync(
            Message("old-dead-lettered", MessageStatus.DeadLettered, now.AddDays(-10)),
            Message("recent-dead-lettered", MessageStatus.DeadLettered, now.AddHours(-1)),
            Message("old-completed", MessageStatus.Completed, now.AddDays(-2)),
            Message("recent-completed", MessageStatus.Completed, now.AddHours(-1)),
            Message("old-failed", MessageStatus.Failed, now.AddDays(-10)));

        await CreateJob(new OutboxOptions()).PerformExecuteAsync(CancellationToken.None);

        (await RemainingKeysAsync()).ShouldBe(["old-failed", "recent-completed", "recent-dead-lettered"]);
    }

    [Fact]
    public async Task PerformExecuteAsync_KeepsAnOldMessageThatWasDeadLetteredRecently()
    {
        // Created long ago (an outage, a backlog), but only just dead-lettered: its retention
        // runs from the last attempt, so there is still time to look at it.
        await SeedAsync(Message("old-but-just-dead-lettered", MessageStatus.Pending, DateTime.UtcNow.AddDays(-10)));
        var store = CreateStore(new OutboxOptions());
        var claimed = await store.ClaimNextAsync([Topic], "node-1", CancellationToken.None);
        await store.MarkDeadLetteredAsync(claimed!.Id, "boom", CancellationToken.None);

        await CreateJob(new OutboxOptions()).PerformExecuteAsync(CancellationToken.None);

        (await RemainingKeysAsync()).ShouldBe(["old-but-just-dead-lettered"]);
    }

    [Fact]
    public async Task PerformExecuteAsync_WithCompletedRetentionDisabled_StillRemovesOldDeadLetteredMessages()
    {
        var now = DateTime.UtcNow;
        await SeedAsync(
            Message("old-dead-lettered", MessageStatus.DeadLettered, now.AddDays(-10)),
            Message("old-completed", MessageStatus.Completed, now.AddDays(-10)));

        await CreateJob(new OutboxOptions { CompletedRetention = TimeSpan.Zero }).PerformExecuteAsync(CancellationToken.None);

        (await RemainingKeysAsync()).ShouldBe(["old-completed"]);
    }

    [Fact]
    public async Task PerformExecuteAsync_WithDeadLetteredRetentionDisabled_KeepsDeadLetteredMessages()
    {
        var now = DateTime.UtcNow;
        await SeedAsync(
            Message("old-dead-lettered", MessageStatus.DeadLettered, now.AddDays(-100)),
            Message("old-completed", MessageStatus.Completed, now.AddDays(-10)));

        await CreateJob(new OutboxOptions { DeadLetteredRetention = TimeSpan.Zero }).PerformExecuteAsync(CancellationToken.None);

        (await RemainingKeysAsync()).ShouldBe(["old-dead-lettered"]);
    }

    private static OutboxMessageEntity Message(string key, MessageStatus status, DateTime createdUtc) => new()
    {
        Topic = Topic,
        Body = "{}",
        IdempotencyKey = key,
        CreatedUtc = createdUtc,
        Status = (int)status,
    };

    private async Task SeedAsync(params OutboxMessageEntity[] messages)
    {
        await using var db = _fixture.CreateContext();
        db.OutboxMessages.AddRange(messages);
        await db.SaveChangesAsync();
    }

    private async Task<List<string?>> RemainingKeysAsync()
    {
        await using var db = _fixture.CreateContext();
        return await db.OutboxMessages.OrderBy(m => m.IdempotencyKey).Select(m => m.IdempotencyKey).ToListAsync();
    }

    private EFCoreOutboxStore CreateStore(OutboxOptions options) => new(
        new TestDbContextFactory(_fixture.CreateContext),
        Options.Create(options),
        NullLogger<EFCoreOutboxStore>.Instance);

    private OutboxCleanupBackgroundJob CreateJob(OutboxOptions options)
    {
        var services = new ServiceCollection()
            .AddSingleton<IOutboxStore>(CreateStore(options))
            .BuildServiceProvider();

        return new OutboxCleanupBackgroundJob(
            services,
            Mock.Of<IOptionsMonitor<OutboxOptions>>(o => o.CurrentValue == options),
            Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Run),
            Mock.Of<IServerRoleAccessor>(s => s.CurrentServerRole == ServerRole.Single),
            Mock.Of<IMainDom>(m => m.IsMainDom == true),
            TimeProvider.System,
            NullLogger<OutboxCleanupBackgroundJob>.Instance);
    }
}
