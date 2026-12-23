using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.BuiltIn;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;

namespace Umbraco.Automate.Tests.Unit.Actions.BuiltIn;

public class UpdateContentPropertyActionTests
{
    private readonly Mock<IContentService> _contentService = new();
    private readonly Mock<IUserIdKeyResolver> _userIdKeyResolver = new();
    private readonly Mock<IBackOfficeSecurityAccessor> _securityAccessor = new();
    private readonly Mock<IUmbracoContextFactory> _contextFactory = new();
    private readonly Mock<IAutomationActionAuthorizer> _authorizer = new();
    private readonly UpdateContentPropertyAction _action;

    public UpdateContentPropertyActionTests()
    {
        _userIdKeyResolver.Setup(x => x.GetAsync(It.IsAny<Guid>())).ReturnsAsync(-1);

        _contextFactory
            .Setup(x => x.EnsureUmbracoContext())
            .Returns(new UmbracoContextReference(
                Mock.Of<IUmbracoContext>(),
                isRoot: false,
                Mock.Of<IUmbracoContextAccessor>()));

        _authorizer
            .Setup(a => a.AuthorizeContentAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Success);

        _action = new UpdateContentPropertyAction(
            new ActionInfrastructure(Mock.Of<IEditableModelResolver>()),
            _contentService.Object,
            _userIdKeyResolver.Object,
            _securityAccessor.Object,
            _contextFactory.Object,
            _authorizer.Object,
            Mock.Of<ILogger<UpdateContentPropertyAction>>());
    }

    [Fact]
    public void HasCorrectAlias()
        => _action.Alias.ShouldBe("umbracoAutomate.updateContentProperty");

    [Fact]
    public async Task ExecuteAsync_InvalidContentKey_ReturnsValidationError()
    {
        var context = CreateContext(new UpdateContentPropertySettings
        {
            ContentKey = "not-a-guid",
            PropertyAlias = "title",
            Value = "Hello",
        });

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Validation);
    }

    [Fact]
    public async Task ExecuteAsync_EmptyPropertyAlias_ReturnsValidationError()
    {
        var context = CreateContext(new UpdateContentPropertySettings
        {
            ContentKey = Guid.NewGuid().ToString(),
            PropertyAlias = "",
            Value = "Hello",
        });

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Validation);
    }

    [Fact]
    public async Task ExecuteAsync_AuthorizerReportsNodeNotFound_SucceedsWithNotFoundOutcome()
    {
        var key = Guid.NewGuid();
        _authorizer
            .Setup(a => a.AuthorizeContentAsync(key, It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.NotFound($"Content node '{key}' not found."));

        var result = await _action.ExecuteAsync(CreateContext(new UpdateContentPropertySettings { ContentKey = key.ToString(), PropertyAlias = "title", Value = "Hello" }, Guid.NewGuid()), CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Success);
    }

    [Fact]
    public async Task ExecuteAsync_AuthorizerReportsNodeNotFound_EmitsNotFoundOutcome()
    {
        var key = Guid.NewGuid();
        _authorizer
            .Setup(a => a.AuthorizeContentAsync(key, It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.NotFound($"Content node '{key}' not found."));

        var result = await _action.ExecuteAsync(CreateContext(new UpdateContentPropertySettings { ContentKey = key.ToString(), PropertyAlias = "title", Value = "Hello" }, Guid.NewGuid()), CancellationToken.None);

        result.Outcome.ShouldBe("notFound");
    }

    [Fact]
    public async Task ExecuteAsync_AuthorizerReportsNodeNotFound_DoesNotSave()
    {
        var key = Guid.NewGuid();
        _authorizer
            .Setup(a => a.AuthorizeContentAsync(key, It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.NotFound($"Content node '{key}' not found."));

        await _action.ExecuteAsync(CreateContext(new UpdateContentPropertySettings { ContentKey = key.ToString(), PropertyAlias = "title", Value = "Hello" }, Guid.NewGuid()), CancellationToken.None);

        _contentService.Verify(x => x.Save(It.IsAny<IContent>(), It.IsAny<int?>(), It.IsAny<ContentScheduleCollection?>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NodeAuthorizationDenied_ReturnsAuthenticationError()
    {
        var key = Guid.NewGuid();
        _authorizer
            .Setup(a => a.AuthorizeContentAsync(key, It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Fail("Out of start-node path."));

        var result = await _action.ExecuteAsync(CreateContext(new UpdateContentPropertySettings { ContentKey = key.ToString(), PropertyAlias = "title", Value = "Hello" }, Guid.NewGuid()), CancellationToken.None);

        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);
    }

    [Fact]
    public async Task ExecuteAsync_ContentNotFound_ReturnsNotFoundOutcome()
    {
        var contentKey = Guid.NewGuid();
        _contentService.Setup(x => x.GetById(contentKey)).Returns((IContent?)null);

        var context = CreateContext(
            new UpdateContentPropertySettings
            {
                ContentKey = contentKey.ToString(),
                PropertyAlias = "title",
                Value = "Hello",
            },
            Guid.NewGuid());

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Success);
        result.Outcome.ShouldBe(UpdateContentPropertyAction.OutcomeNotFound);
    }

    // A root start node passes the authorizer for an item in the recycle bin (#507).
    [Fact]
    public async Task ExecuteAsync_ContentInRecycleBin_ReturnsNotFoundOutcome()
    {
        var contentKey = SetupTrashedContent();

        var result = await _action.ExecuteAsync(CreateContext(new UpdateContentPropertySettings { ContentKey = contentKey.ToString(), PropertyAlias = "title", Value = "Hello" }, Guid.NewGuid()), CancellationToken.None);

        result.Outcome.ShouldBe(UpdateContentPropertyAction.OutcomeNotFound);
    }

    [Fact]
    public async Task ExecuteAsync_ContentInRecycleBin_DoesNotSave()
    {
        var contentKey = SetupTrashedContent();

        await _action.ExecuteAsync(CreateContext(new UpdateContentPropertySettings { ContentKey = contentKey.ToString(), PropertyAlias = "title", Value = "Hello" }, Guid.NewGuid()), CancellationToken.None);

        _contentService.Verify(x => x.Save(It.IsAny<IContent>(), It.IsAny<int?>(), It.IsAny<ContentScheduleCollection?>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_PropertyNotFound_ReturnsPropertyNotFoundOutcome()
    {
        var contentKey = Guid.NewGuid();
        var content = MockContent(contentKey, propertyAliases: []);
        _contentService.Setup(x => x.GetById(contentKey)).Returns(content.Object);

        var context = CreateContext(
            new UpdateContentPropertySettings
            {
                ContentKey = contentKey.ToString(),
                PropertyAlias = "doesNotExist",
                Value = "Hello",
            },
            Guid.NewGuid());

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Success);
        result.Outcome.ShouldBe(UpdateContentPropertyAction.OutcomePropertyNotFound);
    }

    [Fact]
    public async Task ExecuteAsync_PropertyExists_WritesValueAndSaves()
    {
        var contentKey = Guid.NewGuid();
        var content = MockContent(contentKey, propertyAliases: ["title"]);
        content.Setup(x => x.GetValue("title", null, null, false)).Returns("Previous");

        _contentService.Setup(x => x.GetById(contentKey)).Returns(content.Object);
        _contentService
            .Setup(x => x.Save(content.Object, It.IsAny<int?>(), It.IsAny<ContentScheduleCollection?>()))
            .Returns(new OperationResult(OperationResultType.Success, new EventMessages()));

        var context = CreateContext(
            new UpdateContentPropertySettings
            {
                ContentKey = contentKey.ToString(),
                PropertyAlias = "title",
                Value = "Updated",
            },
            Guid.NewGuid());

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Success);
        result.Outcome.ShouldBeNull();

        content.Verify(x => x.SetValue("title", "Updated", null, null), Times.Once);

        var output = result.OutputData as UpdateContentPropertyOutput;
        output.ShouldNotBeNull();
        output.ContentKey.ShouldBe(contentKey);
        output.PropertyAlias.ShouldBe("title");
        output.PreviousValue.ShouldBe("Previous");
    }

    [Fact]
    public async Task ExecuteAsync_SaveCancelledByEvent_MapsToCancelled()
    {
        var contentKey = Guid.NewGuid();
        var content = MockContent(contentKey, propertyAliases: ["title"]);

        _contentService.Setup(x => x.GetById(contentKey)).Returns(content.Object);
        _contentService
            .Setup(x => x.Save(content.Object, It.IsAny<int?>(), It.IsAny<ContentScheduleCollection?>()))
            .Returns(new OperationResult(OperationResultType.FailedCancelledByEvent, new EventMessages()));

        var context = CreateContext(
            new UpdateContentPropertySettings
            {
                ContentKey = contentKey.ToString(),
                PropertyAlias = "title",
                Value = "Updated",
            },
            Guid.NewGuid());

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Cancelled);
    }

    [Fact]
    public async Task ExecuteAsync_InvariantPropertyOnCultureVariantType_BlankCulture_SetsValueWithNoCulture()
    {
        var (content, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: null);

        content.Verify(x => x.SetValue("prop", "Hello", null, null), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_InvariantPropertyOnCultureVariantType_BlankCulture_OutputsNoCulture()
    {
        var (_, result) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: null);

        ((UpdateContentPropertyOutput)result.OutputData!).Culture.ShouldBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_InvariantPropertyOnCultureVariantType_RequestedCulture_SetsValueWithNoCulture()
    {
        var (content, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: "en-US");

        content.Verify(x => x.SetValue("prop", "Hello", null, null), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_InvariantPropertyOnCultureVariantType_RequestedCulture_OutputsNoCulture()
    {
        var (_, result) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: "en-US");

        ((UpdateContentPropertyOutput)result.OutputData!).Culture.ShouldBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_SegmentOnPropertyThatDoesNotVaryBySegment_SetsValueWithNoSegment()
    {
        var (content, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: null, segment: "mobile");

        content.Verify(x => x.SetValue("prop", "Hello", null, null), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_SegmentOnPropertyThatDoesNotVaryBySegment_OutputsNoSegment()
    {
        var (_, result) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: null, segment: "mobile");

        ((UpdateContentPropertyOutput)result.OutputData!).Segment.ShouldBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_CultureVariantProperty_RequestedCulture_SetsValueWithThatCulture()
    {
        var (content, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Culture, culture: "en-US");

        content.Verify(x => x.SetValue("prop", "Hello", "en-US", null), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_CultureVariantProperty_BlankCulture_SetsValueWithFirstAvailableCulture()
    {
        var (content, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Culture, culture: " ");

        content.Verify(x => x.SetValue("prop", "Hello", "da-DK", null), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_SegmentVariantProperty_SetsValueWithSegment()
    {
        var (content, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Segment, culture: null, segment: "mobile", typeVariation: ContentVariation.Segment);

        content.Verify(x => x.SetValue("prop", "Hello", null, "mobile"), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_InvariantPropertyOnCultureVariantType_CultureAndSegmentRequested_ReadsPreviousValueWithNoCultureOrSegment()
    {
        var (_, result) = await ExecuteOnCultureVariantTypeAsync(
            ContentVariation.Nothing, culture: "en-US", segment: "mobile", previousValue: "Previous");

        ((UpdateContentPropertyOutput)result.OutputData!).PreviousValue.ShouldBe("Previous");
    }

    private Guid SetupTrashedContent()
    {
        var contentKey = Guid.NewGuid();
        var content = MockContent(contentKey, propertyAliases: ["title"]);
        content.SetupGet(x => x.Trashed).Returns(true);
        _contentService.Setup(x => x.GetById(contentKey)).Returns(content.Object);
        return contentKey;
    }

    private static Mock<IContent> MockContent(
        Guid key,
        string[] propertyAliases,
        ContentVariation contentTypeVariations = ContentVariation.Nothing,
        IReadOnlyDictionary<string, ContentVariation>? propertyVariations = null,
        string[]? availableCultures = null)
    {
        var contentType = new Mock<ISimpleContentType>();
        contentType.SetupGet(x => x.Alias).Returns("page");
        contentType.SetupGet(x => x.Variations).Returns(contentTypeVariations);

        var properties = new PropertyCollection(
            propertyAliases.Select(alias =>
            {
                var propertyType = new Mock<IPropertyType>();
                propertyType.SetupGet(x => x.Alias).Returns(alias);
                propertyType.SetupGet(x => x.Variations).Returns(
                    propertyVariations is not null && propertyVariations.TryGetValue(alias, out var variations)
                        ? variations
                        : ContentVariation.Nothing);
                return new Property(propertyType.Object);
            }));

        var content = new Mock<IContent>();
        content.SetupGet(x => x.Key).Returns(key);
        content.SetupGet(x => x.ContentType).Returns(contentType.Object);
        content.SetupGet(x => x.Properties).Returns(properties);
        content.SetupGet(x => x.AvailableCultures).Returns(availableCultures ?? []);
        return content;
    }

    private async Task<(Mock<IContent> Content, ActionResult Result)> ExecuteOnCultureVariantTypeAsync(
        ContentVariation propertyVariation,
        string? culture,
        string? segment = null,
        ContentVariation typeVariation = ContentVariation.Culture,
        string? previousValue = null)
    {
        var contentKey = Guid.NewGuid();
        var content = MockContent(
            contentKey,
            propertyAliases: ["prop"],
            contentTypeVariations: typeVariation,
            propertyVariations: new Dictionary<string, ContentVariation> { ["prop"] = propertyVariation },
            availableCultures: ["da-DK", "en-US"]);
        content.Setup(x => x.GetValue("prop", null, null, false)).Returns(previousValue);

        _contentService.Setup(x => x.GetById(contentKey)).Returns(content.Object);
        _contentService
            .Setup(x => x.Save(content.Object, It.IsAny<int?>(), It.IsAny<ContentScheduleCollection?>()))
            .Returns(new OperationResult(OperationResultType.Success, new EventMessages()));

        var result = await _action.ExecuteAsync(
            CreateContext(
                new UpdateContentPropertySettings
                {
                    ContentKey = contentKey.ToString(),
                    PropertyAlias = "prop",
                    Value = "Hello",
                    Culture = culture,
                    Segment = segment,
                },
                Guid.NewGuid()),
            CancellationToken.None);

        return (content, result);
    }

    private static ActionContext CreateContext(UpdateContentPropertySettings settings, Guid? serviceAccountKey = null)
        => new()
        {
            AutomationId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            StepId = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.updateContentProperty",
            Settings = settings,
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
