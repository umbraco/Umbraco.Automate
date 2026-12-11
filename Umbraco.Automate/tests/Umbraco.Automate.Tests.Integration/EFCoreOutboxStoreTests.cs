using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Persistence.Outbox;
using Umbraco.Automate.Tests.Common.Fixtures;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Integration tests for <see cref="EFCoreOutboxStore"/> against real SQLite: the pending-only
/// de-duplication workflow queue messages rely on, a claim that still takes the oldest claimable
/// message across its three cases, and stats that leave completed messages out.
/// </summary>
public class EFCoreOutboxStoreTests : IDisposable
{
    private const string Topic = "umbraco.automate.workflow.queue";
    private const string OtherTopic = "umbraco.automate.trigger";

    private readonly EfCoreTestFixture _fixture = new();
    private readonly OutboxOptions _options = new();
    private readonly EFCoreOutboxStore _store;

    public EFCoreOutboxStoreTests()
    {
        _store = new EFCoreOutboxStore(
            new TestDbContextFactory(_fixture.CreateContext),
            Options.Create(_options),
            NullLogger<EFCoreOutboxStore>.Instance);
    }

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task InsertUnlessPendingAsync_WhileAMessageForTheKeyIsPending_DoesNotInsertAnother()
    {
        (await _store.InsertUnlessPendingAsync(Message("workflow-1"), CancellationToken.None)).ShouldBeTrue();
        (await _store.InsertUnlessPendingAsync(Message("workflow-1"), CancellationToken.None)).ShouldBeFalse();
        (await _store.InsertUnlessPendingAsync(Message("workflow-2"), CancellationToken.None)).ShouldBeTrue();

        await using var db = _fixture.CreateContext();
        db.OutboxMessages.Count().ShouldBe(2);
    }

    [Fact]
    public async Task InsertUnlessPendingAsync_OnceThePendingMessageIsClaimed_InsertsAgain()
    {
        await _store.InsertUnlessPendingAsync(Message("workflow-1"), CancellationToken.None);
        var claimed = await _store.ClaimNextAsync([Topic], "instance-a", CancellationToken.None);
        claimed.ShouldNotBeNull();

        (await _store.InsertUnlessPendingAsync(Message("workflow-1"), CancellationToken.None)).ShouldBeTrue();
    }

    [Fact]
    public async Task InsertUnlessPendingAsync_OnceThePendingMessageIsCompleted_InsertsAgain()
    {
        await _store.InsertUnlessPendingAsync(Message("workflow-1"), CancellationToken.None);
        var claimed = await _store.ClaimNextAsync([Topic], "instance-a", CancellationToken.None);
        await _store.MarkCompletedAsync(claimed!.Id, CancellationToken.None);

        (await _store.InsertUnlessPendingAsync(Message("workflow-1"), CancellationToken.None)).ShouldBeTrue();
    }

    [Fact]
    public async Task InsertUnlessPendingAsync_SameKeyOnAnotherTopic_IsInserted()
    {
        await _store.InsertUnlessPendingAsync(Message("id-1"), CancellationToken.None);

        (await _store.InsertUnlessPendingAsync(Message("id-1", OtherTopic), CancellationToken.None)).ShouldBeTrue();
    }

    [Fact]
    public async Task ClaimNextAsync_TakesTheOldestClaimableMessageAcrossPendingRetryAndStale()
    {
        var now = DateTime.UtcNow;
        var stale = now - _options.StaleClaimThreshold - TimeSpan.FromMinutes(1);

        var pending = await SeedAsync(now.AddMinutes(-10), MessageStatus.Pending);
        var retry = await SeedAsync(now.AddMinutes(-20), MessageStatus.Failed, nextRetryUtc: now.AddSeconds(-1));
        var staleClaim = await SeedAsync(
            now.AddMinutes(-30), MessageStatus.Processing, claimedBy: "crashed", claimedUtc: stale);
        await SeedAsync(now.AddMinutes(-40), MessageStatus.Completed);
        await SeedAsync(now.AddMinutes(-50), MessageStatus.Failed, nextRetryUtc: now.AddMinutes(5));
        await SeedAsync(now.AddMinutes(-60), MessageStatus.Processing, claimedBy: "alive", claimedUtc: now);
        await SeedAsync(now.AddMinutes(-70), MessageStatus.DeadLettered);
        await SeedAsync(now.AddMinutes(-80), MessageStatus.Pending, topic: OtherTopic);

        var claimed = new List<long?>();
        for (var i = 0; i < 4; i++)
        {
            claimed.Add((await _store.ClaimNextAsync([Topic], "instance-a", CancellationToken.None))?.Id);
        }

        claimed.ShouldBe([staleClaim, retry, pending, null]);
    }

    [Fact]
    public async Task ClaimNextAsync_MarksTheMessageClaimedByThisInstance()
    {
        var id = await SeedAsync(DateTime.UtcNow, MessageStatus.Pending);

        var claimed = await _store.ClaimNextAsync([Topic], "instance-a", CancellationToken.None);

        claimed.ShouldNotBeNull();
        claimed.Id.ShouldBe(id);
        claimed.Status.ShouldBe(MessageStatus.Processing);
        claimed.ClaimedByInstance.ShouldBe("instance-a");
    }

    [Fact]
    public async Task GetStatsAsync_CountsEveryStatusButCompleted()
    {
        var now = DateTime.UtcNow;
        await SeedAsync(now, MessageStatus.Pending);
        await SeedAsync(now, MessageStatus.Pending);
        await SeedAsync(now, MessageStatus.Processing, claimedBy: "a", claimedUtc: now);
        await SeedAsync(now, MessageStatus.Failed);
        await SeedAsync(now, MessageStatus.DeadLettered);
        await SeedAsync(now, MessageStatus.Completed);

        var stats = await _store.GetStatsAsync(CancellationToken.None);

        stats.Pending.ShouldBe(2);
        stats.Processing.ShouldBe(1);
        stats.Failed.ShouldBe(1);
        stats.DeadLettered.ShouldBe(1);
    }

    private static OutboxMessage Message(string key, string topic = Topic) => new()
    {
        Topic = topic,
        Body = $$"""{"id":"{{key}}","queue":0}""",
        CreatedUtc = DateTime.UtcNow,
        Status = MessageStatus.Pending,
        IdempotencyKey = key,
    };

    private async Task<long> SeedAsync(
        DateTime createdUtc,
        MessageStatus status,
        string topic = Topic,
        DateTime? nextRetryUtc = null,
        string? claimedBy = null,
        DateTime? claimedUtc = null)
    {
        await using var db = _fixture.CreateContext();
        var entity = new OutboxMessageEntity
        {
            Topic = topic,
            Body = "{}",
            CreatedUtc = createdUtc,
            Status = (int)status,
            NextRetryUtc = nextRetryUtc,
            ClaimedByInstance = claimedBy,
            ClaimedUtc = claimedUtc,
        };
        db.OutboxMessages.Add(entity);
        await db.SaveChangesAsync();
        return entity.Id;
    }
}
