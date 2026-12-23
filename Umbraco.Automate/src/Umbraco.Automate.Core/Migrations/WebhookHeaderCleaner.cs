using Microsoft.Extensions.Logging;
using NPoco;
using Umbraco.Automate.Core.Triggers.BuiltIn;

namespace Umbraco.Automate.Core.Migrations;

/// <summary>
/// Removes the headers listed in <see cref="WebhookExcludedHeaders"/> from trigger data that was
/// stored before they were left out of webhook output: run trigger data, queued outbox messages and
/// the trigger output held in workflow instance data.
/// </summary>
/// <remarks>
/// Rows are read and written in keyset-ordered batches so no more than <see cref="BatchSize"/> rows
/// are held at once. The run table does not record the trigger type, so any trigger data with a
/// top-level <c>headers</c> object is cleaned. A row that cannot be processed is skipped and logged
/// by id, so one bad row never stops the rest.
/// </remarks>
internal sealed class WebhookHeaderCleaner
{
    internal const int BatchSize = 200;

    private const string RunTable = "umbracoAutomateRun";
    private const string OutboxTable = "umbracoAutomateOutbox";
    private const string WorkflowInstanceTable = "umbracoAutomateWorkflowInstance";

    // The topic OutboxTriggerDispatcher publishes trigger events to.
    private const string TriggerTopic = "umbraco.automate.trigger";

    private readonly IDatabase _database;
    private readonly ILogger _logger;

    public WebhookHeaderCleaner(IDatabase database, ILogger logger)
    {
        _database = database;
        _logger = logger;
    }

    /// <returns>The number of rows updated in each table.</returns>
    public CleanResult Clean(bool runTableExists, bool outboxTableExists, bool workflowInstanceTableExists)
        => new(
            runTableExists
                ? CleanTable(RunTable, "Id", "TriggerData", Guid.Empty, Filter("TriggerData", "\"headers\""), [], WebhookExcludedHeaders.RemoveFromTriggerData)
                : 0,
            outboxTableExists
                ? CleanTable(OutboxTable, "Id", "Body", 0L, "Topic = @1 AND Body LIKE '%WebhookTriggerOutput%' AND " + Filter("Body"), [TriggerTopic], WebhookExcludedHeaders.RemoveFromOutboxMessageBody)
                : 0,
            workflowInstanceTableExists
                ? CleanTable(WorkflowInstanceTable, "Id", "Data", string.Empty, Filter("Data", "triggeroutput"), [], WebhookExcludedHeaders.RemoveFromWorkflowData)
                : 0);

    internal int CleanTable<TKey>(
        string table,
        string keyColumn,
        string dataColumn,
        TKey firstKey,
        string where,
        object[] extraArgs,
        Func<string?, string?> clean)
        where TKey : notnull
    {
        var updated = 0;
        var lastKey = firstKey;
        var sql = $"SELECT {keyColumn} AS RowKey, {dataColumn} AS Data FROM {table} WHERE {keyColumn} > @0 AND {where} ORDER BY {keyColumn}";

        while (true)
        {
            var batch = _database.Fetch<Row<TKey>>(1, BatchSize, sql, [lastKey, .. extraArgs]);
            if (batch.Count == 0)
            {
                return updated;
            }

            foreach (var row in batch)
            {
                string? cleaned;
                try
                {
                    cleaned = clean(row.Data);
                }
                catch (Exception ex)
                {
                    // Only the row id and exception type are logged: the row's content is not to be written to logs.
                    _logger.LogWarning(
                        "Skipped row {RowId} in {Table}: its stored data could not be processed ({ExceptionType})",
                        row.RowKey, table, ex.GetType().Name);
                    continue;
                }

                if (cleaned is not null)
                {
                    _database.Execute($"UPDATE {table} SET {dataColumn} = @0 WHERE {keyColumn} = @1", cleaned, row.RowKey);
                    updated++;
                }
            }

            lastKey = batch[^1].RowKey;
        }
    }

    // A cheap pre-filter that does not depend on collation (SQL Server may be case-sensitive; HTTP/2
    // sends lowercase header names): the column is lowered first and the patterns are lowercase.
    // The names come from a fixed internal list, never from input, so they are safe to inline.
    private static string Filter(string column, string? mustContain = null)
    {
        var names = string.Join(" OR ", WebhookExcludedHeaders.Names.Select(n => $"LOWER({column}) LIKE '%{n.ToLowerInvariant()}%'"));
        return mustContain is null
            ? $"({names})"
            : $"LOWER({column}) LIKE '%{mustContain.ToLowerInvariant()}%' AND ({names})";
    }

    internal readonly record struct CleanResult(int Runs, int OutboxMessages, int WorkflowInstances);

    private sealed class Row<TKey>
    {
        public TKey RowKey { get; set; } = default!;

        public string? Data { get; set; }
    }
}
