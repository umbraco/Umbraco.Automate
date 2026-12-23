using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Notifications;
using Umbraco.Automate.Core.Notifications.Channels;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Persistence.Outbox;
using Umbraco.Automate.Persistence.Runs;
using Umbraco.Automate.Tests.Common;
using Umbraco.Automate.Tests.Common.Fixtures;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Sync;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// A run failed by startup recovery or the hourly clean-up gets one failure alert (#798). The lease
/// takeover, the third path, is covered in <see cref="EFCoreWorkflowLockTakeoverTests"/>.
/// </summary>
public class InterruptedRunAlertTests : IDisposable
{
    private readonly EfCoreTestFixture _fixture = new();
    private readonly Guid _automationId = Guid.NewGuid();

    public enum FailurePath
    {
        StartupRecovery,
        HourlyCleanup,
    }

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(FailurePath.StartupRecovery)]
    [InlineData(FailurePath.HourlyCleanup)]
    public async Task FailedRuns_EachQueueOneMessage(FailurePath path)
    {
        var first = await SeedRunAsync();
        var second = await SeedRunAsync();

        await FailRunsAsync(path);
        await FailRunsAsync(path);

        (await ReadQueuedRunIdsAsync()).ShouldBe([first, second], ignoreOrder: true);
    }

    [Theory]
    [InlineData(FailurePath.StartupRecovery)]
    [InlineData(FailurePath.HourlyCleanup)]
    public async Task MoreRunsThanOneBatch_EachQueueOneMessage(FailurePath path)
    {
        await using (var db = _fixture.CreateContext())
        {
            for (var i = 0; i < InterruptedRuns.BatchSize + 1; i++)
            {
                AddRun(db);
            }

            await db.SaveChangesAsync();
        }

        await FailRunsAsync(path);

        var queued = await ReadQueuedRunIdsAsync();
        queued.Count.ShouldBe(InterruptedRuns.BatchSize + 1);
        queued.ShouldBeUnique();
    }

    [Theory]
    [InlineData(FailurePath.StartupRecovery)]
    [InlineData(FailurePath.HourlyCleanup)]
    public async Task RunFinishedBeforeItCouldBeFailed_QueuesNothing(FailurePath path)
    {
        var finished = await SeedRunAsync();
        var interrupted = await SeedRunAsync();
        var interceptor = new BeforeFirstTransactionInterceptor(async () =>
        {
            await using var db = _fixture.CreateContext();
            await db.AutomationRuns.Where(r => r.Id == finished)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, (int)AutomationRunStatus.Completed));
        });

        await FailRunsAsync(path, interceptor);

        interceptor.Fired.ShouldBeTrue();
        (await ReadQueuedRunIdsAsync()).ShouldBe([interrupted]);
    }

    [Theory]
    [InlineData(FailurePath.StartupRecovery)]
    [InlineData(FailurePath.HourlyCleanup)]
    public async Task TwoServersFailingTheSameRun_QueueOneMessage(FailurePath path)
    {
        var runId = await SeedRunAsync();

        // The other server does it all after this one has read which runs to fail.
        var interceptor = new BeforeFirstTransactionInterceptor(() => FailRunsAsync(path));

        await FailRunsAsync(path, interceptor);

        interceptor.Fired.ShouldBeTrue();
        (await ReadQueuedRunIdsAsync()).ShouldBe([runId]);
    }

    [Theory]
    [InlineData(FailurePath.StartupRecovery)]
    [InlineData(FailurePath.HourlyCleanup)]
    public async Task MessageThatCannotBeStored_LeavesTheRunToBeFailedNextTime(FailurePath path)
    {
        var runId = await SeedRunAsync();

        await Should.ThrowAsync<DbUpdateException>(() => FailRunsAsync(path, new FailOutboxInsertInterceptor()));

        await using (var db = _fixture.CreateContext())
        {
            (await db.AutomationRuns.SingleAsync()).Status.ShouldBe((int)AutomationRunStatus.Running);
        }

        await FailRunsAsync(path);

        (await ReadQueuedRunIdsAsync()).ShouldBe([runId]);
    }

    [Fact]
    public async Task StartupRecoveryThatCannotStoreItsMessage_HasStillEndedTheInstance()
    {
        // Otherwise a node that joins before the runs are failed could still pick the instance up.
        var runId = await SeedRunAsync(WorkflowStatus.Runnable);

        await Should.ThrowAsync<DbUpdateException>(
            () => FailRunsAsync(FailurePath.StartupRecovery, new FailOutboxInsertInterceptor()));

        await using (var db = _fixture.CreateContext())
        {
            (await db.WorkflowInstances.SingleAsync()).Status.ShouldBe((int)WorkflowStatus.Terminated);
            (await db.AutomationRuns.SingleAsync()).Status.ShouldBe((int)AutomationRunStatus.Running);
        }

        await FailRunsAsync(FailurePath.StartupRecovery);

        (await ReadQueuedRunIdsAsync()).ShouldBe([runId]);
    }

    [Fact]
    public async Task StartupRecoveryOfMoreRunsThanOneBatch_EndsEveryInstanceBeforeFailingAnyRun()
    {
        await using (var db = _fixture.CreateContext())
        {
            for (var i = 0; i < InterruptedRuns.BatchSize + 1; i++)
            {
                AddRun(db, WorkflowStatus.Runnable);
            }

            await db.SaveChangesAsync();
        }

        int? stillRunnable = null;
        var interceptor = new BeforeFirstTransactionInterceptor(async () =>
        {
            await using var db = _fixture.CreateContext();
            stillRunnable = await db.WorkflowInstances.CountAsync(i => i.Status == (int)WorkflowStatus.Runnable);
        });

        await FailRunsAsync(FailurePath.StartupRecovery, interceptor);

        stillRunnable.ShouldBe(0);
        (await ReadQueuedRunIdsAsync()).Count.ShouldBe(InterruptedRuns.BatchSize + 1);
    }

    [Fact]
    public async Task MessageStoredBeforeTheOutboxRunsAndWhileItIsOverItsLimit_StillSendsOneAlert()
    {
        var runId = await SeedRunAsync();
        await using (var db = _fixture.CreateContext())
        {
            db.OutboxMessages.AddRange(Enumerable.Range(0, 3).Select(_ => new OutboxMessageEntity
            {
                Topic = "test.backlog",
                Body = "{}",
                CreatedUtc = DateTime.UtcNow,
            }));
            await db.SaveChangesAsync();
        }

        await FailRunsAsync(FailurePath.StartupRecovery);

        var alerts = await DeliverAsync(new OutboxOptions
        {
            MaxPendingMessages = 1,
            PollInterval = TimeSpan.FromMilliseconds(10),
        });

        var alert = alerts.ShouldHaveSingleItem();
        alert.Subject.ShouldBe("[Umbraco Automate] Nightly import — Failed");
        alert.HtmlBody.ShouldContain(runId.ToString());
    }

    /// <summary>Runs the outbox dispatcher until the message is handled, and returns the alerts sent.</summary>
    private async Task<IReadOnlyList<NotificationMessage>> DeliverAsync(OutboxOptions outboxOptions)
    {
        var alerts = new List<NotificationMessage>();
        var channel = new Mock<INotificationChannel>();
        channel.Setup(c => c.Alias).Returns("test.channel");
        channel
            .Setup(c => c.NotifyAsync(It.IsAny<NotificationMessage>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .Callback<NotificationMessage, object?, CancellationToken>((message, _, _) => alerts.Add(message))
            .Returns(Task.CompletedTask);

        var contexts = new TestDbContextFactory(_fixture.CreateContext);
        var runs = new AutomationRunService(
            new EFCoreAutomationRunRepository(contexts),
            Mock.Of<IRunDataSanitizer>(),
            Mock.Of<IWorkflowHost>(),
            Mock.Of<IEventAggregator>(),
            NullLogger<AutomationRunService>.Instance);
        var automation = new Automation
        {
            Id = _automationId,
            Alias = "nightlyImport",
            Name = "Nightly import",
            NotificationSettings = new AutomationNotificationSettings
            {
                Channels = [new ChannelConfiguration { ChannelAlias = "test.channel", IsEnabled = true, NotifyOn = NotifyOn.Failed }],
            },
        };
        var alertDispatcher = new RunCompletedNotificationDispatcher(
            new ChannelNotifier(
                new NotificationChannelCollection(() => [channel.Object]), NullLogger<ChannelNotifier>.Instance),
            Mock.Of<IAutomationService>(s =>
                s.GetAutomationAsync(_automationId, It.IsAny<CancellationToken>()) == Task.FromResult<Automation?>(automation)),
            runs);

        var events = new Mock<IEventAggregator>();
        events
            .Setup(e => e.PublishAsync(It.IsAny<AutomationRunCompletedNotification>(), It.IsAny<CancellationToken>()))
            .Returns<AutomationRunCompletedNotification, CancellationToken>(alertDispatcher.HandleAsync);

        var eligibility = Mock.Of<IExecutionNodeEligibility>(e => e.CanExecuteWorkflows());
        var options = Options.Create(outboxOptions);
        var readiness = new AutomateReadinessSignal();
        await using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        using var dispatcher = new OutboxDispatcher(
            new EFCoreOutboxStore(contexts, options, NullLogger<EFCoreOutboxStore>.Instance),
            [new InterruptedRunHandler(runs, events.Object, eligibility, NullLogger<InterruptedRunHandler>.Instance)],
            readiness,
            options,
            ActivatorUtilities.CreateInstance<AutomateMetrics>(services),
            eligibility,
            NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        readiness.Signal();

        var deadline = DateTime.UtcNow + TestTimeouts.WorkflowWait;
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (!await IsHandledAsync())
        {
            (DateTime.UtcNow < deadline).ShouldBeTrue("the message was not handled in time");
            await poll.WaitForNextTickAsync();
        }

        await dispatcher.StopAsync(CancellationToken.None);
        return alerts;
    }

    private async Task<bool> IsHandledAsync()
    {
        await using var db = _fixture.CreateContext();
        return await db.OutboxMessages.AnyAsync(m =>
            m.Topic == InterruptedRunMessage.TopicName && m.Status == (int)MessageStatus.Completed);
    }

    private Task FailRunsAsync(FailurePath path, params IInterceptor[] interceptors)
    {
        var contexts = new TestDbContextFactory(() => _fixture.CreateContext(b => b.AddInterceptors(interceptors)));
        var lockOptions = Options.Create(new WorkflowLockOptions());

        return path switch
        {
            FailurePath.StartupRecovery => new EFCoreStuckRunRecovery(
                contexts,
                Mock.Of<IServerRoleAccessor>(a => a.CurrentServerRole == ServerRole.Single),
                lockOptions,
                new StartupRunTracker(),
                TimeProvider.System,
                NullLogger<EFCoreStuckRunRecovery>.Instance).RecoverStuckRunsAsync(CancellationToken.None),
            _ => new EFCoreAbandonedRunCleanup(
                contexts,
                lockOptions,
                TimeProvider.System,
                NullLogger<EFCoreAbandonedRunCleanup>.Instance).CleanupAbandonedRunsAsync(CancellationToken.None),
        };
    }

    private async Task<List<Guid>> ReadQueuedRunIdsAsync()
    {
        await using var db = _fixture.CreateContext();
        var messages = await db.OutboxMessages.Where(m => m.Topic == InterruptedRunMessage.TopicName).ToListAsync();
        return messages.Select(m => Guid.Parse(m.IdempotencyKey!)).ToList();
    }

    private async Task<Guid> SeedRunAsync(WorkflowStatus instanceStatus = WorkflowStatus.Terminated)
    {
        await using var db = _fixture.CreateContext();
        var runId = AddRun(db, instanceStatus);
        await db.SaveChangesAsync();
        return runId;
    }

    /// <summary>
    /// Adds an unfinished run. By default its instance ended long ago, which is what both paths fail.
    /// </summary>
    private Guid AddRun(
        Persistence.UmbracoAutomateDbContext db, WorkflowStatus instanceStatus = WorkflowStatus.Terminated)
    {
        var runId = Guid.NewGuid();
        var instanceId = Guid.NewGuid().ToString();
        db.WorkflowInstances.Add(new Persistence.Workflows.WorkflowInstanceEntity
        {
            Id = instanceId,
            WorkflowDefinitionId = $"automate-{_automationId}-v1",
            Version = 1,
            Status = (int)instanceStatus,
            CreateTime = DateTime.UtcNow.AddHours(-2),
            CompleteTime = instanceStatus is WorkflowStatus.Terminated ? DateTime.UtcNow.AddHours(-1) : null,
            SchemaVersion = 1,
            Data = "{}",
        });
        db.AutomationRuns.Add(new AutomationRunEntity
        {
            Id = runId,
            AutomationId = _automationId,
            AutomationVersion = 1,
            Status = (int)AutomationRunStatus.Running,
            StartedUtc = DateTime.UtcNow.AddHours(-2),
            InitiatedBy = "system",
            WorkflowInstanceId = instanceId,
        });

        return runId;
    }

    private sealed class BeforeFirstTransactionInterceptor(Func<Task> before) : DbTransactionInterceptor
    {
        private int _fired;

        public bool Fired => _fired != 0;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await before();
            }

            return result;
        }
    }

    private sealed class FailOutboxInsertInterceptor : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
            => command.CommandText.Contains("INSERT INTO \"umbracoAutomateOutbox\"", StringComparison.Ordinal)
                ? throw new InvalidOperationException("The database went away.")
                : ValueTask.FromResult(result);
    }
}
