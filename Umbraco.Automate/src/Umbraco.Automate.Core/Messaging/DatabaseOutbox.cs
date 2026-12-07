using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Dispatch;

namespace Umbraco.Automate.Core.Messaging;

/// <summary>
/// <see cref="IOutbox"/> implementation that writes messages to the database via <see cref="IOutboxStore"/>.
/// </summary>
internal sealed class DatabaseOutbox : IOutbox
{
    private readonly IOutboxStore _store;
    private readonly IOptions<OutboxOptions> _options;
    private readonly AutomateReadinessSignal _readinessSignal;
    private readonly ILogger<DatabaseOutbox> _logger;

    public DatabaseOutbox(
        IOutboxStore store,
        IOptions<OutboxOptions> options,
        AutomateReadinessSignal readinessSignal,
        ILogger<DatabaseOutbox> logger)
    {
        _store = store;
        _options = options;
        _readinessSignal = readinessSignal;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task PublishAsync(string topic, object message, CancellationToken cancellationToken, string? idempotencyKey = null)
    {
        var outboxMessage = await PrepareAsync(topic, message, idempotencyKey, cancellationToken);
        if (outboxMessage is not null)
        {
            await _store.InsertAsync(outboxMessage, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task PublishUnlessPendingAsync(string topic, object message, string key, CancellationToken cancellationToken)
    {
        var outboxMessage = await PrepareAsync(topic, message, key, cancellationToken);
        if (outboxMessage is not null)
        {
            await _store.InsertUnlessPendingAsync(outboxMessage, cancellationToken);
        }
    }

    /// <summary>
    /// Builds the message, or returns <c>null</c> when it must be dropped because the database isn't
    /// ready. Throws <see cref="OutboxBackpressureException"/> at <see cref="OutboxOptions.MaxPendingMessages"/>.
    /// </summary>
    private async Task<OutboxMessage?> PrepareAsync(
        string topic, object message, string? key, CancellationToken cancellationToken)
    {
        // Silently drop messages published before the database is ready (e.g. content
        // published during Umbraco's own migration seeding, before Automate tables exist).
        if (!_readinessSignal.IsReady)
        {
            _logger.LogWarning(
                "Dropping outbox message for topic {Topic} (key {IdempotencyKey}) — readiness signal not set",
                topic, key ?? "<none>");
            return null;
        }

        var maxPending = _options.Value.MaxPendingMessages;
        if (maxPending > 0)
        {
            var stats = await _store.GetStatsAsync(cancellationToken);
            var currentDepth = stats.Pending + stats.Processing;

            if (currentDepth >= maxPending)
            {
                throw new OutboxBackpressureException(currentDepth, maxPending);
            }
        }

        return new OutboxMessage
        {
            Topic = topic,
            Body = JsonSerializer.Serialize(message, JsonOptions.Default),
            CreatedUtc = DateTime.UtcNow,
            Status = MessageStatus.Pending,
            IdempotencyKey = key,
        };
    }
}
