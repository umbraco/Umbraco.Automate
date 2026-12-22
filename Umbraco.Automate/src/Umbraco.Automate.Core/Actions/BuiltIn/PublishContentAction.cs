using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Security;
using UmbracoConstants = Umbraco.Cms.Core.Constants;
using Umbraco.Cms.Core.Actions;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;

namespace Umbraco.Automate.Core.Actions.BuiltIn;

/// <summary>
/// A built-in action that publishes a content item in Umbraco CMS.
/// </summary>
[Action("umbracoAutomate.publishContent", "Publish Content",
    Description = "Publishes a content item in Umbraco CMS.",
    Group = "Content",
    Icon = "icon-globe",
    RequiredSections = [UmbracoConstants.Applications.Content],
    RequiredPermissions = [ActionPublish.ActionLetter])]
public sealed class PublishContentAction : ActionBase<PublishContentSettings, PublishContentOutput>, ICmsAction
{
    private readonly IContentPublishingService _contentPublishingService;
    private readonly IBackOfficeSecurityAccessor _backOfficeSecurityAccessor;
    private readonly IUmbracoContextFactory _umbracoContextFactory;
    private readonly IAutomationActionAuthorizer _authorizer;
    private readonly ILogger<PublishContentAction> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PublishContentAction"/> class.
    /// </summary>
    public PublishContentAction(
        ActionInfrastructure infrastructure,
        IContentPublishingService contentPublishingService,
        IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
        IUmbracoContextFactory umbracoContextFactory,
        IAutomationActionAuthorizer authorizer,
        ILogger<PublishContentAction> logger)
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
        var settings = context.GetSettings<PublishContentSettings>();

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

        var culturesToPublish = BuiltInActionHelpers.ParsePublishCultures(settings.Cultures);

        _logger.LogDebug(
            "Automation {AutomationId} / Run {RunId}: Publishing content {ContentKey} for cultures [{Cultures}]",
            context.AutomationId, context.RunId, contentKey,
            culturesToPublish.Count == 0 ? "invariant" : string.Join(", ", culturesToPublish.Select(c => c.Culture ?? "*")));

        var userKey = BuiltInActionHelpers.GetActingUserKey(_backOfficeSecurityAccessor, context);

        // Required when running from the outbox dispatcher, which has no HTTP request
        // scope. The publish raises notifications (e.g. webhook delivery) that resolve
        // content URLs via UrlProvider, which requires an UmbracoContext.
        using var contextRef = _umbracoContextFactory.EnsureUmbracoContext();

        var result = await _contentPublishingService.PublishAsync(contentKey, culturesToPublish, userKey);

        var item = ActionLogFormat.Item(result.Result?.Content?.Name, contentKey);
        var cultures = ActionLogFormat.Cultures(culturesToPublish.Select(c => c.Culture));

        if (result.Success)
        {
            context.LogInfo(cultures.Length == 0 ? $"Published {item}" : $"Published {item} in {cultures}");

            return Success(new PublishContentOutput
            {
                ContentKey = contentKey,
                Cultures = culturesToPublish.Select(c => c.Culture).ToArray(),
            });
        }

        var status = result.Status;
        var errorCategory = BuiltInActionHelpers.MapPublishErrorCategory(status);

        // The failure message only carries the status; the offending aliases are the actionable part.
        var invalidAliases = result.Result?.InvalidPropertyAliases.ToArray() ?? [];
        if (invalidAliases.Length > 0)
        {
            context.LogWarning($"{item} has invalid property values: {string.Join(", ", invalidAliases)}");
        }

        return ActionResult.Failed(
            new InvalidOperationException($"Failed to publish content '{contentKey}': {status}"),
            errorCategory);
    }
}
