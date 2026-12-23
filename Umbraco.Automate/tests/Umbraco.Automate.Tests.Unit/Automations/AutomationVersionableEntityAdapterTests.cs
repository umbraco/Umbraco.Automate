using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Versioning;
using static Umbraco.Automate.Tests.Unit.Automations.SensitiveSettingsTestHelper;

namespace Umbraco.Automate.Tests.Unit.Automations;

public class AutomationVersionableEntityAdapterTests
{
    private readonly Mock<IAutomationService> _automationService = new();
    private readonly Mock<IAutomationRunService> _runService = new();
    private readonly IVersionableEntityAdapter _adapter;

    public AutomationVersionableEntityAdapterTests()
    {
        _adapter = new AutomationVersionableEntityAdapter(
            _automationService.Object,
            _runService.Object,
            CreateSettingsProtector(),
            NullLogger<AutomationVersionableEntityAdapter>.Instance);
    }

    private static Automation BuildAutomation(string stepSecret, string webhookSecret, string channelSecret, Guid? stepId = null)
    {
        var step = Step(stepSecret);
        step.Id = stepId ?? step.Id;

        return new Automation
        {
            Alias = "withSecrets",
            Name = "With secrets",
            Trigger = WebhookTriggerFromJson(webhookSecret),
            Steps = [step],
            NotificationSettings = Channels(channelSecret),
        };
    }

    [Fact]
    public async Task GetProtectedVersions_ReturnsPublishedVersionsAndThoseOfUnfinishedRuns()
    {
        var automationId = Guid.NewGuid();
        _automationService
            .Setup(s => s.GetPublishedVersionReferencesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([(automationId, 3)]);
        _runService
            .Setup(s => s.GetUnfinishedRunVersionReferencesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([(automationId, 1)]);

        var protectedVersions = await _adapter.GetProtectedVersionsAsync();

        protectedVersions.ShouldBe(
            [new ProtectedVersion(automationId, 3), new ProtectedVersion(automationId, 1)],
            ignoreOrder: true);
    }

    [Fact]
    public async Task GetProtectedVersions_ReadsThePublishedVersionsBeforeTheRuns()
    {
        var reads = new List<string>();
        _automationService
            .Setup(s => s.GetPublishedVersionReferencesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => reads.Add("published"))
            .ReturnsAsync([]);
        _runService
            .Setup(s => s.GetUnfinishedRunVersionReferencesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => reads.Add("runs"))
            .ReturnsAsync([]);

        await _adapter.GetProtectedVersionsAsync();

        reads.ShouldBe(["published", "runs"]);
    }

    [Fact]
    public void CreateSnapshot_EncryptsEverySensitiveSetting()
    {
        var snapshot = _adapter.CreateSnapshot(BuildAutomation("step-plain", "webhook-plain", "channel-plain"));

        snapshot.ShouldContain("ENC:step-plain");
        snapshot.ShouldContain("ENC:webhook-plain");
        snapshot.ShouldContain("ENC:channel-plain");
        snapshot.ShouldNotContain("\"step-plain\"");
        snapshot.ShouldNotContain("\"webhook-plain\"");
        snapshot.ShouldNotContain("\"channel-plain\"");
    }

    [Fact]
    public void CreateSnapshot_DoesNotModifyTheEntity()
    {
        var automation = BuildAutomation("step-plain", "webhook-plain", "channel-plain");

        _adapter.CreateSnapshot(automation);

        ReadString(automation.Steps[0].Settings[ActionSecretKey]).ShouldBe("step-plain");
        ReadString(automation.NotificationSettings!.Channels[0].Settings[ChannelSecretKey]).ShouldBe("channel-plain");
    }

    [Fact]
    public void RestoreFromSnapshot_DecryptsEverySensitiveSetting()
    {
        var snapshot = _adapter.CreateSnapshot(BuildAutomation("step-plain", "webhook-plain", "channel-plain"));

        var restored = _adapter.RestoreFromSnapshot(snapshot).ShouldBeOfType<Automation>();

        ReadString(restored.Steps[0].Settings[ActionSecretKey]).ShouldBe("step-plain");
        ReadWebhookSecret(restored.Trigger!).ShouldBe("webhook-plain");
        ReadString(restored.NotificationSettings!.Channels[0].Settings[ChannelSecretKey]).ShouldBe("channel-plain");
    }

    [Fact]
    public void CompareVersions_WhenSecretsChange_ReportsThemMasked()
    {
        var stepId = Guid.NewGuid();
        var from = BuildAutomation("old-step", "old-webhook", "old-channel", stepId);
        var to = BuildAutomation("new-step", "new-webhook", "new-channel", stepId);

        var changes = _adapter.CompareVersions(from, to);

        changes.ShouldContain(c => c.Path == $"Steps[{stepId}].Settings.{ActionSecretKey}");
        changes.ShouldContain(c => c.Path == "Trigger.Settings.authenticator.settings.secret");
        changes.ShouldContain(c => c.Path == $"NotificationSettings.Channels[0].Settings.{ChannelSecretKey}");

        foreach (var change in changes)
        {
            change.OldValue.ShouldBe(VersionComparer.MaskedValue);
            change.NewValue.ShouldBe(VersionComparer.MaskedValue);
        }
    }

    [Fact]
    public void CompareVersions_WhenSecretsAreUnchanged_ReportsNothing()
    {
        var stepId = Guid.NewGuid();

        var changes = _adapter.CompareVersions(
            BuildAutomation("same", "same", "same", stepId),
            BuildAutomation("same", "same", "same", stepId));

        changes.ShouldBeEmpty();
    }

    [Fact]
    public void CompareVersions_StillShowsNonSensitiveSettings()
    {
        var stepId = Guid.NewGuid();
        var from = BuildAutomation("same", "same", "same", stepId);
        var to = BuildAutomation("same", "same", "same", stepId);
        to.Steps[0].Settings["url"] = "https://changed.example.com";

        var change = _adapter.CompareVersions(from, to).ShouldHaveSingleItem();

        change.Path.ShouldBe($"Steps[{stepId}].Settings.url");
        change.OldValue.ShouldBe("https://example.com");
        change.NewValue.ShouldBe("https://changed.example.com");
    }

    [Fact]
    public void CompareVersions_WhenConnectionBindingChanges_ReportsIt()
    {
        var stepId = Guid.NewGuid();
        var from = BuildAutomation("same", "same", "same", stepId);
        var to = BuildAutomation("same", "same", "same", stepId);
        to.Steps[0].ConnectionBinding = "${ loop.item.id }";

        var change = _adapter.CompareVersions(from, to).ShouldHaveSingleItem();

        change.Path.ShouldBe($"Steps[{stepId}].ConnectionBinding");
        change.OldValue.ShouldBeNull();
        change.NewValue.ShouldBe("${ loop.item.id }");
    }
}
