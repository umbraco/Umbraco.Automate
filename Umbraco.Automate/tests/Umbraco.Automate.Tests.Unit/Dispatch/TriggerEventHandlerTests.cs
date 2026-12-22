using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Configuration;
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
    private readonly TriggerCollection _triggers;
    private readonly TriggerDispatchAuthorizerCollection _dispatchAuthorizers;
    private readonly TriggerEventHandler _handler;

    public TriggerEventHandlerTests()
    {
        _nodeEligibility.Setup(e => e.CanExecuteWorkflows()).Returns(true);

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
            Mock.Of<ILogger<TriggerEventHandler>>());
    }

    private static IOptionsMonitor<ExecutionOptions> CreateExecutionOptionsMonitor(int maxChainDepth = 5)
    {
        var monitor = new Mock<IOptionsMonitor<ExecutionOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(new ExecutionOptions { MaxChainDepth = maxChainDepth });
        return monitor.Object;
    }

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

    private OutboxMessage CreateOutboxMessage(long id, DateTime? createdUtc = null) => new()
    {
        Id = id,
        Topic = OutboxTriggerDispatcher.TopicName,
        Body = SerializeMessage(new TriggerEventMessage { TriggerAlias = "myTrigger", InitiatorType = "system" }),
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

    private TriggerEventHandler CreateHandler(ITriggerDispatchAuthorizer[] authorizers)
        => new(
            _automationService.Object,
            Mock.Of<IEntityVersionService>(),
            _executor.Object,
            _nodeEligibility.Object,
            _triggers,
            _serviceAccountResolver.Object,
            new SectionAccessChecker(),
            new TriggerDispatchAuthorizerCollection(() => authorizers),
            CreateExecutionOptionsMonitor(),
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
