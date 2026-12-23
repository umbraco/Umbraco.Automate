using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Security;
using UmbracoConstants = Umbraco.Cms.Core.Constants;
using Umbraco.Cms.Core.Actions;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;

namespace Umbraco.Automate.Core.Actions.BuiltIn;

/// <summary>
/// A built-in action that unpublishes a content item in Umbraco CMS.
/// </summary>
[Action("umbracoAutomate.unpublishContent", "Unpublish Content",
    Description = "Unpublishes a content item in Umbraco CMS.",
    Group = "Content",
    Icon = "icon-globe",
    RequiredSections = [UmbracoConstants.Applications.Content],
    RequiredPermissions = [ActionPublish.ActionLetter])]
public sealed class UnpublishContentAction : ActionBase<UnpublishContentActionSettings, UnpublishContentOutput>, ICmsAction
{
    private readonly IContentPublishingService _contentPublishingService;
    private readonly IBackOfficeSecurityAccessor _backOfficeSecurityAccessor;
    private readonly IUmbracoContextFactory _umbracoContextFactory;
    private readonly IAutomationActionAuthorizer _authorizer;
    private readonly ILogger<UnpublishContentAction> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="UnpublishContentAction"/> class.
    /// </summary>
    public UnpublishContentAction(
        ActionInfrastructure infrastructure,
        IContentPublishingService contentPublishingService,
        IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
        IUmbracoContextFactory umbracoContextFactory,
        IAutomationActionAuthorizer authorizer,
        ILogger<UnpublishContentAction> logger)
        : base(infrastructure)
    {
        _contentPublishingService = contentPublishingService;
        _backOfficeSecurityAccessor = backOfficeSecurityAccessor;
        _umbracoContextFactory = umbracoContextFactory;
        _authorizer = authorizer;
        _logger = logger;
    }

    /// <inheritdoc />
    public override async Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<UnpublishContentActionSettings>();

        if (string.IsNullOrWhiteSpace(settings.ContentKey) || !Guid.TryParse(settings.ContentKey, out var contentKey))
        {
            return ActionResult.Failed(
                new ArgumentException($"Invalid or missing content key: '{settings.ContentKey}'."),
                StepRunErrorCategory.Validation);
        }

        if (await _authorizer.AuthorizeContentOrFailAsync(contentKey, RequiredPermissions, cancellationToken) is { } failure)
        {
            return failure;
        }

        var cultures = BuiltInActionHelpers.ParseUnpublishCultures(settings.Cultures);

        _logger.LogDebug(
            "Automation {AutomationId} / Run {RunId}: Unpublishing content {ContentKey} for cultures [{Cultures}]",
            context.AutomationId, context.RunId, contentKey,
            cultures is null ? "invariant" : string.Join(", ", cultures));

        var userKey = BuiltInActionHelpers.GetActingUserKey(_backOfficeSecurityAccessor, context);

        // Required when running from the outbox dispatcher, which has no HTTP request
        // scope. The unpublish raises notifications (e.g. webhook delivery) that resolve
        // content URLs via UrlProvider, which requires an UmbracoContext.
        using var contextRef = _umbracoContextFactory.EnsureUmbracoContext();

        var result = await _contentPublishingService.UnpublishAsync(contentKey, cultures, userKey);

        if (result.Success)
        {
            context.LogInfo(cultures is null
                ? $"Unpublished content {contentKey}"
                : $"Unpublished content {contentKey} in {ActionLogFormat.Cultures(cultures)}");

            return Success(new UnpublishContentOutput
            {
                ContentKey = contentKey,
                Cultures = cultures?.ToArray(),
            });
        }

        var status = result.Result;
        var errorCategory = BuiltInActionHelpers.MapUnpublishErrorCategory(status);

        return ActionResult.Failed(
            new InvalidOperationException($"Failed to unpublish content '{contentKey}': {status}"),
            errorCategory);
    }
}
