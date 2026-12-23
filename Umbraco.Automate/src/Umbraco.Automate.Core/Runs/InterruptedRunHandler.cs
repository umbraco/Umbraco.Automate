using System.Text.Json;
using Microsoft.Extensions.Logging;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Notifications;
using Umbraco.Cms.Core.Events;

namespace Umbraco.Automate.Core.Runs;

/// <summary>
/// Publishes <see cref="AutomationRunCompletedNotification"/> for a run that was failed because its
/// server stopped, so failure alerts and other listeners hear about it as they do for any other
/// failed run.
/// </summary>
internal sealed class InterruptedRunHandler : IMessageHandler
{
    private readonly IAutomationRunService _runService;
    private readonly IEventAggregator _eventAggregator;
    private readonly IExecutionNodeEligibility _nodeEligibility;
    private readonly ILogger<InterruptedRunHandler> _logger;

    public InterruptedRunHandler(
        IAutomationRunService runService,
        IEventAggregator eventAggregator,
        IExecutionNodeEligibility nodeEligibility,
        ILogger<InterruptedRunHandler> logger)
    {
        _runService = runService;
        _eventAggregator = eventAggregator;
        _nodeEligibility = nodeEligibility;
        _logger = logger;
    }

    public string Topic => InterruptedRunMessage.TopicName;

    /// <summary>
    /// Only where runs execute, as that is where the notification is published for every other run.
    /// </summary>
    public bool CanProcessNow() => _nodeEligibility.CanExecuteWorkflows();

    public async Task HandleAsync(string body, CancellationToken cancellationToken)
    {
        if (!_nodeEligibility.CanExecuteWorkflows())
        {
            throw new NodeNotEligibleException(Topic);
        }

        var message = JsonSerializer.Deserialize<InterruptedRunMessage>(body, JsonOptions.Default)
                      ?? throw new InvalidOperationException("Failed to deserialize InterruptedRunMessage");

        var run = await _runService.GetRunAsync(message.RunId, cancellationToken);
        if (run is null)
        {
            _logger.LogInformation("Run {RunId} was deleted before its failure could be reported", message.RunId);
            return;
        }

        // A server that lost its lease but kept going can still have saved its own outcome over the
        // failure, and has then published the notification for that outcome itself.
        if (!run.WasInterrupted)
        {
            _logger.LogInformation(
                "Run {RunId} is now {Status}, so it is not reported as interrupted", run.Id, run.Status);
            return;
        }

        try
        {
            await _eventAggregator.PublishAsync(
                new AutomationRunCompletedNotification(run, new EventMessages()),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Letting this out would deliver the message again, and repeat the alerts already sent.
            _logger.LogError(ex, "A handler of the completed notification for run {RunId} threw", run.Id);
        }
    }
}
