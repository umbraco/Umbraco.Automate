using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Persistence;
using Umbraco.Automate.Persistence.Outbox;
using Umbraco.Automate.Tests.Common;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// When an event matched several automations and one can't be started, only that one is retried, through
/// the real outbox and dispatcher.
/// </summary>
public sealed class RetryFailedAutomationTests : EventDispatchTestBase
{
    private readonly List<Guid> _started = [];

    private Automation _first = null!;
    private Automation _broken = null!;
    private Automation _last = null!;

    public RetryFailedAutomationTests()
    {
        OutboxOptions.PollInterval = TimeSpan.FromMilliseconds(10);
        OutboxOptions.BaseRetryDelay = TimeSpan.FromMilliseconds(10);
    }

    [Fact]
    public async Task OneOfThreeKeepsFailing_TheOthersRunOnceAndOnlyItsOwnMessageIsDeadLettered()
    {
        await CreateThreeAutomationsAsync();
        FailBroken(times: int.MaxValue);
        await RaiseEventAsync();

        var (original, retry) = await RunDispatcherAsync(deliveries: 1 + OutboxOptions.MaxRetries);

        Ran.ShouldBe([_first.Id, _last.Id]);
        original.Status.ShouldBe((int)MessageStatus.Completed);
        retry.Status.ShouldBe((int)MessageStatus.DeadLettered);
        retry.Error.ShouldBe("broken");
        _started.Count(id => id == _broken.Id).ShouldBe(1 + OutboxOptions.MaxRetries);
    }

    [Fact]
    public async Task TheRetrySucceedsOnALaterAttempt_TheAutomationRunsOnce()
    {
        await CreateThreeAutomationsAsync();
        FailBroken(times: 2);
        await RaiseEventAsync();

        var (original, retry) = await RunDispatcherAsync(deliveries: 3);

        Ran.ShouldBe([_first.Id, _last.Id, _broken.Id]);
        original.Status.ShouldBe((int)MessageStatus.Completed);
        retry.Status.ShouldBe((int)MessageStatus.Completed);
        _started.Count(id => id == _broken.Id).ShouldBe(3);
    }

    [Fact]
    public async Task UnpublishedBeforeTheRetry_TheRetryStartsNothing()
    {
        await CreateThreeAutomationsAsync();
        FailBroken(times: 1, beforeFailing: () => Service.UnpublishAutomationAsync(_broken.Id));
        await RaiseEventAsync();

        await ShouldCompleteWithoutStartingTheBrokenOneAgainAsync();
    }

    [Fact]
    public async Task DeletedBeforeTheRetry_TheRetryStartsNothing()
    {
        await CreateThreeAutomationsAsync();
        FailBroken(times: 1, beforeFailing: () => Service.DeleteAutomationAsync(_broken.Id));
        await RaiseEventAsync();

        await ShouldCompleteWithoutStartingTheBrokenOneAgainAsync();
    }

    [Fact]
    public async Task UnpublishedAndPublishedAgainBeforeTheRetry_TheRetryStartsNothing()
    {
        // Published again before the retry is written, so the retry's own ID is past the publish marker.
        await CreateThreeAutomationsAsync();
        FailBroken(times: 1, beforeFailing: async () =>
        {
            await Service.UnpublishAutomationAsync(_broken.Id);
            await Service.PublishAutomationAsync(_broken.Id);
        });
        await RaiseEventAsync();

        await ShouldCompleteWithoutStartingTheBrokenOneAgainAsync();
    }

    [Fact]
    public async Task TheSiteStopsBeforeTheEventIsCompleted_TheFailedAutomationIsStartedByItsOwnMessageOnly()
    {
        await CreateThreeAutomationsAsync();
        FailBroken(times: 1);
        await RaiseEventAsync();
        OutboxMessage original = (await OutboxStore.ClaimNextAsync([Handler.Topic], "test", CancellationToken.None))!;
        await Handler.HandleAsync(original, CancellationToken.None);
        Ran.Clear();

        // The message was never marked as completed, so it is handled again. The broken one would start now.
        await Handler.HandleAsync(original, CancellationToken.None);
        Ran.ShouldBe([_first.Id, _last.Id]);
        await OutboxStore.MarkCompletedAsync(original.Id, CancellationToken.None);
        await RunDispatcherAsync(deliveries: 1);

        Ran.ShouldBe([_first.Id, _last.Id, _broken.Id]);
    }

    [Fact]
    public async Task GetExistingIdempotencyKeys_ReturnsOnlyTheGivenKeysThatTheTopicHas()
    {
        await InsertAsync("topic", "asked");
        await InsertAsync("topic", "not-asked");
        await InsertAsync("topic", null);
        await InsertAsync("other-topic", "other");

        IReadOnlySet<string> existing = await OutboxStore.GetExistingIdempotencyKeysAsync(
            "topic", ["asked", "other", "missing"], CancellationToken.None);

        existing.ShouldBe(["asked"]);
    }

    private Task InsertAsync(string topic, string? idempotencyKey)
        => OutboxStore.InsertAsync(
            new OutboxMessage { Topic = topic, Body = "{}", IdempotencyKey = idempotencyKey, CreatedUtc = DateTime.UtcNow },
            CancellationToken.None);

    // An event starts its automations in order of name, so the broken one is in the middle.
    private async Task CreateThreeAutomationsAsync()
    {
        _first = await CreatePublishedAsync("1");
        _broken = await CreatePublishedAsync("2");
        _last = await CreatePublishedAsync("3");
    }

    private void FailBroken(int times, Func<Task>? beforeFailing = null)
    {
        var failures = 0;
        OnStart = async automation =>
        {
            _started.Add(automation.Id);
            if (automation.Id != _broken.Id || failures == times)
            {
                return;
            }

            failures++;
            await (beforeFailing?.Invoke() ?? Task.CompletedTask);
            throw new InvalidOperationException("broken");
        };
    }

    private async Task ShouldCompleteWithoutStartingTheBrokenOneAgainAsync()
    {
        var (original, retry) = await RunDispatcherAsync(deliveries: 2);

        original.Status.ShouldBe((int)MessageStatus.Completed);
        retry.Status.ShouldBe((int)MessageStatus.Completed);
        retry.Error.ShouldBeNull();
        _started.ShouldBe([_first.Id, _broken.Id, _last.Id]);
    }

    /// <summary>
    /// Runs the real dispatcher for this many deliveries, then returns the event's own message and its
    /// one retry.
    /// </summary>
    private async Task<(OutboxMessageEntity Original, OutboxMessageEntity Retry)> RunDispatcherAsync(int deliveries)
    {
        var handler = new DeliveryCounter(Handler, deliveries);
        using var dispatcher = new OutboxDispatcher(
            OutboxStore, [handler], Readiness, Options.Create(OutboxOptions), Metrics, NodeEligibility, NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        await handler.Done.WaitAsync(TestTimeouts.WorkflowWait);

        // Stopping lets the last delivery finish, so its message has its outcome by the time this returns.
        await dispatcher.StopAsync(CancellationToken.None);

        await using UmbracoAutomateDbContext db = CreateContext();
        List<OutboxMessageEntity> messages = await db.OutboxMessages.OrderBy(m => m.Id).ToListAsync();
        messages.Count.ShouldBe(2);
        ReadEvent(messages[0]).TargetAutomationId.ShouldBeNull();
        ReadEvent(messages[1]).TargetAutomationId.ShouldBe(_broken.Id);

        return (messages[0], messages[1]);
    }

    private static TriggerEventMessage ReadEvent(OutboxMessageEntity message)
        => JsonSerializer.Deserialize<TriggerEventMessage>(message.Body, JsonOptions.Default)!;

    /// <summary>Passes each message on, and tells when the handler is done with the last one expected.</summary>
    private sealed class DeliveryCounter(IMessageHandler inner, int expected) : IMessageHandler
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _delivered;

        public Task Done => _done.Task;

        public string Topic => inner.Topic;

        public bool CanProcessNow() => inner.CanProcessNow();

        public Task HandleAsync(string body, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The dispatcher should pass the whole message.");

        public async Task HandleAsync(OutboxMessage message, CancellationToken cancellationToken)
        {
            try
            {
                await inner.HandleAsync(message, cancellationToken);
            }
            finally
            {
                _delivered++;
                if (_delivered == expected)
                {
                    _done.TrySetResult();
                }
            }
        }
    }
}
