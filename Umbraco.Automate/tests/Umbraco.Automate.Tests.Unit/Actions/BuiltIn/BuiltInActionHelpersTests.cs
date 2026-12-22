using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.BuiltIn;
using Umbraco.Automate.Core.Execution;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;

namespace Umbraco.Automate.Tests.Unit.Actions.BuiltIn;

public class BuiltInActionHelpersTests
{
    [Theory]
    [InlineData(OperationResultType.FailedCancelledByEvent, StepRunErrorCategory.Cancelled)]
    [InlineData(OperationResultType.FailedCannot, StepRunErrorCategory.Validation)]
    [InlineData(OperationResultType.FailedExceptionThrown, StepRunErrorCategory.Unknown)]
    [InlineData(OperationResultType.Success, StepRunErrorCategory.Unknown)]
    public void MapSaveErrorCategory_MapsStatus(OperationResultType status, StepRunErrorCategory expected)
        => BuiltInActionHelpers.MapSaveErrorCategory(status).ShouldBe(expected);

    [Theory]
    [InlineData(ContentPublishingOperationStatus.ContentNotFound, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.ContentInvalid, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.InvalidCulture, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.CultureMissing, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.MandatoryCultureMissing, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.CannotPublishInvariantWhenVariant, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.CannotPublishVariantWhenNotVariant, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.PathNotPublished, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.InTrash, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.NothingToPublish, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.CancelledByEvent, StepRunErrorCategory.Cancelled)]
    [InlineData(ContentPublishingOperationStatus.ConcurrencyViolation, StepRunErrorCategory.ServiceUnavailable)]
    [InlineData(ContentPublishingOperationStatus.CannotUnpublishWhenReferenced, StepRunErrorCategory.Unknown)]
    [InlineData(ContentPublishingOperationStatus.Success, StepRunErrorCategory.Unknown)]
    public void MapPublishErrorCategory_MapsStatus(ContentPublishingOperationStatus status, StepRunErrorCategory expected)
        => BuiltInActionHelpers.MapPublishErrorCategory(status).ShouldBe(expected);

    [Theory]
    [InlineData(ContentPublishingOperationStatus.ContentNotFound, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.ContentInvalid, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.InvalidCulture, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.CultureMissing, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.MandatoryCultureMissing, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.CannotPublishInvariantWhenVariant, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.CannotPublishVariantWhenNotVariant, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.InTrash, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.CannotUnpublishWhenReferenced, StepRunErrorCategory.Validation)]
    [InlineData(ContentPublishingOperationStatus.CancelledByEvent, StepRunErrorCategory.Cancelled)]
    [InlineData(ContentPublishingOperationStatus.ConcurrencyViolation, StepRunErrorCategory.ServiceUnavailable)]
    [InlineData(ContentPublishingOperationStatus.PathNotPublished, StepRunErrorCategory.Unknown)]
    [InlineData(ContentPublishingOperationStatus.NothingToPublish, StepRunErrorCategory.Unknown)]
    [InlineData(ContentPublishingOperationStatus.Success, StepRunErrorCategory.Unknown)]
    public void MapUnpublishErrorCategory_MapsStatus(ContentPublishingOperationStatus status, StepRunErrorCategory expected)
        => BuiltInActionHelpers.MapUnpublishErrorCategory(status).ShouldBe(expected);

    [Theory]
    [InlineData(ContentEditingOperationStatus.NotFound, StepRunErrorCategory.Validation)]
    [InlineData(ContentEditingOperationStatus.InvalidKey, StepRunErrorCategory.Validation)]
    [InlineData(ContentEditingOperationStatus.ParentNotFound, StepRunErrorCategory.Validation)]
    [InlineData(ContentEditingOperationStatus.ParentInvalid, StepRunErrorCategory.Validation)]
    [InlineData(ContentEditingOperationStatus.NotAllowed, StepRunErrorCategory.Validation)]
    [InlineData(ContentEditingOperationStatus.InTrash, StepRunErrorCategory.Validation)]
    [InlineData(ContentEditingOperationStatus.CancelledByNotification, StepRunErrorCategory.Cancelled)]
    [InlineData(ContentEditingOperationStatus.Unknown, StepRunErrorCategory.Unknown)]
    [InlineData(ContentEditingOperationStatus.Success, StepRunErrorCategory.Unknown)]
    public void MapMoveErrorCategory_MapsStatus(ContentEditingOperationStatus status, StepRunErrorCategory expected)
        => BuiltInActionHelpers.MapMoveErrorCategory(status).ShouldBe(expected);

    [Fact]
    public void ParsePublishCultures_Empty_ReturnsOneInvariantModel()
    {
        var result = BuiltInActionHelpers.ParsePublishCultures("  ");

        var model = result.ShouldHaveSingleItem();
        model.Culture.ShouldBeNull();
        model.Schedule.ShouldBeNull();
    }

    [Fact]
    public void ParsePublishCultures_Null_ReturnsOneInvariantModel()
        => BuiltInActionHelpers.ParsePublishCultures(null).ShouldHaveSingleItem().Culture.ShouldBeNull();

    [Fact]
    public void ParsePublishCultures_List_TrimsAndDropsEmptyEntries()
    {
        var result = BuiltInActionHelpers.ParsePublishCultures("en-US, da-DK,,");

        result.Select(x => x.Culture).ShouldBe(["en-US", "da-DK"]);
        result.ShouldAllBe(x => x.Schedule == null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ParseUnpublishCultures_Empty_ReturnsNull(string? cultures)
        => BuiltInActionHelpers.ParseUnpublishCultures(cultures).ShouldBeNull();

    [Fact]
    public void ParseUnpublishCultures_List_TrimsAndDropsEmptyEntries()
    {
        var result = BuiltInActionHelpers.ParseUnpublishCultures("en-US, da-DK,,");

        result.ShouldNotBeNull();
        result.Count.ShouldBe(2);
        result.ShouldContain("en-US");
        result.ShouldContain("da-DK");
    }

    [Fact]
    public void ParseUnpublishCultures_List_IsCaseInsensitive()
    {
        var result = BuiltInActionHelpers.ParseUnpublishCultures("en-US");

        result.ShouldNotBeNull();
        result.Contains("EN-us").ShouldBeTrue();
    }

    [Theory]
    [InlineData(true, null, null, null, "Updated 'title' on item, saved as a draft")]
    [InlineData(false, null, null, null, "Updated 'title' on item")]
    [InlineData(true, "da-DK", "da-DK", null, "Updated 'title' on item (da-DK), saved as a draft")]
    [InlineData(false, "da-DK", "da-DK", null, "Updated 'title' on item (da-DK)")]
    [InlineData(true, "da-DK", "da-DK", "mobile", "Updated 'title' on item (da-DK / mobile), saved as a draft")]
    [InlineData(false, "da-DK", "da-DK", "mobile", "Updated 'title' on item (da-DK / mobile)")]
    [InlineData(true, null, null, "mobile", "Updated 'title' on item (invariant / mobile), saved as a draft")]
    [InlineData(false, null, null, "mobile", "Updated 'title' on item (invariant / mobile)")]
    [InlineData(true, null, "da-DK", null, "Updated 'title' on item (da-DK), saved as a draft; no culture was given, so da-DK was used")]
    [InlineData(false, "  ", "da-DK", null, "Updated 'title' on item (da-DK); no culture was given, so da-DK was used")]
    public void DescribeUpdate_DescribesTheUpdate(bool savedAsDraft, string? requestedCulture, string? culture, string? segment, string expected)
        => BuiltInActionHelpers.DescribeUpdate("title", "item", requestedCulture, culture, segment, savedAsDraft).ShouldBe(expected);

    [Fact]
    public void ResolvePropertyCulture_PropertyDoesNotVaryByCulture_ReturnsNull()
    {
        var result = BuiltInActionHelpers.ResolvePropertyCulture(
            "da-DK", PropertyType(ContentVariation.Nothing), ContentWithCultures("en-US"));

        result.ShouldBeNull();
    }

    [Fact]
    public void ResolvePropertyCulture_PropertyVariesByCulture_UsesRequestedCulture()
    {
        var result = BuiltInActionHelpers.ResolvePropertyCulture(
            "da-DK", PropertyType(ContentVariation.Culture), ContentWithCultures("en-US"));

        result.ShouldBe("da-DK");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void ResolvePropertyCulture_PropertyVariesByCulture_NoneRequested_UsesFirstAvailableCulture(string? requested)
    {
        var result = BuiltInActionHelpers.ResolvePropertyCulture(
            requested, PropertyType(ContentVariation.Culture), ContentWithCultures("en-US", "da-DK"));

        result.ShouldBe("en-US");
    }

    [Fact]
    public void ResolvePropertyCulture_PropertyVariesByCulture_NoAvailableCultures_ReturnsNull()
    {
        var result = BuiltInActionHelpers.ResolvePropertyCulture(
            null, PropertyType(ContentVariation.Culture), ContentWithCultures());

        result.ShouldBeNull();
    }

    [Fact]
    public void ResolvePropertySegment_PropertyDoesNotVaryBySegment_ReturnsNull()
        => BuiltInActionHelpers.ResolvePropertySegment("mobile", PropertyType(ContentVariation.Culture)).ShouldBeNull();

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void ResolvePropertySegment_NoneRequested_ReturnsNull(string? requested)
        => BuiltInActionHelpers.ResolvePropertySegment(requested, PropertyType(ContentVariation.Segment)).ShouldBeNull();

    [Fact]
    public void ResolvePropertySegment_PropertyVariesBySegment_ReturnsRequestedSegment()
        => BuiltInActionHelpers.ResolvePropertySegment("mobile", PropertyType(ContentVariation.Segment)).ShouldBe("mobile");

    [Fact]
    public void NormaliseCulture_TypeDoesNotVaryByCulture_ReturnsNull()
    {
        var result = BuiltInActionHelpers.NormaliseCulture(
            "da-DK", PublishedContent(ContentVariation.Nothing, "en-US"));

        result.ShouldBeNull();
    }

    [Fact]
    public void NormaliseCulture_TypeVariesByCulture_UsesRequestedCulture()
    {
        var result = BuiltInActionHelpers.NormaliseCulture(
            "da-DK", PublishedContent(ContentVariation.Culture, "en-US"));

        result.ShouldBe("da-DK");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void NormaliseCulture_TypeVariesByCulture_NoneRequested_UsesFirstPublishedCulture(string? requested)
    {
        var result = BuiltInActionHelpers.NormaliseCulture(
            requested, PublishedContent(ContentVariation.Culture, "en-US", "da-DK"));

        result.ShouldBe("en-US");
    }

    [Fact]
    public void NormaliseCulture_TypeVariesByCulture_NoPublishedCultures_ReturnsNull()
    {
        var result = BuiltInActionHelpers.NormaliseCulture(
            null, PublishedContent(ContentVariation.Culture));

        result.ShouldBeNull();
    }

    [Fact]
    public void GetActingUserKey_BackOfficeUser_ReturnsUserKeyOverServiceAccount()
    {
        var userKey = Guid.NewGuid();

        var result = BuiltInActionHelpers.GetActingUserKey(
            Accessor(userKey), ActionContextFor(Guid.NewGuid()));

        result.ShouldBe(userKey);
    }

    [Fact]
    public void GetActingUserKey_NoBackOfficeUser_ReturnsServiceAccountKey()
    {
        var serviceAccountKey = Guid.NewGuid();

        var result = BuiltInActionHelpers.GetActingUserKey(
            Accessor(null), ActionContextFor(serviceAccountKey));

        result.ShouldBe(serviceAccountKey);
    }

    [Fact]
    public void GetActingUserKey_NoSecurityAtAll_ReturnsServiceAccountKey()
    {
        var serviceAccountKey = Guid.NewGuid();

        var result = BuiltInActionHelpers.GetActingUserKey(
            Mock.Of<IBackOfficeSecurityAccessor>(), ActionContextFor(serviceAccountKey));

        result.ShouldBe(serviceAccountKey);
    }

    [Fact]
    public void GetActingUserKey_NoIdentity_Throws()
    {
        var exception = Should.Throw<InvalidOperationException>(
            () => BuiltInActionHelpers.GetActingUserKey(Accessor(null), ActionContextFor(null)));

        exception.Message.ShouldBe("No backoffice identity available. Ensure the automation is running within a workspace with a valid service account.");
    }

    private static IPropertyType PropertyType(ContentVariation variations)
    {
        var propertyType = new Mock<IPropertyType>();
        propertyType.SetupGet(x => x.Variations).Returns(variations);
        return propertyType.Object;
    }

    private static IContentBase ContentWithCultures(params string[] cultures)
    {
        var content = new Mock<IContentBase>();
        content.SetupGet(x => x.AvailableCultures).Returns(cultures);
        return content.Object;
    }

    private static IPublishedContent PublishedContent(ContentVariation variations, params string[] cultures)
    {
        var contentType = new Mock<IPublishedContentType>();
        contentType.SetupGet(x => x.Variations).Returns(variations);

        var content = new Mock<IPublishedContent>();
        content.SetupGet(x => x.ContentType).Returns(contentType.Object);
        content.SetupGet(x => x.Cultures).Returns(
            cultures.ToDictionary(c => c, c => new PublishedCultureInfo(c, c, null, DateTime.UtcNow)));
        return content.Object;
    }

    private static IBackOfficeSecurityAccessor Accessor(Guid? userKey)
    {
        var security = new Mock<IBackOfficeSecurity>();
        if (userKey.HasValue)
        {
            var user = new Mock<IUser>();
            user.SetupGet(x => x.Key).Returns(userKey.Value);
            security.SetupGet(x => x.CurrentUser).Returns(user.Object);
        }

        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(x => x.BackOfficeSecurity).Returns(security.Object);
        return accessor.Object;
    }

    private static ActionContext ActionContextFor(Guid? serviceAccountKey)
        => new()
        {
            AutomationId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            StepId = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.test",
            ExecutionContext = serviceAccountKey.HasValue
                ? new AutomationExecutionContext
                {
                    ServiceAccountKey = serviceAccountKey.Value,
                    WorkspaceId = Guid.NewGuid(),
                    WorkspaceName = "Test",
                    AutomationId = Guid.NewGuid(),
                    AutomationName = "Test",
                    RunId = Guid.NewGuid(),
                    InitiatorType = "test",
                    AllowedConnections = [],
                }
                : null,
        };
}
