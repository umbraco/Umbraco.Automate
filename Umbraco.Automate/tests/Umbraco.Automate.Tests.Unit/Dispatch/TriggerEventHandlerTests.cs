using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Dispatch.Authorization;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.BuiltIn;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Cms.Core.Models.Membership;

namespace Umbraco.Automate.Tests.Unit.Dispatch;

public class TriggerEventHandlerTests
{
    private readonly Mock<IAutomationService> _automationService = new();
    private readonly Mock<IAutomationExecutor> _executor = new();
    private readonly Mock<IExecutionNodeEligibility> _nodeEligibility = new();
    private readonly Mock<IWorkspaceServiceAccountResolver> _serviceAccountResolver = new();
    private readonly Mock<IAutomationActionAuthorizer> _nodeAuthorizer = new();
    private readonly Mock<IEntityVersionService> _versionService = new();
    private readonly Mock<IOutboxStore> _outboxStore = new();
    private readonly List<OutboxMessage> _inserted = [];
    private readonly List<Guid> _executed = [];
    private readonly Meter _meter = new(AutomateMetrics.MeterName);
    private readonly TriggerCollection _triggers;
    private readonly TriggerDispatchAuthorizerCollection _dispatchAuthorizers;
    private readonly TriggerEventHandler _handler;

    public TriggerEventHandlerTests()
    {
        _nodeEligibility.Setup(e => e.CanExecuteWorkflows()).Returns(true);

        _outboxStore.Setup(o => o.GetExistingIdempotencyKeysAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());
        _outboxStore.Setup(o => o.InsertAsync(It.IsAny<OutboxMessage>(), It.IsAny<CancellationToken>()))
            .Callback((OutboxMessage message, CancellationToken _) => _inserted.Add(message))
            .Returns(Task.CompletedTask);

        _executor.Setup(e => e.ExecuteAsync(
                It.IsAny<Automation>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>>()))
            .Callback((Automation automation, string _, string? _, Dictionary<string, object?>? _, CancellationToken _, IReadOnlyList<Guid>? _)
                => _executed.Add(automation.Id))
            .ReturnsAsync(Guid.NewGuid);

        // Default service-account resolver so the runtime section guard passes.
        // Individual tests override to exercise the deny path.
        _serviceAccountResolver.Setup(r => r.GetServiceAccountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUser>(u => u.AllowedSections == new[] { "content", "media", "members", "users" }));

        // Default node authoriser passes for all keys. Tests that exercise the node-level
        // deny path override per-key.
        _nodeAuthorizer.Setup(a => a.AuthorizeContentAsync(It.IsAny<IUser>(), It.IsAny<Guid>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Success);
        _nodeAuthorizer.Setup(a => a.AuthorizeMediaAsync(It.IsAny<IUser>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Success);

        var modelResolver = new EditableModelResolver(new ConfigurationReferenceResolver(new ConfigurationBuilder().Build()));
        _triggers = new TriggerCollection(() =>
        {
            var infra = new TriggerInfrastructure(modelResolver);
            return new ITrigger[]
            {
                new ContentSavedTrigger(infra),
                new ContentPublishedTrigger(infra),
                new ContentBatchSavedTrigger(infra),
            };
        });

        // Production DI registers NodeScopedTriggerDispatchAuthorizer plus any provider
        // package additions. Tests use only the built-in — it's what the unit suite was
        // already exercising via the (now-internal) inline node guard.
        _dispatchAuthorizers = new TriggerDispatchAuthorizerCollection(() => new ITriggerDispatchAuthorizer[]
        {
            new NodeScopedTriggerDispatchAuthorizer(_nodeAuthorizer.Object),
        });

        _handler = new TriggerEventHandler(
            _automationService.Object,
            _versionService.Object,
            _executor.Object,
            _nodeEligibility.Object,
            _triggers,
            _serviceAccountResolver.Object,
            new SectionAccessChecker(),
            _dispatchAuthorizers,
            CreateExecutionOptionsMonitor(),
            _outboxStore.Object,
            CreateMetrics(),
            Mock.Of<ILogger<TriggerEventHandler>>());
    }

    private static IOptionsMonitor<ExecutionOptions> CreateExecutionOptionsMonitor(int maxChainDepth = 5)
    {
        var monitor = new Mock<IOptionsMonitor<ExecutionOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new ExecutionOptions { MaxChainDepth = maxChainDepth });
        return monitor.Object;
    }

    private AutomateMetrics CreateMetrics()
        => new(Mock.Of<IMeterFactory>(f => f.Create(It.IsAny<MeterOptions>()) == _meter));

    [Fact]
    public async Task HandleAsync_MatchingAutomation_ExecutesRun()
    {
        var automation = CreatePublishedAutomation("myTrigger");
        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "system",
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            automation,
            "system",
            null,
            null,
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Once);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    public async Task HandleAsync_MessageAtOrBelowPublishMarker_DoesNotExecute(long messageId)
    {
        SetupAutomations(CreateAutomationPublishedAfter(10));

        await _handler.HandleAsync(CreateOutboxMessage(messageId), CancellationToken.None);

        VerifyNoRunStarted();
    }

    [Fact]
    public async Task HandleAsync_MessageAbovePublishMarker_ExecutesRun()
    {
        var automation = CreateAutomationPublishedAfter(10);
        SetupAutomations(automation);

        await _handler.HandleAsync(CreateOutboxMessage(11), CancellationToken.None);

        VerifyRunStarted(automation, Times.Once());
    }

    [Fact]
    public async Task HandleAsync_NoPublishMarker_ExecutesRun()
    {
        var automation = CreateAutomationPublishedAfter(null);
        SetupAutomations(automation);

        await _handler.HandleAsync(CreateOutboxMessage(1), CancellationToken.None);

        VerifyRunStarted(automation, Times.Once());
    }

    [Fact]
    public async Task HandleAsync_BodyOnly_ExecutesRunEvenWithPublishMarker()
    {
        var automation = CreateAutomationPublishedAfter(10);
        SetupAutomations(automation);

        await _handler.HandleAsync(CreateOutboxMessage(1).Body, CancellationToken.None);

        VerifyRunStarted(automation, Times.Once());
    }

    [Fact]
    public async Task HandleAsync_EventSharedWithAutomationPublishedAfterIt_RunsOnlyTheEarlierOne()
    {
        var publishedBefore = CreateAutomationPublishedAfter(4);
        var publishedAfter = CreateAutomationPublishedAfter(10);
        SetupAutomations(publishedBefore, publishedAfter);

        await _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None);

        VerifyRunStarted(publishedBefore, Times.Once());
        VerifyRunStarted(publishedAfter, Times.Never());
    }

    [Fact]
    public async Task HandleAsync_SkippedAutomationLeavesOneMatchOverRateLimit_ThrowsSoTheOutboxRetriesTheEvent()
    {
        var overLimit = CreateAutomationPublishedAfter(null);
        SetupAutomations(overLimit, CreateAutomationPublishedAfter(10));
        _executor.Setup(e => e.ExecuteAsync(
                overLimit,
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>>()))
            .ThrowsAsync(new RateLimitExceededException(overLimit.Id, "over the limit"));

        // The skipped automation started nothing, so a retry can't start a duplicate run.
        await Should.ThrowAsync<RateLimitExceededException>(
            () => _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None));
    }

    [Fact]
    public async Task HandleAsync_MessageCreatedWellAfterTheMarkerWasSet_ExecutesRunDespiteLowerId()
    {
        // Message numbering started again from 1.
        var automation = CreateAutomationPublishedAfter(10);
        SetupAutomations(automation);

        await _handler.HandleAsync(
            CreateOutboxMessage(1, automation.PublishMarkerSetUtc!.Value.AddMinutes(11)), CancellationToken.None);

        VerifyRunStarted(automation, Times.Once());
    }

    [Fact]
    public async Task HandleAsync_MessageCreatedShortlyAfterTheMarkerWasSet_IsStillSkipped()
    {
        // Another server's clock runs ahead of the one that published.
        var automation = CreateAutomationPublishedAfter(10);
        SetupAutomations(automation);

        await _handler.HandleAsync(
            CreateOutboxMessage(9, automation.PublishMarkerSetUtc!.Value.AddMinutes(5)), CancellationToken.None);

        VerifyNoRunStarted();
    }

    [Fact]
    public async Task HandleAsync_MarkerWithoutTheTimeItWasSet_ExecutesRun()
    {
        var automation = CreateAutomationPublishedAfter(10);
        automation.PublishMarkerSetUtc = null;
        SetupAutomations(automation);

        await _handler.HandleAsync(CreateOutboxMessage(9), CancellationToken.None);

        VerifyRunStarted(automation, Times.Once());
    }

    [Fact]
    public async Task HandleAsync_PublishedSnapshot_ReadsTheMarkerFromTheLiveAutomation()
    {
        var automation = new AutomationBuilder().WithTrigger("myTrigger").WithPublishedVersion(1).Build();
        automation.PublishedAfterMessageId = 10;
        automation.PublishMarkerSetUtc = DateTime.UtcNow;
        SetupAutomations(automation);

        // A snapshot never carries the marker.
        var snapshot = new AutomationBuilder().WithId(automation.Id).WithTrigger("myTrigger").Build();
        _versionService.Setup(v => v.GetVersionSnapshotAsync<Automation>(automation.Id, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);

        await _handler.HandleAsync(CreateOutboxMessage(9), CancellationToken.None);

        VerifyNoRunStarted();
    }

    [Fact]
    public async Task HandleAsync_AutomationSavedSinceTheMarkerWasSet_StillRunsNewEventsWithLowerIds()
    {
        // Numbering started again from 1 after publishing, and a draft was saved a moment ago.
        var automation = CreateAutomationPublishedAfter(10);
        automation.PublishMarkerSetUtc = DateTime.UtcNow.AddHours(-2);
        automation.DateModified = DateTime.UtcNow;
        SetupAutomations(automation);

        await _handler.HandleAsync(CreateOutboxMessage(1), CancellationToken.None);

        VerifyRunStarted(automation, Times.Once());
    }

    private static Automation CreateAutomationPublishedAfter(long? messageId)
    {
        var automation = new AutomationBuilder().WithId(Guid.NewGuid()).WithTrigger("myTrigger").Build();
        automation.PublishedAfterMessageId = messageId;
        automation.PublishMarkerSetUtc = messageId is null ? null : DateTime.UtcNow;
        return automation;
    }

    private void SetupAutomations(params Automation[] automations)
        => _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(automations);

    private OutboxMessage CreateOutboxMessage(long id, DateTime? createdUtc = null, TriggerEventMessage? body = null) => new()
    {
        Id = id,
        Topic = OutboxTriggerDispatcher.TopicName,
        Body = SerializeMessage(body ?? CreateEvent()),
        CreatedUtc = createdUtc ?? DateTime.UtcNow,
    };

    private void VerifyRunStarted(Automation automation, Times times)
        => _executor.Verify(e => e.ExecuteAsync(
            automation,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), times);

    [Fact]
    public async Task HandleAsync_NoMatchingAutomations_DoesNotExecute()
    {
        var automation = CreatePublishedAutomation("otherTrigger");
        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "system",
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_DraftAutomation_DoesNotExecute()
    {
        Automation automation = new AutomationBuilder()
            .WithTrigger("myTrigger")
            .AsDraft();

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "system",
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_MultipleMatchingAutomations_ExecutesAll()
    {
        var a1 = CreatePublishedAutomation("myTrigger");
        var a2 = CreatePublishedAutomation("myTrigger");

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { a1, a2 });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "system",
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Exactly(2));
    }

    [Fact]
    public async Task HandleAsync_AutomationOverRateLimit_SkipsItAndRunsTheOthersWithoutThrowing()
    {
        var a1 = CreatePublishedAutomation("myTrigger");
        var overLimit = CreatePublishedAutomation("myTrigger");
        var a3 = CreatePublishedAutomation("myTrigger");

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { a1, overLimit, a3 });

        _executor.Setup(e => e.ExecuteAsync(
                It.Is<Automation>(a => a.Id == overLimit.Id),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>>()))
            .ThrowsAsync(new RateLimitExceededException(overLimit.Id, "over the limit"));

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "system",
        });

        // A throw here would fail the outbox message and retry it, re-running a1 each time.
        await Should.NotThrowAsync(() => _handler.HandleAsync(body, CancellationToken.None));

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Exactly(3));
    }

    [Fact]
    public async Task HandleAsync_OnlyMatchingAutomationOverRateLimit_ThrowsSoTheOutboxRetriesTheEvent()
    {
        var overLimit = CreatePublishedAutomation("myTrigger");

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { overLimit });

        _executor.Setup(e => e.ExecuteAsync(
                It.Is<Automation>(a => a.Id == overLimit.Id),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>>()))
            .ThrowsAsync(new RateLimitExceededException(overLimit.Id, "over the limit"));

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "system",
        });

        // Nothing else ran on this attempt, so a retry can't start a duplicate run.
        await Should.ThrowAsync<RateLimitExceededException>(() => _handler.HandleAsync(body, CancellationToken.None));
    }

    [Fact]
    public async Task HandleAsync_TargetedAutomationOverRateLimit_ThrowsSoTheOutboxRetriesTheEvent()
    {
        // The webhook case: siblings share the trigger alias, but the event targets one automation.
        var target = new AutomationBuilder().WithId(Guid.NewGuid()).WithTrigger("myTrigger").Build();
        var sibling = new AutomationBuilder().WithId(Guid.NewGuid()).WithTrigger("myTrigger").Build();

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { target, sibling });

        _executor.Setup(e => e.ExecuteAsync(
                It.Is<Automation>(a => a.Id == target.Id),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>>()))
            .ThrowsAsync(new RateLimitExceededException(target.Id, "over the limit"));

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "webhook",
            TargetAutomationId = target.Id,
        });

        await Should.ThrowAsync<RateLimitExceededException>(() => _handler.HandleAsync(body, CancellationToken.None));

        _executor.Verify(e => e.ExecuteAsync(
            It.Is<Automation>(a => a.Id == sibling.Id),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_OneAutomationsTriggerSettingsFailToResolve_SkipsItAndRunsTheOthersWithoutThrowing()
    {
        var broken = BuildContentSavedAutomationWithUnresolvableSettings();
        var healthy = new AutomationBuilder()
            .WithTrigger("umbracoAutomate.contentSaved", new Dictionary<string, object?> { ["contentTypes"] = "" })
            .Build();

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { broken, healthy });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
        });

        // A throw here would fail the outbox message: the healthy automation would never run,
        // or would run again on each retry if it came first, until the event was dead-lettered.
        await Should.NotThrowAsync(() => _handler.HandleAsync(body, CancellationToken.None));

        _executor.Verify(e => e.ExecuteAsync(
            It.Is<Automation>(a => a.Id == healthy.Id),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Once);

        // Never run unfiltered: with no resolved settings the trigger's filter would match anything.
        _executor.Verify(e => e.ExecuteAsync(
            It.Is<Automation>(a => a.Id == broken.Id),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_OnlyMatchingAutomationsTriggerSettingsFailToResolve_SkipsItWithoutThrowing()
    {
        var broken = BuildContentSavedAutomationWithUnresolvableSettings();

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { broken });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
        });

        // Unlike a rate limit, a settings failure isn't transient: retrying would fail the same
        // way every time, so the event is dropped for this automation rather than retried.
        await Should.NotThrowAsync(() => _handler.HandleAsync(body, CancellationToken.None));

        VerifyNoRunStarted();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task HandleAsync_OneOfThreeFails_RunsTheOthersOnceAndRetriesOnlyThatOne(int failingIndex)
    {
        var automations = SetupThreeAutomations();
        var failing = automations[failingIndex];
        SetupExecuteToThrow(failing, new InvalidOperationException("broken"));

        await Should.NotThrowAsync(() => _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None));

        automations.ShouldAllBe(a => _executed.Count(id => id == a.Id) == 1);
        ReadRetries().ShouldHaveSingleItem().TargetAutomationId.ShouldBe(failing.Id);
    }

    [Fact]
    public async Task HandleAsync_TwoOfThreeFail_WritesAMessageForEach()
    {
        var automations = SetupThreeAutomations();
        SetupExecuteToThrow(automations[0], new InvalidOperationException("broken"));
        SetupExecuteToThrow(automations[2], new InvalidOperationException("broken"));

        await _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None);

        _executed.ShouldBe(automations.Select(a => a.Id));
        ReadRetries().Select(r => r.TargetAutomationId).ShouldBe([automations[0].Id, automations[2].Id]);
    }

    [Fact]
    public async Task HandleAsync_OneOfThreeFails_TheRetryCarriesTheWholeEvent()
    {
        var failing = SetupThreeAutomations()[1];
        SetupExecuteToThrow(failing, new InvalidOperationException("broken"));
        var raisedUtc = DateTime.UtcNow.AddHours(-1);
        var original = new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "user",
            InitiatorId = "initiator",
            OutputData = """{"contentName":"Page"}""",
            OutputTypeName = "Some.Output, Some.Assembly",
            IdempotencyKey = "first-key",
            OriginRunId = Guid.NewGuid(),
            OriginAutomationChain = [Guid.NewGuid(), Guid.NewGuid()],
        };

        await _handler.HandleAsync(CreateOutboxMessage(7, raisedUtc, original), CancellationToken.None);

        var expectedKey = $"retry:7:{failing.Id}";
        var message = _inserted.ShouldHaveSingleItem();
        message.Topic.ShouldBe(OutboxTriggerDispatcher.TopicName);
        message.IdempotencyKey.ShouldBe(expectedKey);
        message.CreatedUtc.ShouldBe(DateTime.UtcNow, TimeSpan.FromMinutes(1));

        var retry = ReadRetries().ShouldHaveSingleItem();
        retry.TriggerAlias.ShouldBe(original.TriggerAlias);
        retry.InitiatorType.ShouldBe(original.InitiatorType);
        retry.InitiatorId.ShouldBe(original.InitiatorId);
        retry.OutputData.ShouldBe(original.OutputData);
        retry.OutputTypeName.ShouldBe(original.OutputTypeName);
        retry.OriginRunId.ShouldBe(original.OriginRunId);
        retry.OriginAutomationChain.ShouldBe(original.OriginAutomationChain);
        retry.TargetAutomationId.ShouldBe(failing.Id);
        retry.IdempotencyKey.ShouldBe(expectedKey);
        retry.RetryOfMessageId.ShouldBe(7);
        retry.RetryOfCreatedUtc.ShouldBe(raisedUtc);
    }

    [Fact]
    public async Task HandleAsync_OneOfThreeFails_CountsTheRetryAsPublished()
    {
        SetupExecuteToThrow(SetupThreeAutomations()[1], new InvalidOperationException("broken"));
        long published = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == _meter && instrument.Name == "automate.outbox.published")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => published += measurement);
        listener.Start();

        await _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None);

        published.ShouldBe(1);
    }

    [Fact]
    public async Task HandleAsync_OnlyMatchFails_ThrowsSoTheMessageItselfIsRetried()
    {
        var failing = CreateAutomationPublishedAfter(null);
        SetupAutomations(failing);
        SetupExecuteToThrow(failing, new InvalidOperationException("broken"));

        await Should.ThrowAsync<InvalidOperationException>(
            () => _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None));

        _inserted.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_TargetedAutomationFails_ThrowsSoTheMessageItselfIsRetried()
    {
        var failing = SetupThreeAutomations()[1];
        SetupExecuteToThrow(failing, new InvalidOperationException("broken"));

        await Should.ThrowAsync<InvalidOperationException>(
            () => _handler.HandleAsync(CreateOutboxMessage(7, body: CreateEvent(failing.Id)), CancellationToken.None));

        _executed.ShouldBe([failing.Id]);
        _inserted.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_BodyOnlyAndOneOfThreeFails_Throws()
    {
        // With no message there is no ID to make the retry's key from.
        SetupExecuteToThrow(SetupThreeAutomations()[0], new InvalidOperationException("broken"));

        await Should.ThrowAsync<InvalidOperationException>(
            () => _handler.HandleAsync(CreateOutboxMessage(7).Body, CancellationToken.None));

        _inserted.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_TheRetryCannotBeWritten_ThrowsSoTheWholeMessageIsRetried()
    {
        SetupExecuteToThrow(SetupThreeAutomations()[1], new InvalidOperationException("broken"));
        _outboxStore.Setup(o => o.InsertAsync(It.IsAny<OutboxMessage>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("no database"));

        await Should.ThrowAsync<IOException>(
            () => _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None));
    }

    public static TheoryData<Exception> ErrorsOfTheWholeNode => new()
    {
        new NodeNotEligibleException("topic"),
        new AutomationEngineNotRunningException(),
        new AutomateNotReadyException(new InvalidOperationException("migration failed")),
    };

    [Theory]
    [MemberData(nameof(ErrorsOfTheWholeNode))]
    public async Task HandleAsync_TheNodeCannotRunAutomations_ThrowsAndStopsTheWholeMessage(Exception error)
    {
        var automations = SetupThreeAutomations();
        SetupExecuteToThrow(automations[0], error);

        var thrown = await Should.ThrowAsync<Exception>(
            () => _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None));

        thrown.ShouldBeSameAs(error);
        _executed.ShouldBe([automations[0].Id]);
        _inserted.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_CancelledByTheCaller_ThrowsAndStopsTheWholeMessage()
    {
        using var cancellation = new CancellationTokenSource();
        var automations = SetupThreeAutomations();
        SetupExecute(automations[0], () =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });

        await Should.ThrowAsync<OperationCanceledException>(
            () => _handler.HandleAsync(CreateOutboxMessage(7), cancellation.Token));

        _executed.ShouldBe([automations[0].Id]);
        _inserted.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_ATimeoutInOneAutomation_IsThatAutomationsOwnError()
    {
        var automations = SetupThreeAutomations();
        SetupExecuteToThrow(automations[0], new TaskCanceledException("timed out"));

        await _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None);

        _executed.ShouldBe(automations.Select(a => a.Id));
        ReadRetries().ShouldHaveSingleItem().TargetAutomationId.ShouldBe(automations[0].Id);
    }

    [Fact]
    public async Task HandleAsync_TriggerFilterThrowsForOneAutomation_RetriesOnlyThatOne()
    {
        var trigger = new Mock<ITrigger>();
        trigger.Setup(t => t.Alias).Returns("myTrigger");
        trigger.Setup(t => t.SettingsType).Returns(typeof(object));
        trigger.Setup(t => t.OutputType).Returns(typeof(ContentSavedTriggerOutput));
        trigger.Setup(t => t.RequiredSections).Returns([]);
        trigger.Setup(t => t.ResolveSettings(It.IsAny<Dictionary<string, object?>>()))
            .Returns((Dictionary<string, object?> settings) => settings["filter"]);
        trigger.Setup(t => t.CanHandle(It.IsAny<object>(), "matches")).Returns(true);
        trigger.Setup(t => t.CanHandle(It.IsAny<object>(), "throws")).Throws(new InvalidOperationException("broken filter"));
        var failing = CreateAutomationWithFilter("throws");
        var healthy = CreateAutomationWithFilter("matches");
        SetupAutomations(failing, healthy);
        var handler = CreateHandler([], new TriggerCollection(() => [trigger.Object]));

        await handler.HandleAsync(CreateOutboxMessage(7, body: CreateContentSavedEvent("myTrigger")), CancellationToken.None);

        _executed.ShouldBe([healthy.Id]);
        ReadRetries().ShouldHaveSingleItem().TargetAutomationId.ShouldBe(failing.Id);
    }

    [Fact]
    public async Task HandleAsync_DispatchAuthorizerThrowsForOneAutomation_RetriesOnlyThatOne()
    {
        const string trigger = "umbracoAutomate.contentSaved";
        var failing = new AutomationBuilder().WithId(Guid.NewGuid()).WithTrigger(trigger).Build();
        var healthy = new AutomationBuilder().WithId(Guid.NewGuid()).WithTrigger(trigger).Build();
        SetupAutomations(failing, healthy);
        var authorizer = new Mock<ITriggerDispatchAuthorizer>();
        authorizer.Setup(a => a.AuthorizeAsync(It.IsAny<TriggerDispatchAuthorizationContext>(), It.IsAny<CancellationToken>()))
            .Returns((TriggerDispatchAuthorizationContext context, CancellationToken _) => context.Automation.Id == failing.Id
                ? throw new InvalidOperationException("broken authoriser")
                : Task.FromResult(AutomationAuthorizationResult.Success));

        await CreateHandler([authorizer.Object])
            .HandleAsync(CreateOutboxMessage(7, body: CreateContentSavedEvent(trigger)), CancellationToken.None);

        _executed.ShouldBe([healthy.Id]);
        ReadRetries().ShouldHaveSingleItem().TargetAutomationId.ShouldBe(failing.Id);
    }

    [Fact]
    public async Task HandleAsync_PublishedVersionCannotBeRead_RetriesOnlyThatOne()
    {
        var failing = new AutomationBuilder().WithId(Guid.NewGuid()).WithTrigger("myTrigger").WithPublishedVersion(1).Build();
        var healthy = CreateAutomationPublishedAfter(null);
        SetupAutomations(failing, healthy);
        _versionService.Setup(v => v.GetVersionSnapshotAsync<Automation>(failing.Id, 1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new JsonException("broken snapshot"));

        await _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None);

        _executed.ShouldBe([healthy.Id]);
        ReadRetries().ShouldHaveSingleItem().TargetAutomationId.ShouldBe(failing.Id);
    }

    [Fact]
    public async Task HandleAsync_HandledAgainAfterWritingARetry_LeavesThatAutomationOut()
    {
        var automations = SetupThreeAutomations();
        SetupExistingRetries(7, automations[1]);

        await _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None);

        _executed.ShouldBe([automations[0].Id, automations[2].Id]);
    }

    [Fact]
    public async Task HandleAsync_HandledAgainAndTheOnlyMatchHasARetry_StartsNothing()
    {
        var automation = CreateAutomationPublishedAfter(null);
        SetupAutomations(automation);
        SetupExistingRetries(7, automation);

        await _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None);

        _executed.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_HandledAgainWithOneMatchLeftOverRateLimit_ThrowsSoTheMessageItselfIsRetried()
    {
        var overLimit = CreateAutomationPublishedAfter(null);
        var hasRetry = CreateAutomationPublishedAfter(null);
        SetupAutomations(overLimit, hasRetry);
        SetupExistingRetries(7, hasRetry);
        SetupExecuteToThrow(overLimit, new RateLimitExceededException(overLimit.Id, "over the limit"));

        await Should.ThrowAsync<RateLimitExceededException>(
            () => _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None));
    }

    [Fact]
    public async Task HandleAsync_RetryOfAnEventFromBeforePublishing_IsSkippedDespiteItsOwnHigherId()
    {
        // Unpublished and published again after the event was raised, so the marker is past the event
        // but not past the message that retries it.
        var automation = CreateAutomationPublishedAfter(10);
        SetupAutomations(automation);

        await _handler.HandleAsync(
            CreateOutboxMessage(11, body: CreateRetry(automation, 7, DateTime.UtcNow)), CancellationToken.None);

        _executed.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_RetryWrittenLongAfterPublishing_IsJudgedByWhenTheEventWasRaised()
    {
        var automation = CreateAutomationPublishedAfter(20);
        SetupAutomations(automation);
        var publishedUtc = automation.PublishMarkerSetUtc!.Value;

        await _handler.HandleAsync(
            CreateOutboxMessage(11, publishedUtc.AddMinutes(11), CreateRetry(automation, 7, publishedUtc)),
            CancellationToken.None);

        _executed.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_RetryOfAnEventRaisedAfterPublishing_StartsTheAutomation()
    {
        var automation = CreateAutomationPublishedAfter(6);
        SetupAutomations(automation);

        await _handler.HandleAsync(
            CreateOutboxMessage(11, body: CreateRetry(automation, 7, DateTime.UtcNow)), CancellationToken.None);

        _executed.ShouldBe([automation.Id]);
    }

    [Fact]
    public async Task HandleAsync_OneOfThreeOverRateLimit_IsSkippedWithoutARetry()
    {
        var automations = SetupThreeAutomations();
        SetupExecuteToThrow(automations[1], new RateLimitExceededException(automations[1].Id, "over the limit"));

        await _handler.HandleAsync(CreateOutboxMessage(7), CancellationToken.None);

        _executed.ShouldBe(automations.Select(a => a.Id));
        _inserted.ShouldBeEmpty();
    }

    private Automation[] SetupThreeAutomations()
    {
        Automation[] automations =
        [
            CreateAutomationPublishedAfter(null),
            CreateAutomationPublishedAfter(null),
            CreateAutomationPublishedAfter(null),
        ];
        SetupAutomations(automations);

        return automations;
    }

    private void SetupExecuteToThrow(Automation automation, Exception error)
        => SetupExecute(automation, () => throw error);

    private void SetupExecute(Automation automation, Func<Task<Guid>> execute)
        => _executor.Setup(e => e.ExecuteAsync(
                It.Is<Automation>(a => a.Id == automation.Id),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>>()))
            .Returns(() =>
            {
                _executed.Add(automation.Id);
                return execute();
            });

    private void SetupExistingRetries(long messageId, params Automation[] automations)
    {
        var existing = automations.Select(a => $"retry:{messageId}:{a.Id}").ToHashSet();
        _outboxStore.Setup(o => o.GetExistingIdempotencyKeysAsync(
                OutboxTriggerDispatcher.TopicName, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IReadOnlyCollection<string> keys, CancellationToken _) => keys.Where(existing.Contains).ToHashSet());
    }

    private List<TriggerEventMessage> ReadRetries()
        => _inserted.ConvertAll(m => JsonSerializer.Deserialize<TriggerEventMessage>(m.Body, JsonOptions.Default)!);

    private static TriggerEventMessage CreateEvent(Guid? targetAutomationId = null) => new()
    {
        TriggerAlias = "myTrigger",
        InitiatorType = "system",
        TargetAutomationId = targetAutomationId,
    };

    private static TriggerEventMessage CreateContentSavedEvent(string triggerAlias) => new()
    {
        TriggerAlias = triggerAlias,
        InitiatorType = "system",
        OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
    };

    private static TriggerEventMessage CreateRetry(Automation automation, long originalId, DateTime originalCreatedUtc)
    {
        var retry = CreateEvent(automation.Id);
        retry.RetryOfMessageId = originalId;
        retry.RetryOfCreatedUtc = originalCreatedUtc;

        return retry;
    }

    private static Automation CreateAutomationWithFilter(string filter)
        => new AutomationBuilder()
            .WithId(Guid.NewGuid())
            .WithTrigger("myTrigger", new Dictionary<string, object?> { ["filter"] = filter })
            .Build();

    [Fact]
    public async Task HandleAsync_TargetAutomationId_RunsOnlyTargetedAutomation()
    {
        // Two published automations share the alias (the webhook fan-out scenario). The event
        // targets exactly one — only that automation should run, never the sibling.
        var target = new AutomationBuilder().WithId(Guid.NewGuid()).WithTrigger("myTrigger").Build();
        var sibling = new AutomationBuilder().WithId(Guid.NewGuid()).WithTrigger("myTrigger").Build();

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { target, sibling });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "webhook",
            TargetAutomationId = target.Id,
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            target,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Once);

        _executor.Verify(e => e.ExecuteAsync(
            sibling,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_TargetAutomationId_NoMatch_DoesNotExecute()
    {
        // The targeted automation isn't among the published set (deleted/unpublished since the
        // event was queued) — drop rather than fall back to firing the alias siblings.
        var sibling = CreatePublishedAutomation("myTrigger");

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { sibling });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "webhook",
            TargetAutomationId = Guid.NewGuid(),
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WithOutputData_DeserializesAndPassesToExecutor()
    {
        var automation = CreatePublishedAutomation("myTrigger");
        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        Dictionary<string, object?>? capturedData = null;
        _executor.Setup(e => e.ExecuteAsync(
                It.IsAny<Automation>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>>()))
            .Callback<Automation, string, string?, Dictionary<string, object?>?, CancellationToken, IReadOnlyList<Guid>?>(
                (_, _, _, data, _, _) => capturedData = data)
            .ReturnsAsync(Guid.NewGuid());

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "system",
            OutputData = "{\"contentName\":\"Hello\"}",
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        capturedData.ShouldNotBeNull();
        capturedData.ShouldContainKey("contentName");
    }

    [Fact]
    public async Task HandleAsync_NodeIneligible_ThrowsNodeNotEligibleException()
    {
        // Defensive race-guard: eligibility flipped between the dispatcher's pre-claim
        // filter and HandleAsync. Throw so the dispatcher releases the claim back to
        // Pending (rather than silently completing and losing the trigger event).
        _nodeEligibility.Setup(e => e.CanExecuteWorkflows()).Returns(false);

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "system",
        });

        await Should.ThrowAsync<NodeNotEligibleException>(
            () => _handler.HandleAsync(body, CancellationToken.None));

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public void CanProcessNow_DelegatesToEligibilityService()
    {
        _nodeEligibility.Setup(e => e.CanExecuteWorkflows()).Returns(false);
        _handler.CanProcessNow().ShouldBeFalse();

        _nodeEligibility.Setup(e => e.CanExecuteWorkflows()).Returns(true);
        _handler.CanProcessNow().ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_TriggerSettingsFilter_SkipsNonMatchingAutomation()
    {
        var allowedTypeKey = Guid.NewGuid();
        var blockedTypeKey = Guid.NewGuid();

        var matching = new AutomationBuilder()
            .WithTrigger("umbracoAutomate.contentSaved", new Dictionary<string, object?>
            {
                ["contentTypes"] = allowedTypeKey.ToString(),
            })
            .Build();

        var nonMatching = new AutomationBuilder()
            .WithTrigger("umbracoAutomate.contentSaved", new Dictionary<string, object?>
            {
                ["contentTypes"] = blockedTypeKey.ToString(),
            })
            .Build();

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { matching, nonMatching });

        var output = new ContentSavedTriggerOutput
        {
            ContentKey = Guid.NewGuid(),
            ContentName = "Page",
            ContentTypeKey = allowedTypeKey,
            ContentTypeAlias = "blogPost",
        };

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(output, JsonOptions.Default),
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            matching,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Once);

        _executor.Verify(e => e.ExecuteAsync(
            nonMatching,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_TriggerSettingsFilter_EmptyFilterMatchesAll()
    {
        var automation = new AutomationBuilder()
            .WithTrigger("umbracoAutomate.contentSaved")
            .Build();

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var output = new ContentSavedTriggerOutput
        {
            ContentKey = Guid.NewGuid(),
            ContentName = "Page",
            ContentTypeKey = Guid.NewGuid(),
            ContentTypeAlias = "blogPost",
        };

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(output, JsonOptions.Default),
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            automation,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<Guid>>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_ChainLengthExceedsLimit_DropsEvent()
    {
        // Belt-and-braces backstop: even if a per-trigger SkipAutomationOriginatedEvents
        // toggle is off, runaway cascades stop here when the chain grows past the limit.
        var handler = new TriggerEventHandler(
            _automationService.Object,
            Mock.Of<IEntityVersionService>(),
            _executor.Object,
            _nodeEligibility.Object,
            _triggers,
            _serviceAccountResolver.Object,
            new SectionAccessChecker(),
            _dispatchAuthorizers,
            CreateExecutionOptionsMonitor(maxChainDepth: 3),
            _outboxStore.Object,
            CreateMetrics(),
            Mock.Of<ILogger<TriggerEventHandler>>());

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "myTrigger",
            InitiatorType = "system",
            OriginRunId = Guid.NewGuid(),
            OriginAutomationChain = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()],
        });

        await handler.HandleAsync(body, CancellationToken.None);

        _automationService.Verify(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()), Times.Never);
        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_SkipOnCycle_AutomationInChain_SkipsAsCycle()
    {
        // Direct self-loop: A's action saves → event chain contains A → A would re-trigger
        // itself → drop. Models the "save inside an automation re-fires the same automation"
        // scenario the loop-prevention is built for.
        var automationId = Guid.NewGuid();
        var automation = BuildContentSavedAutomation(automationId, AutomationOriginatedEventBehavior.SkipOnCycle);

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
            OriginRunId = Guid.NewGuid(),
            OriginAutomationChain = [automationId],
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_NoSavedTriggerSettings_AutomationInChain_SkipsAsCycleByDefault(bool nullSettings)
    {
        // An automation created through the Management API can carry `settings: {}` (or
        // none at all). Loop protection must still apply the settings type's default
        // (SkipOnCycle) instead of letting the automation re-trigger itself.
        var automationId = Guid.NewGuid();
        var automation = new AutomationBuilder()
            .WithId(automationId)
            .WithTrigger("umbracoAutomate.contentSaved")
            .Build();
        automation.Trigger!.Settings = nullSettings ? null! : [];

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
            OriginRunId = Guid.NewGuid(),
            OriginAutomationChain = [automationId],
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        VerifyNoRunStarted();
    }

    [Fact]
    public async Task HandleAsync_SkipOnCycle_OutputNotDeserializable_StillSkipsAsCycle()
    {
        // The settings filter can't run on output that doesn't match the trigger's output
        // type, but loop protection only needs the saved settings, so it must still apply.
        var automationId = Guid.NewGuid();
        var automation = BuildContentSavedAutomation(automationId, AutomationOriginatedEventBehavior.SkipOnCycle);

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = """{"contentKey":"not-a-guid"}""",
            OriginRunId = Guid.NewGuid(),
            OriginAutomationChain = [automationId],
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        VerifyNoRunStarted();
    }

    [Fact]
    public async Task HandleAsync_NoSavedTriggerSettings_AutomationNotInChain_Runs()
    {
        // The default only blocks a cycle: an event caused by another automation still
        // starts a run, and empty settings still match every item.
        var automation = new AutomationBuilder()
            .WithTrigger("umbracoAutomate.contentSaved")
            .Build();

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
            OriginRunId = Guid.NewGuid(),
            OriginAutomationChain = [Guid.NewGuid()],
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_SkipOnCycle_PingPongAtoBtoA_SkipsA()
    {
        // Indirect cycle: A's action saved content, B fired, B's action saved again, the
        // resulting chain is [A, B]. A receiving that event finds itself in the chain and
        // skips — proving the chain catches A → B → A patterns where a single-ID compare
        // would have missed it.
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var automationA = BuildContentSavedAutomation(idA, AutomationOriginatedEventBehavior.SkipOnCycle);

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automationA });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
            OriginRunId = Guid.NewGuid(),
            OriginAutomationChain = [idA, idB],
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_SkipOnCycle_AutomationNotInChain_RunsWithChainPropagated()
    {
        // Pure observer: B is listening to content saves but isn't part of any cycle
        // upstream. Chain is [A], B is not in it, so B runs — and inherits the chain so
        // its own side effects extend it correctly. SkipAlways behavior would block this;
        // SkipOnCycle is the more precise default.
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var automationB = BuildContentSavedAutomation(idB, AutomationOriginatedEventBehavior.SkipOnCycle);

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automationB });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
            OriginRunId = Guid.NewGuid(),
            OriginAutomationChain = [idA],
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            automationB,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.Is<IReadOnlyList<Guid>>(c => c != null && c.SequenceEqual(new[] { idA }))), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_SkipAlways_BlocksAnyAutomationOriginatedEvent()
    {
        // Strict mode: this trigger should only fire on external input. Any chain — even
        // one that doesn't contain this automation — drops the event.
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var automationB = BuildContentSavedAutomation(idB, AutomationOriginatedEventBehavior.SkipAlways);

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automationB });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
            OriginRunId = Guid.NewGuid(),
            OriginAutomationChain = [idA],
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_Run_IgnoresChainAndAlwaysFires()
    {
        // Operator opted into "Run" — chains are intentional, fire even when this automation
        // is in the chain. Chain-length backstop is the only remaining safety net.
        var automationId = Guid.NewGuid();
        var automation = BuildContentSavedAutomation(automationId, AutomationOriginatedEventBehavior.Run);

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
            OriginRunId = Guid.NewGuid(),
            OriginAutomationChain = [automationId],
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            automation,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_NoOriginChain_RunsRegardlessOfBehavior()
    {
        // User-initiated save: no chain → no origin-aware filtering applies. SkipAlways
        // explicitly should still permit this case because no automation caused the event.
        var automation = BuildContentSavedAutomation(Guid.NewGuid(), AutomationOriginatedEventBehavior.SkipAlways);

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "user",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            automation,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.Is<IReadOnlyList<Guid>>(c => c != null && c.Count == 0)), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_ServiceAccountLacksNodeAccess_SkipsAutomation()
    {
        // Trigger emits a Content node the service account is forbidden to access (outside
        // its start-node path). Section access alone passes; node-level guard must reject.
        var automation = new AutomationBuilder()
            .WithTrigger("umbracoAutomate.contentSaved")
            .Build();

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var triggerOutput = BuildContentSavedOutput();
        _nodeAuthorizer.Setup(a => a.AuthorizeContentAsync(
                It.IsAny<IUser>(),
                triggerOutput.ContentKey,
                It.IsAny<IReadOnlySet<string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Fail("Outside start-node path."));

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(triggerOutput, JsonOptions.Default),
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_ServiceAccountLacksTriggerSection_SkipsAutomation()
    {
        // Trigger requires `content`; service account only has `media` → runtime guard skips
        // the automation without starting a run. Models post-publish service-account downgrade.
        var automation = new AutomationBuilder()
            .WithTrigger("umbracoAutomate.contentSaved")
            .Build();

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        _serviceAccountResolver.Setup(r => r.GetServiceAccountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUser>(u => u.AllowedSections == new[] { "media" }));

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_ServiceAccountMissing_SkipsAutomationWithSectionedTrigger()
    {
        var automation = new AutomationBuilder()
            .WithTrigger("umbracoAutomate.contentSaved")
            .Build();

        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        _serviceAccountResolver.Setup(r => r.GetServiceAccountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IUser?)null);

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
        });

        await _handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_FirstAuthorizerDenial_ShortCircuitsRemainingAuthorizers()
    {
        // Two authorisers, both would deny — but only the first should be consulted. Proves
        // the collection iteration short-circuits on first failure rather than running the
        // whole chain.
        var first = new RecordingAuthorizer(deny: true, reason: "first");
        var second = new RecordingAuthorizer(deny: true, reason: "second");

        var modelResolver = new EditableModelResolver(new ConfigurationReferenceResolver(new ConfigurationBuilder().Build()));
        var triggers = new TriggerCollection(() => new ITrigger[]
        {
            new ContentSavedTrigger(new TriggerInfrastructure(modelResolver)),
        });

        var authorisers = new TriggerDispatchAuthorizerCollection(
            () => new ITriggerDispatchAuthorizer[] { first, second });

        var handler = new TriggerEventHandler(
            _automationService.Object,
            Mock.Of<IEntityVersionService>(),
            _executor.Object,
            _nodeEligibility.Object,
            triggers,
            _serviceAccountResolver.Object,
            new SectionAccessChecker(),
            authorisers,
            CreateExecutionOptionsMonitor(),
            _outboxStore.Object,
            CreateMetrics(),
            Mock.Of<ILogger<TriggerEventHandler>>());

        var automation = new AutomationBuilder().WithTrigger("umbracoAutomate.contentSaved").Build();
        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
        });

        await handler.HandleAsync(body, CancellationToken.None);

        first.Calls.ShouldBe(1);
        second.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task HandleAsync_EmptyAuthorizerCollection_AllowsDispatch()
    {
        // Section gate is enough on its own: with no authorisers registered, a trigger that
        // passes section access (or has no section requirements) should dispatch normally.
        // Matches the manual / scheduled trigger code path where no node-scoping applies.
        var modelResolver = new EditableModelResolver(new ConfigurationReferenceResolver(new ConfigurationBuilder().Build()));
        var triggers = new TriggerCollection(() => new ITrigger[]
        {
            new ContentSavedTrigger(new TriggerInfrastructure(modelResolver)),
        });

        var authorisers = new TriggerDispatchAuthorizerCollection(
            () => Array.Empty<ITriggerDispatchAuthorizer>());

        var handler = new TriggerEventHandler(
            _automationService.Object,
            Mock.Of<IEntityVersionService>(),
            _executor.Object,
            _nodeEligibility.Object,
            triggers,
            _serviceAccountResolver.Object,
            new SectionAccessChecker(),
            authorisers,
            CreateExecutionOptionsMonitor(),
            _outboxStore.Object,
            CreateMetrics(),
            Mock.Of<ILogger<TriggerEventHandler>>());

        var automation = new AutomationBuilder().WithTrigger("umbracoAutomate.contentSaved").Build();
        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { automation });

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = "umbracoAutomate.contentSaved",
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(BuildContentSavedOutput(), JsonOptions.Default),
        });

        await handler.HandleAsync(body, CancellationToken.None);

        _executor.Verify(e => e.ExecuteAsync(
            automation,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_BatchAllItemsAllowed_RunReceivesAllItems()
    {
        var (batch, _, _) = BuildMixedContentSavedBatch();
        var captured = CaptureRunData();
        await HandleBatchAsync(batch, CreatePublishedAutomation(ContentBatchSavedAlias));

        GetItemKeys(captured()).ShouldBe(batch.Items.Select(i => i.ContentKey.ToString()));
    }

    [Fact]
    public async Task HandleAsync_BatchMixedAccess_RunReceivesOnlyAllowedItems()
    {
        var (batch, allowedKey, deniedKey) = BuildMixedContentSavedBatch();
        DenyContentNode(deniedKey);
        var captured = CaptureRunData();

        await HandleBatchAsync(batch, CreatePublishedAutomation(ContentBatchSavedAlias));

        GetItemKeys(captured()).ShouldBe([allowedKey.ToString()]);
    }

    [Fact]
    public async Task HandleAsync_BatchMixedAccess_RunCountMatchesAllowedItems()
    {
        var (batch, _, deniedKey) = BuildMixedContentSavedBatch();
        DenyContentNode(deniedKey);
        var captured = CaptureRunData();

        await HandleBatchAsync(batch, CreatePublishedAutomation(ContentBatchSavedAlias));

        captured()!["count"].ShouldBe(1L);
    }

    [Fact]
    public async Task HandleAsync_BatchNoItemsAllowed_SkipsAutomation()
    {
        var (batch, allowedKey, deniedKey) = BuildMixedContentSavedBatch();
        DenyContentNode(allowedKey);
        DenyContentNode(deniedKey);

        await HandleBatchAsync(batch, CreatePublishedAutomation(ContentBatchSavedAlias));

        VerifyNoRunStarted();
    }

    [Fact]
    public async Task HandleAsync_BatchSettingsMatchedOnlyByDeniedItem_SkipsAutomation()
    {
        // Batch settings filters match if *any* item matches. When the only matching item is
        // one the service account can't see, the run must not fire — firing would itself
        // reveal that a hidden node of that type changed.
        var (batch, _, deniedKey) = BuildMixedContentSavedBatch();
        DenyContentNode(deniedKey);
        var deniedTypeKey = batch.Items.Single(i => i.ContentKey == deniedKey).ContentTypeKey;
        var automation = new AutomationBuilder()
            .WithTrigger(ContentBatchSavedAlias, new Dictionary<string, object?>
            {
                ["contentTypes"] = deniedTypeKey.ToString(),
            })
            .Build();

        await HandleBatchAsync(batch, automation);

        VerifyNoRunStarted();
    }

    [Fact]
    public async Task HandleAsync_BatchSettingsMatchedByAllowedItem_StartsRun()
    {
        var (batch, allowedKey, deniedKey) = BuildMixedContentSavedBatch();
        DenyContentNode(deniedKey);
        var automation = BuildContentBatchSavedAutomationFilteredTo(batch, allowedKey);

        await HandleBatchAsync(batch, automation);

        _executor.Verify(e => e.ExecuteAsync(
            automation,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_BatchSettingsMatchedByAllowedItem_RunReceivesOnlyAllowedItem()
    {
        var (batch, allowedKey, deniedKey) = BuildMixedContentSavedBatch();
        DenyContentNode(deniedKey);
        var captured = CaptureRunData();

        await HandleBatchAsync(batch, BuildContentBatchSavedAutomationFilteredTo(batch, allowedKey));

        GetItemKeys(captured()).ShouldBe([allowedKey.ToString()]);
    }

    [Fact]
    public async Task HandleAsync_BatchForAutomationsSharingServiceAccount_ChecksEachItemOnce()
    {
        // Narrowing depends only on the service account and the output, so a second
        // automation on the same account reuses the first one's per-item checks.
        var (batch, _, deniedKey) = BuildMixedContentSavedBatch();
        DenyContentNode(deniedKey);

        await HandleBatchAsync(
            batch,
            CreatePublishedAutomation(ContentBatchSavedAlias),
            CreatePublishedAutomation(ContentBatchSavedAlias));

        _nodeAuthorizer.Verify(a => a.AuthorizeContentAsync(
            It.IsAny<IUser>(),
            It.IsAny<Guid>(),
            It.IsAny<IReadOnlySet<string>>(),
            It.IsAny<CancellationToken>()), Times.Exactly(batch.Items.Count));
    }

    [Fact]
    public async Task HandleAsync_BatchForAutomationsWithDifferentServiceAccounts_ChecksItemsPerAccount()
    {
        // The narrowing cache must never carry one account's view over to another account.
        var (batch, _, _) = BuildMixedContentSavedBatch();
        var workspaceA = Guid.NewGuid();
        var workspaceB = Guid.NewGuid();
        SetServiceAccount(workspaceA, Guid.NewGuid());
        SetServiceAccount(workspaceB, Guid.NewGuid());

        await HandleBatchAsync(
            batch,
            new AutomationBuilder().WithTrigger(ContentBatchSavedAlias).WithWorkspaceId(workspaceA).Build(),
            new AutomationBuilder().WithTrigger(ContentBatchSavedAlias).WithWorkspaceId(workspaceB).Build());

        _nodeAuthorizer.Verify(a => a.AuthorizeContentAsync(
            It.IsAny<IUser>(),
            It.IsAny<Guid>(),
            It.IsAny<IReadOnlySet<string>>(),
            It.IsAny<CancellationToken>()), Times.Exactly(batch.Items.Count * 2));
    }

    [Fact]
    public async Task HandleAsync_BatchNarrowed_LaterAuthorizerSeesNarrowedOutput()
    {
        // Provider authorisers registered after the built-in one judge only the items the run
        // will actually receive.
        var (batch, _, deniedKey) = BuildMixedContentSavedBatch();
        DenyContentNode(deniedKey);
        var recorder = new RecordingAuthorizer(deny: false, reason: string.Empty);
        var handler = CreateHandler(new ITriggerDispatchAuthorizer[]
        {
            new NodeScopedTriggerDispatchAuthorizer(_nodeAuthorizer.Object),
            recorder,
        });

        await HandleBatchAsync(batch, CreatePublishedAutomation(ContentBatchSavedAlias), handler);

        recorder.LastOutput.ShouldBeOfType<BatchTriggerOutput<ContentSavedTriggerOutput>>().Count.ShouldBe(1);
    }

    private const string ContentBatchSavedAlias = "umbracoAutomate.contentBatchSaved";

    private TriggerEventHandler CreateHandler(ITriggerDispatchAuthorizer[] authorizers, TriggerCollection? triggers = null)
        => new(
            _automationService.Object,
            Mock.Of<IEntityVersionService>(),
            _executor.Object,
            _nodeEligibility.Object,
            triggers ?? _triggers,
            _serviceAccountResolver.Object,
            new SectionAccessChecker(),
            new TriggerDispatchAuthorizerCollection(() => authorizers),
            CreateExecutionOptionsMonitor(),
            _outboxStore.Object,
            CreateMetrics(),
            Mock.Of<ILogger<TriggerEventHandler>>());

    private Task HandleBatchAsync(
        BatchTriggerOutput<ContentSavedTriggerOutput> batch,
        Automation automation,
        TriggerEventHandler? handler = null)
        => HandleBatchAsync(batch, [automation], handler);

    private Task HandleBatchAsync(
        BatchTriggerOutput<ContentSavedTriggerOutput> batch,
        params Automation[] automations)
        => HandleBatchAsync(batch, automations, handler: null);

    private async Task HandleBatchAsync(
        BatchTriggerOutput<ContentSavedTriggerOutput> batch,
        Automation[] automations,
        TriggerEventHandler? handler)
    {
        _automationService.Setup(s => s.GetAllAutomationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(automations);

        var body = SerializeMessage(new TriggerEventMessage
        {
            TriggerAlias = ContentBatchSavedAlias,
            InitiatorType = "system",
            OutputData = JsonSerializer.Serialize(batch, JsonOptions.Default),
        });

        await (handler ?? _handler).HandleAsync(body, CancellationToken.None);
    }

    private Func<Dictionary<string, object?>?> CaptureRunData()
    {
        Dictionary<string, object?>? captured = null;
        _executor.Setup(e => e.ExecuteAsync(
                It.IsAny<Automation>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>>()))
            .Callback<Automation, string, string?, Dictionary<string, object?>?, CancellationToken, IReadOnlyList<Guid>?>(
                (_, _, _, data, _, _) => captured = data)
            .ReturnsAsync(Guid.NewGuid());

        return () => captured;
    }

    private static IEnumerable<string?> GetItemKeys(Dictionary<string, object?>? runData)
        => ((List<object?>)runData!["items"]!)
            .Cast<Dictionary<string, object?>>()
            .Select(item => item["contentKey"] as string);

    private void DenyContentNode(Guid key)
        => _nodeAuthorizer.Setup(a => a.AuthorizeContentAsync(
                It.IsAny<IUser>(),
                key,
                It.IsAny<IReadOnlySet<string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Fail("Outside start-node path."));

    private static Automation BuildContentBatchSavedAutomationFilteredTo(
        BatchTriggerOutput<ContentSavedTriggerOutput> batch,
        Guid itemKey)
        => new AutomationBuilder()
            .WithTrigger(ContentBatchSavedAlias, new Dictionary<string, object?>
            {
                ["contentTypes"] = batch.Items.Single(i => i.ContentKey == itemKey).ContentTypeKey.ToString(),
            })
            .Build();

    // A configuration reference to a key that no longer exists (e.g. removed after publish),
    // so resolving the saved trigger settings throws SettingsResolutionException.
    private static Automation BuildContentSavedAutomationWithUnresolvableSettings()
        => new AutomationBuilder()
            .WithTrigger("umbracoAutomate.contentSaved", new Dictionary<string, object?>
            {
                ["contentTypes"] = "$Umbraco:Automate:Variables:RemovedKey",
            })
            .Build();

    private void SetServiceAccount(Guid workspaceId, Guid userKey)
        => _serviceAccountResolver.Setup(r => r.GetServiceAccountAsync(workspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUser>(u => u.Key == userKey && u.AllowedSections == new[] { "content" }));

    private void VerifyNoRunStarted()
        => _executor.Verify(e => e.ExecuteAsync(
            It.IsAny<Automation>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object?>?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IReadOnlyList<Guid>>()), Times.Never);

    private static (BatchTriggerOutput<ContentSavedTriggerOutput> Batch, Guid AllowedKey, Guid DeniedKey) BuildMixedContentSavedBatch()
    {
        var allowed = BuildContentSavedOutput();
        var denied = BuildContentSavedOutput();
        var batch = new BatchTriggerOutput<ContentSavedTriggerOutput>
        {
            Items = [allowed, denied],
            Count = 2,
        };

        return (batch, allowed.ContentKey, denied.ContentKey);
    }

    private sealed class RecordingAuthorizer : ITriggerDispatchAuthorizer
    {
        private readonly bool _deny;
        private readonly string _reason;

        public RecordingAuthorizer(bool deny, string reason)
        {
            _deny = deny;
            _reason = reason;
        }

        public int Calls { get; private set; }

        public object? LastOutput { get; private set; }

        public Task<AutomationAuthorizationResult> AuthorizeAsync(
            TriggerDispatchAuthorizationContext context,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastOutput = context.TypedOutput;
            return Task.FromResult(_deny
                ? AutomationAuthorizationResult.Fail(_reason)
                : AutomationAuthorizationResult.Success);
        }
    }

    private static Automation BuildContentSavedAutomation(Guid id, AutomationOriginatedEventBehavior behavior)
        => new AutomationBuilder()
            .WithId(id)
            .WithTrigger("umbracoAutomate.contentSaved", new Dictionary<string, object?>
            {
                ["onAutomationOriginatedEvent"] = behavior.ToString(),
            })
            .Build();

    private static ContentSavedTriggerOutput BuildContentSavedOutput() => new()
    {
        ContentKey = Guid.NewGuid(),
        ContentName = "Page",
        ContentTypeKey = Guid.NewGuid(),
        ContentTypeAlias = "blogPost",
    };

    private static string SerializeMessage(TriggerEventMessage message)
        => JsonSerializer.Serialize(message, JsonOptions.Default);

    private static Automation CreatePublishedAutomation(string triggerAlias) =>
        new AutomationBuilder()
            .WithTrigger(triggerAlias)
            .Build();
}
