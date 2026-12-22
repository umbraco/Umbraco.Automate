using Umbraco.Automate.Core.Triggers;

namespace Umbraco.Automate.Tests.Integration.Cms.Harness;

/// <summary>
/// Reports a subscriber for every trigger, so no event is skipped for lack of a published automation.
/// </summary>
internal sealed class AllSubscribedTriggerRegistry : ITriggerSubscriptionRegistry
{
    public Task<bool> HasSubscribersAsync(string triggerAlias, CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    public void Invalidate()
    {
    }
}
