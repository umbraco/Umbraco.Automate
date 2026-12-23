using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using NPoco;
using Umbraco.Automate.Core.Migrations;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Execution.ControlFlow;
using Umbraco.Automate.Core.Persistence.Scoping;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Persistence;
using Umbraco.Automate.Persistence.Workflows;
using Umbraco.Automate.Tests.Common.Fixtures;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Scoping;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// Integration tests for <see cref="EFCoreWorkflowPersistenceProvider"/> against in-memory
/// SQLite. Cover the normalized pointer schema (pointers persisted as their own rows, delta
/// writes), full field round-trip fidelity through the JSON sub-field columns, and the lazy
/// upgrade of legacy (SchemaVersion 0) whole-instance blobs.
/// </summary>
public class WorkflowPersistenceProviderTests : IDisposable
{
    // Must match EFCoreWorkflowPersistenceProvider.JsonSettings so the legacy-blob test writes
    // a row the provider's legacy decoder can read.
    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        TypeNameHandling = TypeNameHandling.All,
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
        DateParseHandling = DateParseHandling.None,
    };

    private readonly EfCoreTestFixture _fixture;
    private readonly EFCoreWorkflowPersistenceProvider _provider;
    private readonly RunFinalizer _finalizer;

    public WorkflowPersistenceProviderTests()
    {
        _fixture = new EfCoreTestFixture();
        var dbContextFactory = new TestDbContextFactory(_fixture.CreateContext);

        var meterFactory = new Mock<IMeterFactory>();
        meterFactory.Setup(f => f.Create(It.IsAny<MeterOptions>())).Returns(new Meter("test"));
        var metrics = new AutomateMetrics(meterFactory.Object);

        var hydrationCache = new StepOutputHydrationCache(Mock.Of<IAutomationRunRepository>());
        var collectionCache = new ForEachCollectionCache(
            new BindingEvaluator(new BindingFilterCollection(Array.Empty<IBindingFilter>)),
            hydrationCache);

        _finalizer = new RunFinalizer(
            Mock.Of<IAutomationRunRepository>(),
            hydrationCache,
            Mock.Of<ICoreScopeProvider>(),
            Mock.Of<IEventMessagesFactory>(),
            metrics,
            collectionCache,
            NullLogger<RunFinalizer>.Instance);

        _provider = new EFCoreWorkflowPersistenceProvider(
            dbContextFactory, _finalizer, NullLogger<EFCoreWorkflowPersistenceProvider>.Instance);
    }

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task RoundTrip_PreservesInstanceAndAllPointerFields()
    {
        var containerStepId = Guid.NewGuid();
        var start = new DateTime(2026, 7, 7, 10, 0, 0, DateTimeKind.Utc);

        var workflow = NewWorkflow();
        var pointer = new ExecutionPointer
        {
            Id = "ptr-1",
            StepId = 3,
            Active = true,
            SleepUntil = start.AddMinutes(1),
            StartTime = start,
            EndTime = start.AddMinutes(2),
            RetryCount = 2,
            PredecessorId = "pred-1",
            EventName = "myEvent",
            EventKey = "myKey",
            EventPublished = true,
            EventData = "event-payload",
            StepName = "Step Three",
            Status = PointerStatus.Running,
            PersistenceData = new IteratorPersistenceData { ChildrenActive = true, Index = 4 },
            ContextItem = new ForEachIterationContext(null, 5, containerStepId),
            Outcome = "outcome-value",
            Children = ["child-a", "child-b"],
            Scope = ["scope-1", "scope-2"],
        };
        pointer.ExtensionAttributes["attr-key"] = "attr-value";
        workflow.ExecutionPointers.Add(pointer);

        await _provider.CreateNewWorkflow(workflow, CancellationToken.None);
        var reloaded = await _provider.GetWorkflowInstance(workflow.Id, CancellationToken.None);

        reloaded.WorkflowDefinitionId.ShouldBe("test-def");
        reloaded.Version.ShouldBe(7);
        reloaded.Status.ShouldBe(WorkflowStatus.Runnable);
        reloaded.Description.ShouldBe("a description");
        reloaded.Reference.ShouldBe("a-reference");
        reloaded.NextExecution.ShouldBe(9999L);
        reloaded.ExecutionPointers.Count.ShouldBe(1);

        var rp = reloaded.ExecutionPointers.Single();
        rp.Id.ShouldBe("ptr-1");
        rp.StepId.ShouldBe(3);
        rp.Active.ShouldBeTrue();
        rp.SleepUntil.ShouldBe(start.AddMinutes(1));
        rp.StartTime.ShouldBe(start);
        rp.EndTime.ShouldBe(start.AddMinutes(2));
        rp.RetryCount.ShouldBe(2);
        rp.PredecessorId.ShouldBe("pred-1");
        rp.EventName.ShouldBe("myEvent");
        rp.EventKey.ShouldBe("myKey");
        rp.EventPublished.ShouldBeTrue();
        rp.EventData.ShouldBe("event-payload");
        rp.StepName.ShouldBe("Step Three");
        rp.Status.ShouldBe(PointerStatus.Running);
        rp.Outcome.ShouldBe("outcome-value");
        rp.Children.ShouldBe(new[] { "child-a", "child-b" });
        rp.Scope.ShouldBe(new[] { "scope-1", "scope-2" });

        // Polymorphic sub-fields survive the JSON round-trip with their concrete types.
        rp.PersistenceData.ShouldBeOfType<IteratorPersistenceData>().Index.ShouldBe(4);
        rp.ContextItem.ShouldBe(new ForEachIterationContext(null, 5, containerStepId));
        rp.ExtensionAttributes["attr-key"].ShouldBe("attr-value");
    }

    // Inline trigger and step outputs must come back exactly as they went in. If Newtonsoft
    // parses ISO-looking strings into DateTime, a date with a UTC offset becomes server local
    // time and loses its offset, so bindings inside steps disagree with the trigger edge (#559).
    [Theory]
    [InlineData("2026-11-04T10:00:00+05:00")]
    [InlineData("2026-11-04T10:00:00-03:30")]
    [InlineData("2026-11-04T10:00:00Z")]
    [InlineData("2026-11-04T10:00:00")]
    public async Task RoundTrip_KeepsDateStringsInWorkflowDataAsWritten(string raw)
    {
        var stepId = Guid.NewGuid();
        var workflow = NewWorkflow();
        workflow.Data = new AutomationWorkflowData
        {
            RunId = Guid.NewGuid(),
            TriggerOutput = new Dictionary<string, object?> { ["date"] = raw },
            StepOutputs = { [stepId] = new Dictionary<string, object?> { ["date"] = raw } },
        };

        await _provider.CreateNewWorkflow(workflow, CancellationToken.None);
        var loaded = (AutomationWorkflowData)(await _provider.GetWorkflowInstance(workflow.Id, CancellationToken.None)).Data;

        loaded.TriggerOutput["date"].ShouldBe(raw);
        loaded.StepOutputs[stepId]["date"].ShouldBe(raw);
    }

    [Fact]
    public async Task RoundTrip_KeepsThatAStepsWorkIsDoneAndTheErrorOfItsConnectionsFilter()
    {
        // FinishedUtc is compared with a step run's completion time, so it has to come back exactly.
        var finishedUtc = new DateTime(2026, 7, 7, 10, 0, 0, DateTimeKind.Utc).AddTicks(1234567);
        var workflow = NewWorkflow();
        var pointer = new ExecutionPointer
        {
            Id = "ptr-1",
            StartTime = finishedUtc.AddTicks(-1),
            PersistenceData = new FinishedStepPersistenceData { Outcome = "2026-07-07T10:00:00", FinishedUtc = finishedUtc },
        };
        pointer.ExtensionAttributes[ConnectionFilterErrorMiddleware.ErrorAttribute] = "filter failed";
        workflow.ExecutionPointers.Add(pointer);

        await _provider.CreateNewWorkflow(workflow, CancellationToken.None);
        var reloaded = (await _provider.GetWorkflowInstance(workflow.Id, CancellationToken.None)).ExecutionPointers.Single();

        var finished = reloaded.PersistenceData.ShouldBeOfType<FinishedStepPersistenceData>();
        finished.Outcome.ShouldBe("2026-07-07T10:00:00");
        finished.FinishedUtc.ShouldBe(finishedUtc);
        reloaded.StartTime.ShouldBe(finishedUtc.AddTicks(-1));
        ConnectionFilterErrorMiddleware.GetError(reloaded).ShouldBe("filter failed");
    }

    [Fact]
    public async Task CreateNewWorkflow_NormalizesPointersIntoTable_WithSchemaVersion1()
    {
        var workflow = NewWorkflow();
        workflow.ExecutionPointers.Add(new ExecutionPointer
        {
            Id = "ptr-1",
            ContextItem = new ForEachIterationContext(null, 0, Guid.NewGuid()),
        });
        workflow.ExecutionPointers.Add(new ExecutionPointer { Id = "ptr-2" });

        await _provider.CreateNewWorkflow(workflow, CancellationToken.None);

        await using var db = _fixture.CreateContext();
        var entity = db.WorkflowInstances.Single(e => e.Id == workflow.Id);
        var pointerRows = db.WorkflowExecutionPointers.Count(p => p.WorkflowInstanceId == workflow.Id);

        entity.SchemaVersion.ShouldBe(1);
        pointerRows.ShouldBe(2);
        // Pointers are normalized out of the instance Data column.
        entity.Data.ShouldNotContain("ForEachIterationContext");
        entity.Data.ShouldNotContain("ptr-1");
    }

    [Fact]
    public async Task PersistWorkflow_WritesDelta_AddsNewAndUpdatesExistingPointers()
    {
        var workflow = NewWorkflow();
        workflow.ExecutionPointers.Add(new ExecutionPointer { Id = "ptr-1", Active = true, StepId = 0 });
        await _provider.CreateNewWorkflow(workflow, CancellationToken.None);

        // Mutate the first pointer and add a second, then persist.
        var end = new DateTime(2026, 7, 7, 11, 0, 0, DateTimeKind.Utc);
        workflow.ExecutionPointers.Single(p => p.Id == "ptr-1").Active = false;
        workflow.ExecutionPointers.Single(p => p.Id == "ptr-1").EndTime = end;
        workflow.ExecutionPointers.Add(new ExecutionPointer { Id = "ptr-2", Active = true, StepId = 1 });
        await _provider.PersistWorkflow(workflow, CancellationToken.None);

        var reloaded = await _provider.GetWorkflowInstance(workflow.Id, CancellationToken.None);
        reloaded.ExecutionPointers.Count.ShouldBe(2);

        var first = reloaded.ExecutionPointers.Single(p => p.Id == "ptr-1");
        first.Active.ShouldBeFalse();
        first.EndTime.ShouldBe(end);
        reloaded.ExecutionPointers.Single(p => p.Id == "ptr-2").Active.ShouldBeTrue();
    }

    [Fact]
    public async Task WorkflowExecutionPointers_UniqueIndex_RejectsDuplicatePointerIdForSameInstance()
    {
        var workflow = NewWorkflow();
        await _provider.CreateNewWorkflow(workflow, CancellationToken.None);

        await using var db = _fixture.CreateContext();
        db.WorkflowExecutionPointers.Add(new WorkflowExecutionPointerEntity
        {
            WorkflowInstanceId = workflow.Id,
            PointerId = "dup-ptr",
        });
        await db.SaveChangesAsync();

        db.WorkflowExecutionPointers.Add(new WorkflowExecutionPointerEntity
        {
            WorkflowInstanceId = workflow.Id,
            PointerId = "dup-ptr",
        });

        await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task PersistWorkflow_ConcurrentPointerCollision_DiscardsLoserInsteadOfThrowing()
    {
        var workflow = NewWorkflow();
        await _provider.CreateNewWorkflow(workflow, CancellationToken.None);
        workflow.ExecutionPointers.Add(new ExecutionPointer { Id = "race-ptr", StepId = 1 });

        // Deterministically reproduce the race window the unique index (and this catch) guards:
        // between the provider's own LoadTrackedAsync (which finds no "race-ptr" pointer yet)
        // and its SaveChangesAsync actually issuing the INSERT, a *different* writer commits a
        // pointer row with the same (WorkflowInstanceId, PointerId) first. EF Core's
        // DbContext.SavingChanges event fires synchronously right before that INSERT is
        // executed, so it's used here (test-side only) to inject the other writer's commit into
        // that exact gap - true OS-thread concurrency over an in-memory SQLite database isn't
        // reliably interleaved by Task.WhenAll, since both the query and the write complete
        // near-instantly with no real I/O wait to yield on.
        var racingFactory = new HookingDbContextFactory(_fixture.CreateContext, () =>
        {
            using var other = _fixture.CreateContext();
            other.WorkflowExecutionPointers.Add(new WorkflowExecutionPointerEntity
            {
                WorkflowInstanceId = workflow.Id,
                PointerId = "race-ptr",
                StepId = 99,
            });
            other.SaveChanges();
        });
        var racingProvider = new EFCoreWorkflowPersistenceProvider(
            racingFactory, _finalizer, NullLogger<EFCoreWorkflowPersistenceProvider>.Instance);

        // The provider must not surface the other writer's DbUpdateException to its caller.
        await Should.NotThrowAsync(() => racingProvider.PersistWorkflow(workflow, CancellationToken.None));

        // The unique index prevents a duplicate row from ever landing: the other writer's row
        // survives, and this call's insert was silently discarded rather than retried or thrown.
        await using var verify = _fixture.CreateContext();
        var rows = verify.WorkflowExecutionPointers
            .Where(p => p.WorkflowInstanceId == workflow.Id && p.PointerId == "race-ptr")
            .ToList();
        rows.Count.ShouldBe(1);
        rows.Single().StepId.ShouldBe(99);
    }

    // Wraps context creation so a one-shot callback fires on DbContext.SavingChanges - the
    // synchronous event EF Core raises immediately before a save's DB commands execute -
    // letting a test inject another writer's commit into the exact load-then-save gap the
    // provider's DbUpdateException catch defends against.
    private sealed class HookingDbContextFactory : IDetachedDbContextFactory<UmbracoAutomateDbContext>
    {
        private readonly Func<UmbracoAutomateDbContext> _inner;
        private readonly Action _onSavingChanges;

        public HookingDbContextFactory(Func<UmbracoAutomateDbContext> inner, Action onSavingChanges)
        {
            _inner = inner;
            _onSavingChanges = onSavingChanges;
        }

        public UmbracoAutomateDbContext CreateDbContext()
        {
            var context = _inner();
            context.SavingChanges += (_, _) => _onSavingChanges();
            return context;
        }
    }

    [Fact]
    public async Task LegacyBlob_IsReadViaFallback_ThenUpgradedOnNextPersist()
    {
        // Seed a legacy (SchemaVersion 0) row: the whole WorkflowInstance serialized into Data,
        // pointers inlined, no pointer-table rows.
        var legacy = NewWorkflow();
        legacy.ExecutionPointers.Add(new ExecutionPointer
        {
            Id = "legacy-ptr",
            StepId = 2,
            Active = true,
            ContextItem = new ForEachIterationContext(null, 1, Guid.NewGuid()),
        });

        await using (var seed = _fixture.CreateContext())
        {
            seed.WorkflowInstances.Add(new WorkflowInstanceEntity
            {
                Id = legacy.Id,
                WorkflowDefinitionId = legacy.WorkflowDefinitionId,
                Version = legacy.Version,
                Status = (int)legacy.Status,
                Description = legacy.Description,
                Reference = legacy.Reference,
                CreateTime = legacy.CreateTime,
                NextExecution = legacy.NextExecution,
                SchemaVersion = 0,
                Data = JsonConvert.SerializeObject(legacy, JsonSettings),
            });
            await seed.SaveChangesAsync();
        }

        // Read via the legacy fallback.
        var read = await _provider.GetWorkflowInstance(legacy.Id, CancellationToken.None);
        read.WorkflowDefinitionId.ShouldBe("test-def");
        read.ExecutionPointers.Count.ShouldBe(1);
        read.ExecutionPointers.Single().Id.ShouldBe("legacy-ptr");

        // Persisting rewrites it in the normalized format.
        await _provider.PersistWorkflow(read, CancellationToken.None);

        await using var db = _fixture.CreateContext();
        var entity = db.WorkflowInstances.Single(e => e.Id == legacy.Id);
        entity.SchemaVersion.ShouldBe(1);
        db.WorkflowExecutionPointers.Count(p => p.WorkflowInstanceId == legacy.Id).ShouldBe(1);
        entity.Data.ShouldNotContain("legacy-ptr");
    }

    private static Dictionary<string, object?> StoredWebhookOutput() => new()
    {
        ["method"] = "POST",
        ["body"] = "{\"token\":\"t\"}",
        ["headers"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Cookie"] = "session=abc",
            ["Authorization"] = "Bearer abc",
            ["Proxy-Authorization"] = "Basic abc",
            ["X-Custom"] = "c",
        },
        ["query"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["a"] = "1" },
    };

    private WebhookHeaderCleaner.CleanResult CleanStoredWorkflowData()
    {
        using var connection = new SqliteConnection(_fixture.CreateContext().Database.GetConnectionString());
        connection.Open();
        using var database = new Database(connection, DatabaseType.SQLite);
        return new WebhookHeaderCleaner(database, NullLogger.Instance)
            .Clean(runTableExists: false, outboxTableExists: false, workflowInstanceTableExists: true);
    }

    private static void AssertWebhookOutputCleaned(AutomationWorkflowData loaded)
    {
        loaded.TriggerOutput["method"].ShouldBe("POST");
        loaded.TriggerOutput["body"].ShouldBe("{\"token\":\"t\"}");
        var headers = loaded.TriggerOutput["headers"].ShouldBeAssignableTo<IDictionary<string, object?>>()!;
        headers.Keys.ShouldBe(["X-Custom"]);
        headers["X-Custom"].ShouldBe("c");
        loaded.TriggerOutput["query"].ShouldBeAssignableTo<IDictionary<string, object?>>()!["a"].ShouldBe("1");
    }

    [Fact]
    public async Task Migration_removes_credential_headers_from_stored_workflow_data_and_it_still_loads()
    {
        var runId = Guid.NewGuid();
        var workflow = NewWorkflow();
        workflow.Data = new AutomationWorkflowData { RunId = runId, TriggerOutput = StoredWebhookOutput() };
        await _provider.CreateNewWorkflow(workflow, CancellationToken.None);

        var result = CleanStoredWorkflowData();

        result.WorkflowInstances.ShouldBe(1);
        var loaded = (AutomationWorkflowData)(await _provider.GetWorkflowInstance(workflow.Id, CancellationToken.None)).Data;
        loaded.RunId.ShouldBe(runId);
        AssertWebhookOutputCleaned(loaded);
    }

    [Fact]
    public async Task Migration_removes_credential_headers_from_legacy_workflow_blobs_and_they_still_load()
    {
        var workflow = NewWorkflow();
        workflow.Data = new AutomationWorkflowData { RunId = Guid.NewGuid(), TriggerOutput = StoredWebhookOutput() };
        workflow.ExecutionPointers.Add(new ExecutionPointer { Id = "legacy-ptr", StepId = 2, Active = true });

        await using (var seed = _fixture.CreateContext())
        {
            seed.WorkflowInstances.Add(new WorkflowInstanceEntity
            {
                Id = workflow.Id,
                WorkflowDefinitionId = workflow.WorkflowDefinitionId,
                Version = workflow.Version,
                Status = (int)workflow.Status,
                CreateTime = workflow.CreateTime,
                SchemaVersion = 0,
                Data = JsonConvert.SerializeObject(workflow, JsonSettings),
            });
            await seed.SaveChangesAsync();
        }

        CleanStoredWorkflowData().WorkflowInstances.ShouldBe(1);

        var read = await _provider.GetWorkflowInstance(workflow.Id, CancellationToken.None);
        read.ExecutionPointers.Single().Id.ShouldBe("legacy-ptr");
        AssertWebhookOutputCleaned((AutomationWorkflowData)read.Data);
    }

    [Fact]
    public async Task Migration_leaves_workflow_data_with_a_trigger_marker_alone()
    {
        var workflow = NewWorkflow();
        workflow.Data = new AutomationWorkflowData { RunId = Guid.NewGuid(), TriggerOutput = new() { ["headers"] = "not-a-headers-object" } };
        await _provider.CreateNewWorkflow(workflow, CancellationToken.None);

        CleanStoredWorkflowData().WorkflowInstances.ShouldBe(0);
    }

    // WorkflowCore's poller passes local time. The July date makes a missing conversion show up on a
    // machine that observes summer time; on a UTC build agent this passes either way.
    [Theory]
    [InlineData(-30, false)]
    [InlineData(30, true)]
    public async Task GetRunnableInstances_WithALocalTime_ComparesInUtc(int minutesFromDue, bool isDue)
    {
        var due = new DateTime(2026, 7, 7, 10, 0, 0, DateTimeKind.Utc);
        var workflow = NewWorkflow();
        workflow.NextExecution = due.Ticks;
        await _provider.CreateNewWorkflow(workflow, CancellationToken.None);

        var runnable = await _provider.GetRunnableInstances(due.AddMinutes(minutesFromDue).ToLocalTime(), CancellationToken.None);

        runnable.Contains(workflow.Id).ShouldBe(isDue);
    }

    [Theory]
    [InlineData(-30, false)]
    [InlineData(30, true)]
    public async Task GetRunnableEvents_WithALocalTime_ComparesInUtc(int minutesFromDue, bool isDue)
    {
        var due = new DateTime(2026, 7, 7, 10, 0, 0, DateTimeKind.Utc);
        var id = await _provider.CreateEvent(
            new Event { EventName = "myEvent", EventKey = "myKey", EventTime = due }, CancellationToken.None);

        var runnable = await _provider.GetRunnableEvents(due.AddMinutes(minutesFromDue).ToLocalTime(), CancellationToken.None);

        runnable.Contains(id).ShouldBe(isDue);
    }

    [Fact]
    public async Task ScheduleCommand_RepeatedFutureCommand_KeepsOneRow()
    {
        var command = NewCommand(DateTime.UtcNow.AddHours(1));

        await _provider.ScheduleCommand(command);
        await _provider.ScheduleCommand(command);

        CountScheduledCommands().ShouldBe(1);
    }

    [Fact]
    public async Task ScheduleCommand_LaterThanAPendingOne_IsSkipped()
    {
        await _provider.ScheduleCommand(NewCommand(DateTime.UtcNow.AddHours(1)));

        await _provider.ScheduleCommand(NewCommand(DateTime.UtcNow.AddHours(2)));

        CountScheduledCommands().ShouldBe(1);
    }

    // A due row is queued before it is deleted, so it can't stand in for a later wake-up.
    [Fact]
    public async Task ScheduleCommand_WhenTheExistingRowIsAlreadyDue_AddsTheFutureOne()
    {
        await _provider.ScheduleCommand(NewCommand(DateTime.UtcNow.AddMinutes(-1)));

        await _provider.ScheduleCommand(NewCommand(DateTime.UtcNow.AddHours(1)));

        CountScheduledCommands().ShouldBe(2);
    }

    [Fact]
    public async Task ScheduleCommand_EarlierThanAPendingOne_IsAdded()
    {
        await _provider.ScheduleCommand(NewCommand(DateTime.UtcNow.AddHours(2)));

        await _provider.ScheduleCommand(NewCommand(DateTime.UtcNow.AddHours(1)));

        CountScheduledCommands().ShouldBe(2);
    }

    [Theory]
    [InlineData(ScheduledCommand.ProcessWorkflow, "other-item")]
    [InlineData(ScheduledCommand.ProcessEvent, "item")]
    public async Task ScheduleCommand_ForAnotherItemOrCommand_IsAdded(string commandName, string data)
    {
        var executeTime = DateTime.UtcNow.AddHours(1);
        await _provider.ScheduleCommand(NewCommand(executeTime));

        await _provider.ScheduleCommand(new ScheduledCommand
        {
            CommandName = commandName,
            Data = data,
            ExecuteTime = executeTime.Ticks,
        });

        CountScheduledCommands().ShouldBe(2);
    }

    private static ScheduledCommand NewCommand(DateTime executeTimeUtc) => new()
    {
        CommandName = ScheduledCommand.ProcessWorkflow,
        Data = "item",
        ExecuteTime = executeTimeUtc.Ticks,
    };

    private int CountScheduledCommands()
    {
        using var db = _fixture.CreateContext();
        return db.ScheduledCommands.Count();
    }

    private static WorkflowInstance NewWorkflow() => new()
    {
        Id = Guid.NewGuid().ToString(),
        WorkflowDefinitionId = "test-def",
        Version = 7,
        Status = WorkflowStatus.Runnable,
        Description = "a description",
        Reference = "a-reference",
        CreateTime = new DateTime(2026, 7, 7, 9, 0, 0, DateTimeKind.Utc),
        NextExecution = 9999L,
        Data = new Dictionary<string, object> { ["foo"] = "bar" },
        ExecutionPointers = new ExecutionPointerCollection(4),
    };
}
