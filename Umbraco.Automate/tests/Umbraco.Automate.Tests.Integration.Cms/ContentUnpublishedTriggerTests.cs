using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.BuiltIn;
using Umbraco.Automate.Tests.Integration.Cms.Harness;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;
using Umbraco.Cms.Tests.Common.Builders;

namespace Umbraco.Automate.Tests.Integration.Cms;

/// <summary>
/// Pins the CMS side of "a delete isn't an unpublish": deletes raise the unpublished notification too.
/// </summary>
public class ContentUnpublishedTriggerTests : TriggerIntegrationTest
{
    private const string Published = "umbracoAutomate.contentPublished";
    private const string Unpublished = "umbracoAutomate.contentUnpublished";
    private const string BatchUnpublished = "umbracoAutomate.contentBatchUnpublished";

    private IContentService ContentService => GetRequiredService<IContentService>();

    private IContentTypeService ContentTypeService => GetRequiredService<IContentTypeService>();

    [Test]
    public async Task Unpublishing_published_content_queues_one_event_of_each_unpublished_trigger()
    {
        var content = CreatePublishedContent(await CreateContentTypeAsync(), "Page");

        ContentService.Unpublish(content).Success.ShouldBeTrue();

        var single = Dispatcher.EventsFor(Unpublished).ShouldHaveSingleItem()
            .ShouldBeOfType<TriggerEvent<ContentUnpublishedTriggerOutput>>();
        single.Output!.ContentKey.ShouldBe(content.Key);
        var batch = Dispatcher.EventsFor(BatchUnpublished).ShouldHaveSingleItem()
            .ShouldBeOfType<TriggerEvent<BatchTriggerOutput<ContentUnpublishedTriggerOutput>>>();
        batch.Output!.Items.ShouldHaveSingleItem().ContentKey.ShouldBe(content.Key);
    }

    [Test]
    public async Task Deleting_published_content_queues_no_unpublished_event()
    {
        var content = CreatePublishedContent(await CreateContentTypeAsync(), "Page");

        ContentService.Delete(content).Success.ShouldBeTrue();

        ContentService.GetById(content.Key).ShouldBeNull();
        Dispatcher.EventsFor(Unpublished).ShouldBeEmpty();
        Dispatcher.EventsFor(BatchUnpublished).ShouldBeEmpty();
    }

    [Test]
    public async Task Deleting_a_content_type_with_published_content_queues_no_unpublished_event()
    {
        var contentType = await CreateContentTypeAsync();
        var first = CreatePublishedContent(contentType, "First");
        var second = CreatePublishedContent(contentType, "Second");

        var result = await ContentTypeService.DeleteAsync(contentType.Key, Constants.Security.SuperUserKey);

        result.ShouldBe(ContentTypeOperationStatus.Success);
        ContentService.GetById(first.Key).ShouldBeNull();
        ContentService.GetById(second.Key).ShouldBeNull();
        Dispatcher.EventsFor(Unpublished).ShouldBeEmpty();
        Dispatcher.EventsFor(BatchUnpublished).ShouldBeEmpty();
    }

    private async Task<IContentType> CreateContentTypeAsync()
    {
        var contentType = ContentTypeBuilder.CreateBasicContentType();
        var result = await ContentTypeService.CreateAsync(contentType, Constants.Security.SuperUserKey);
        result.Success.ShouldBeTrue();
        return contentType;
    }

    /// <summary>
    /// Publishes a new item, checking the publish was recorded so a later "no event" can't pass on dead wiring.
    /// </summary>
    private IContent CreatePublishedContent(IContentType contentType, string name)
    {
        var content = ContentBuilder.CreateBasicContent(contentType);
        content.Name = name;
        ContentService.Save(content);

        Dispatcher.Clear();
        ContentService.Publish(content, ["*"]).Success.ShouldBeTrue();
        Dispatcher.EventsFor(Published).ShouldHaveSingleItem();
        Dispatcher.Clear();

        return content;
    }
}
