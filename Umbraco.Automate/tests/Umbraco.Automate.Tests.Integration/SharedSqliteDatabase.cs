using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Persistence;
using Umbraco.Automate.Persistence;
using Umbraco.Cms.Core.Configuration.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// A file-backed SQLite database in WAL mode, standing in for an Umbraco database that Automate
/// shares, plus a rival that writes to it on its own connection.
/// </summary>
internal sealed class SharedSqliteDatabase : IDisposable
{
    private readonly string _databasePath =
        Path.Combine(Path.GetTempPath(), $"automate_write_lock_{Guid.NewGuid():N}.sqlite");

    /// <param name="busyTimeoutSeconds">How long a connection waits for another's write lock before it fails.</param>
    public SharedSqliteDatabase(int busyTimeoutSeconds = 1)
    {
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Pooling = false,
            DefaultTimeout = busyTimeoutSeconds,
        }.ToString();

        using UmbracoAutomateDbContext context = CreateContext();
        context.Database.EnsureCreated();
        context.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");

        // umbracoLock is deliberately left empty: the write lock must not depend on any row in it.
        Execute("CREATE TABLE umbracoLock (id INTEGER PRIMARY KEY, value INTEGER NOT NULL, name TEXT NOT NULL);");
        Execute("CREATE TABLE rivalProbe (counter INTEGER NOT NULL); INSERT INTO rivalProbe (counter) VALUES (0);");
    }

    public string ConnectionString { get; }

    public UmbracoAutomateDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<UmbracoAutomateDbContext>();
        UmbracoAutomateDbContext.ConfigureProvider(options, ConnectionString, Cms.Core.Constants.ProviderNames.SQLLite);

        return new UmbracoAutomateDbContext(options.Options);
    }

    /// <summary>
    /// Tries to commit a change from a second connection.
    /// </summary>
    /// <returns><c>false</c> when the database was locked against it.</returns>
    public bool TryCommitRivalChange()
    {
        try
        {
            // The value has to change: SQLite writes no page for a row updated to what it already holds.
            Execute("UPDATE rivalProbe SET counter = counter + 1;");
            return true;
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 5)
        {
            return false;
        }
    }

    public static IOptionsMonitor<ConnectionStrings> ConnectionStringOptions()
        => Mock.Of<IOptionsMonitor<ConnectionStrings>>();

    public IConfiguration Configuration(string providerName = Cms.Core.Constants.ProviderNames.SQLLite)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [DatabaseConnectionInfo.UseNamedConnectionStringConfigKey] = "umbracoDbDSN",
                ["ConnectionStrings:umbracoDbDSN"] = ConnectionString,
                ["ConnectionStrings:umbracoDbDSN_ProviderName"] = providerName,
            })
            .Build();

    public void Dispose()
    {
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            var path = _databasePath + suffix;

            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
