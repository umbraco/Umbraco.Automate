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

public class ContentUnpublishedTriggerTests
{
    private readonly ContentUnpublishedTrigger _trigger = new(
        new TriggerInfrastructure(Mock.Of<IEditableModelResolver>()));

    [Fact]
    public void HasCorrectAlias()
        => _trigger.Alias.ShouldBe("umbracoAutomate.contentUnpublished");

    [Fact]
    public void HasCorrectName()
        => _trigger.Name.ShouldBe("Content Unpublished");

    [Fact]
    public void HasSettingsType()
        => _trigger.SettingsType.ShouldBe(typeof(ContentUnpublishedTriggerSettings));

    [Fact]
    public void HasOutputType()
        => _trigger.OutputType.ShouldBe(typeof(ContentUnpublishedTriggerOutput));

    [Fact]
    public void HasSettingsSchema()
    {
        var schema = _trigger.GetSettingsSchema();
        schema.ShouldNotBeNull();
        schema.Fields.ShouldContain(f => f.PropertyName == "ContentTypes");
    }

    [Fact]
    public void HasOutputProperties()
    {
        var schema = _trigger.GetOutputSchema();
        schema.ShouldNotBeNull();
        var properties = schema.GetKeyword<PropertiesKeyword>()?.Properties;
        properties.ShouldNotBeNull();
        properties.Keys.ShouldContain("contentKey");
        properties.Keys.ShouldContain("contentName");
        properties.Keys.ShouldContain("contentTypeAlias");
    }

    [Fact]
    public void MapEvent_ProducesEventPerUnpublishedItem()
    {
        var content1 = CreateContent(Guid.NewGuid(), "Page One", "blogPost");
        var content2 = CreateContent(Guid.NewGuid(), "Page Two", "article");

        var notification = new ContentUnpublishedNotification(
            new[] { content1, content2 },
            new EventMessages());

        var events = _trigger.MapEvent(notification).ToList();

        events.Count.ShouldBe(2);

        var first = events[0].ShouldBeOfType<TriggerEvent<ContentUnpublishedTriggerOutput>>();
        first.TriggerAlias.ShouldBe("umbracoAutomate.contentUnpublished");
        first.Output.ContentName.ShouldBe("Page One");
        first.Output.ContentTypeAlias.ShouldBe("blogPost");

        var second = events[1].ShouldBeOfType<TriggerEvent<ContentUnpublishedTriggerOutput>>();
        second.Output.ContentName.ShouldBe("Page Two");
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
    public void MapEvent_SetsIdempotencyKey()
    {
        var contentKey = Guid.NewGuid();
        var content = CreateContent(contentKey, "Page", "blogPost");

        var notification = new ContentUnpublishedNotification(
            new[] { content },
            new EventMessages());

        var events = _trigger.MapEvent(notification).ToList();

        events.Count.ShouldBe(1);
        events[0].IdempotencyKey.ShouldNotBeNullOrWhiteSpace();
        events[0].IdempotencyKey.ShouldStartWith($"umbracoAutomate.contentUnpublished:{contentKey}:");
    }

    [Fact]
    public void MapEvent_InvariantContent_CulturesIsNull()
    {
        var content = CreateContent(Guid.NewGuid(), "Page", "blogPost");

        var notification = new ContentUnpublishedNotification(new[] { content }, new EventMessages());

        var output = _trigger.MapEvent(notification)
            .ShouldHaveSingleItem()
            .ShouldBeOfType<TriggerEvent<ContentUnpublishedTriggerOutput>>()
            .Output;

        output.Cultures.ShouldBeNull();
    }

    [Fact]
    public void MapEvent_VariantContent_CulturesContainsAllPreviouslyPublishedCultures()
    {
        // ContentUnpublishedNotification fires when the whole item is unpublished —
        // so all currently-published cultures (whether dirty or not) are being unpublished.
        var publishCultureInfos = ContentPublishedTriggerTests.BuildCultureInfos(
            clean: new[] { "en-US", "fr-FR" });
        var content = CreateContent(
            Guid.NewGuid(),
            "Page",
            "blogPost",
            variations: ContentVariation.Culture,
            publishCultureInfos: publishCultureInfos);

        var notification = new ContentUnpublishedNotification(new[] { content }, new EventMessages());

        var output = _trigger.MapEvent(notification)
            .ShouldHaveSingleItem()
            .ShouldBeOfType<TriggerEvent<ContentUnpublishedTriggerOutput>>()
            .Output;

        output.Cultures.ShouldNotBeNull();
        output.Cultures.ShouldBe(new[] { "en-US", "fr-FR" }, ignoreOrder: true);
    }

    [Fact]
    public void MapEvent_VariantContent_PrefersNotificationUnpublishedCultures()
    {
        // The per-document UnpublishedCultures delta the CMS now reports (PR #23313) must win over
        // the "all currently-published cultures" heuristic (which would report en-US + fr-FR here).
        var key = Guid.NewGuid();
        var content = CreateContent(
            key,
            "Page",
            "blogPost",
            variations: ContentVariation.Culture,
            publishCultureInfos: ContentPublishedTriggerTests.BuildCultureInfos(clean: new[] { "en-US", "fr-FR" }));

        var unpublishedCultures = new Dictionary<Guid, IReadOnlyCollection<string>>
        {
            [key] = new[] { "fr-FR" },
        };
        var notification = new ContentUnpublishedNotification(new[] { content }, new EventMessages(), unpublishedCultures);

        var output = _trigger.MapEvent(notification)
            .ShouldHaveSingleItem()
            .ShouldBeOfType<TriggerEvent<ContentUnpublishedTriggerOutput>>()
            .Output;

        output.Cultures.ShouldBe(new[] { "fr-FR" });
    }

    [Fact]
    public void MapEvent_DeletedItem_ProducesNoEvents()
    {
        // Deleting a published item raises ContentUnpublishedNotification too; the CMS has
        // already set DeleteDate on the instance by the time the notification is handled.
        var content = CreateContent(Guid.NewGuid(), "Deleted", "blogPost", deleteDate: DateTime.UtcNow);

        var notification = new ContentUnpublishedNotification(new[] { content }, new EventMessages());

        _trigger.MapEvent(notification).ShouldBeEmpty();
    }

    [Fact]
    public void MapEvent_MixOfDeletedAndUnpublished_ProducesEventOnlyForUnpublished()
    {
        var deleted = CreateContent(Guid.NewGuid(), "Deleted", "blogPost", deleteDate: DateTime.UtcNow);
        var unpublished = CreateContent(Guid.NewGuid(), "Unpublished", "article");

        var notification = new ContentUnpublishedNotification(new[] { deleted, unpublished }, new EventMessages());

        var output = _trigger.MapEvent(notification)
            .ShouldHaveSingleItem()
            .ShouldBeOfType<TriggerEvent<ContentUnpublishedTriggerOutput>>()
            .Output;

        output.ContentName.ShouldBe("Unpublished");
    }

    [Fact]
    public void MapEvent_TrashedUndeletedItem_StillProducesEvent()
    {
        // Unpublishing an item in or restored from the recycle bin has no DeleteDate, so it still fires.
        var content = CreateContent(Guid.NewGuid(), "Trashed", "blogPost", trashed: true);

        var notification = new ContentUnpublishedNotification(new[] { content }, new EventMessages());

        var output = _trigger.MapEvent(notification)
            .ShouldHaveSingleItem()
            .ShouldBeOfType<TriggerEvent<ContentUnpublishedTriggerOutput>>()
            .Output;

        output.ContentName.ShouldBe("Trashed");
    }

    private static IContent CreateContent(
        Guid key,
        string name,
        string contentTypeAlias,
        ContentVariation variations = ContentVariation.Nothing,
        ContentCultureInfosCollection? publishCultureInfos = null,
        DateTime? deleteDate = null,
        bool trashed = false)
    {
        var contentType = new Mock<ISimpleContentType>();
        contentType.SetupGet(ct => ct.Alias).Returns(contentTypeAlias);
        contentType.SetupGet(ct => ct.Variations).Returns(variations);

        var content = new Mock<IContent>();
        content.SetupGet(c => c.Key).Returns(key);
        content.SetupGet(c => c.Name).Returns(name);
        content.SetupGet(c => c.ContentType).Returns(contentType.Object);
        content.SetupGet(c => c.PublishCultureInfos).Returns(publishCultureInfos);
        content.SetupGet(c => c.DeleteDate).Returns(deleteDate);
        content.SetupGet(c => c.Trashed).Returns(trashed);

        return content.Object;
    }
}
