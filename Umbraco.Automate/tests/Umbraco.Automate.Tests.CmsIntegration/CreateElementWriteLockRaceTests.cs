using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.BuiltIn;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;
using Umbraco.Cms.Tests.Common.Builders;
using Umbraco.Cms.Tests.Common.Testing;
using Umbraco.Cms.Tests.Integration.Testing;

namespace Umbraco.Automate.Tests.CmsIntegration;

/// <summary>
/// Forces the SQLite race Create Element's write lock exists for: another connection commits after the
/// step's scope has read and before it writes. Without the lock the write then fails with
/// <c>SQLITE_BUSY_SNAPSHOT</c>, however long it waits.
/// </summary>
/// <remarks>
/// Installs into a database file. The test base's own SQLite database is a shared-cache in-memory one,
/// which locks differently from a real site's. Automate has no database here, so this also covers a
/// site that keeps Automate's tables somewhere else.
/// </remarks>
[UmbracoTest(Database = UmbracoTestOptions.Database.None)]
public class CreateElementWriteLockRaceTests : UmbracoIntegrationTest
{
    private readonly string _databasePath =
        Path.Combine(Path.GetTempPath(), $"automate_create_element_{Guid.NewGuid():N}.sqlite");

    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = _databasePath,
        ForeignKeys = true,
        Pooling = false,
        DefaultTimeout = 1,
    }.ToString();

    private RivalWhileSaving Rival => GetRequiredService<RivalWhileSaving>();

    public CreateElementWriteLockRaceTests()
    {
        InMemoryConfiguration["ConnectionStrings:umbracoDbDSN"] = ConnectionString;
        InMemoryConfiguration["ConnectionStrings:umbracoDbDSN_ProviderName"] = Constants.ProviderNames.SQLLite;
    }

    [SetUp]
    public async Task InstallUmbracoAsync()
    {
        await GetRequiredService<IEventAggregator>().PublishAsync(new RuntimeUnattendedInstallNotification());
        GetRequiredService<IRuntimeState>().DetermineRuntimeLevel();

        Rival.CreateTable(ConnectionString);
    }

    [TearDown]
    public void DeleteDatabase()
    {
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            System.IO.File.Delete(_databasePath + suffix);
        }
    }

    // In a folder, because the CMS caches the other things it reads on a real site, but never a folder.
    [Test]
    public async Task Creating_an_element_in_a_folder_survives_a_rival_commit()
    {
        var elementType = ContentTypeBuilder.CreateSimpleElementType();
        (await GetRequiredService<IContentTypeService>().CreateAsync(elementType, Constants.Security.SuperUserKey))
            .Result.ShouldBe(ContentTypeOperationStatus.Success);
        var folder = (await GetRequiredService<IElementContainerService>().CreateAsync(
            null, "Folder", null, Constants.Security.SuperUserKey)).Result!;

        Rival.Arm(ConnectionString);
        var result = await ActivatorUtilities.CreateInstance<CreateElementAction>(Services)
            .ExecuteAsync(CreateContext(elementType, folder), CancellationToken.None);

        Rival.Tried.ShouldBeTrue("the rival never got to run, so nothing raced the step");
        Rival.Committed.ShouldBeFalse("the write lock should have kept the rival out");
        result.Status.ShouldBe(ActionResultStatus.Success);

        var elementKey = result.OutputData.ShouldBeOfType<CreateElementOutput>().ElementKey;
        GetRequiredService<IElementService>().GetById(elementKey)!.GetValue<string>("title").ShouldBe("From the step");
    }

    protected override void CustomTestSetup(IUmbracoBuilder builder)
    {
        builder.Services.AddSingleton<RivalWhileSaving>();
        builder.Services.AddSingleton<INotificationHandler<ElementSavingNotification>>(
            services => services.GetRequiredService<RivalWhileSaving>());
        builder.Services.AddSingleton(new ActionInfrastructure(Mock.Of<IEditableModelResolver>()));

        var authorizer = new Mock<IAutomationActionAuthorizer>();
        authorizer
            .Setup(a => a.AuthorizeElementParentAsync(
                It.IsAny<Guid?>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Success);
        builder.Services.AddSingleton(authorizer.Object);
    }

    private static ActionContext CreateContext(IContentType elementType, EntityContainer folder)
        => new()
        {
            AutomationId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            StepId = Guid.NewGuid(),
            ActionAlias = "umbracoAutomate.createElement",
            Settings = new CreateElementSettings
            {
                FolderKey = folder.Key.ToString(),
                ElementType = elementType.Key.ToString(),
                Name = "Snippet",
                PropertiesJson = """{"title":"From the step"}""",
            },
            ExecutionContext = new AutomationExecutionContext
            {
                ServiceAccountKey = Constants.Security.SuperUserKey,
                WorkspaceId = Guid.NewGuid(),
                WorkspaceName = "Test",
                AutomationId = Guid.NewGuid(),
                AutomationName = "Test",
                RunId = Guid.NewGuid(),
                InitiatorType = "test",
                AllowedConnections = [],
            },
        };

    /// <summary>
    /// Tries once to commit from a second connection while the CMS is saving the element, which is after
    /// it has read and before it writes.
    /// </summary>
    private sealed class RivalWhileSaving : INotificationHandler<ElementSavingNotification>
    {
        private string? _connectionString;

        public bool Tried { get; private set; }

        public bool Committed { get; private set; }

        public void CreateTable(string connectionString)
            => Execute(connectionString, "CREATE TABLE rivalProbe (counter INTEGER NOT NULL); INSERT INTO rivalProbe VALUES (0);");

        public void Arm(string connectionString) => _connectionString = connectionString;

        public void Handle(ElementSavingNotification notification)
        {
            if (Interlocked.Exchange(ref _connectionString, null) is not { } connectionString)
            {
                return;
            }

            Tried = true;
            try
            {
                // The value has to change: SQLite writes no page for a row updated to what it already holds.
                Execute(connectionString, "UPDATE rivalProbe SET counter = counter + 1;");
                Committed = true;
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode == 5)
            {
                // Locked out.
            }
        }

        private static void Execute(string connectionString, string sql)
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();

            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }
}
