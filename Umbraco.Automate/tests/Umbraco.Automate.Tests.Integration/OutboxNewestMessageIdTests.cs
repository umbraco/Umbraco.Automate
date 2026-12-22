using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Persistence;
using Umbraco.Automate.Persistence.Outbox;
using Umbraco.Automate.Tests.Common.Fixtures;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// <see cref="EFCoreOutboxStore.GetNewestMessageIdAsync"/> against a file-backed SQLite database made
/// by the real migrations, which is where the message numbering comes from.
/// </summary>
public class OutboxNewestMessageIdTests : IAsyncLifetime
{
    private readonly string _databasePath =
        Path.Combine(Path.GetTempPath(), $"automate_outbox_{Guid.NewGuid():N}.sqlite.db");

    private EFCoreOutboxStore _store = null!;

    public async Task InitializeAsync()
    {
        var optionsBuilder = new DbContextOptionsBuilder<UmbracoAutomateDbContext>();
        UmbracoAutomateDbContext.ConfigureProvider(
            optionsBuilder, $"Data Source={_databasePath};Pooling=false", Umbraco.Cms.Core.Constants.ProviderNames.SQLLite);
        Func<UmbracoAutomateDbContext> createContext = () => new UmbracoAutomateDbContext(optionsBuilder.Options);

        await using (UmbracoAutomateDbContext db = createContext())
        {
            await db.Database.MigrateAsync();
        }

        _store = new EFCoreOutboxStore(
            new TestDbContextFactory(createContext),
            Options.Create(new OutboxOptions()),
            NullLogger<EFCoreOutboxStore>.Instance);
    }

    [Fact]
    public async Task GetNewestMessageIdAsync_EmptyOutbox_ReturnsNull()
    {
        (await _store.GetNewestMessageIdAsync(CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task GetNewestMessageIdAsync_SeveralMessages_ReturnsTheLastOneWritten()
    {
        await InsertAsync();
        long? first = await _store.GetNewestMessageIdAsync(CancellationToken.None);
        await InsertAsync();

        long? newest = await _store.GetNewestMessageIdAsync(CancellationToken.None);

        newest.ShouldNotBeNull();
        newest.Value.ShouldBeGreaterThan(first!.Value);
    }

    [Fact]
    public async Task GetNewestMessageIdAsync_AfterCleanUpEmptiesTheOutbox_NumberingCarriesOn()
    {
        await InsertAsync();
        await InsertAsync();
        long before = (await _store.GetNewestMessageIdAsync(CancellationToken.None))!.Value;
        await _store.MarkCompletedAsync(before - 1, CancellationToken.None);
        await _store.MarkCompletedAsync(before, CancellationToken.None);
        await _store.CleanupCompletedAsync(TimeSpan.Zero, CancellationToken.None);
        (await _store.GetNewestMessageIdAsync(CancellationToken.None)).ShouldBeNull();

        await InsertAsync();

        (await _store.GetNewestMessageIdAsync(CancellationToken.None))!.Value.ShouldBeGreaterThan(before);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_databasePath);
        return Task.CompletedTask;
    }

    private Task InsertAsync()
        => _store.InsertAsync(
            new OutboxMessage { Topic = "test", Body = "{}", CreatedUtc = DateTime.UtcNow.AddMinutes(-1) },
            CancellationToken.None);
}
