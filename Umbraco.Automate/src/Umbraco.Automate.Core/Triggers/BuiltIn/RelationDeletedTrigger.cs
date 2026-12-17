using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using UmbracoConstants = Umbraco.Cms.Core.Constants;

namespace Umbraco.Automate.Core.Triggers.BuiltIn;

/// <summary>
/// Fires when a relation is deleted in Umbraco CMS.
/// Produces one <see cref="TriggerEvent"/> per deleted relation.
/// </summary>
/// <remarks>
/// Umbraco also raises <see cref="RelationDeletedNotification"/> (with
/// <see cref="RelationDeletedNotification.IsAutomatic"/> set) when saving content, media or
/// members removes reference-tracking relations. Those are skipped in <see cref="MapEvent"/>,
/// before anything is written to the outbox, as they would otherwise fire on most content
/// edits.
/// </remarks>
[Trigger(
    "umbracoAutomate.relationDeleted",
    "Relation Deleted",
    Description = "Fires when a relation is deleted.",
    Group = "Relations",
    Icon = "icon-delete",
    RequiredSections = [UmbracoConstants.Applications.Settings])]
public sealed class RelationDeletedTrigger
    : NotificationTriggerBase<RelationDeletedTriggerSettings, RelationDeletedTriggerOutput, RelationDeletedNotification>
{
    private readonly IIdKeyMap _idKeyMap;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelationDeletedTrigger"/> class.
    /// </summary>
    public RelationDeletedTrigger(TriggerInfrastructure infrastructure, IIdKeyMap idKeyMap)
        : base(infrastructure)
    {
        _idKeyMap = idKeyMap;
    }

    /// <inheritdoc />
    public override IEnumerable<TriggerEvent> MapEvent(RelationDeletedNotification notification)
    {
        if (notification.IsAutomatic)
        {
            yield break;
        }

        foreach (var relation in notification.DeletedEntities)
        {
            yield return new TriggerEvent<RelationDeletedTriggerOutput>
            {
                TriggerAlias = Alias,
                InitiatorType = TriggerInitiatorType.System,
                // Relations have no stored GUID: Key is generated per instance, so it is only
                // stable within this notification.
                IdempotencyKey = GenerateVersionlessIdempotencyKey(relation.Key),
                Output = new RelationDeletedTriggerOutput
                {
                    Id = relation.Id,
                    RelationTypeKey = relation.RelationType.Key,
                    ChildId = relation.ChildId,
                    ChildKey = RelationEntityKeyResolver.ResolveEntityKey(_idKeyMap, relation.ChildId, relation.ChildObjectType),
                    ParentId = relation.ParentId,
                    ParentKey = RelationEntityKeyResolver.ResolveEntityKey(_idKeyMap, relation.ParentId, relation.ParentObjectType),
                    ChildObjectTypeKey = relation.ChildObjectType,
                    ParentObjectTypeKey = relation.ParentObjectType,
                    Comment = relation.Comment,
                },
            };
        }
    }
}
