using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Messaging;

namespace Umbraco.Automate.Persistence.Outbox;

/// <summary>
/// EF Core implementation of <see cref="IOutboxStore"/> using optimistic concurrency for claiming.
/// </summary>
internal sealed class EFCoreOutboxStore : IOutboxStore
{
    private readonly IDbContextFactory<UmbracoAutomateDbContext> _dbContextFactory;
    private readonly IOptions<OutboxOptions> _options;
    private readonly ILogger<EFCoreOutboxStore> _logger;

    public EFCoreOutboxStore(
        IDbContextFactory<UmbracoAutomateDbContext> dbContextFactory,
        IOptions<OutboxOptions> options,
        ILogger<EFCoreOutboxStore> logger)
    {
        _dbContextFactory = dbContextFactory;
        _options = options;
        _logger = logger;
    }

    public async Task InsertAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // Idempotency: if a message with the same topic + key already exists, skip.
        if (!string.IsNullOrEmpty(message.IdempotencyKey))
        {
            var exists = await db.OutboxMessages.AnyAsync(
                m => m.Topic == message.Topic && m.IdempotencyKey == message.IdempotencyKey,
                cancellationToken);

            if (exists)
            {
                _logger.LogDebug(
                    "Duplicate outbox message for topic {Topic} with idempotency key {IdempotencyKey}, skipping",
                    message.Topic, message.IdempotencyKey);
                return;
            }
        }

        db.OutboxMessages.Add(new OutboxMessageEntity
        {
            Topic = message.Topic,
            Body = message.Body,
            IdempotencyKey = message.IdempotencyKey,
            CreatedUtc = message.CreatedUtc,
            Status = (int)MessageStatus.Pending,
            RetryCount = 0,
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> InsertUnlessPendingAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(message.IdempotencyKey);

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // Served by the (Topic, IdempotencyKey) index. Two publishers racing past this check both
        // insert; the second copy is harmless, as each delivery only asks WorkflowCore to look again.
        var pending = await db.OutboxMessages.AnyAsync(
            m => m.Topic == message.Topic
                 && m.IdempotencyKey == message.IdempotencyKey
                 && m.Status == (int)MessageStatus.Pending
                 && m.ClaimedByInstance == null,
            cancellationToken);

        if (pending)
        {
            return false;
        }

        db.OutboxMessages.Add(new OutboxMessageEntity
        {
            Topic = message.Topic,
            Body = message.Body,
            IdempotencyKey = message.IdempotencyKey,
            CreatedUtc = message.CreatedUtc,
            Status = (int)MessageStatus.Pending,
            RetryCount = 0,
        });
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<OutboxMessage?> ClaimNextAsync(
        IReadOnlyList<string> topics, string instanceId, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var staleThreshold = DateTime.UtcNow - _options.Value.StaleClaimThreshold;

        var now = DateTime.UtcNow;

        // The oldest message that is pending, failed and due for a retry, or claimed so long ago that
        // its instance has probably crashed. One query per case, each seeking the (Status, CreatedUtc)
        // index and stopping at its first match: a single query ORing the three cases can't seek, so
        // it reads the whole table, completed messages and their bodies included, every poll.
        var candidates = new[]
        {
            await OldestAsync(
                db.OutboxMessages.Where(m => m.Status == (int)MessageStatus.Pending && m.ClaimedByInstance == null),
                topics,
                cancellationToken),
            await OldestAsync(
                db.OutboxMessages.Where(m => m.Status == (int)MessageStatus.Failed
                                             && m.ClaimedByInstance == null
                                             && m.NextRetryUtc != null
                                             && m.NextRetryUtc <= now),
                topics,
                cancellationToken),
            await OldestAsync(
                db.OutboxMessages.Where(m => m.Status == (int)MessageStatus.Processing
                                             && m.ClaimedUtc != null
                                             && m.ClaimedUtc < staleThreshold),
                topics,
                cancellationToken),
        };

        var entity = candidates.OfType<OutboxMessageEntity>().MinBy(m => m.CreatedUtc);
        if (entity is null)
        {
            return null;
        }

        // Claim it
        entity.ClaimedByInstance = instanceId;
        entity.ClaimedUtc = now;
        entity.Status = (int)MessageStatus.Processing;

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another instance claimed it first — that's fine.
            return null;
        }

        return entity.ToOutboxMessage();
    }

    private static Task<OutboxMessageEntity?> OldestAsync(
        IQueryable<OutboxMessageEntity> messages, IReadOnlyList<string> topics, CancellationToken cancellationToken)
        => messages
            .Where(m => topics.Contains(m.Topic))
            .OrderBy(m => m.CreatedUtc)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task MarkCompletedAsync(long messageId, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var entity = await db.OutboxMessages.FindAsync([messageId], cancellationToken);
        if (entity is not null)
        {
            entity.Status = (int)MessageStatus.Completed;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task MarkFailedAsync(long messageId, string error, DateTime? nextRetryUtc, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var entity = await db.OutboxMessages.FindAsync([messageId], cancellationToken);
        if (entity is not null)
        {
            entity.Status = (int)MessageStatus.Failed;
            entity.Error = error;
            entity.NextRetryUtc = nextRetryUtc;
            entity.RetryCount++;
            entity.ClaimedByInstance = null;
            entity.ClaimedUtc = null;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task ReleaseClaimAsync(long messageId, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var entity = await db.OutboxMessages.FindAsync([messageId], cancellationToken);
        if (entity is not null)
        {
            entity.Status = (int)MessageStatus.Pending;
            entity.ClaimedByInstance = null;
            entity.ClaimedUtc = null;
            // Intentionally do not touch RetryCount — releasing the claim is not a failure.
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task MarkDeadLetteredAsync(long messageId, string error, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var entity = await db.OutboxMessages.FindAsync([messageId], cancellationToken);
        if (entity is not null)
        {
            entity.Status = (int)MessageStatus.DeadLettered;
            entity.Error = error;
            entity.ClaimedByInstance = null;
            entity.ClaimedUtc = null;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task CleanupCompletedAsync(TimeSpan olderThan, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var threshold = DateTime.UtcNow - olderThan;

        await db.OutboxMessages
            .Where(m => m.Status == (int)MessageStatus.Completed && m.CreatedUtc < threshold)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<OutboxStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // Completed messages are kept for CompletedRetention and have no count in OutboxStats.
        // Leaving them out lets the (Status, CreatedUtc) index answer without reading them.
        var counts = await db.OutboxMessages
            .Where(m => m.Status != (int)MessageStatus.Completed)
            .GroupBy(m => m.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        return new OutboxStats
        {
            Pending = counts.FirstOrDefault(c => c.Status == (int)MessageStatus.Pending)?.Count ?? 0,
            Processing = counts.FirstOrDefault(c => c.Status == (int)MessageStatus.Processing)?.Count ?? 0,
            Failed = counts.FirstOrDefault(c => c.Status == (int)MessageStatus.Failed)?.Count ?? 0,
            DeadLettered = counts.FirstOrDefault(c => c.Status == (int)MessageStatus.DeadLettered)?.Count ?? 0,
        };
    }
}
