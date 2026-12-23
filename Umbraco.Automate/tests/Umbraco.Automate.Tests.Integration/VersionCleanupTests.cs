using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.BuiltIn;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Notifications.Channels;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Triggers.Webhooks;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Automate.Persistence.Automations;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Persistence.Versioning;
using Umbraco.Automate.Persistence.Workflows;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Tests.Common.Fixtures;
using Umbraco.Cms.Core.Events;
using WorkflowCore.Interface;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// The version cleanup on a real SQLite database: the real version service, automation adapter and run
/// service decide which versions of an automation can be deleted.
/// </summary>
public sealed class VersionCleanupTests : IDisposable
{
    private const string EntityType = "Automation";

    private readonly SharedSqliteDatabase _database = new();
    private readonly TestDbContextFactory _contexts;
    private readonly EFCoreAutomationRunRepository _runRepository;
    private readonly EFCoreAutomationRepository _automationRepository;
    private readonly AutomationSettingsProtector _settingsProtector;
    private readonly VersionCleanupPolicy _policy = new();
    private readonly EntityVersionService _versionService;
    private readonly Guid _automationId = Guid.NewGuid();

    public VersionCleanupTests()
    {
        _contexts = new TestDbContextFactory(_database.CreateContext);
        _runRepository = new EFCoreAutomationRunRepository(_contexts);

        var serializer = new EditableModelSerializer(
            Mock.Of<ISensitiveFieldProtector>(),
            new ConfigurationReferenceResolver(new ConfigurationBuilder().Build()));
        _settingsProtector = new AutomationSettingsProtector(
            serializer,
            new ActionCollection(() => []),
            new TriggerCollection(() => []),
            new WebhookAuthenticatorCollection(() => []),
            new NotificationChannelCollection(() => []));
        _automationRepository = new EFCoreAutomationRepository(
            _contexts, new AutomationFactory(serializer, _settingsProtector));

        var automationService = new Mock<IAutomationService>();
        automationService
            .Setup(s => s.GetPublishedVersionReferencesAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => _automationRepository.GetPublishedVersionReferencesAsync(ct));

        var runService = new AutomationRunService(
            _runRepository,
            Mock.Of<IRunDataSanitizer>(),
            Mock.Of<IWorkflowHost>(),
            Mock.Of<IEventAggregator>(),
            NullLogger<AutomationRunService>.Instance);

        _versionService = new EntityVersionService(
            new EFCoreEntityVersionRepository(_contexts),
            new VersionableEntityAdapterCollection(() =>
            [
                new AutomationVersionableEntityAdapter(
                    automationService.Object,
                    runService,
                    _settingsProtector,
                    NullLogger<AutomationVersionableEntityAdapter>.Instance),
            ]),
            Mock.Of<IOptionsMonitor<VersionCleanupPolicy>>(o => o.CurrentValue == _policy));
    }

    public void Dispose() => _database.Dispose();

    [Theory]
    [InlineData(AutomationRunStatus.Pending)]
    [InlineData(AutomationRunStatus.Running)]
    [InlineData(AutomationRunStatus.Suspended)]
    public async Task CleanupByAge_VersionOfAnUnfinishedRun_IsKept(AutomationRunStatus status)
    {
        await SeedVersionsAsync(1, 2);
        await SeedRunAsync(status, version: 1);

        await CleanUpByAgeAsync();

        (await VersionsAsync()).ShouldBe([1]);
    }

    [Theory]
    [InlineData(AutomationRunStatus.Pending)]
    [InlineData(AutomationRunStatus.Running)]
    [InlineData(AutomationRunStatus.Suspended)]
    public async Task CleanupByCount_VersionOfAnUnfinishedRun_IsKept(AutomationRunStatus status)
    {
        await SeedVersionsAsync(1, 2, 3);
        await SeedRunAsync(status, version: 1);

        await CleanUpByCountAsync();

        (await VersionsAsync()).ShouldBe([1, 3]);
    }

    [Theory]
    [InlineData(AutomationRunStatus.Completed)]
    [InlineData(AutomationRunStatus.Failed)]
    [InlineData(AutomationRunStatus.Cancelled)]
    [InlineData(AutomationRunStatus.Rejected)]
    public async Task Cleanup_AfterTheRunEnded_DeletesItsVersion(AutomationRunStatus endStatus)
    {
        await SeedVersionsAsync(1, 2);
        var run = await SeedRunAsync(AutomationRunStatus.Suspended, version: 1);
        await CleanUpByCountAsync();
        (await VersionsAsync()).ShouldBe([1, 2]);

        run.Status = endStatus;
        await _runRepository.SaveAsync(run);
        await CleanUpByCountAsync();

        (await VersionsAsync()).ShouldBe([2]);
    }

    [Fact]
    public async Task CleanupByAge_KeepsThePublishedVersionAndDeletesTheUnused()
    {
        await SeedVersionsAsync(1, 2, 3);
        await SeedPublishedAutomationAsync(publishedVersion: 2);

        await CleanUpByAgeAsync();

        (await VersionsAsync()).ShouldBe([2]);
    }

    [Fact]
    public async Task CleanupByCount_KeepsThePublishedVersionAndDeletesTheUnused()
    {
        await SeedVersionsAsync(1, 2, 3, 4);
        await SeedPublishedAutomationAsync(publishedVersion: 2);

        await CleanUpByCountAsync();

        (await VersionsAsync()).ShouldBe([2, 4]);
    }

    [Fact]
    public async Task Cleanup_WorkflowInstanceHasAnotherVersionThanTheRunRow_KeepsTheInstanceVersion()
    {
        await SeedVersionsAsync(1, 2, 3);
        await SeedRunAsync(AutomationRunStatus.Suspended, version: 1, instanceVersion: 2);

        await CleanUpByCountAsync();

        (await VersionsAsync()).ShouldBe([2, 3]);
    }

    [Fact]
    public async Task GetRunVersionReferences_RunWithoutAWorkflowInstance_UsesTheRunRowVersion()
    {
        await SeedRunAsync(AutomationRunStatus.Pending, version: 3);

        var references = await UnfinishedReferencesAsync();

        references.ShouldBe([(_automationId, 3)]);
    }

    [Fact]
    public async Task GetRunVersionReferences_ManyRunsOnOneVersion_ReturnsItOnce()
    {
        await SeedRunAsync(AutomationRunStatus.Pending, version: 1);
        await SeedRunAsync(AutomationRunStatus.Running, version: 1, instanceVersion: 1);
        await SeedRunAsync(AutomationRunStatus.Suspended, version: 1, instanceVersion: 1);

        var references = await UnfinishedReferencesAsync();

        references.ShouldBe([(_automationId, 1)]);
    }

    private Task<IReadOnlyCollection<(Guid AutomationId, int Version)>> UnfinishedReferencesAsync()
        => _runRepository.GetRunVersionReferencesByStatusAsync(AutomationRunService.UnfinishedStatuses);

    private Task CleanUpByAgeAsync()
    {
        _policy.RetentionDays = 30;
        _policy.MaxVersionsPerEntity = 0;
        return _versionService.CleanupVersionsAsync();
    }

    private Task CleanUpByCountAsync()
    {
        _policy.RetentionDays = 0;
        _policy.MaxVersionsPerEntity = 1;
        return _versionService.CleanupVersionsAsync();
    }

    // Old enough for every age-based cleanup.
    private async Task SeedVersionsAsync(params int[] versions)
    {
        await using var db = _database.CreateContext();
        db.EntityVersions.AddRange(versions.Select(version => new EntityVersionEntity
        {
            Id = Guid.NewGuid(),
            EntityId = _automationId,
            EntityType = EntityType,
            Version = version,
            Snapshot = "{}",
            DateCreated = DateTime.UtcNow.AddDays(-100),
        }));
        await db.SaveChangesAsync();
    }

    private async Task<int[]> VersionsAsync()
    {
        await using var db = _database.CreateContext();
        return db.EntityVersions
            .Where(v => v.EntityId == _automationId)
            .OrderBy(v => v.Version)
            .Select(v => v.Version)
            .ToArray();
    }

    private async Task SeedPublishedAutomationAsync(int publishedVersion)
    {
        var automation = new AutomationBuilder().WithId(_automationId).Build();
        await _automationRepository.SaveAsync(automation);

        await using var db = _database.CreateContext();
        var entity = await db.Automations.FindAsync(_automationId);
        entity!.PublishedVersion = publishedVersion;
        await db.SaveChangesAsync();
    }

    private async Task<AutomationRun> SeedRunAsync(
        AutomationRunStatus status, int version, int? instanceVersion = null)
    {
        var run = new AutomationRun
        {
            Id = Guid.NewGuid(),
            AutomationId = _automationId,
            AutomationVersion = version,
            WorkspaceId = Guid.NewGuid(),
            ServiceAccountKey = Guid.NewGuid(),
            Status = status,
            InitiatedBy = "test",
        };

        if (instanceVersion is { } engineVersion)
        {
            run.WorkflowInstanceId = Guid.NewGuid().ToString();

            await using var db = _database.CreateContext();
            db.WorkflowInstances.Add(new WorkflowInstanceEntity
            {
                Id = run.WorkflowInstanceId,
                WorkflowDefinitionId = $"automate-{_automationId}-v{engineVersion}",
                Version = engineVersion,
                Data = "{}",
            });
            await db.SaveChangesAsync();
        }

        return await _runRepository.SaveAsync(run);
    }
}

/// <summary>
/// The version on a run row can differ from the one the engine runs, so the run versions come from the
/// workflow instance.
/// </summary>
[Collection("WorkflowHost")]
public sealed class RunVersionReferenceTests : IAsyncLifetime
{
    private WorkflowEngineHost _host = null!;

    public async Task InitializeAsync()
        => _host = await WorkflowEngineHost.StartAsync(
            deps => [new RequestApprovalAction(deps)],
            configureServices: (services, contexts) =>
            {
                services.AddSingleton<IGreyList, NoGreyList>();
                WorkflowEngineHost.AddProductionEngineServices(services, contexts);
            });

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task RunStartedFromASnapshotSavedBeforeItsPublish_ReferencesTheVersionTheEngineRuns()
    {
        var approvalStep = new StepConfiguration
        {
            Id = Guid.NewGuid(),
            ActionAlias = RequestApprovalAction.ApprovalActionAlias,
            Name = "Approval",
            Alias = "approval",
            Settings = new Dictionary<string, object?> { ["prompt"] = "Please approve" },
        };
        var automation = new AutomationBuilder()
            .WithManualTrigger()
            .AddStep(approvalStep)
            .WithTriggerConnection(approvalStep.Id)
            .Build();

        // As the snapshot of version 2 reads: it was saved while version 1 was the published one.
        automation.Version = 2;
        automation.PublishedVersion = 1;

        await _host.Services.GetRequiredService<IAutomationExecutor>()
            .ExecuteAsync(automation, "system", null, null, CancellationToken.None);

        var references = await _host.RunRepository.GetRunVersionReferencesByStatusAsync(
            AutomationRunService.UnfinishedStatuses);

        references.ShouldBe([(automation.Id, 2)]);
    }
}
