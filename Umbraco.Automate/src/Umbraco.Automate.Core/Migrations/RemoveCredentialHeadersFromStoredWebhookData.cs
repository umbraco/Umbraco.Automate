using Microsoft.Extensions.Logging;
using Umbraco.Cms.Infrastructure.Migrations;

namespace Umbraco.Automate.Core.Migrations;

/// <summary>
/// Removes credential and session headers from webhook trigger data stored by earlier versions.
/// </summary>
internal sealed class RemoveCredentialHeadersFromStoredWebhookData : AsyncMigrationBase
{
    private const string RunTable = "umbracoAutomateRun";
    private const string OutboxTable = "umbracoAutomateOutbox";
    private const string WorkflowInstanceTable = "umbracoAutomateWorkflowInstance";

    /// <summary>
    /// Initializes a new instance of the <see cref="RemoveCredentialHeadersFromStoredWebhookData"/> class.
    /// </summary>
    public RemoveCredentialHeadersFromStoredWebhookData(IMigrationContext context)
        : base(context)
    {
    }

    /// <inheritdoc />
    protected override Task MigrateAsync()
    {
        // A fresh install has no Automate tables yet at this point, and nothing stored to clean.
        var result = new WebhookHeaderCleaner(Database, Logger)
            .Clean(TableExists(RunTable), TableExists(OutboxTable), TableExists(WorkflowInstanceTable));

        Logger.LogInformation(
            "Removed credential headers from {RunCount} stored runs, {MessageCount} queued trigger messages and {InstanceCount} workflow instances",
            result.Runs, result.OutboxMessages, result.WorkflowInstances);

        return Task.CompletedTask;
    }
}
