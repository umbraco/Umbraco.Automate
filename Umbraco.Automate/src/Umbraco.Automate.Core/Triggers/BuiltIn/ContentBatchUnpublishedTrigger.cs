using UmbracoConstants = Umbraco.Cms.Core.Constants;
using Umbraco.Cms.Core.Notifications;

namespace Umbraco.Automate.Core.Triggers.BuiltIn;

/// <summary>
/// Fires once when one or more content items are unpublished, with all items as a collection.
/// Use with ForEach to iterate over all unpublished items in a single automation run.
/// </summary>
[Trigger("umbracoAutomate.contentBatchUnpublished", "Content Batch Unpublished",
    Description = "Fires once when one or more content items are unpublished, with all items as a collection.",
    Group = "Content",
    Icon = "icon-documents",
    RequiredSections = [UmbracoConstants.Applications.Content])]
public sealed class ContentBatchUnpublishedTrigger
    : NotificationTriggerBase<ContentUnpublishedTriggerSettings, BatchTriggerOutput<ContentUnpublishedTriggerOutput>, ContentUnpublishedNotification>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ContentBatchUnpublishedTrigger"/> class.
    /// </summary>
    public ContentBatchUnpublishedTrigger(TriggerInfrastructure infrastructure) : base(infrastructure)
    {
    }

    /// <inheritdoc />
    public override IEnumerable<TriggerEvent> MapEvent(ContentUnpublishedNotification notification)
    {
        // Deleting a published item raises this notification too, but a delete isn't an
        // unpublish: the CMS sets DeleteDate on the deleted instance first, so skip those.
        // An unpublish of an item in or restored from the recycle bin has no DeleteDate and still fires.
        var entities = notification.UnpublishedEntities
            .Where(content => content.DeleteDate is null)
            .ToList();
        if (entities.Count == 0)
        {
            yield break;
        }

        var items = entities.Select(content => new ContentUnpublishedTriggerOutput
        {
            ContentKey = content.Key,
            ContentName = content.Name,
            ContentTypeKey = content.ContentType?.Key,
            ContentTypeAlias = content.ContentType?.Alias,
            Cultures = ContentCultureHelpers.GetUnpublishedCultures(content, notification.UnpublishedCultures),
        }).ToList();

        // Use PublishedVersionId to identify what was unpublished — same logic as the
        // single-content unpublish trigger.
        var batchIdentity = entities
            .Select(c => (c.Key, c.PublishedVersionId))
            .ToList();

        yield return new TriggerEvent<BatchTriggerOutput<ContentUnpublishedTriggerOutput>>
        {
            TriggerAlias = Alias,
            InitiatorType = TriggerInitiatorType.System,
            IdempotencyKey = IdempotencyKeyFactory.ForEntityBatch(Alias, batchIdentity),
            Output = new BatchTriggerOutput<ContentUnpublishedTriggerOutput>
            {
                Items = items,
                Count = items.Count,
            },
        };
    }

    /// <inheritdoc />
    // Match-if-any semantics: the batch fires whole when at least one item matches the
    // configured filter. Automations needing strict per-item filtering should use a
    // filter step inside the workflow.
    protected override bool CanHandle(BatchTriggerOutput<ContentUnpublishedTriggerOutput> output, ContentUnpublishedTriggerSettings? settings)
    {
        if (string.IsNullOrWhiteSpace(settings?.ContentTypes))
        {
            return true;
        }

        foreach (var item in output.Items)
        {
            if (EntityTypesFilter.Matches(item.ContentTypeKey, settings.ContentTypes))
            {
                return true;
            }
        }

        return false;
    }
}
