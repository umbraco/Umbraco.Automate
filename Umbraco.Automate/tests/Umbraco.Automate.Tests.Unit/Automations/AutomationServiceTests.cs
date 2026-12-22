using System.Data;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Automations.Transfer;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Core.ControlFlow;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Notifications;
using Umbraco.Automate.Core.Notifications.Channels;
using Umbraco.Automate.Core.Persistence.Scoping;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.Webhooks;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Automate.Core.Workspaces;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Scoping;

namespace Umbraco.Automate.Tests.Unit.Automations;

public class AutomationServiceTests
{
    private readonly Mock<IAutomationRepository> _repo = new();
    private readonly Mock<IAutomationRunRepository> _runRepo = new();
    private readonly Mock<IWorkspaceService> _workspaceService = new();
    private readonly Mock<ICoreScopeProvider> _scopeProvider = new();
    private readonly Mock<ICoreScope> _scope = new();
    private readonly Mock<IScopedNotificationPublisher> _notifications = new();
    private readonly Mock<IOutboxStore> _outbox = new();
    private readonly Mock<IAmbientWriteLock> _writeLock = new();
    private readonly AutomationService _service;

    public AutomationServiceTests()
    {
        _scope.Setup(s => s.Notifications).Returns(_notifications.Object);
        _scopeProvider.Setup(p => p.CreateCoreScope(
                It.IsAny<IsolationLevel>(),
                It.IsAny<RepositoryCacheMode>(),
                It.IsAny<IEventDispatcher?>(),
                It.IsAny<IScopedNotificationPublisher?>(),
                It.IsAny<bool?>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()))
            .Returns(_scope.Object);

        // Default workspace mock — returns a valid workspace for any ID.
        _workspaceService.Setup(w => w.GetWorkspaceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceBuilder().Build());

        // Default service-account stub for any workspace so the publish-time section validator
        // can resolve an IUser. Tests in this class do not exercise section-specific scenarios.
        var serviceAccountResolver = new Mock<IWorkspaceServiceAccountResolver>();
        serviceAccountResolver.Setup(r => r.GetServiceAccountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IUser>(u => u.AllowedSections == new[] { "content", "media", "members", "users" }));

        var actions = new ActionCollection(() => []);
        var triggers = new TriggerCollection(() => []);
        var controlFlows = new ControlFlowCollection(() => []);
        var connectionTypes = new ConnectionTypeCollection(() => []);

        _service = new AutomationService(
            _repo.Object,
            _runRepo.Object,
            Mock.Of<IEntityVersionService>(),
            _workspaceService.Object,
            Mock.Of<IConnectionService>(),
            serviceAccountResolver.Object,
            _scopeProvider.Object,
            _writeLock.Object,
            _outbox.Object,
            Mock.Of<IEventMessagesFactory>(),
            actions,
            triggers,
            controlFlows,
            new SensitiveSettingsStripper(
                actions, triggers, controlFlows, connectionTypes,
                new WebhookAuthenticatorCollection(() => []),
                new NotificationChannelCollection(() => [])),
            new SectionAccessChecker(),
            Mock.Of<IConfigurationReferenceResolver>(),
            new BindingEvaluator(new BindingFilterCollection(Array.Empty<IBindingFilter>)));
    }

    private Automation ExistingAutomation(AutomationStatus status)
    {
        Automation automation = new AutomationBuilder().WithManualTrigger().Build();
        automation.Status = status;

        _repo.Setup(r => r.GetAsync(automation.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);
        _repo.Setup(r => r.SaveMetadataAsync(It.IsAny<Automation>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Automation a, Guid? _, CancellationToken _) => a);

        return automation;
    }

    [Fact]
    public async Task PublishAutomationAsync_SetsPublishedVersionAndStatus()
    {
        var id = Guid.NewGuid();
        var automation = new AutomationBuilder()
            .WithId(id)
            .AsDraft()
            .WithVersion(3)
            .WithManualTrigger()
            .Build();

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);
        _repo.Setup(r => r.SaveMetadataAsync(It.IsAny<Automation>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Automation a, Guid? _, CancellationToken _) => a);

        var result = await _service.PublishAutomationAsync(id);

        result.PublishedVersion.ShouldBe(3);
        result.Status.ShouldBe(AutomationStatus.Published);
    }

    [Theory]
    [InlineData(AutomationStatus.Draft)]
    [InlineData(AutomationStatus.Unpublished)]
    public async Task PublishAutomationAsync_NotPublished_StoresTheNewestMessageId(AutomationStatus status)
    {
        Automation automation = ExistingAutomation(status);
        _outbox.Setup(o => o.GetNewestMessageIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(42L);

        var result = await _service.PublishAutomationAsync(automation.Id);

        result.PublishedAfterMessageId.ShouldBe(42L);
    }

    [Fact]
    public async Task PublishAutomationAsync_NotPublished_StoresATimeReadAfterTheNewestMessageId()
    {
        Automation automation = ExistingAutomation(AutomationStatus.Draft);
        var idReadUtc = DateTime.MaxValue;
        _outbox.Setup(o => o.GetNewestMessageIdAsync(It.IsAny<CancellationToken>()))
            .Callback(() => idReadUtc = DateTime.UtcNow)
            .ReturnsAsync(42L);

        var result = await _service.PublishAutomationAsync(automation.Id);

        result.PublishMarkerSetUtc.ShouldNotBeNull();
        result.PublishMarkerSetUtc.Value.ShouldBeInRange(idReadUtc, DateTime.UtcNow);
    }

    [Fact]
    public async Task PublishAutomationAsync_AlreadyPublished_KeepsTheMarkerWithoutReadingTheOutbox()
    {
        Automation automation = ExistingAutomation(AutomationStatus.Published);
        var markerSetUtc = new DateTime(2026, 5, 18, 9, 30, 0, DateTimeKind.Utc);
        automation.PublishedAfterMessageId = 7;
        automation.PublishMarkerSetUtc = markerSetUtc;

        var result = await _service.PublishAutomationAsync(automation.Id);

        result.PublishedAfterMessageId.ShouldBe(7);
        result.PublishMarkerSetUtc.ShouldBe(markerSetUtc);
        _outbox.Verify(o => o.GetNewestMessageIdAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PublishAutomationAsync_EmptyOutbox_ClearsAnOldMarker()
    {
        Automation automation = ExistingAutomation(AutomationStatus.Unpublished);
        automation.PublishedAfterMessageId = 7;
        automation.PublishMarkerSetUtc = DateTime.UtcNow.AddDays(-1);

        var result = await _service.PublishAutomationAsync(automation.Id);

        result.PublishedAfterMessageId.ShouldBeNull();
        result.PublishMarkerSetUtc.ShouldBeNull();
    }

    [Fact]
    public async Task PublishAutomationAsync_ReadsTheNewestMessageIdUnderTheWriteLock()
    {
        Automation automation = ExistingAutomation(AutomationStatus.Draft);
        var calls = new List<string>();
        _writeLock.Setup(l => l.Acquire()).Callback(() => calls.Add("lock"));
        _outbox.Setup(o => o.GetNewestMessageIdAsync(It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("read"))
            .ReturnsAsync(42L);

        await _service.PublishAutomationAsync(automation.Id);

        calls.ShouldBe(["lock", "read"]);
    }

    [Fact]
    public async Task UnpublishAutomationAsync_KeepsTheMarker()
    {
        Automation automation = ExistingAutomation(AutomationStatus.Published);
        automation.PublishedAfterMessageId = 7;

        var result = await _service.UnpublishAutomationAsync(automation.Id);

        result.PublishedAfterMessageId.ShouldBe(7);
        _outbox.Verify(o => o.GetNewestMessageIdAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UnpublishAutomationAsync_SetsUnpublished()
    {
        var id = Guid.NewGuid();
        Automation automation = new AutomationBuilder().WithId(id);
        automation.Status = AutomationStatus.Published;

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);
        _repo.Setup(r => r.SaveMetadataAsync(It.IsAny<Automation>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Automation a, Guid? _, CancellationToken _) => a);

        var result = await _service.UnpublishAutomationAsync(id);

        result.Status.ShouldBe(AutomationStatus.Unpublished);
    }

    [Fact]
    public async Task PublishAutomationAsync_NotFound_Throws()
    {
        _repo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Automation?)null);

        await Should.ThrowAsync<InvalidOperationException>(
            () => _service.PublishAutomationAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task UnpublishAutomationAsync_NotFound_Throws()
    {
        _repo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Automation?)null);

        await Should.ThrowAsync<InvalidOperationException>(
            () => _service.UnpublishAutomationAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task UnpublishAutomationAsync_DraftAutomation_ThrowsValidationException()
    {
        var id = Guid.NewGuid();
        var automation = new AutomationBuilder().WithId(id).AsDraft().Build();

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.UnpublishAutomationAsync(id));

        ex.Errors.ShouldContain(e => e.Contains("Draft"));
        _repo.Verify(
            r => r.SaveMetadataAsync(It.IsAny<Automation>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UnpublishAutomationAsync_UnpublishedAutomation_ThrowsValidationException()
    {
        var id = Guid.NewGuid();
        var automation = new AutomationBuilder().WithId(id).AsUnpublished().Build();

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.UnpublishAutomationAsync(id));

        ex.Errors.ShouldContain(e => e.Contains("Unpublished"));
        _repo.Verify(
            r => r.SaveMetadataAsync(It.IsAny<Automation>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CreateAutomationAsync_AssignsIdWhenEmpty()
    {
        Automation automation = new AutomationBuilder().AsDraft();

        _repo.Setup(r => r.SaveAsync(It.IsAny<Automation>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Automation a, Guid? _, CancellationToken _) => a);

        var result = await _service.CreateAutomationAsync(automation);

        result.Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task DeleteAutomationAsync_NotFound_ReturnsFalse()
    {
        _repo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Automation?)null);

        var result = await _service.DeleteAutomationAsync(Guid.NewGuid());

        result.ShouldBeFalse();
    }

    [Fact]
    public async Task DeleteAutomationAsync_Found_DeletesRunsAndAutomation()
    {
        var id = Guid.NewGuid();
        Automation automation = new AutomationBuilder().WithId(id);

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);
        _repo.Setup(r => r.DeleteAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _service.DeleteAutomationAsync(id);

        result.ShouldBeTrue();
        _runRepo.Verify(r => r.DeleteByAutomationAsync(id, It.IsAny<CancellationToken>()), Times.Once);
        _repo.Verify(r => r.DeleteAsync(id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PublishAutomationAsync_NoTrigger_ThrowsValidationException()
    {
        var id = Guid.NewGuid();
        var automation = new AutomationBuilder().WithId(id).AsDraft().Build();

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.PublishAutomationAsync(id));

        ex.Errors.ShouldContain(e => e.Contains("trigger"));
    }

    [Fact]
    public async Task PublishAutomationAsync_WorkspaceNotFound_ThrowsValidationException()
    {
        var id = Guid.NewGuid();
        var automation = new AutomationBuilder().WithId(id).AsDraft().WithManualTrigger().Build();

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);
        _workspaceService.Setup(w => w.GetWorkspaceAsync(automation.WorkspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Workspace?)null);

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.PublishAutomationAsync(id));

        ex.Errors.ShouldContain(e => e.Contains("Workspace"));
    }

    [Fact]
    public async Task PublishAutomationAsync_DisallowedConnection_ThrowsValidationException()
    {
        var id = Guid.NewGuid();
        var disallowedConnectionId = Guid.NewGuid();

        var step = new StepConfigurationBuilder()
            .WithActionAlias("someAction")
            .WithConnectionId(disallowedConnectionId)
            .Build();

        var automation = new AutomationBuilder()
            .WithId(id)
            .AsDraft()
            .WithManualTrigger()
            .AddStep(step)
            .Build();

        // Workspace allows no connections.
        var workspace = new WorkspaceBuilder().Build();
        _workspaceService.Setup(w => w.GetWorkspaceAsync(automation.WorkspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(workspace);

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.PublishAutomationAsync(id));

        ex.Errors.ShouldContain(e => e.Contains(disallowedConnectionId.ToString()));
    }

    [Fact]
    public async Task PublishAutomationAsync_DanglingStepBindingReference_ThrowsValidationException()
    {
        var id = Guid.NewGuid();

        var step = new StepConfigurationBuilder()
            .WithActionAlias("someAction")
            .WithAlias("myStep")
            .WithSetting("message", "${ steps.renamedAway.value }")
            .Build();

        var automation = new AutomationBuilder()
            .WithId(id)
            .AsDraft()
            .WithManualTrigger()
            .AddStep(step)
            .Build();

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.PublishAutomationAsync(id));

        ex.Errors.ShouldContain(e => e.Contains("renamedAway"));
    }

    [Fact]
    public async Task PublishAutomationAsync_ValidStepBindingReference_Succeeds()
    {
        var id = Guid.NewGuid();

        var sourceStep = new StepConfigurationBuilder()
            .WithActionAlias("someAction")
            .WithAlias("sourceStep")
            .Build();
        var dependentStep = new StepConfigurationBuilder()
            .WithActionAlias("someAction")
            .WithAlias("dependentStep")
            .WithSetting("message", "${ steps.sourceStep.value }")
            .Build();

        var automation = new AutomationBuilder()
            .WithId(id)
            .AsDraft()
            .WithManualTrigger()
            .AddStep(sourceStep)
            .AddStep(dependentStep)
            .Build();

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);
        _repo.Setup(r => r.SaveMetadataAsync(It.IsAny<Automation>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Automation a, Guid? _, CancellationToken _) => a);

        var result = await _service.PublishAutomationAsync(id);

        result.Status.ShouldBe(AutomationStatus.Published);
    }

    [Fact]
    public async Task PublishAutomationAsync_AllowedConnection_Succeeds()
    {
        var id = Guid.NewGuid();
        var connectionId = Guid.NewGuid();

        var step = new StepConfigurationBuilder()
            .WithActionAlias("someAction")
            .WithConnectionId(connectionId)
            .Build();

        var automation = new AutomationBuilder()
            .WithId(id)
            .AsDraft()
            .WithManualTrigger()
            .AddStep(step)
            .Build();

        // Workspace allows the connection.
        var workspace = new WorkspaceBuilder()
            .WithAllowedConnections(connectionId)
            .Build();
        _workspaceService.Setup(w => w.GetWorkspaceAsync(automation.WorkspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(workspace);

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);
        _repo.Setup(r => r.SaveMetadataAsync(It.IsAny<Automation>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Automation a, Guid? _, CancellationToken _) => a);

        var result = await _service.PublishAutomationAsync(id);

        result.Status.ShouldBe(AutomationStatus.Published);
    }

    [Fact]
    public async Task PublishAutomationAsync_ConnectionBinding_Succeeds()
    {
        // A bound connection is only known at run time, so publish does not check it against the workspace.
        var automation = ArrangePublishableAutomation(new StepConfigurationBuilder()
            .WithActionAlias("someAction")
            .WithConnectionBinding("${ trigger.connectionId }")
            .Build());

        var result = await _service.PublishAutomationAsync(automation.Id);

        result.Status.ShouldBe(AutomationStatus.Published);
    }

    [Fact]
    public async Task PublishAutomationAsync_ConnectionIdAndConnectionBinding_ThrowsValidationException()
    {
        var connectionId = Guid.NewGuid();
        var automation = ArrangePublishableAutomation(
            new StepConfigurationBuilder()
                .WithActionAlias("someAction")
                .WithName("Both")
                .WithConnectionId(connectionId)
                .WithConnectionBinding("${ trigger.connectionId }")
                .Build(),
            connectionId);

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.PublishAutomationAsync(automation.Id));

        ex.Errors.ShouldContain(e => e.Contains("'Both'") && e.Contains("both a selected connection and a connection binding"));
    }

    [Fact]
    public async Task PublishAutomationAsync_ConnectionBindingWithoutExpression_ThrowsValidationException()
    {
        var automation = ArrangePublishableAutomation(new StepConfigurationBuilder()
            .WithActionAlias("someAction")
            .WithConnectionBinding("not-a-binding")
            .Build());

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.PublishAutomationAsync(automation.Id));

        ex.Errors.ShouldContain(e => e.Contains("'not-a-binding'") && e.Contains("not a binding expression"));
    }

    [Fact]
    public async Task PublishAutomationAsync_ConnectionBindingReferencingUnknownStep_ThrowsValidationException()
    {
        var automation = ArrangePublishableAutomation(new StepConfigurationBuilder()
            .WithActionAlias("someAction")
            .WithConnectionBinding("${ steps.renamedAway.connectionId }")
            .Build());

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.PublishAutomationAsync(automation.Id));

        ex.Errors.ShouldContain(e => e.Contains("renamedAway"));
    }

    [Fact]
    public async Task PublishAutomationAsync_ConnectionBindingWithUnknownFilter_ThrowsValidationException()
    {
        var automation = ArrangePublishableAutomation(new StepConfigurationBuilder()
            .WithActionAlias("someAction")
            .WithConnectionBinding("${ trigger.connectionId | uppercse }")
            .Build());

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.PublishAutomationAsync(automation.Id));

        ex.Errors.ShouldContain(e => e.Contains("Connection binding") && e.Contains("uppercse"));
    }

    private Automation ArrangePublishableAutomation(StepConfiguration step, params Guid[] allowedConnections)
    {
        var automation = new AutomationBuilder()
            .WithId(Guid.NewGuid())
            .AsDraft()
            .WithManualTrigger()
            .AddStep(step)
            .Build();

        var workspace = new WorkspaceBuilder()
            .WithAllowedConnections(allowedConnections)
            .Build();
        _workspaceService.Setup(w => w.GetWorkspaceAsync(automation.WorkspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(workspace);
        _repo.Setup(r => r.GetAsync(automation.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);
        _repo.Setup(r => r.SaveMetadataAsync(It.IsAny<Automation>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Automation a, Guid? _, CancellationToken _) => a);

        return automation;
    }

    [Fact]
    public async Task PublishAutomationAsync_CancelledByNotification_Throws()
    {
        var id = Guid.NewGuid();
        Automation automation = new AutomationBuilder().WithId(id).AsDraft().WithManualTrigger();

        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);

        // Simulate notification cancellation
        _notifications.Setup(n => n.PublishCancelableAsync(It.IsAny<AutomationPublishingNotification>()))
            .ReturnsAsync(true);

        await Should.ThrowAsync<OperationCanceledException>(
            () => _service.PublishAutomationAsync(id));
    }

    // --- Step alias validation ---

    [Fact]
    public async Task CreateAutomationAsync_DuplicateStepAliases_ThrowsValidationException()
    {
        var automation = new AutomationBuilder()
            .WithAlias("test")
            .WithName("Test")
            .AddStep(new StepConfigurationBuilder()
                .WithActionAlias("umbracoAutomate.logMessage")
                .WithName("Step 1")
                .WithAlias("myAlias"))
            .AddStep(new StepConfigurationBuilder()
                .WithActionAlias("umbracoAutomate.logMessage")
                .WithName("Step 2")
                .WithAlias("myAlias"))
            .Build();

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.CreateAutomationAsync(automation));

        ex.Errors.ShouldContain(e => e.Contains("Duplicate"));
    }

    [Fact]
    public async Task CreateAutomationAsync_ReservedStepAlias_ThrowsValidationException()
    {
        var automation = new AutomationBuilder()
            .WithAlias("test")
            .WithName("Test")
            .AddStep(new StepConfigurationBuilder()
                .WithActionAlias("umbracoAutomate.logMessage")
                .WithName("Step 1")
                .WithAlias("trigger"))
            .Build();

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.CreateAutomationAsync(automation));

        ex.Errors.ShouldContain(e => e.Contains("reserved"));
    }

    [Fact]
    public async Task CreateAutomationAsync_InvalidAliasFormat_ThrowsValidationException()
    {
        var automation = new AutomationBuilder()
            .WithAlias("test")
            .WithName("Test")
            .AddStep(new StepConfigurationBuilder()
                .WithActionAlias("umbracoAutomate.logMessage")
                .WithName("Step 1")
                .WithAlias("http-request"))
            .Build();

        var ex = await Should.ThrowAsync<AutomationValidationException>(
            () => _service.CreateAutomationAsync(automation));

        ex.Errors.ShouldContain(e => e.Contains("invalid alias"));
    }

    [Fact]
    public async Task CreateAutomationAsync_NullAliases_AutoGeneratesFromActionAlias()
    {
        Automation? saved = null;
        _repo.Setup(r => r.SaveAsync(It.IsAny<Automation>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<Automation, Guid?, CancellationToken>((a, _, _) => saved = a)
            .ReturnsAsync((Automation a, Guid? _, CancellationToken _) => a);

        var automation = new AutomationBuilder()
            .WithAlias("test")
            .WithName("Test")
            .AddStep(new StepConfigurationBuilder()
                .WithActionAlias("umbracoAutomate.httpRequest")
                .WithName("Fetch Data"))
            .Build();

        await _service.CreateAutomationAsync(automation);

        saved.ShouldNotBeNull();
        saved.Steps[0].Alias.ShouldBe("httpRequest");
    }

    [Fact]
    public async Task CreateAutomationAsync_DuplicateActionAliases_GeneratesUniqueAliases()
    {
        Automation? saved = null;
        _repo.Setup(r => r.SaveAsync(It.IsAny<Automation>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<Automation, Guid?, CancellationToken>((a, _, _) => saved = a)
            .ReturnsAsync((Automation a, Guid? _, CancellationToken _) => a);

        var automation = new AutomationBuilder()
            .WithAlias("test")
            .WithName("Test")
            .AddStep(new StepConfigurationBuilder()
                .WithActionAlias("umbracoAutomate.httpRequest")
                .WithName("Fetch 1"))
            .AddStep(new StepConfigurationBuilder()
                .WithActionAlias("umbracoAutomate.httpRequest")
                .WithName("Fetch 2"))
            .AddStep(new StepConfigurationBuilder()
                .WithActionAlias("umbracoAutomate.httpRequest")
                .WithName("Fetch 3"))
            .Build();

        await _service.CreateAutomationAsync(automation);

        saved.ShouldNotBeNull();
        saved.Steps[0].Alias.ShouldBe("httpRequest");
        saved.Steps[1].Alias.ShouldBe("httpRequest2");
        saved.Steps[2].Alias.ShouldBe("httpRequest3");
    }

    // --- GenerateUniqueAlias unit tests ---

    [Fact]
    public void GenerateUniqueAlias_ExtractsLastSegment()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var alias = AutomationService.GenerateUniqueAlias("umbracoAutomate.httpRequest", used);

        alias.ShouldBe("httpRequest");
    }

    [Fact]
    public void GenerateUniqueAlias_DeduplicatesWithNumber()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "httpRequest" };
        var alias = AutomationService.GenerateUniqueAlias("umbracoAutomate.httpRequest", used);

        alias.ShouldBe("httpRequest2");
    }

    [Fact]
    public void GenerateUniqueAlias_SkipsReservedWords()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var alias = AutomationService.GenerateUniqueAlias("custom.trigger", used);

        // "trigger" is reserved, so it should get a suffix
        alias.ShouldBe("trigger2");
    }
}
