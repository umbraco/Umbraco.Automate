using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Automations.Transfer;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Persistence;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// An event only starts an automation that was published when the event was raised, through the real
/// outbox, trigger handler and automation service, on a database made by the real migrations.
/// </summary>
public sealed class EventsBeforePublishTests : EventDispatchTestBase
{
    [Fact]
    public async Task EventWaitingWhenPublished_DoesNotStartTheAutomation()
    {
        Automation existing = await CreatePublishedAsync();
        Automation late = await CreateDraftAsync();
        await RaiseEventAsync();

        await Service.PublishAutomationAsync(late.Id);
        await DispatchWaitingEventsAsync();

        Ran.ShouldBe([existing.Id]);
    }

    [Fact]
    public async Task EventRaisedAfterPublishing_StartsTheAutomation()
    {
        Automation existing = await CreatePublishedAsync();
        Automation late = await CreateDraftAsync();
        await RaiseEventAsync();
        await Service.PublishAutomationAsync(late.Id);
        await DispatchWaitingEventsAsync();
        Ran.Clear();

        await RaiseEventAsync();
        await DispatchWaitingEventsAsync();

        Ran.ShouldBe([existing.Id, late.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task EventWaitingWhenAPublishedAutomationIsPublishedAgain_StartsIt()
    {
        Automation automation = await CreatePublishedAsync();
        await RaiseEventAsync();
        await EditAsync(automation.Id);

        await Service.PublishAutomationAsync(automation.Id);
        await DispatchWaitingEventsAsync();

        Ran.ShouldBe([automation.Id]);
    }

    [Fact]
    public async Task EventWaitingWhenUnpublishedAndPublishedAgain_DoesNotStartTheAutomation()
    {
        Automation automation = await CreatePublishedAsync();
        await RaiseEventAsync();

        await Service.UnpublishAutomationAsync(automation.Id);
        await Service.PublishAutomationAsync(automation.Id);

        (await DispatchWaitingEventsAsync()).ShouldBe(1);
        Ran.ShouldBeEmpty();
    }

    [Fact]
    public async Task EventWaitingForAnAutomationPublishedBeforeTheUpgrade_StartsIt()
    {
        await RaiseEventAsync();
        Automation automation = await CreatePublishedAsync();
        await using (UmbracoAutomateDbContext db = CreateContext())
        {
            await db.Automations.ExecuteUpdateAsync(set => set
                .SetProperty(a => a.PublishedAfterMessageId, (long?)null)
                .SetProperty(a => a.PublishMarkerSetUtc, (DateTime?)null));
        }

        await DispatchWaitingEventsAsync();

        Ran.ShouldBe([automation.Id]);
    }

    [Fact]
    public async Task EventRaisedWhileThePublishIsBeingSaved_StartsTheAutomation()
    {
        await RaiseEventAsync();
        Automation automation = await CreateDraftAsync();
        AfterMarkerRead = RaiseEventAsync;

        await Service.PublishAutomationAsync(automation.Id);

        // Two events are waiting: only the one raised during the publish starts it.
        (await DispatchWaitingEventsAsync()).ShouldBe(2);
        Ran.ShouldBe([automation.Id]);
    }

    [Fact]
    public async Task RollbackAndDraftSave_KeepTheMarker()
    {
        await RaiseEventAsync();
        Automation automation = await CreatePublishedAsync();
        (long? Id, DateTime? SetUtc) marker = await ReadMarkerAsync(automation.Id);
        await RaiseEventAsync();

        await EditAsync(automation.Id);
        (long? Id, DateTime? SetUtc) afterSave = await ReadMarkerAsync(automation.Id);
        await Service.RollbackAutomationAsync(automation.Id, targetVersion: 1);

        marker.Id.ShouldNotBeNull();
        afterSave.ShouldBe(marker);
        (await ReadMarkerAsync(automation.Id)).ShouldBe(marker);
    }

    [Fact]
    public async Task Export_DoesNotCarryTheMarker()
    {
        await RaiseEventAsync();
        Automation automation = await CreatePublishedAsync();
        (await ReadMarkerAsync(automation.Id)).Id.ShouldNotBeNull();

        string json = JsonSerializer.Serialize(
            await Service.ExportAutomationAsync(automation.Id), JsonOptions.Default);

        json.ShouldNotContain(nameof(Automation.PublishedAfterMessageId), Case.Insensitive);
        json.ShouldNotContain(nameof(Automation.PublishMarkerSetUtc), Case.Insensitive);
    }

    [Fact]
    public async Task ImportingAnExportAsANewAutomation_StoresNoMarker()
    {
        await RaiseEventAsync();
        Automation automation = await CreatePublishedAsync();
        AutomationExportModel export = (await Service.ExportAutomationAsync(automation.Id))!;
        await Service.DeleteAutomationAsync(automation.Id);

        AutomationImportResult result = await Service.ImportAutomationAsync(export, automation.WorkspaceId);

        result.Success.ShouldBeTrue(string.Join(", ", result.Errors));
        (await ReadMarkerAsync(result.AutomationId!.Value)).ShouldBe((null, null));
    }

    private async Task EditAsync(Guid id)
    {
        Automation automation = (await Service.GetAutomationAsync(id))!;
        automation.Name = "Renamed";

        await Service.UpdateAutomationAsync(automation);
    }

    private async Task<(long? Id, DateTime? SetUtc)> ReadMarkerAsync(Guid id)
    {
        Automation automation = (await Service.GetAutomationAsync(id))!;

        return (automation.PublishedAfterMessageId, automation.PublishMarkerSetUtc);
    }

    // Claims and handles each waiting message the way OutboxDispatcher does, without its polling.
    private async Task<int> DispatchWaitingEventsAsync()
    {
        var handled = 0;
        while (await OutboxStore.ClaimNextAsync([Handler.Topic], "test", CancellationToken.None) is { } message)
        {
            await Handler.HandleAsync(message, CancellationToken.None);
            await OutboxStore.MarkCompletedAsync(message.Id, CancellationToken.None);
            handled++;
        }

        return handled;
    }
}
