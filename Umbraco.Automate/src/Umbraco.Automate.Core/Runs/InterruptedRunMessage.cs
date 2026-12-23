namespace Umbraco.Automate.Core.Runs;

/// <summary>
/// Outbox message saying that a run was failed because the server executing it stopped. Stored in
/// the transaction that fails the run, and handled by <see cref="InterruptedRunHandler"/>.
/// </summary>
internal sealed class InterruptedRunMessage
{
    internal const string TopicName = "umbraco.automate.run.interrupted";

    public required Guid RunId { get; init; }
}
