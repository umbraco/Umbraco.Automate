using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Notifications;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Cms.Core.Events;

namespace Umbraco.Automate.Tests.Unit.Runs;

public class InterruptedRunHandlerTests
{
    private readonly Mock<IAutomationRunService> _runService = new();
    private readonly Mock<IEventAggregator> _eventAggregator = new();
    private readonly Mock<IExecutionNodeEligibility> _eligibility = new();
    private readonly InterruptedRunHandler _handler;

    public InterruptedRunHandlerTests()
    {
        _eligibility.Setup(e => e.CanExecuteWorkflows()).Returns(true);
        _handler = new InterruptedRunHandler(
            _runService.Object,
            _eventAggregator.Object,
            _eligibility.Object,
            NullLogger<InterruptedRunHandler>.Instance);
    }

    [Fact]
    public async Task HandleAsync_InterruptedRun_PublishesTheCompletedNotification()
    {
        var run = SetupRun(new AutomationRunBuilder().AsFailed(AutomationRun.InterruptedError));

        await HandleAsync(run.Id);

        _eventAggregator.Verify(
            e => e.PublishAsync(
                It.Is<AutomationRunCompletedNotification>(n => n.Run == run), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_RunIsGone_PublishesNothing()
    {
        await HandleAsync(Guid.NewGuid());

        ShouldNotHavePublished();
    }

    [Fact]
    public async Task HandleAsync_RunHasAnotherOutcomeByNow_PublishesNothing()
    {
        var completed = SetupRun(new AutomationRunBuilder().AsCompleted());
        var failed = SetupRun(new AutomationRunBuilder().AsFailed("The step failed."));

        await HandleAsync(completed.Id);
        await HandleAsync(failed.Id);

        ShouldNotHavePublished();
    }

    [Fact]
    public async Task HandleAsync_AListenerThrows_IsNotDeliveredAgain()
    {
        var run = SetupRun(new AutomationRunBuilder().AsFailed(AutomationRun.InterruptedError));
        SetupPublish(new InvalidOperationException("A listener failed."));

        await Should.NotThrowAsync(() => HandleAsync(run.Id));
    }

    [Fact]
    public async Task HandleAsync_CancelledByShutdown_IsDeliveredAgain()
    {
        var run = SetupRun(new AutomationRunBuilder().AsFailed(AutomationRun.InterruptedError));
        SetupPublish(new OperationCanceledException());

        await Should.ThrowAsync<OperationCanceledException>(
            () => HandleAsync(run.Id, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task HandleAsync_NodeDoesNotRunWorkflows_LeavesTheMessageForAnother()
    {
        _eligibility.Setup(e => e.CanExecuteWorkflows()).Returns(false);

        _handler.CanProcessNow().ShouldBeFalse();
        await Should.ThrowAsync<NodeNotEligibleException>(() => HandleAsync(Guid.NewGuid()));
        ShouldNotHavePublished();
    }

    private Task HandleAsync(Guid runId, CancellationToken cancellationToken = default)
        => _handler.HandleAsync(
            JsonSerializer.Serialize(new InterruptedRunMessage { RunId = runId }, JsonOptions.Default), cancellationToken);

    private AutomationRun SetupRun(AutomationRun run)
    {
        _runService.Setup(s => s.GetRunAsync(run.Id, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        return run;
    }

    private void SetupPublish(Exception failure)
        => _eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<AutomationRunCompletedNotification>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

    private void ShouldNotHavePublished()
        => _eventAggregator.Verify(
            e => e.PublishAsync(It.IsAny<AutomationRunCompletedNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
}
