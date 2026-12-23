using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Notifications.Channels;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.Webhooks;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Automate.Persistence;
using Umbraco.Automate.Persistence.Automations;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common.Fixtures;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// The publish marker (<see cref="Automation.PublishedAfterMessageId"/> and
/// <see cref="Automation.PublishMarkerSetUtc"/>) is written only by
/// <see cref="EFCoreAutomationRepository.SaveMetadataAsync"/>, and never travels outside the database.
/// </summary>
public class AutomationPublishMarkerPersistenceTests : IDisposable
{
    private const long Marker = 987654321;

    private static readonly DateTime MarkerSetUtc = new(2026, 5, 18, 9, 30, 0, DateTimeKind.Utc);

    private readonly EfCoreTestFixture _fixture = new();
    private readonly AutomationSettingsProtector _settingsProtector;
    private readonly EFCoreAutomationRepository _repository;

    public AutomationPublishMarkerPersistenceTests()
    {
        var serializer = new EditableModelSerializer(
            Mock.Of<ISensitiveFieldProtector>(p => p.IsProtected(It.IsAny<string>()) == false),
            new ConfigurationReferenceResolver(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()));
        _settingsProtector = new AutomationSettingsProtector(
            serializer,
            new ActionCollection(Array.Empty<IAction>),
            new TriggerCollection(Array.Empty<ITrigger>),
            new WebhookAuthenticatorCollection(Array.Empty<IWebhookAuthenticator>),
            new NotificationChannelCollection(Array.Empty<INotificationChannel>));
        _repository = new EFCoreAutomationRepository(
            new TestDbContextFactory(_fixture.CreateContext),
            new AutomationFactory(serializer, _settingsProtector));
    }

    [Fact]
    public async Task SaveMetadataAsync_Marker_IsReadBackByGetAsync()
    {
        Automation automation = await SaveWithMarkerAsync();

        Automation? read = await _repository.GetAsync(automation.Id);

        read!.PublishedAfterMessageId.ShouldBe(Marker);
    }

    [Fact]
    public async Task SaveMetadataAsync_MarkerSetTime_IsReadBackAsUtc()
    {
        Automation automation = await SaveWithMarkerAsync();

        Automation? read = await _repository.GetAsync(automation.Id);

        read!.PublishMarkerSetUtc.ShouldBe(MarkerSetUtc);
        read.PublishMarkerSetUtc!.Value.Kind.ShouldBe(DateTimeKind.Utc);
    }

    [Fact]
    public async Task SaveMetadataAsync_Marker_IsReadBackByGetAllAsync()
    {
        await SaveWithMarkerAsync();

        IEnumerable<Automation> read = await _repository.GetAllAsync();

        read.Single().PublishedAfterMessageId.ShouldBe(Marker);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5L)]
    public async Task SaveAsync_ExistingAutomation_KeepsTheStoredMarker(long? passedMarker)
    {
        Automation automation = await SaveWithMarkerAsync();
        automation.PublishedAfterMessageId = passedMarker;
        automation.PublishMarkerSetUtc = passedMarker is null ? null : MarkerSetUtc.AddDays(1);

        await _repository.SaveAsync(automation);

        Automation read = (await _repository.GetAsync(automation.Id))!;
        read.PublishedAfterMessageId.ShouldBe(Marker);
        read.PublishMarkerSetUtc.ShouldBe(MarkerSetUtc);
    }

    [Fact]
    public async Task SaveAsync_NewAutomationWithMarker_StoresNone()
    {
        Automation automation = new AutomationBuilder().Build();
        automation.PublishedAfterMessageId = Marker;
        automation.PublishMarkerSetUtc = MarkerSetUtc;

        await _repository.SaveAsync(automation);

        Automation read = (await _repository.GetAsync(automation.Id))!;
        read.PublishedAfterMessageId.ShouldBeNull();
        read.PublishMarkerSetUtc.ShouldBeNull();
    }

    [Fact]
    public void VersionSnapshot_DoesNotContainTheMarker()
    {
        Automation automation = new AutomationBuilder().Build();
        automation.PublishedAfterMessageId = Marker;
        automation.PublishMarkerSetUtc = MarkerSetUtc;
        IVersionableEntityAdapter adapter = new AutomationVersionableEntityAdapter(
            Mock.Of<IAutomationService>(),
            Mock.Of<IAutomationRunService>(),
            _settingsProtector,
            NullLogger<AutomationVersionableEntityAdapter>.Instance);

        string snapshot = adapter.CreateSnapshot(automation);

        snapshot.ShouldNotContain(Marker.ToString());
        snapshot.ShouldNotContain("publishMarkerSetUtc", Case.Insensitive);
    }

    [Fact]
    public async Task Migrations_AppliedOverExistingAutomationRow_KeepItWithNoMarker()
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"automate_marker_{Guid.NewGuid():N}.sqlite.db");
        string connectionString = $"Data Source={databasePath};Pooling=false";
        try
        {
            var automationId = Guid.NewGuid();
            await using (UmbracoAutomateDbContext before = CreateFileDbContext(connectionString))
            {
                // The database as it was before this change: everything up to AddStepRunIteration.
                await before.GetService<IMigrator>()
                    .MigrateAsync("UmbracoAutomate_AddStepRunIteration");

                // SQLite stores Guids as upper-case text, so write them that way for EF to find the row.
                await before.Database.ExecuteSqlRawAsync(
                    "INSERT INTO umbracoAutomateAutomation (Id, Alias, Name, Status, WorkspaceId, Version, DateCreated, DateModified) " +
                    $"VALUES ('{automationId.ToString().ToUpperInvariant()}', 'existing', 'Existing', 0, " +
                    $"'{Guid.NewGuid().ToString().ToUpperInvariant()}', 1, '2026-01-01 00:00:00', '2026-01-01 00:00:00')");
            }

            await using (UmbracoAutomateDbContext after = CreateFileDbContext(connectionString))
            {
                await after.Database.MigrateAsync();

                AutomationEntity row = await after.Automations.SingleAsync(a => a.Id == automationId);
                row.Alias.ShouldBe("existing");
                row.PublishedAfterMessageId.ShouldBeNull();
                row.PublishMarkerSetUtc.ShouldBeNull();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    private async Task<Automation> SaveWithMarkerAsync()
    {
        Automation automation = new AutomationBuilder().Build();
        await _repository.SaveAsync(automation);

        automation.PublishedAfterMessageId = Marker;
        automation.PublishMarkerSetUtc = MarkerSetUtc;
        await _repository.SaveMetadataAsync(automation);
        return automation;
    }

    private static UmbracoAutomateDbContext CreateFileDbContext(string connectionString)
    {
        var optionsBuilder = new DbContextOptionsBuilder<UmbracoAutomateDbContext>();
        UmbracoAutomateDbContext.ConfigureProvider(
            optionsBuilder, connectionString, Umbraco.Cms.Core.Constants.ProviderNames.SQLLite);
        return new UmbracoAutomateDbContext(optionsBuilder.Options);
    }

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }
}
