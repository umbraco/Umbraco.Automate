using Umbraco.Automate.Core.Execution;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.ContentPublishing;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;
using Umbraco.Extensions;

namespace Umbraco.Automate.Core.Actions.BuiltIn;

/// <summary>
/// Helpers shared by the built-in content, media and element actions, so a fix to one of them
/// is made in one place.
/// </summary>
internal static class BuiltInActionHelpers
{
    /// <summary>
    /// Gets the key of the user the action runs as: the current backoffice user, or else the
    /// automation's service account.
    /// </summary>
    /// <param name="backOfficeSecurityAccessor">The backoffice security accessor.</param>
    /// <param name="context">The action context.</param>
    /// <returns>The acting user's key.</returns>
    /// <exception cref="InvalidOperationException">Neither identity is available.</exception>
    public static Guid GetActingUserKey(IBackOfficeSecurityAccessor backOfficeSecurityAccessor, ActionContext context)
        => backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser?.Key
            ?? context.ExecutionContext?.ServiceAccountKey
            ?? throw new InvalidOperationException("No backoffice identity available. Ensure the automation is running within a workspace with a valid service account.");

    /// <summary>
    /// Maps the result of saving a content, media or element item to an error category.
    /// </summary>
    /// <param name="status">The operation result type.</param>
    /// <returns>The error category.</returns>
    public static StepRunErrorCategory MapSaveErrorCategory(OperationResultType status) => status switch
    {
        OperationResultType.FailedCancelledByEvent => StepRunErrorCategory.Cancelled,
        OperationResultType.FailedCannot => StepRunErrorCategory.Validation,
        OperationResultType.FailedExceptionThrown => StepRunErrorCategory.Unknown,
        _ => StepRunErrorCategory.Unknown,
    };

    /// <summary>
    /// Maps a publish status to an error category.
    /// </summary>
    /// <param name="status">The publishing operation status.</param>
    /// <returns>The error category.</returns>
    public static StepRunErrorCategory MapPublishErrorCategory(ContentPublishingOperationStatus status) => status switch
    {
        ContentPublishingOperationStatus.ContentNotFound => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.ContentInvalid => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.InvalidCulture => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.CultureMissing => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.MandatoryCultureMissing => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.CannotPublishInvariantWhenVariant => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.CannotPublishVariantWhenNotVariant => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.PathNotPublished => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.InTrash => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.NothingToPublish => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.CancelledByEvent => StepRunErrorCategory.Cancelled,
        ContentPublishingOperationStatus.ConcurrencyViolation => StepRunErrorCategory.ServiceUnavailable,
        _ => StepRunErrorCategory.Unknown,
    };

    /// <summary>
    /// Maps an unpublish status to an error category.
    /// </summary>
    /// <param name="status">The publishing operation status.</param>
    /// <returns>The error category.</returns>
    public static StepRunErrorCategory MapUnpublishErrorCategory(ContentPublishingOperationStatus status) => status switch
    {
        ContentPublishingOperationStatus.ContentNotFound => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.ContentInvalid => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.InvalidCulture => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.CultureMissing => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.MandatoryCultureMissing => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.CannotPublishInvariantWhenVariant => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.CannotPublishVariantWhenNotVariant => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.InTrash => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.CannotUnpublishWhenReferenced => StepRunErrorCategory.Validation,
        ContentPublishingOperationStatus.CancelledByEvent => StepRunErrorCategory.Cancelled,
        ContentPublishingOperationStatus.ConcurrencyViolation => StepRunErrorCategory.ServiceUnavailable,
        _ => StepRunErrorCategory.Unknown,
    };

    /// <summary>
    /// Maps a move status to an error category.
    /// </summary>
    /// <param name="status">The content editing operation status.</param>
    /// <returns>The error category.</returns>
    public static StepRunErrorCategory MapMoveErrorCategory(ContentEditingOperationStatus status) => status switch
    {
        ContentEditingOperationStatus.NotFound => StepRunErrorCategory.Validation,
        ContentEditingOperationStatus.InvalidKey => StepRunErrorCategory.Validation,
        ContentEditingOperationStatus.ParentNotFound => StepRunErrorCategory.Validation,
        ContentEditingOperationStatus.ParentInvalid => StepRunErrorCategory.Validation,
        ContentEditingOperationStatus.NotAllowed => StepRunErrorCategory.Validation,
        ContentEditingOperationStatus.InTrash => StepRunErrorCategory.Validation,
        ContentEditingOperationStatus.CancelledByNotification => StepRunErrorCategory.Cancelled,
        _ => StepRunErrorCategory.Unknown,
    };

    /// <summary>
    /// Describes a property update for the run log.
    /// </summary>
    /// <param name="alias">The property alias.</param>
    /// <param name="item">The formatted item, as produced by <see cref="ActionLogFormat"/>.</param>
    /// <param name="requestedCulture">The culture the settings asked for, if any.</param>
    /// <param name="culture">The culture the update was applied to, if any.</param>
    /// <param name="segment">The segment the update was applied to, if any.</param>
    /// <param name="savedAsDraft">Whether to say the change was saved as a draft (content and elements, not media).</param>
    /// <returns>The log message.</returns>
    public static string DescribeUpdate(string alias, string item, string? requestedCulture, string? culture, string? segment, bool savedAsDraft)
    {
        var variant = segment is null ? culture : $"{culture ?? "invariant"} / {segment}";
        var suffix = savedAsDraft ? ", saved as a draft" : string.Empty;
        var description = variant is null
            ? $"Updated '{alias}' on {item}{suffix}"
            : $"Updated '{alias}' on {item} ({variant}){suffix}";

        // A culture-variant item with no culture requested falls back to its first culture, which
        // the Input tab cannot show.
        return culture is not null && string.IsNullOrWhiteSpace(requestedCulture)
            ? $"{description}; no culture was given, so {culture} was used"
            : description;
    }

    /// <summary>
    /// Normalises the culture to read from a published item: none when the item's type is
    /// invariant, otherwise the requested culture or the item's first culture.
    /// </summary>
    /// <param name="requested">The requested culture, if any.</param>
    /// <param name="element">The published item.</param>
    /// <returns>The culture to read, or null for an invariant type.</returns>
    public static string? NormaliseCulture(string? requested, IPublishedElement element)
    {
        if (!element.ContentType.VariesByCulture())
        {
            return null;
        }

        return !string.IsNullOrWhiteSpace(requested)
            ? requested
            : element.Cultures.Keys.FirstOrDefault();
    }

    /// <summary>
    /// Resolves the culture to write a property in. The property's own variation decides: none
    /// when it doesn't vary by culture, otherwise the requested culture or the item's first culture.
    /// </summary>
    /// <param name="requested">The requested culture, if any.</param>
    /// <param name="propertyType">The property type.</param>
    /// <param name="content">The item being updated.</param>
    /// <returns>The culture to write, or null for an invariant property.</returns>
    public static string? ResolvePropertyCulture(string? requested, IPropertyType propertyType, IContentBase content)
    {
        if (!propertyType.VariesByCulture())
        {
            return null;
        }

        return !string.IsNullOrWhiteSpace(requested)
            ? requested
            : content.AvailableCultures.FirstOrDefault();
    }

    /// <summary>
    /// Resolves the segment to write a property in: the requested segment, only when the
    /// property varies by segment.
    /// </summary>
    /// <param name="requested">The requested segment, if any.</param>
    /// <param name="propertyType">The property type.</param>
    /// <returns>The segment to write, or null.</returns>
    public static string? ResolvePropertySegment(string? requested, IPropertyType propertyType)
    {
        if (!propertyType.VariesBySegment() || string.IsNullOrWhiteSpace(requested))
        {
            return null;
        }

        return requested;
    }

    /// <summary>
    /// Parses a comma-separated culture list into publish models. An empty list means invariant
    /// content: one model with no culture and no schedule.
    /// </summary>
    /// <param name="cultures">The comma-separated cultures, if any.</param>
    /// <returns>The publish schedule models.</returns>
    public static List<CulturePublishScheduleModel> ParsePublishCultures(string? cultures)
    {
        if (string.IsNullOrWhiteSpace(cultures))
        {
            // Invariant content — publish with null culture, no schedule.
            return [new CulturePublishScheduleModel { Culture = null, Schedule = null }];
        }

        return cultures
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(culture => new CulturePublishScheduleModel { Culture = culture, Schedule = null })
            .ToList();
    }

    /// <summary>
    /// Parses a comma-separated culture list into a case-insensitive set.
    /// </summary>
    /// <param name="cultures">The comma-separated cultures, if any.</param>
    /// <returns>The cultures, or null when none were given.</returns>
    public static HashSet<string>? ParseUnpublishCultures(string? cultures)
    {
        if (string.IsNullOrWhiteSpace(cultures))
        {
            return null;
        }

        return cultures
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
