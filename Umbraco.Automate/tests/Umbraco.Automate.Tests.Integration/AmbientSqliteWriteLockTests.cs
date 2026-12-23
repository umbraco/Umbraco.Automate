using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using StackExchange.Profiling;
using StackExchange.Profiling.Data;
using Umbraco.Automate.Core.Persistence.Scoping;
using Umbraco.Automate.Extensions;
using Umbraco.Cms.Infrastructure.Scoping;

namespace Umbraco.Automate.Tests.Integration;

public sealed class AmbientSqliteWriteLockTests : IDisposable
{
    private readonly SharedSqliteDatabase _database = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Acquire_OnSqlite_KeepsOtherWritersOutUntilTheTransactionEnds(bool wrapLikeUmbraco)
    {
        using DbTransaction transaction = BeginDeferredTransaction(wrapLikeUmbraco);
        using DbConnection connection = transaction.Connection!;

        // The transaction on its own holds nothing, so a refusal below is down to Acquire.
        _database.TryCommitRivalChange().ShouldBeTrue();

        CreateSut(transaction).Acquire();

        _database.TryCommitRivalChange().ShouldBeFalse();
        transaction.Commit();
        _database.TryCommitRivalChange().ShouldBeTrue();
    }

    [Fact]
    public void Acquire_OnSqlServer_NeverTouchesTheAmbientTransaction()
    {
        // Reading Transaction is what opens the scope's transaction.
        var ambientConnection = new Mock<IAmbientAutomateConnection>();

        CreateSut(ambientConnection.Object, _database.Configuration(Cms.Core.Constants.ProviderNames.SQLServer))
            .Acquire();

        ambientConnection.VerifyGet(c => c.Transaction, Times.Never);
    }

    [Fact]
    public void Acquire_WithoutAConnectionString_DoesNothing()
    {
        var ambientConnection = new Mock<IAmbientAutomateConnection>();

        CreateSut(ambientConnection.Object, new ConfigurationBuilder().Build()).Acquire();

        ambientConnection.VerifyGet(c => c.Transaction, Times.Never);
    }

    [Fact]
    public void Acquire_WithoutAnAmbientTransaction_DoesNothing()
    {
        // No ambient scope, or Automate has its own database.
        CreateSut(transaction: null).Acquire();

        _database.TryCommitRivalChange().ShouldBeTrue();
    }

    [Fact]
    public void AcquireSqliteWriteLock_OnSqlServer_NeverOpensTheScopesTransaction()
    {
        // Reading Database is what opens it.
        var scope = new Mock<IScope>();
        scope.Setup(s => s.SqlContext.SqlSyntax.ProviderName).Returns(Cms.Core.Constants.ProviderNames.SQLServer);

        scope.Object.AcquireSqliteWriteLock();

        scope.VerifyGet(s => s.Database, Times.Never);
    }

    public void Dispose() => _database.Dispose();

    // Deferred, the way Umbraco's SQLite connections begin theirs. A wrapped one has the shape a real
    // ambient scope hands over: see AmbientTransactionParticipationTests.
    private DbTransaction BeginDeferredTransaction(bool wrapLikeUmbraco)
    {
        var sqliteConnection = new SqliteConnection(_database.ConnectionString);
        sqliteConnection.Open();

        SqliteTransaction transaction = sqliteConnection.BeginTransaction(deferred: true);

        if (!wrapLikeUmbraco)
        {
            return transaction;
        }

        var profiled = new ProfiledDbConnection(sqliteConnection, MiniProfiler.Current);

        return new ProfiledDbTransaction(transaction, profiled);
    }

    private AmbientSqliteWriteLock CreateSut(DbTransaction? transaction)
        => CreateSut(
            Mock.Of<IAmbientAutomateConnection>(c => c.Transaction == transaction),
            _database.Configuration());

    private static AmbientSqliteWriteLock CreateSut(
        IAmbientAutomateConnection ambientConnection,
        IConfiguration configuration)
        => new(ambientConnection, SharedSqliteDatabase.ConnectionStringOptions(), configuration);
}
