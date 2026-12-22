using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.StepTypes;
using Umbraco.Automate.Extensions;
using UmbracoConstants = Umbraco.Cms.Core.Constants;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Extensions;

namespace Umbraco.Automate.Core.Actions.BuiltIn;

/// <summary>
/// A built-in action that writes a single property value on a media item. The change is
/// persisted via <see cref="IMediaService.Save(IMedia, int)"/> — media has no draft /
/// published split so this is the only step needed to commit the change.
/// </summary>
[Action("umbracoAutomate.updateMediaProperty", "Update Media Property",
    Description = "Writes a single property value on a media item.",
    Group = "Media",
    Icon = "icon-edit",
    RequiredSections = [UmbracoConstants.Applications.Media])]
public sealed class UpdateMediaPropertyAction : ActionBase<UpdateMediaPropertySettings, UpdateMediaPropertyOutput>, ICmsAction
{
    /// <summary>
    /// Outcome key for the normal result. It is the default outcome, so it is also the key of
    /// the canvas handle that a connection from a successful step leaves from.
    /// </summary>
    public const string OutcomeSuccess = "success";

    /// <summary>
    /// Outcome emitted when the media item does not exist.
    /// </summary>
    public const string OutcomeNotFound = "notFound";

    /// <summary>
    /// Outcome emitted when the property alias doesn't exist on the media type.
    /// </summary>
    public const string OutcomePropertyNotFound = "propertyNotFound";

    private readonly IMediaService _mediaService;
    private readonly IUserIdKeyResolver _userIdKeyResolver;
    private readonly IBackOfficeSecurityAccessor _backOfficeSecurityAccessor;
    private readonly IUmbracoContextFactory _umbracoContextFactory;
    private readonly IAutomationActionAuthorizer _authorizer;
    private readonly ILogger<UpdateMediaPropertyAction> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdateMediaPropertyAction"/> class.
    /// </summary>
    public UpdateMediaPropertyAction(
        ActionInfrastructure infrastructure,
        IMediaService mediaService,
        IUserIdKeyResolver userIdKeyResolver,
        IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
        IUmbracoContextFactory umbracoContextFactory,
        IAutomationActionAuthorizer authorizer,
        ILogger<UpdateMediaPropertyAction> logger)
        : base(infrastructure)
    {
        _mediaService = mediaService;
        _userIdKeyResolver = userIdKeyResolver;
        _backOfficeSecurityAccessor = backOfficeSecurityAccessor;
        _umbracoContextFactory = umbracoContextFactory;
        _authorizer = authorizer;
        _logger = logger;
    }

    /// <inheritdoc />
    public override IReadOnlyList<StepOutcome> GetOutcomes()
        =>
        [
            new StepOutcome(OutcomeSuccess, "#uaOutcomes_updated") { IsDefault = true },
            new StepOutcome(OutcomeNotFound, "#uaOutcomes_notFound"),
            new StepOutcome(OutcomePropertyNotFound, "#uaOutcomes_propertyNotFound"),
        ];

    /// <inheritdoc />
    public override async Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<UpdateMediaPropertySettings>();

        if (string.IsNullOrWhiteSpace(settings.MediaKey) || !Guid.TryParse(settings.MediaKey, out var mediaKey))
        {
            return ActionResult.Failed(
                new ArgumentException($"Invalid or missing media key: '{settings.MediaKey}'."),
                StepRunErrorCategory.Validation);
        }

        if (string.IsNullOrWhiteSpace(settings.PropertyAlias))
        {
            return ActionResult.Failed(
                new ArgumentException("Property alias is required."),
                StepRunErrorCategory.Validation);
        }

        // A key the CMS reports as not existing (e.g. deleted) is not a permission problem, so it
        // routes to the notFound outcome.
        var authorization = await _authorizer.AuthorizeMediaAsync(mediaKey, cancellationToken);
        if (authorization.IsNotFound)
        {
            context.LogWarning($"Media {mediaKey} was not found, so nothing was updated");

            return SuccessWithOutcome(OutcomeNotFound, new UpdateMediaPropertyOutput
            {
                MediaKey = mediaKey,
                PropertyAlias = settings.PropertyAlias,
                Culture = settings.Culture,
                Segment = settings.Segment,
            });
        }

        if (!authorization.Authorized)
        {
            return authorization.ToFailedActionResult();
        }

        // A service account with a root start node is authorised for the recycle bin too, so a
        // trashed item gets this far. Treat it as missing, as every other account already does.
        var media = _mediaService.GetById(mediaKey);
        if (media is null || media.Trashed)
        {
            _logger.LogDebug(
                "Automation {AutomationId} / Run {RunId}: Media {MediaKey} not found.",
                context.AutomationId, context.RunId, mediaKey);

            context.LogWarning($"Media {mediaKey} was not found, so nothing was updated");

            return SuccessWithOutcome(OutcomeNotFound, new UpdateMediaPropertyOutput
            {
                MediaKey = mediaKey,
                PropertyAlias = settings.PropertyAlias,
                Culture = settings.Culture,
                Segment = settings.Segment,
            });
        }

        if (!media.Properties.Contains(settings.PropertyAlias))
        {
            _logger.LogDebug(
                "Automation {AutomationId} / Run {RunId}: Property {PropertyAlias} not found on {MediaTypeAlias}.",
                context.AutomationId, context.RunId, settings.PropertyAlias, media.ContentType.Alias);

            context.LogWarning($"Property '{settings.PropertyAlias}' does not exist on {media.ContentType.Alias}, so nothing was updated");

            return SuccessWithOutcome(OutcomePropertyNotFound, new UpdateMediaPropertyOutput
            {
                MediaKey = mediaKey,
                PropertyAlias = settings.PropertyAlias,
                Culture = settings.Culture,
                Segment = settings.Segment,
            });
        }

        // The property's own variation decides, not the media type's: an invariant property on a
        // culture-variant type rejects any culture or segment.
        var propertyType = media.Properties[settings.PropertyAlias]!.PropertyType;
        var culture = ResolveCulture(settings.Culture, propertyType, media);
        var segment = ResolveSegment(settings.Segment, propertyType);

        var previousValue = media.GetValue(settings.PropertyAlias, culture, segment);

        media.SetValue(settings.PropertyAlias, settings.Value, culture, segment);

        var userKey = _backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser?.Key
            ?? context.ExecutionContext?.ServiceAccountKey
            ?? throw new InvalidOperationException("No backoffice identity available. Ensure the automation is running within a workspace with a valid service account.");

        var userId = await _userIdKeyResolver.GetAsync(userKey);

        // Required when running from the outbox dispatcher, which has no HTTP request
        // scope. The save raises notifications (e.g. webhook delivery) that resolve
        // media URLs via UrlProvider, which requires an UmbracoContext.
        using var contextRef = _umbracoContextFactory.EnsureUmbracoContext();

        var result = _mediaService.Save(media, userId);

        if (result.Success)
        {
            context.LogInfo(DescribeUpdate(settings.PropertyAlias, ActionLogFormat.Item(media.Name, mediaKey), settings.Culture, culture, segment));

            return Success(new UpdateMediaPropertyOutput
            {
                MediaKey = mediaKey,
                PropertyAlias = settings.PropertyAlias,
                Culture = culture,
                Segment = segment,
                PreviousValue = previousValue,
            });
        }

        var status = result.Result?.Result ?? OperationResultType.FailedExceptionThrown;
        return ActionResult.Failed(
            new InvalidOperationException($"Failed to save media '{mediaKey}': {status}"),
            MapErrorCategory(status));
    }

    private static string DescribeUpdate(string alias, string item, string? requestedCulture, string? culture, string? segment)
    {
        var variant = segment is null ? culture : $"{culture ?? "invariant"} / {segment}";
        var description = variant is null
            ? $"Updated '{alias}' on {item}"
            : $"Updated '{alias}' on {item} ({variant})";

        // A culture-variant item with no culture requested falls back to its first culture, which
        // the Input tab cannot show.
        return culture is not null && string.IsNullOrWhiteSpace(requestedCulture)
            ? $"{description}; no culture was given, so {culture} was used"
            : description;
    }

    private static string? ResolveCulture(string? requested, IPropertyType propertyType, IMedia media)
    {
        if (!propertyType.VariesByCulture())
        {
            return null;
        }

        return !string.IsNullOrWhiteSpace(requested)
            ? requested
            : media.AvailableCultures.FirstOrDefault();
    }

    private static string? ResolveSegment(string? requested, IPropertyType propertyType)
    {
        if (!propertyType.VariesBySegment() || string.IsNullOrWhiteSpace(requested))
        {
            return null;
        }

        return requested;
    }

    private static StepRunErrorCategory MapErrorCategory(OperationResultType status) => status switch
    {
        OperationResultType.FailedCancelledByEvent => StepRunErrorCategory.Cancelled,
        OperationResultType.FailedCannot => StepRunErrorCategory.Validation,
        OperationResultType.FailedExceptionThrown => StepRunErrorCategory.Unknown,
        _ => StepRunErrorCategory.Unknown,
    };
}
