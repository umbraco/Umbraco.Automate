namespace Umbraco.Automate.Core.Messaging;

/// <summary>
/// Publishes messages to the outbox for reliable async dispatch.
/// </summary>
internal interface IOutbox
{
    /// <summary>
    /// Publishes a message to the specified topic.
    /// </summary>
    /// <param name="topic">The topic name for routing.</param>
    /// <param name="message">The message payload (will be JSON-serialized).</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <param name="idempotencyKey">Optional idempotency key. When set, duplicate messages
    /// with the same topic and key are silently dropped.</param>
    Task PublishAsync(string topic, object message, CancellationToken cancellationToken, string? idempotencyKey = null);

    /// <summary>
    /// Publishes a message unless one with the same topic and key is still waiting to be claimed.
    /// For work that only needs to happen once more, however often it is asked for: a queued
    /// message that hasn't been delivered yet already covers the new request. Unlike an
    /// idempotency key, the key is free again once the earlier message has been claimed.
    /// </summary>
    /// <param name="topic">The topic name for routing.</param>
    /// <param name="message">The message payload (will be JSON-serialized).</param>
    /// <param name="key">Identifies the work, such as a workflow instance id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task PublishUnlessPendingAsync(string topic, object message, string key, CancellationToken cancellationToken);
}
