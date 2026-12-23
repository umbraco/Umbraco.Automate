namespace Umbraco.Automate.Core.Dispatch;

/// <summary>
/// Serializable message published to the outbox when a trigger fires.
/// </summary>
internal sealed class TriggerEventMessage
{
    /// <summary>
    /// Gets or sets the alias of the trigger that fired.
    /// </summary>
    public required string TriggerAlias { get; set; }

    /// <summary>
    /// Gets or sets the initiator type ("system", "user", "webhook", "ai-agent").
    /// </summary>
    public required string InitiatorType { get; set; }

    /// <summary>
    /// Gets or sets an optional initiator identifier.
    /// </summary>
    public string? InitiatorId { get; set; }

    /// <summary>
    /// Gets or sets an optional target automation. When set, only that automation runs rather
    /// than every published automation subscribed to <see cref="TriggerAlias"/>. <c>null</c>
    /// for pub/sub triggers that dispatch to all subscribers.
    /// </summary>
    public Guid? TargetAutomationId { get; set; }

    /// <summary>
    /// Gets or sets the JSON-serialized trigger output data.
    /// </summary>
    public string? OutputData { get; set; }

    /// <summary>
    /// Gets or sets the assembly-qualified type name of the output data.
    /// </summary>
    public string? OutputTypeName { get; set; }

    /// <summary>
    /// Gets or sets an optional idempotency key for duplicate prevention.
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>
    /// Gets or sets the ID of the outbox message this one repeats for the one automation that failed,
    /// or <c>null</c> when this is the event's first message.
    /// </summary>
    public long? RetryOfMessageId { get; set; }

    /// <summary>
    /// Gets or sets when the message in <see cref="RetryOfMessageId"/> was created, which is when the
    /// event was raised.
    /// </summary>
    public DateTime? RetryOfCreatedUtc { get; set; }

    /// <summary>
    /// Gets or sets the run ID of the automation that produced this event as a side
    /// effect, or <c>null</c> when raised from outside an automation. Used in diagnostic
    /// logging only — cycle detection uses <see cref="OriginAutomationChain"/>.
    /// </summary>
    public Guid? OriginRunId { get; set; }

    /// <summary>
    /// Gets or sets the automation cascade chain — ordered list of automation IDs (oldest
    /// to newest) including the most recent. Receivers skip events where their own ID
    /// appears in this chain (cycle detection). Length doubles as the cascade depth and
    /// is bounded by <c>ExecutionOptions.MaxChainDepth</c>.
    /// </summary>
    public IReadOnlyList<Guid> OriginAutomationChain { get; set; } = [];

    /// <summary>
    /// Copies the event for the one automation it could not start.
    /// </summary>
    /// <param name="automationId">The automation to try again.</param>
    /// <param name="idempotencyKey">The key of the outbox message the copy goes in.</param>
    /// <param name="originalMessageId">The ID of the outbox message the event was raised in.</param>
    /// <param name="originalCreatedUtc">When that message was created.</param>
    public TriggerEventMessage CreateRetry(
        Guid automationId, string idempotencyKey, long originalMessageId, DateTime originalCreatedUtc)
    {
        var retry = (TriggerEventMessage)MemberwiseClone();
        retry.TargetAutomationId = automationId;
        retry.IdempotencyKey = idempotencyKey;
        retry.RetryOfMessageId = originalMessageId;
        retry.RetryOfCreatedUtc = originalCreatedUtc;

        return retry;
    }
}
