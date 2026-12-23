using System.Data.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;

namespace Umbraco.Automate.Core.Persistence.Scoping;

/// <summary>
/// <see cref="IAmbientWriteLock"/> for SQLite, the only supported provider where reading before
/// writing can make the write impossible.
/// </summary>
internal sealed class AmbientSqliteWriteLock : IAmbientWriteLock
{
    // Matching no rows still takes SQLite's write lock and changes nothing. Not depending on a lock row
    // of our own means no migration, and nothing that can be missing on an upgraded or restored site.
    private const string TakeWriteLockSql = "UPDATE umbracoLock SET value = value WHERE 1 = 0";

    private readonly IAmbientAutomateConnection _ambientConnection;
    private readonly IOptionsMonitor<ConnectionStrings> _connectionStrings;
    private readonly IConfiguration _configuration;

    public AmbientSqliteWriteLock(
        IAmbientAutomateConnection ambientConnection,
        IOptionsMonitor<ConnectionStrings> connectionStrings,
        IConfiguration configuration)
    {
        _ambientConnection = ambientConnection;
        _connectionStrings = connectionStrings;
        _configuration = configuration;
    }

    /// <inheritdoc />
    public void Acquire()
    {
        // The provider is checked before the transaction: reading Transaction opens the scope's
        // transaction, which only SQLite needs this early.
        if (!UsesSqlite())
        {
            return;
        }

        // No transaction means no ambient scope, or Automate has its own database. Either way there is
        // no snapshot to protect.
        if (_ambientConnection.Transaction is { } transaction)
        {
            Take(transaction);
        }
    }

    /// <summary>
    /// Takes the write lock in <paramref name="transaction"/>, which must be on a SQLite Umbraco database.
    /// </summary>
    internal static void Take(DbTransaction transaction)
    {
        // A transaction that has already ended has no connection.
        if (transaction.Connection is not { } connection)
        {
            return;
        }

        using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = TakeWriteLockSql;
        command.ExecuteNonQuery();
    }

    // Asked of the configuration, not the connection: a real site hands over a wrapped connection.
    private bool UsesSqlite()
    {
        try
        {
            var (_, providerName) = DatabaseConnectionInfo.Resolve(_connectionStrings, _configuration);

            return AutomateDatabaseTarget.IsSqlite(providerName);
        }
        catch (InvalidOperationException)
        {
            // No connection string configured yet, so there is nothing to lock. The real error surfaces
            // from the DbContext factory rather than from here.
            return false;
        }
    }
}
