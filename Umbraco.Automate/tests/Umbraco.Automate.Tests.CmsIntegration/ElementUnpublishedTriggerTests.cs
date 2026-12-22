using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.BuiltIn;
using Umbraco.Automate.Tests.CmsIntegration.Harness;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;
using Umbraco.Cms.Tests.Common.Builders;

namespace Umbraco.Automate.Tests.CmsIntegration;

/// <summary>
/// Pins the CMS side of "a delete isn't an unpublish" for Library elements.
/// </summary>
public class ElementUnpublishedTriggerTests : TriggerIntegrationTest
{
    private const string Published = "umbracoAutomate.elementPublished";
    private const string Unpublished = "umbracoAutomate.elementUnpublished";

    private IElementService ElementService => GetRequiredService<IElementService>();

    private IContentTypeService ContentTypeService => GetRequiredService<IContentTypeService>();

    [Test]
    public async Task Unpublishing_a_published_element_queues_one_unpublished_event()
    {
        var element = CreatePublishedElement(await CreateElementTypeAsync(), "Snippet");

        ElementService.Unpublish(element).Success.ShouldBeTrue();

        var queued = Dispatcher.EventsFor(Unpublished).ShouldHaveSingleItem()
            .ShouldBeOfType<TriggerEvent<ElementUnpublishedTriggerOutput>>();
        queued.Output!.ElementKey.ShouldBe(element.Key);
    }

    [Test]
    public async Task Deleting_a_published_element_queues_no_unpublished_event()
    {
        var element = CreatePublishedElement(await CreateElementTypeAsync(), "Snippet");

        ElementService.Delete(element).Success.ShouldBeTrue();

        ElementService.GetById(element.Key).ShouldBeNull();
        Dispatcher.EventsFor(Unpublished).ShouldBeEmpty();
    }

    [Test]
    public async Task Deleting_an_element_type_with_published_elements_queues_no_unpublished_event()
    {
        var elementType = await CreateElementTypeAsync();
        var first = CreatePublishedElement(elementType, "First");
        var second = CreatePublishedElement(elementType, "Second");

        var result = await ContentTypeService.DeleteAsync(elementType.Key, Constants.Security.SuperUserKey);

        result.ShouldBe(ContentTypeOperationStatus.Success);
        ElementService.GetById(first.Key).ShouldBeNull();
        ElementService.GetById(second.Key).ShouldBeNull();
        Dispatcher.EventsFor(Unpublished).ShouldBeEmpty();
    }

    private async Task<IContentType> CreateElementTypeAsync()
    {
        var elementType = ContentTypeBuilder.CreateSimpleElementType();
        var result = await ContentTypeService.CreateAsync(elementType, Constants.Security.SuperUserKey);
        result.Success.ShouldBeTrue();
        return elementType;
    }

    /// <summary>
    /// Publishes a new element, checking the publish was recorded so a later "no event" can't pass on dead wiring.
    /// </summary>
    private IElement CreatePublishedElement(IContentType elementType, string name)
    {
        var element = new Element(name, Constants.System.Root, elementType);
        ElementService.Save(element);

        Dispatcher.Clear();
        ElementService.Publish(element, ["*"]).Success.ShouldBeTrue();
        Dispatcher.EventsFor(Published).ShouldHaveSingleItem();
        Dispatcher.Clear();

        return element;
    }
}
