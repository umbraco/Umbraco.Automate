using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NPoco;
using Umbraco.Automate.Core.Migrations;
using Umbraco.Automate.Core.Triggers.BuiltIn;

namespace Umbraco.Automate.Tests.Unit.Migrations;

public class WebhookHeaderCleanerTests : IDisposable
{
    private const string TriggerTopic = "umbraco.automate.trigger";

    private const string StoredWebhook =
        """{"method":"POST","body":"{\"token\":\"t\"}","headers":{"Cookie":"session=abc","Authorization":"Bearer abc","proxy-authorization":"Basic abc","X-Custom":"c"},"query":{"a":"1"}}""";

    private readonly SqliteConnection _connection;
    private readonly Database _database;

    public WebhookHeaderCleanerTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _database = new Database(_connection, DatabaseType.SQLite);

        _database.Execute("CREATE TABLE umbracoAutomateRun (Id TEXT NOT NULL PRIMARY KEY, TriggerData TEXT NULL)");
        _database.Execute(
            "CREATE TABLE umbracoAutomateOutbox (Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, Topic TEXT NOT NULL, Body TEXT NOT NULL)");
    }

    [Fact]
    public void Migration_removes_credential_headers_from_stored_run_data()
    {
        var id = Guid.NewGuid();
        _database.Execute("INSERT INTO umbracoAutomateRun (Id, TriggerData) VALUES (@0, @1)", id, StoredWebhook);

        var runs = Cleaner().Clean(true, true, false).Runs;

        runs.ShouldBe(1);
        var json = RunData(id);
        json.ShouldBe(
            """{"method":"POST","body":"{\"token\":\"t\"}","headers":{"X-Custom":"c"},"query":{"a":"1"}}""",
            "only the three headers are removed; method, body, other headers and query are untouched");
    }

    [Fact]
    public void Migration_leaves_unaffected_run_rows_alone()
    {
        var plain = Guid.NewGuid();
        var noHeaders = Guid.NewGuid();
        var nullData = Guid.NewGuid();
        var plainJson = """{"method":"POST","headers":{"X-Custom":"c"}}""";
        var noHeadersJson = """{"value":"Cookie"}""";
        _database.Execute("INSERT INTO umbracoAutomateRun (Id, TriggerData) VALUES (@0, @1)", plain, plainJson);
        _database.Execute("INSERT INTO umbracoAutomateRun (Id, TriggerData) VALUES (@0, @1)", noHeaders, noHeadersJson);
        _database.Execute("INSERT INTO umbracoAutomateRun (Id, TriggerData) VALUES (@0, NULL)", nullData);

        var runs = Cleaner().Clean(true, true, false).Runs;

        runs.ShouldBe(0);
        RunData(plain).ShouldBe(plainJson);
        RunData(noHeaders).ShouldBe(noHeadersJson);
        RunData(nullData).ShouldBeNull();
    }

    [Fact]
    public void Migration_cleans_every_batch_of_runs()
    {
        var ids = Enumerable.Range(0, (WebhookHeaderCleaner.BatchSize * 2) + 5).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
        {
            _database.Execute("INSERT INTO umbracoAutomateRun (Id, TriggerData) VALUES (@0, @1)", id, StoredWebhook);
        }

        var runs = Cleaner().Clean(true, true, false).Runs;

        runs.ShouldBe(ids.Count);
        _database.ExecuteScalar<int>("SELECT COUNT(*) FROM umbracoAutomateRun WHERE TriggerData LIKE '%Cookie%'").ShouldBe(0);
    }

    [Fact]
    public void Migration_removes_credential_headers_from_queued_trigger_messages()
    {
        var output = StoredWebhook.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var message = $$"""{"triggerAlias":"umbracoAutomate.webhook","initiatorType":"webhook","outputData":"{{output}}","outputTypeName":"Umbraco.Automate.Core.Triggers.BuiltIn.WebhookTriggerOutput, Umbraco.Automate.Core"}""";
        _database.Execute("INSERT INTO umbracoAutomateOutbox (Topic, Body) VALUES (@0, @1)", TriggerTopic, message);
        _database.Execute("INSERT INTO umbracoAutomateOutbox (Topic, Body) VALUES (@0, @1)", "other.topic", message);

        var messages = Cleaner().Clean(true, true, false).OutboxMessages;

        messages.ShouldBe(1);
        var bodies = _database.Fetch<string>("SELECT Body FROM umbracoAutomateOutbox ORDER BY Id");
        bodies[1].ShouldBe(message, "messages on other topics are not touched");
        var cleaned = System.Text.Json.JsonDocument.Parse(bodies[0]).RootElement;
        cleaned.GetProperty("triggerAlias").GetString().ShouldBe("umbracoAutomate.webhook");
        var data = cleaned.GetProperty("outputData").GetString()!;
        data.ShouldNotContain("Cookie");
        data.ShouldNotContain("Authorization", Case.Insensitive);
        data.ShouldContain("X-Custom");
        data.ShouldContain("\"query\"");
    }

    [Fact]
    public void Migration_skips_tables_that_do_not_exist()
    {
        var result = Cleaner().Clean(false, false, false);

        result.ShouldBe(new WebhookHeaderCleaner.CleanResult(0, 0, 0));
    }

    [Fact]
    public void Migration_removes_lowercase_and_duplicate_keyed_headers()
    {
        // HTTP/2 sends lowercase names; a case-sensitive database must still find them.
        var lower = Guid.NewGuid();
        var duplicated = Guid.NewGuid();
        _database.Execute("INSERT INTO umbracoAutomateRun (Id, TriggerData) VALUES (@0, @1)", lower, """{"headers":{"cookie":"a","x-custom":"c"}}""");
        _database.Execute("INSERT INTO umbracoAutomateRun (Id, TriggerData) VALUES (@0, @1)", duplicated, """{"headers":{"Cookie":"a","cookie":"b","COOKIE":"c","authorization":"d","X-Custom":"c"},"headers":{"Cookie":"e"}}""");

        Cleaner().Clean(true, true, false).Runs.ShouldBe(2);

        RunData(lower).ShouldBe("""{"headers":{"x-custom":"c"}}""");
        RunData(duplicated).ShouldBe("""{"headers":{"X-Custom":"c"},"headers":{}}""");
    }

    [Fact]
    public void Migration_skips_a_row_that_cannot_be_processed_and_logs_only_its_id()
    {
        var bad = Guid.NewGuid();
        var good = Guid.NewGuid();
        _database.Execute("INSERT INTO umbracoAutomateRun (Id, TriggerData) VALUES (@0, @1)", bad, "SECRET-CONTENT");
        _database.Execute("INSERT INTO umbracoAutomateRun (Id, TriggerData) VALUES (@0, @1)", good, "good");
        var logger = new CapturingLogger();

        var updated = new WebhookHeaderCleaner(_database, logger).CleanTable(
            "umbracoAutomateRun",
            "Id",
            "TriggerData",
            Guid.Empty,
            "1 = 1",
            [],
            data => data == "SECRET-CONTENT" ? throw new InvalidOperationException("SECRET-CONTENT") : "cleaned");

        updated.ShouldBe(1);
        RunData(good).ShouldBe("cleaned");
        RunData(bad).ShouldBe("SECRET-CONTENT");
        logger.Messages.Count.ShouldBe(1);
        logger.Messages.Single().ShouldContain(bad.ToString(), Case.Insensitive);
        logger.Messages.Single().ShouldNotContain("SECRET-CONTENT");
    }

    [Fact]
    public void Migration_step_can_be_created_by_the_migration_builder()
    {
        // The plan names the step by type, and the CMS builds it from its constructor.
        var context = Mock.Of<Umbraco.Cms.Infrastructure.Migrations.IMigrationContext>();
        var services = new ServiceCollection()
            .AddSingleton(context)
            .AddSingleton<ILogger<Umbraco.Cms.Infrastructure.Migrations.IMigrationContext>>(NullLogger<Umbraco.Cms.Infrastructure.Migrations.IMigrationContext>.Instance)
            .BuildServiceProvider();

        var step = ActivatorUtilities.CreateInstance(services, typeof(RemoveCredentialHeadersFromStoredWebhookData));

        step.ShouldBeOfType<RemoveCredentialHeadersFromStoredWebhookData>();
        new UmbracoAutomateMigrationPlan().Transitions.Values
            .Select(t => t.MigrationType)
            .ShouldContain(typeof(RemoveCredentialHeadersFromStoredWebhookData));
    }

    private WebhookHeaderCleaner Cleaner() => new(_database, NullLogger.Instance);

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception) + (exception?.Message ?? string.Empty));
    }

    private string? RunData(Guid id)
        => _database.ExecuteScalar<string?>("SELECT TriggerData FROM umbracoAutomateRun WHERE Id = @0", id);

    public void Dispose()
    {
        _database.Dispose();
        _connection.Dispose();
    }
}

public class WebhookExcludedHeadersTests
{
    [Theory]
    [InlineData("Cookie")]
    [InlineData("COOKIE")]
    [InlineData("authorization")]
    [InlineData("Proxy-Authorization")]
    public void Excluded_headers_match_in_any_casing(string name)
        => WebhookExcludedHeaders.IsExcluded(name).ShouldBeTrue();

    [Fact]
    public void Ordinary_headers_are_not_excluded()
        => WebhookExcludedHeaders.IsExcluded("X-Custom").ShouldBeFalse();

    [Fact]
    public void Trigger_data_without_excluded_headers_is_reported_unchanged()
        => WebhookExcludedHeaders.RemoveFromTriggerData("""{"headers":{"X-Custom":"c"}}""").ShouldBeNull();

    [Fact]
    public void Duplicate_and_case_variant_keys_are_all_removed_without_error()
    {
        WebhookExcludedHeaders
            .RemoveFromTriggerData("""{"headers":{"Cookie":"a","cookie":"b","X":"1"},"Headers":{"AUTHORIZATION":"c"},"a":1,"a":2}""")
            .ShouldBe("""{"headers":{"X":"1"},"Headers":{},"a":1,"a":2}""");
    }

    [Fact]
    public void Workflow_data_in_both_stored_shapes_is_cleaned_and_the_rest_kept()
    {
        WebhookExcludedHeaders
            .RemoveFromWorkflowData("""{"$type":"T","RunId":"r","TriggerOutput":{"$type":"D","headers":{"$type":"D","Cookie":"a","cookie":"b","X":"1"},"n":1.50},"StepOutputs":{"headers":{"Cookie":"keep"}}}""")
            .ShouldBe("""{"$type":"T","RunId":"r","TriggerOutput":{"$type":"D","headers":{"$type":"D","X":"1"},"n":1.50},"StepOutputs":{"headers":{"Cookie":"keep"}}}""");
        WebhookExcludedHeaders
            .RemoveFromWorkflowData("""{"Data":{"TriggerOutput":{"headers":{"Cookie":"a"}}},"ExecutionPointers":[]}""")
            .ShouldBe("""{"Data":{"TriggerOutput":{"headers":{}}},"ExecutionPointers":[]}""");
    }

    [Fact]
    public void Text_that_is_not_a_json_object_is_reported_unchanged()
    {
        WebhookExcludedHeaders.RemoveFromTriggerData("not json").ShouldBeNull();
        WebhookExcludedHeaders.RemoveFromTriggerData("[1,2]").ShouldBeNull();
        WebhookExcludedHeaders.RemoveFromTriggerData(null).ShouldBeNull();
    }
}
