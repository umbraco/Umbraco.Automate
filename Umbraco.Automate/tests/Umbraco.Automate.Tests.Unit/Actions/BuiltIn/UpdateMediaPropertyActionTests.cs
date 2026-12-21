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

public class UpdateMediaPropertyActionTests
{
    private readonly Mock<IMediaService> _mediaService = new();
    private readonly Mock<IUserIdKeyResolver> _userIdKeyResolver = new();
    private readonly Mock<IBackOfficeSecurityAccessor> _securityAccessor = new();
    private readonly Mock<IUmbracoContextFactory> _contextFactory = new();
    private readonly Mock<IAutomationActionAuthorizer> _authorizer = new();
    private readonly UpdateMediaPropertyAction _action;

    public UpdateMediaPropertyActionTests()
    {
        _userIdKeyResolver.Setup(x => x.GetAsync(It.IsAny<Guid>())).ReturnsAsync(-1);

        _contextFactory
            .Setup(x => x.EnsureUmbracoContext())
            .Returns(new UmbracoContextReference(
                Mock.Of<IUmbracoContext>(),
                isRoot: false,
                Mock.Of<IUmbracoContextAccessor>()));

        _authorizer
            .Setup(a => a.AuthorizeMediaAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Success);

        _action = new UpdateMediaPropertyAction(
            new ActionInfrastructure(Mock.Of<IEditableModelResolver>()),
            _mediaService.Object,
            _userIdKeyResolver.Object,
            _securityAccessor.Object,
            _contextFactory.Object,
            _authorizer.Object,
            Mock.Of<ILogger<UpdateMediaPropertyAction>>());
    }

    [Fact]
    public void HasCorrectAlias()
        => _action.Alias.ShouldBe("umbracoAutomate.updateMediaProperty");

    [Fact]
    public async Task ExecuteAsync_AuthorizerReportsNodeNotFound_SucceedsWithNotFoundOutcome()
    {
        var key = Guid.NewGuid();
        _authorizer
            .Setup(a => a.AuthorizeMediaAsync(key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.NotFound($"Media node '{key}' not found."));

        var result = await _action.ExecuteAsync(CreateContext(new UpdateMediaPropertySettings { MediaKey = key.ToString(), PropertyAlias = "alt", Value = "x" }, Guid.NewGuid()), CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Success);
    }

    [Fact]
    public async Task ExecuteAsync_AuthorizerReportsNodeNotFound_EmitsNotFoundOutcome()
    {
        var key = Guid.NewGuid();
        _authorizer
            .Setup(a => a.AuthorizeMediaAsync(key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.NotFound($"Media node '{key}' not found."));

        var result = await _action.ExecuteAsync(CreateContext(new UpdateMediaPropertySettings { MediaKey = key.ToString(), PropertyAlias = "alt", Value = "x" }, Guid.NewGuid()), CancellationToken.None);

        result.Outcome.ShouldBe("notFound");
    }

    [Fact]
    public async Task ExecuteAsync_AuthorizerReportsNodeNotFound_DoesNotWrite()
    {
        var key = Guid.NewGuid();
        _authorizer
            .Setup(a => a.AuthorizeMediaAsync(key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.NotFound($"Media node '{key}' not found."));

        await _action.ExecuteAsync(CreateContext(new UpdateMediaPropertySettings { MediaKey = key.ToString(), PropertyAlias = "alt", Value = "x" }, Guid.NewGuid()), CancellationToken.None);

        _mediaService.Verify(x => x.Save(It.IsAny<IMedia>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NodeAuthorizationDenied_ReturnsAuthenticationError()
    {
        var key = Guid.NewGuid();
        _authorizer
            .Setup(a => a.AuthorizeMediaAsync(key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Fail("Out of start-node path."));

        var result = await _action.ExecuteAsync(CreateContext(new UpdateMediaPropertySettings { MediaKey = key.ToString(), PropertyAlias = "alt", Value = "x" }, Guid.NewGuid()), CancellationToken.None);

        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);
    }

    [Fact]
    public async Task ExecuteAsync_InvalidMediaKey_ReturnsValidationError()
    {
        var context = CreateContext(new UpdateMediaPropertySettings
        {
            MediaKey = "not-a-guid",
            PropertyAlias = "alt",
            Value = "Sunset over the harbour",
        });

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Validation);
    }

    [Fact]
    public async Task ExecuteAsync_EmptyPropertyAlias_ReturnsValidationError()
    {
        var context = CreateContext(new UpdateMediaPropertySettings
        {
            MediaKey = Guid.NewGuid().ToString(),
            PropertyAlias = "",
            Value = "Sunset over the harbour",
        });

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Validation);
    }

    [Fact]
    public async Task ExecuteAsync_MediaNotFound_ReturnsNotFoundOutcome()
    {
        var mediaKey = Guid.NewGuid();
        _mediaService.Setup(x => x.GetById(mediaKey)).Returns((IMedia?)null);

        var context = CreateContext(
            new UpdateMediaPropertySettings
            {
                MediaKey = mediaKey.ToString(),
                PropertyAlias = "alt",
                Value = "Sunset over the harbour",
            },
            Guid.NewGuid());

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Success);
        result.Outcome.ShouldBe(UpdateMediaPropertyAction.OutcomeNotFound);
    }

    // A root start node passes the authorizer for an item in the recycle bin (#507).
    [Fact]
    public async Task ExecuteAsync_MediaInRecycleBin_ReturnsNotFoundOutcome()
    {
        var mediaKey = SetupTrashedMedia();

        var result = await _action.ExecuteAsync(CreateContext(new UpdateMediaPropertySettings { MediaKey = mediaKey.ToString(), PropertyAlias = "alt", Value = "Sunset" }, Guid.NewGuid()), CancellationToken.None);

        result.Outcome.ShouldBe(UpdateMediaPropertyAction.OutcomeNotFound);
    }

    [Fact]
    public async Task ExecuteAsync_MediaInRecycleBin_DoesNotSave()
    {
        var mediaKey = SetupTrashedMedia();

        await _action.ExecuteAsync(CreateContext(new UpdateMediaPropertySettings { MediaKey = mediaKey.ToString(), PropertyAlias = "alt", Value = "Sunset" }, Guid.NewGuid()), CancellationToken.None);

        _mediaService.Verify(x => x.Save(It.IsAny<IMedia>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_PropertyNotFound_ReturnsPropertyNotFoundOutcome()
    {
        var mediaKey = Guid.NewGuid();
        var media = MockMedia(mediaKey, propertyAliases: []);
        _mediaService.Setup(x => x.GetById(mediaKey)).Returns(media.Object);

        var context = CreateContext(
            new UpdateMediaPropertySettings
            {
                MediaKey = mediaKey.ToString(),
                PropertyAlias = "doesNotExist",
                Value = "Sunset over the harbour",
            },
            Guid.NewGuid());

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Success);
        result.Outcome.ShouldBe(UpdateMediaPropertyAction.OutcomePropertyNotFound);
    }

    [Fact]
    public async Task ExecuteAsync_PropertyExists_WritesValueAndSaves()
    {
        var mediaKey = Guid.NewGuid();
        var media = MockMedia(mediaKey, propertyAliases: ["alt"]);
        media.Setup(x => x.GetValue("alt", null, null, false)).Returns("Old alt");

        _mediaService.Setup(x => x.GetById(mediaKey)).Returns(media.Object);
        _mediaService
            .Setup(x => x.Save(media.Object, It.IsAny<int>()))
            .Returns(Attempt<OperationResult?>.Succeed(new OperationResult(OperationResultType.Success, new EventMessages())));

        var context = CreateContext(
            new UpdateMediaPropertySettings
            {
                MediaKey = mediaKey.ToString(),
                PropertyAlias = "alt",
                Value = "Sunset over the harbour",
            },
            Guid.NewGuid());

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Success);
        result.Outcome.ShouldBeNull();

        media.Verify(x => x.SetValue("alt", "Sunset over the harbour", null, null), Times.Once);

        var output = result.OutputData as UpdateMediaPropertyOutput;
        output.ShouldNotBeNull();
        output.MediaKey.ShouldBe(mediaKey);
        output.PropertyAlias.ShouldBe("alt");
        output.PreviousValue.ShouldBe("Old alt");
    }

    [Fact]
    public async Task ExecuteAsync_SaveCancelledByEvent_MapsToCancelled()
    {
        var mediaKey = Guid.NewGuid();
        var media = MockMedia(mediaKey, propertyAliases: ["alt"]);

        _mediaService.Setup(x => x.GetById(mediaKey)).Returns(media.Object);
        _mediaService
            .Setup(x => x.Save(media.Object, It.IsAny<int>()))
            .Returns(Attempt<OperationResult?>.Fail(new OperationResult(OperationResultType.FailedCancelledByEvent, new EventMessages())));

        var context = CreateContext(
            new UpdateMediaPropertySettings
            {
                MediaKey = mediaKey.ToString(),
                PropertyAlias = "alt",
                Value = "Sunset over the harbour",
            },
            Guid.NewGuid());

        var result = await _action.ExecuteAsync(context, CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Cancelled);
    }

    [Fact]
    public async Task ExecuteAsync_InvariantPropertyOnCultureVariantType_BlankCulture_SetsValueWithNoCulture()
    {
        var (media, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: null);

        media.Verify(x => x.SetValue("prop", "Hello", null, null), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_InvariantPropertyOnCultureVariantType_BlankCulture_OutputsNoCulture()
    {
        var (_, result) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: null);

        ((UpdateMediaPropertyOutput)result.OutputData!).Culture.ShouldBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_InvariantPropertyOnCultureVariantType_RequestedCulture_SetsValueWithNoCulture()
    {
        var (media, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: "en-US");

        media.Verify(x => x.SetValue("prop", "Hello", null, null), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_InvariantPropertyOnCultureVariantType_RequestedCulture_OutputsNoCulture()
    {
        var (_, result) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: "en-US");

        ((UpdateMediaPropertyOutput)result.OutputData!).Culture.ShouldBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_SegmentOnPropertyThatDoesNotVaryBySegment_SetsValueWithNoSegment()
    {
        var (media, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: null, segment: "mobile");

        media.Verify(x => x.SetValue("prop", "Hello", null, null), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_SegmentOnPropertyThatDoesNotVaryBySegment_OutputsNoSegment()
    {
        var (_, result) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Nothing, culture: null, segment: "mobile");

        ((UpdateMediaPropertyOutput)result.OutputData!).Segment.ShouldBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_CultureVariantProperty_RequestedCulture_SetsValueWithThatCulture()
    {
        var (media, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Culture, culture: "en-US");

        media.Verify(x => x.SetValue("prop", "Hello", "en-US", null), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_CultureVariantProperty_BlankCulture_SetsValueWithFirstAvailableCulture()
    {
        var (media, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Culture, culture: " ");

        media.Verify(x => x.SetValue("prop", "Hello", "da-DK", null), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_SegmentVariantProperty_SetsValueWithSegment()
    {
        var (media, _) = await ExecuteOnCultureVariantTypeAsync(ContentVariation.Segment, culture: null, segment: "mobile", typeVariation: ContentVariation.Segment);

        media.Verify(x => x.SetValue("prop", "Hello", null, "mobile"), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_InvariantPropertyOnCultureVariantType_CultureAndSegmentRequested_ReadsPreviousValueWithNoCultureOrSegment()
    {
        var (_, result) = await ExecuteOnCultureVariantTypeAsync(
            ContentVariation.Nothing, culture: "en-US", segment: "mobile", previousValue: "Previous");

        ((UpdateMediaPropertyOutput)result.OutputData!).PreviousValue.ShouldBe("Previous");
    }

    private Guid SetupTrashedMedia()
    {
        var mediaKey = Guid.NewGuid();
        var media = MockMedia(mediaKey, propertyAliases: ["alt"]);
        media.SetupGet(x => x.Trashed).Returns(true);
        _mediaService.Setup(x => x.GetById(mediaKey)).Returns(media.Object);
        return mediaKey;
    }

    private static Mock<IMedia> MockMedia(
        Guid key,
        string[] propertyAliases,
        ContentVariation contentTypeVariations = ContentVariation.Nothing,
        IReadOnlyDictionary<string, ContentVariation>? propertyVariations = null,
        string[]? availableCultures = null)
    {
        var contentType = new Mock<ISimpleContentType>();
        contentType.SetupGet(x => x.Alias).Returns("Image");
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

        var media = new Mock<IMedia>();
        media.SetupGet(x => x.Key).Returns(key);
        media.SetupGet(x => x.ContentType).Returns(contentType.Object);
        media.SetupGet(x => x.Properties).Returns(properties);
        media.SetupGet(x => x.AvailableCultures).Returns(availableCultures ?? []);
        return media;
    }

    private async Task<(Mock<IMedia> Media, ActionResult Result)> ExecuteOnCultureVariantTypeAsync(
        ContentVariation propertyVariation,
        string? culture,
        string? segment = null,
        ContentVariation typeVariation = ContentVariation.Culture,
        string? previousValue = null)
    {
        var mediaKey = Guid.NewGuid();
        var media = MockMedia(
            mediaKey,
            propertyAliases: ["prop"],
            contentTypeVariations: typeVariation,
            propertyVariations: new Dictionary<string, ContentVariation> { ["prop"] = propertyVariation },
            availableCultures: ["da-DK", "en-US"]);
        media.Setup(x => x.GetValue("prop", null, null, false)).Returns(previousValue);

        _mediaService.Setup(x => x.GetById(mediaKey)).Returns(media.Object);
        _mediaService
            .Setup(x => x.Save(media.Object, It.IsAny<int>()))
            .Returns(Attempt<OperationResult?>.Succeed(new OperationResult(OperationResultType.Success, new EventMessages())));

        var result = await _action.ExecuteAsync(
            CreateContext(
                new UpdateMediaPropertySettings
                {
                    MediaKey = mediaKey.ToString(),
                    PropertyAlias = "prop",
                    Value = "Hello",
                    Culture = culture,
                    Segment = segment,
                },
                Guid.NewGuid()),
            CancellationToken.None);

        return (media, result);
    }

    private static ActionContext CreateContext(UpdateMediaPropertySettings settings, Guid? serviceAccountKey = null)
        => new()
        {
            AutomationId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            StepId = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.updateMediaProperty",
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
