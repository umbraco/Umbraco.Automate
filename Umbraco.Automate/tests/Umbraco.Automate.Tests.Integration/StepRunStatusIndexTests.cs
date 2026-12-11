using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Persistence;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Startup recovery reads the runs that have a step in a durable status before it lets the engine
/// start. Without an index on the step status that read scans every step run, inputs, outputs and
/// log entries included, and on a large table it outlasts the command timeout, which leaves the
/// engine stopped until the site restarts.
/// </summary>
public class StepRunStatusIndexTests : IDisposable
{
    private readonly string _databasePath;
    private readonly string _connectionString;

    public StepRunStatusIndexTests()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"automate_steprun_index_{Guid.NewGuid():N}.sqlite.db");
        _connectionString = $"Data Source={_databasePath};Pooling=false";
    }

    [Fact]
    public async Task DurableStepRead_UsesTheStatusIndex_AfterMigration()
    {
        await using UmbracoAutomateDbContext dbContext = CreateDbContext();
        await dbContext.Database.MigrateAsync();

        var durableStatuses = $"{(int)StepRunStatus.Sleeping}, {(int)StepRunStatus.WaitingForInput}";
        var plan = await ExplainAsync(
            dbContext,
            $"SELECT DISTINCT RunId FROM umbracoAutomateStepRun WHERE Status IN ({durableStatuses})");

        plan.ShouldContain("IX_umbracoAutomateStepRun_Status_RunId");
        plan.ShouldNotContain("SCAN umbracoAutomateStepRun");
    }

    private static async Task<string> ExplainAsync(UmbracoAutomateDbContext dbContext, string sql)
    {
        var connection = dbContext.Database.GetDbConnection();
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = $"EXPLAIN QUERY PLAN {sql}";

        var details = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            details.Add(reader.GetString(reader.GetOrdinal("detail")));
        }

        return string.Join(Environment.NewLine, details);
    }

    private UmbracoAutomateDbContext CreateDbContext()
    {
        var optionsBuilder = new DbContextOptionsBuilder<UmbracoAutomateDbContext>();
        UmbracoAutomateDbContext.ConfigureProvider(
            optionsBuilder, _connectionString, Umbraco.Cms.Core.Constants.ProviderNames.SQLLite);

        return new UmbracoAutomateDbContext(optionsBuilder.Options);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();

        if (File.Exists(_databasePath))
        {
            File.Delete(_databasePath);
        }

        GC.SuppressFinalize(this);
    }
}
