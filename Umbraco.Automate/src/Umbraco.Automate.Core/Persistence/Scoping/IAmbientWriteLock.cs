namespace Umbraco.Automate.Core.Persistence.Scoping;

/// <summary>
/// Takes the database's write lock for the ambient scope before anything is read in it.
/// </summary>
/// <remarks>
/// <para>
/// SQLite fixes a transaction's view of the database at its first read. Once another connection has
/// committed after that read, the transaction can never write: it fails with
/// <c>SQLITE_BUSY_SNAPSHOT</c> however long it waits. Taking the write lock first means other writers
/// wait for this scope instead.
/// </para>
/// <para>
/// Call it as the first statement of a scope that reads and then writes. It cannot help when a caller
/// opened an outer scope and already read in it, because the view is fixed by then.
/// </para>
/// <para>
/// This one is for Automate's own tables. A scope around CMS calls needs
/// <see cref="Umbraco.Automate.Extensions.CoreScopeWriteLockExtensions.AcquireSqliteWriteLock"/>, which
/// works even when Automate has its own database.
/// </para>
/// </remarks>
internal interface IAmbientWriteLock
{
    /// <summary>
    /// Takes the write lock, held until the ambient transaction ends. Does nothing unless Automate
    /// shares a SQLite Umbraco database and there is an ambient scope.
    /// </summary>
    void Acquire();
}
