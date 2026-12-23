using System.Collections.Concurrent;
using Umbraco.Automate.Core.Execution;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>A server's lock store, which can be made to fail the ways a server fails.</summary>
internal sealed class MortalLockStore(IWorkflowLockStore inner) : IWorkflowLockStore
{
    private readonly ConcurrentDictionary<string, int> _releases = new();
    private volatile bool _dead;
    private volatile bool _acquiringStopped;
    private volatile bool _renewalsFail;

    /// <summary>Stops every write, as a killed process would.</summary>
    public void Die() => _dead = true;

    public void StopAcquiring() => _acquiringStopped = true;

    public void FailRenewals() => _renewalsFail = true;

    public int ReleaseCount(string lockId) => _releases.GetValueOrDefault(lockId);

    public async Task<bool> TryAcquireAsync(
        string lockId, Guid ownerToken, DateTime nowUtc, DateTime expiresUtc, CancellationToken cancellationToken)
        => !_dead
            && !_acquiringStopped
            && await inner.TryAcquireAsync(lockId, ownerToken, nowUtc, expiresUtc, cancellationToken);

    public async Task ReleaseAsync(string lockId, Guid ownerToken, CancellationToken cancellationToken)
    {
        if (_dead)
        {
            return;
        }

        await inner.ReleaseAsync(lockId, ownerToken, cancellationToken);
        _releases.AddOrUpdate(lockId, 1, (_, count) => count + 1);
    }

    public Task RenewAsync(
        IReadOnlyCollection<string> lockIds, Guid ownerToken, DateTime expiresUtc, CancellationToken cancellationToken)
    {
        if (_renewalsFail)
        {
            throw new InvalidOperationException("Renewal failed.");
        }

        return _dead ? Task.CompletedTask : inner.RenewAsync(lockIds, ownerToken, expiresUtc, cancellationToken);
    }
}

/// <summary>A server's heartbeat store, which goes quiet when the server is killed.</summary>
internal sealed class MortalHeartbeatStore(IWorkflowNodeHeartbeatStore inner) : IWorkflowNodeHeartbeatStore
{
    private volatile bool _dead;

    public void Die() => _dead = true;

    public Task BeatAsync(Guid nodeId, DateTime nowUtc, CancellationToken cancellationToken)
        => _dead ? Task.CompletedTask : inner.BeatAsync(nodeId, nowUtc, cancellationToken);

    public Task RemoveAsync(Guid nodeId, CancellationToken cancellationToken)
        => _dead ? Task.CompletedTask : inner.RemoveAsync(nodeId, cancellationToken);

    public Task RemoveStaleAsync(DateTime staleBeforeUtc, CancellationToken cancellationToken)
        => _dead ? Task.CompletedTask : inner.RemoveStaleAsync(staleBeforeUtc, cancellationToken);
}
