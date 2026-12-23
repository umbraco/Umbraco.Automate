using Umbraco.Automate.Core.Persistence.Scoping;
using Umbraco.Cms.Core.Scoping;
using IScope = Umbraco.Cms.Infrastructure.Scoping.IScope;

namespace Umbraco.Automate.Extensions;

/// <summary>
/// Takes SQLite's write lock for a scope that calls CMS services.
/// </summary>
internal static class CoreScopeWriteLockExtensions
{
    /// <summary>
    /// Takes the write lock on the scope's own database, held until its transaction ends. Does nothing
    /// unless Umbraco runs on SQLite.
    /// </summary>
    /// <remarks>
    /// Call it as the first statement of a scope around CMS calls that read and then write.
    /// <see cref="IAmbientWriteLock"/> explains why. Use that one for Automate's own tables: it does
    /// nothing when they live in another database, and a CMS write needs the lock even then.
    /// </remarks>
    internal static void AcquireSqliteWriteLock(this ICoreScope coreScope)
    {
        // The provider is checked before the transaction: reading Database opens the scope's
        // transaction, which only SQLite needs this early.
        if (coreScope is not IScope scope || !AutomateDatabaseTarget.IsSqlite(scope.SqlContext.SqlSyntax.ProviderName))
        {
            return;
        }

        if (scope.Database.Transaction is { } transaction)
        {
            AmbientSqliteWriteLock.Take(transaction);
        }
    }
}
