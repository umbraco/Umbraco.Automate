using System.Collections.Concurrent;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Triggers;

namespace Umbraco.Automate.Tests.Integration.Cms.Harness;

/// <summary>
/// Keeps the dispatched events instead of writing them to the outbox.
/// </summary>
internal sealed class RecordingTriggerDispatcher : ITriggerDispatcher
{
    private readonly ConcurrentQueue<TriggerEvent> _events = new();

    public IReadOnlyList<TriggerEvent> EventsFor(string triggerAlias)
        => _events.Where(e => e.TriggerAlias == triggerAlias).ToList();

    public void Clear() => _events.Clear();

    public Task DispatchAsync(TriggerEvent triggerEvent, CancellationToken cancellationToken)
    {
        _events.Enqueue(triggerEvent);
        return Task.CompletedTask;
    }
}
