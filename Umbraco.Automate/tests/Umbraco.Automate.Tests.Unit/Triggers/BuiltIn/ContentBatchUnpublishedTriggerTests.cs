using Json.Schema;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.BuiltIn;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;

namespace Umbraco.Automate.Tests.Unit.Triggers.BuiltIn;

public class ContentBatchUnpublishedTriggerTests
{
    private readonly ContentBatchUnpublishedTrigger _trigger = new(
        new TriggerInfrastructure(Mock.Of<IEditableModelResolver>()));

    [Fact]
    public void HasCorrectAlias()
        => _trigger.Alias.ShouldBe("umbracoAutomate.contentBatchUnpublished");

    [Fact]
    public void HasCorrectName()
        => _trigger.Name.ShouldBe("Content Batch Unpublished");

    [Fact]
    public void HasOutputType()
        => _trigger.OutputType.ShouldBe(typeof(BatchTriggerOutput<ContentUnpublishedTriggerOutput>));

    [Fact]
    public void HasOutputSchema()
    {
        var schema = _trigger.GetOutputSchema();
        schema.ShouldNotBeNull();
        var properties = schema.GetKeyword<PropertiesKeyword>()?.Properties;
        properties.ShouldNotBeNull();
        properties.Keys.ShouldContain("items");
        properties.Keys.ShouldContain("count");
    }

    [Fact]
    public void MapEvent_ProducesSingleEventWithAllItems()
    {
        var content1 = CreateContent(Guid.NewGuid(), "Page One", "blogPost");
        var content2 = CreateContent(Guid.NewGuid(), "Page Two", "article");

        var notification = new ContentUnpublishedNotification(
            new[] { content1, content2 },
            new EventMessages());

        var events = _trigger.MapEvent(notification).ToList();

        events.Count.ShouldBe(1);

        var batchEvent = events[0].ShouldBeOfType<TriggerEvent<BatchTriggerOutput<ContentUnpublishedTriggerOutput>>>();
        batchEvent.TriggerAlias.ShouldBe("umbracoAutomate.contentBatchUnpublished");
        batchEvent.Output.Count.ShouldBe(2);
        batchEvent.Output.Items.Count.ShouldBe(2);
        batchEvent.Output.Items[0].ContentName.ShouldBe("Page One");
        batchEvent.Output.Items[1].ContentName.ShouldBe("Page Two");
    }

    [Fact]
    public void MapEvent_EmptyNotification_ProducesNoEvents()
    {
        var notification = new ContentUnpublishedNotification(
            Array.Empty<IContent>(),
            new EventMessages());

        var events = _trigger.MapEvent(notification).ToList();
        events.ShouldBeEmpty();
    }

    [Fact]
    public void MapEvent_AllItemsDeleted_ProducesNoEvents()
    {
        // Deleting a published item raises ContentUnpublishedNotification too; the CMS has
        // already set DeleteDate on the instance by the time the notification is handled.
        var deleted1 = CreateContent(Guid.NewGuid(), "Deleted One", "blogPost", deleteDate: DateTime.UtcNow);
        var deleted2 = CreateContent(Guid.NewGuid(), "Deleted Two", "article", deleteDate: DateTime.UtcNow);

        var notification = new ContentUnpublishedNotification(
            new[] { deleted1, deleted2 },
            new EventMessages());

        _trigger.MapEvent(notification).ShouldBeEmpty();
    }

    [Fact]
    public void MapEvent_MixOfDeletedAndUnpublished_ItemsCoverOnlyUnpublished()
    {
        var deleted = CreateContent(Guid.NewGuid(), "Deleted", "blogPost", publishedVersionId: 7, deleteDate: DateTime.UtcNow);
        var unpublished = CreateContent(Guid.NewGuid(), "Unpublished", "article", publishedVersionId: 3);

        var notification = new ContentUnpublishedNotification(
            new[] { deleted, unpublished },
            new EventMessages());

        var batchEvent = _trigger.MapEvent(notification)
            .ShouldHaveSingleItem()
            .ShouldBeOfType<TriggerEvent<BatchTriggerOutput<ContentUnpublishedTriggerOutput>>>();

        batchEvent.Output.Count.ShouldBe(1);
        batchEvent.Output.Items.ShouldHaveSingleItem().ContentName.ShouldBe("Unpublished");
    }

    [Fact]
    public void MapEvent_MixOfDeletedAndUnpublished_IdempotencyKeyCoversOnlyUnpublished()
    {
        var unpublishedKey = Guid.NewGuid();
        var deleted = CreateContent(Guid.NewGuid(), "Deleted", "blogPost", publishedVersionId: 7, deleteDate: DateTime.UtcNow);
        var unpublished = CreateContent(unpublishedKey, "Unpublished", "article", publishedVersionId: 3);
        var unpublishedAlone = CreateContent(unpublishedKey, "Unpublished", "article", publishedVersionId: 3);

        var mixed = _trigger.MapEvent(new ContentUnpublishedNotification(
                new[] { deleted, unpublished },
                new EventMessages()))
            .ShouldHaveSingleItem();
        var alone = _trigger.MapEvent(new ContentUnpublishedNotification(
                new[] { unpublishedAlone },
                new EventMessages()))
            .ShouldHaveSingleItem();

        mixed.IdempotencyKey.ShouldBe(alone.IdempotencyKey);
    }

    [Fact]
    public void MapEvent_TrashedUndeletedItem_StillProducesEvent()
    {
        // Unpublishing an item in or restored from the recycle bin has no DeleteDate, so it still fires.
        var content = CreateContent(Guid.NewGuid(), "Trashed", "blogPost", trashed: true);

        var notification = new ContentUnpublishedNotification(
            new[] { content },
            new EventMessages());

        var batchEvent = _trigger.MapEvent(notification)
            .ShouldHaveSingleItem()
            .ShouldBeOfType<TriggerEvent<BatchTriggerOutput<ContentUnpublishedTriggerOutput>>>();

        batchEvent.Output.Items.ShouldHaveSingleItem().ContentName.ShouldBe("Trashed");
    }

    private static IContent CreateContent(
        Guid key,
        string name,
        string contentTypeAlias,
        int? publishedVersionId = null,
        DateTime? deleteDate = null,
        bool trashed = false)
    {
        var contentType = new Mock<ISimpleContentType>();
        contentType.SetupGet(ct => ct.Alias).Returns(contentTypeAlias);

        var content = new Mock<IContent>();
        content.SetupGet(c => c.Key).Returns(key);
        content.SetupGet(c => c.Name).Returns(name);
        content.SetupGet(c => c.ContentType).Returns(contentType.Object);
        content.SetupGet(c => c.PublishedVersionId).Returns(publishedVersionId ?? 0);
        content.SetupGet(c => c.DeleteDate).Returns(deleteDate);
        content.SetupGet(c => c.Trashed).Returns(trashed);

        return content.Object;
    }
}
