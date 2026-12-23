using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Dispatch.Authorization;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Messaging;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Core.Versioning;
using Umbraco.Cms.Core.Models.Membership;

namespace Umbraco.Automate.Core.Dispatch;

/// <summary>
/// Handles trigger event messages from the outbox and starts matching automation runs.
/// </summary>
internal sealed class TriggerEventHandler : IMessageHandler
{
    /// <summary>
    /// How long after the publish marker was set an event can have been created and still count as
    /// raised before it. Allows for clocks that differ between servers.
    /// </summary>
    private static readonly TimeSpan PublishMarkerClockTolerance = TimeSpan.FromMinutes(10);

    private readonly IAutomationService _automationService;
    private readonly IEntityVersionService _versionService;
    private readonly IAutomationExecutor _executor;
    private readonly IExecutionNodeEligibility _nodeEligibility;
    private readonly TriggerCollection _triggers;
    private readonly IWorkspaceServiceAccountResolver _serviceAccountResolver;
    private readonly ISectionAccessChecker _sectionAccessChecker;
    private readonly TriggerDispatchAuthorizerCollection _dispatchAuthorizers;
    private readonly IOptionsMonitor<ExecutionOptions> _executionOptions;
    private readonly IOutboxStore _outboxStore;
    private readonly AutomateMetrics _metrics;
    private readonly ILogger<TriggerEventHandler> _logger;

    public TriggerEventHandler(
        IAutomationService automationService,
        IEntityVersionService versionService,
        IAutomationExecutor executor,
        IExecutionNodeEligibility nodeEligibility,
        TriggerCollection triggers,
        IWorkspaceServiceAccountResolver serviceAccountResolver,
        ISectionAccessChecker sectionAccessChecker,
        TriggerDispatchAuthorizerCollection dispatchAuthorizers,
        IOptionsMonitor<ExecutionOptions> executionOptions,
        IOutboxStore outboxStore,
        AutomateMetrics metrics,
        ILogger<TriggerEventHandler> logger)
    {
        _automationService = automationService;
        _versionService = versionService;
        _executor = executor;
        _nodeEligibility = nodeEligibility;
        _triggers = triggers;
        _serviceAccountResolver = serviceAccountResolver;
        _sectionAccessChecker = sectionAccessChecker;
        _dispatchAuthorizers = dispatchAuthorizers;
        _executionOptions = executionOptions;
        _outboxStore = outboxStore;
        _metrics = metrics;
        _logger = logger;
    }

    public string Topic => OutboxTriggerDispatcher.TopicName;

    public bool CanProcessNow() => _nodeEligibility.CanExecuteWorkflows();

    public Task HandleAsync(OutboxMessage message, CancellationToken cancellationToken)
        => HandleEventAsync(message.Body, message, cancellationToken);

    // Without the message there is no ID to compare, so no automation is skipped as published too late.
    public Task HandleAsync(string body, CancellationToken cancellationToken)
        => HandleEventAsync(body, null, cancellationToken);

    private async Task HandleEventAsync(string body, OutboxMessage? outboxMessage, CancellationToken cancellationToken)
    {
        // Defensive: if eligibility flipped between the dispatcher's pre-claim check and
        // now, throw so the dispatcher retries on backoff (rather than silently completing
        // the message and losing the trigger event).
        if (!_nodeEligibility.CanExecuteWorkflows())
        {
            throw new NodeNotEligibleException(Topic);
        }

        var message = JsonSerializer.Deserialize<TriggerEventMessage>(body, JsonOptions.Default)
                      ?? throw new InvalidOperationException("Failed to deserialize TriggerEventMessage");

        _logger.LogDebug("Received trigger event for {TriggerAlias}", message.TriggerAlias);

        // Global chain-length backstop: drop the event before doing any work if the cascade
        // chain has exceeded the configured limit. This catches loops the per-trigger
        // SkipAutomationOriginatedEvents toggle misses (e.g. operator deliberately turned
        // the toggle off, or a chain that doesn't repeat any automation but goes too deep).
        var maxChainDepth = _executionOptions.CurrentValue.MaxChainDepth;
        if (message.OriginAutomationChain.Count > maxChainDepth)
        {
            _logger.LogWarning(
                "Dropping trigger {TriggerAlias} — chain length {ChainLength} exceeded MaxChainDepth {MaxChainDepth} (origin run {OriginRunId}, chain {Chain})",
                message.TriggerAlias, message.OriginAutomationChain.Count, maxChainDepth, message.OriginRunId,
                string.Join(" -> ", message.OriginAutomationChain));
            return;
        }

        // Find all published automations that use this trigger. When the event targets a
        // specific automation (imperative entry points like the webhook endpoint, addressed by
        // automation ID), narrow to that one — otherwise this fans out to every published
        // automation subscribed to the alias, running them all.
        var automations = await _automationService.GetAllAutomationsAsync(cancellationToken);
        var matching = automations
            .Where(a => a.Status == AutomationStatus.Published
                        && a.Trigger?.TriggerAlias == message.TriggerAlias
                        && (message.TargetAutomationId is null || a.Id == message.TargetAutomationId))
            .ToList();

        if (matching.Count == 0)
        {
            _logger.LogInformation(
                "No published automations matched trigger {TriggerAlias} — event dropped",
                message.TriggerAlias);
            return;
        }

        // Done before `matching.Count` is used below: a skipped automation starts nothing, so it
        // mustn't stop a rate-limited event from being retried.
        if (outboxMessage is not null)
        {
            // A retry is judged by when the event was raised, not by when the retry was written.
            var raisedInMessageId = message.RetryOfMessageId ?? outboxMessage.Id;
            var raisedUtc = message.RetryOfCreatedUtc ?? outboxMessage.CreatedUtc;
            matching.RemoveAll(a => SkipAsRaisedBeforePublish(a, raisedInMessageId, raisedUtc, message.TriggerAlias));

            if (message.TargetAutomationId is null && matching.Count > 0)
            {
                await RemoveAutomationsWithRetryAsync(matching, outboxMessage, message.TriggerAlias, cancellationToken);
            }

            if (matching.Count == 0)
            {
                return;
            }
        }

        // Deserialize trigger output data for the run context.
        // Unwrap JsonElement values to primitives so they survive the Newtonsoft.Json
        // round-trip used by the WorkflowCore persistence provider.
        Dictionary<string, object?>? triggerOutputData = null;
        if (!string.IsNullOrEmpty(message.OutputData))
        {
            triggerOutputData = JsonOptions.DeserializeToUnwrappedDictionary(message.OutputData);
        }

        // Look up the trigger so we can consult its per-automation settings filter
        // (ITrigger.CanHandle). Not finding the trigger is unusual but shouldn't drop
        // events — fall through and dispatch unconditionally.
        var trigger = _triggers.GetByAlias(message.TriggerAlias);

        var triggerEvent = new TriggerEventState
        {
            Message = message,
            Trigger = trigger,
            OutputData = triggerOutputData,
            MatchedSeveral = matching.Count > 1,
        };

        foreach (var automation in matching)
        {
            try
            {
                await StartAutomationAsync(automation, triggerEvent, cancellationToken);
            }
            catch (Exception ex) when (triggerEvent.MatchedSeveral && outboxMessage is not null && !StopsWholeMessage(ex, cancellationToken))
            {
                // A throw would retry the message for every automation on the trigger: later ones
                // would miss the event and earlier ones would run again on each retry. With a single
                // match, which a message aimed at one automation always is, the message itself can
                // be retried.
                _logger.LogError(
                    ex,
                    "Automation {AutomationAlias} ({AutomationId}) could not be started for trigger {TriggerAlias}. It will be retried on its own, without the other automations the event matched.",
                    automation.Alias, automation.Id, message.TriggerAlias);

                // An error here is let out: retrying the whole message is better than losing the event.
                await EnqueueRetryAsync(automation, message, outboxMessage, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Whether an error says that no automation can be started now, rather than that one is broken.
    /// </summary>
    private static bool StopsWholeMessage(Exception exception, CancellationToken cancellationToken)
        => exception switch
        {
            NodeNotEligibleException or AutomationEngineNotRunningException or AutomateNotReadyException => true,

            // Any other cancellation, such as a timeout, is the automation's own error.
            OperationCanceledException => cancellationToken.IsCancellationRequested,
            _ => false,
        };

    /// <summary>
    /// Puts the event back in the outbox for one automation only.
    /// </summary>
    private async Task EnqueueRetryAsync(
        Automation automation,
        TriggerEventMessage message,
        OutboxMessage original,
        CancellationToken cancellationToken)
    {
        var key = CreateRetryKey(original.Id, automation.Id);
        var retry = message.CreateRetry(automation.Id, key, original.Id, original.CreatedUtc);

        // Straight to the store: IOutbox refuses new messages when the queue is full, and this one
        // replaces work that was already accepted.
        await _outboxStore.InsertAsync(
            new OutboxMessage
            {
                Topic = Topic,
                Body = JsonSerializer.Serialize(retry, JsonOptions.Default),
                CreatedUtc = DateTime.UtcNow,
                Status = MessageStatus.Pending,
                IdempotencyKey = key,
            },
            cancellationToken);

        _metrics.OutboxMessagePublished(Topic);
    }

    private static string CreateRetryKey(long messageId, Guid automationId) => $"retry:{messageId}:{automationId}";

    /// <summary>
    /// Leaves out the automations that already have a message of their own from an earlier delivery of
    /// this one. A message is delivered again when it wasn't marked as completed, for example because
    /// the site stopped or a later automation's retry couldn't be written.
    /// Otherwise they could start from both.
    /// </summary>
    private async Task RemoveAutomationsWithRetryAsync(
        List<Automation> matching,
        OutboxMessage message,
        string triggerAlias,
        CancellationToken cancellationToken)
    {
        var existingKeys = await _outboxStore.GetExistingIdempotencyKeysAsync(
            Topic, matching.ConvertAll(a => CreateRetryKey(message.Id, a.Id)), cancellationToken);

        foreach (var automation in matching.FindAll(a => existingKeys.Contains(CreateRetryKey(message.Id, a.Id))))
        {
            _logger.LogInformation(
                "Automation {AutomationAlias} ({AutomationId}) skipped for trigger {TriggerAlias} — an earlier delivery of message {MessageId} already gave it a message of its own",
                automation.Alias, automation.Id, triggerAlias, message.Id);
            matching.Remove(automation);
        }
    }

    /// <summary>
    /// Starts a run of one automation that matched the event, unless a filter or a guard skips it.
    /// </summary>
    private async Task StartAutomationAsync(
        Automation automation,
        TriggerEventState triggerEvent,
        CancellationToken cancellationToken)
    {
        var message = triggerEvent.Message;
        var trigger = triggerEvent.Trigger;

        // Resolve the published version snapshot for execution.
        // This ensures we run the frozen, published state — not the current draft.
        var executionAutomation = automation;
        if (automation.PublishedVersion.HasValue)
        {
            var snapshot = await _versionService.GetVersionSnapshotAsync<Automation>(
                automation.Id, automation.PublishedVersion.Value, cancellationToken);

            if (snapshot is not null)
            {
                executionAutomation = snapshot;
            }
            else
            {
                _logger.LogWarning(
                    "Published version {Version} snapshot not found for automation {AutomationId}, using current state",
                    automation.PublishedVersion.Value, automation.Id);
            }
        }

        // Filter: apply the trigger's per-automation settings predicate against the
        // published snapshot's settings. Skip when there are no configured settings,
        // no trigger, or the trigger declares no settings type — nothing to match on.
        // The resolved settings are kept so the filter can be re-applied if a dispatch
        // authoriser later narrows the output (see below).
        var triggerSettings = executionAutomation.Trigger?.Settings;
        var hasSavedSettings = triggerSettings is { Count: > 0 };
        var settingsFilterApplied = false;
        object? resolvedSettings = null;
        if (trigger is not null
            && trigger.SettingsType is not null
            && triggerSettings is { Count: > 0 })
        {
            settingsFilterApplied = GetTypedOutput(triggerEvent, trigger) is not null;

            // Resolved even when the output didn't deserialize if the event came from an
            // automation: the origin check below needs the settings, not the output.
            if (settingsFilterApplied || message.OriginAutomationChain.Count > 0)
            {
                try
                {
                    resolvedSettings = trigger.ResolveSettings(triggerSettings);
                }
                catch (SettingsResolutionException ex)
                {
                    // Skipped, not retried: unlike a rate limit the failure isn't transient, so a
                    // retry wouldn't help. Never run the automation unfiltered instead: its
                    // filter is unknown.
                    _logger.LogWarning(
                        ex,
                        "Automation {AutomationAlias} ({AutomationId}) skipped for trigger {TriggerAlias} — its trigger settings could not be resolved. Check the settings and any configuration keys they reference.",
                        executionAutomation.Alias, executionAutomation.Id, message.TriggerAlias);
                    return;
                }
            }
        }

        // Origin-aware filtering runs before the settings filter, whatever the saved
        // settings hold: an automation with no saved settings (e.g. created through the
        // Management API with `settings: {}`) still gets its trigger's default behaviour.
        if (IsBlockedByOriginChain(message.OriginAutomationChain, trigger, hasSavedSettings, resolvedSettings, executionAutomation.Id, out var behavior))
        {
            _logger.LogDebug(
                "Automation {AutomationId} skipped — trigger {TriggerAlias} behavior {Behavior} blocks event from chain {Chain}",
                executionAutomation.Id, message.TriggerAlias, behavior,
                string.Join(" -> ", message.OriginAutomationChain));
            return;
        }

        if (settingsFilterApplied && !trigger!.CanHandle(triggerEvent.TypedOutput!, resolvedSettings))
        {
            _logger.LogDebug(
                "Automation {AutomationId} skipped by trigger {TriggerAlias} settings filter",
                executionAutomation.Id, message.TriggerAlias);
            return;
        }

        // Runtime section guard: even if the trigger was permitted at publish time,
        // the workspace's service account may have been downgraded since. Skip the run
        // (no run record, no payload exposure) when the account no longer has the
        // sections the trigger requires. After that, run any registered dispatch
        // authorisers — built-in NodeScopedTriggerDispatchAuthorizer plus any provider
        // packages have registered (e.g. Commerce store-scoped).
        // An authoriser may narrow the output (e.g. drop batch items the account can't
        // see); the run then starts with that narrowed payload instead of the original.
        var runOutputData = triggerEvent.OutputData;
        var sectionGated = trigger is not null && trigger.RequiredSections.Count > 0;
        var hasDispatchAuthorizers = _dispatchAuthorizers.Count > 0;
        if (sectionGated || hasDispatchAuthorizers)
        {
            var serviceAccount = await ResolveServiceAccountAsync(executionAutomation.WorkspaceId, triggerEvent.ServiceAccounts, cancellationToken);
            if (serviceAccount is null)
            {
                _logger.LogWarning(
                    "Automation {AutomationId} skipped — workspace service account could not be resolved for trigger {TriggerAlias}.",
                    executionAutomation.Id, message.TriggerAlias);
                return;
            }

            if (sectionGated && !_sectionAccessChecker.CanAccess(serviceAccount, trigger!))
            {
                _logger.LogWarning(
                    "Automation {AutomationId} skipped — workspace service account does not satisfy trigger {TriggerAlias} section requirements ({Sections}). Republish or update the service account.",
                    executionAutomation.Id, message.TriggerAlias, string.Join(", ", trigger!.RequiredSections));
                return;
            }

            if (hasDispatchAuthorizers && trigger is not null)
            {
                var authContext = new TriggerDispatchAuthorizationContext
                {
                    Trigger = trigger,
                    TypedOutput = GetTypedOutput(triggerEvent, trigger),
                    ServiceAccount = serviceAccount,
                    Automation = executionAutomation,
                };

                var authorization = await EvaluateAuthorizersAsync(authContext, triggerEvent.NarrowingResults, cancellationToken);
                if (authorization.Denial is { } deny)
                {
                    _logger.LogInformation(
                        "Automation {AutomationId} skipped by dispatch authoriser {Authoriser} (trigger {TriggerAlias}): {Reason}",
                        executionAutomation.Id, deny.AuthorizerName, message.TriggerAlias, deny.Result.FailureReason);
                    return;
                }

                if (authorization.NarrowedOutput is { } narrowedOutput)
                {
                    // The settings filter matched against the full output (batch triggers
                    // match if any item matches). Re-check against what the account may
                    // actually see so a run never fires only because of a hidden item.
                    if (settingsFilterApplied && !trigger.CanHandle(narrowedOutput, resolvedSettings))
                    {
                        _logger.LogDebug(
                            "Automation {AutomationId} skipped by trigger {TriggerAlias} settings filter after dispatch authorisation narrowed the output",
                            executionAutomation.Id, message.TriggerAlias);
                        return;
                    }

                    _logger.LogDebug(
                        "Dispatch authorisation narrowed the output of trigger {TriggerAlias} for automation {AutomationId}",
                        message.TriggerAlias, executionAutomation.Id);

                    runOutputData = JsonOptions.DeserializeToUnwrappedDictionary(
                        JsonSerializer.Serialize(narrowedOutput, narrowedOutput.GetType(), JsonOptions.Default));
                }
            }
        }

        try
        {
            // Logged once the executor returns, not before: a rate-limited attempt starts
            // no run, and the outbox may retry it, so logging up front would report a run
            // start on every attempt.
            var runId = await _executor.ExecuteAsync(
                executionAutomation,
                message.InitiatorType,
                message.InitiatorId,
                runOutputData,
                cancellationToken,
                originChain: message.OriginAutomationChain);

            // The executor returns no run ID when it skips the run (an open circuit
            // breaker), and logs why itself, so there is no run to report here.
            if (runId == Guid.Empty)
            {
                return;
            }

            _logger.LogInformation(
                "Dispatched trigger {TriggerAlias} to automation {AutomationAlias} ({AutomationId}) version {Version} as run {RunId}",
                message.TriggerAlias, executionAutomation.Alias, executionAutomation.Id, executionAutomation.Version, runId);
        }
        catch (RateLimitExceededException ex) when (triggerEvent.MatchedSeveral)
        {
            // Skipped, not retried on its own: in a burst over the limit, every event would write a
            // second message. With a single match (always the case for a webhook or a scheduled
            // tick) the exception propagates and the outbox retries the event with backoff,
            // instead of dropping an event the caller was already told was accepted. Note that
            // matches are counted by trigger alias before the per-automation filters above, so an
            // event that matched two but would run only one is still skipped here.
            _logger.LogWarning(
                "Automation {AutomationAlias} ({AutomationId}) skipped for trigger {TriggerAlias} — rate limit exceeded: {Reason}",
                executionAutomation.Alias, executionAutomation.Id, message.TriggerAlias, ex.Message);
        }
    }

    /// <summary>
    /// Decides whether the event was raised before the automation was published, and logs the skip.
    /// </summary>
    /// <param name="automation">The live automation: a published version snapshot has no marker.</param>
    /// <param name="messageId">The ID of the outbox message the event was raised in.</param>
    /// <param name="raisedUtc">When that message was created.</param>
    /// <param name="triggerAlias">The alias of the trigger that raised the event.</param>
    private bool SkipAsRaisedBeforePublish(Automation automation, long messageId, DateTime raisedUtc, string triggerAlias)
    {
        if (automation.PublishedAfterMessageId is not { } marker || messageId > marker)
        {
            return false;
        }

        // If the outbox's numbering ever starts again from 1 (the table is truncated, or the
        // automations are copied to another database), new events sit below the marker too. An
        // event created well after the marker was set can't be from before it, so it runs.
        // DateModified can't stand in for that time: every save moves it. With no time to check
        // against, run.
        if (automation.PublishMarkerSetUtc is not { } markerSetUtc
            || raisedUtc > markerSetUtc + PublishMarkerClockTolerance)
        {
            return false;
        }

        _logger.LogInformation(
            "Automation {AutomationAlias} ({AutomationId}) skipped for trigger {TriggerAlias} — the event (message {MessageId}) was raised before the automation was published",
            automation.Alias, automation.Id, triggerAlias, messageId);
        return true;
    }

    private async Task<AuthorizerEvaluation> EvaluateAuthorizersAsync(
        TriggerDispatchAuthorizationContext context,
        Dictionary<NarrowingCacheKey, NarrowingCacheEntry> narrowingCache,
        CancellationToken cancellationToken)
    {
        object? narrowedOutput = null;

        foreach (var authorizer in _dispatchAuthorizers)
        {
            AutomationAuthorizationResult result;
            if (authorizer is IOutputNarrowingTriggerDispatchAuthorizer narrowing)
            {
                var narrowingResult = await NarrowAsync(narrowing, context, narrowingCache, cancellationToken);
                result = narrowingResult.Result;

                if (result.Authorized && narrowingResult.NarrowedOutput is { } narrowed)
                {
                    // Later authorisers judge only what the run will actually receive.
                    narrowedOutput = narrowed;
                    context = new TriggerDispatchAuthorizationContext
                    {
                        Trigger = context.Trigger,
                        TypedOutput = narrowed,
                        ServiceAccount = context.ServiceAccount,
                        Automation = context.Automation,
                    };
                }
            }
            else
            {
                result = await authorizer.AuthorizeAsync(context, cancellationToken);
            }

            if (!result.Authorized)
            {
                return new AuthorizerEvaluation((result, authorizer.GetType().Name), null);
            }
        }

        return new AuthorizerEvaluation(null, narrowedOutput);
    }

    private static async Task<TriggerDispatchNarrowingResult> NarrowAsync(
        IOutputNarrowingTriggerDispatchAuthorizer authorizer,
        TriggerDispatchAuthorizationContext context,
        Dictionary<NarrowingCacheKey, NarrowingCacheEntry> cache,
        CancellationToken cancellationToken)
    {
        var key = new NarrowingCacheKey(authorizer, context.ServiceAccount.Key);

        // Reuse only when the authoriser saw the very same output instance: an earlier
        // narrowing authoriser may have handed this one a different output.
        if (cache.TryGetValue(key, out var cached) && ReferenceEquals(cached.Input, context.TypedOutput))
        {
            return cached.Result;
        }

        var result = await authorizer.AuthorizeAndNarrowAsync(context, cancellationToken);
        cache[key] = new NarrowingCacheEntry(context.TypedOutput, result);
        return result;
    }

    private readonly record struct NarrowingCacheKey(IOutputNarrowingTriggerDispatchAuthorizer Authorizer, Guid ServiceAccountKey);

    private readonly record struct NarrowingCacheEntry(object? Input, TriggerDispatchNarrowingResult Result);

    /// <summary>
    /// Outcome of running the dispatch authoriser collection for one automation.
    /// </summary>
    /// <param name="Denial">The first denial and the authoriser that issued it, or <c>null</c> when all passed.</param>
    /// <param name="NarrowedOutput">The narrowed output to run with, or <c>null</c> when unchanged.</param>
    private readonly record struct AuthorizerEvaluation(
        (AutomationAuthorizationResult Result, string AuthorizerName)? Denial,
        object? NarrowedOutput);

    private async Task<IUser?> ResolveServiceAccountAsync(
        Guid workspaceId,
        Dictionary<Guid, IUser?> cache,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(workspaceId, out var cached))
        {
            return cached;
        }

        var user = await _serviceAccountResolver.GetServiceAccountAsync(workspaceId, cancellationToken);
        cache[workspaceId] = user;
        return user;
    }

    /// <summary>
    /// Decides whether an automation-originated event must not start a run of this automation.
    /// Three postures, configured per trigger through <see cref="IAutomationOriginatedEventBehavior"/>:
    /// <list type="bullet">
    ///   <item><c>Run</c>: always fire.</item>
    ///   <item><c>SkipOnCycle</c>: skip when this automation is in the chain (a direct or indirect
    ///   cycle). The default for the built-in triggers.</item>
    ///   <item><c>SkipAlways</c>: skip whenever any automation caused the event.</item>
    /// </list>
    /// With no saved settings, the settings type's defaults apply, so an automation saved
    /// without settings is still protected from re-triggering itself.
    /// </summary>
    private static bool IsBlockedByOriginChain(
        IReadOnlyList<Guid> originChain,
        ITrigger? trigger,
        bool hasSavedSettings,
        object? resolvedSettings,
        Guid automationId,
        out AutomationOriginatedEventBehavior behavior)
    {
        behavior = AutomationOriginatedEventBehavior.Run;

        if (originChain.Count == 0)
        {
            return false;
        }

        var behaviorConfig = hasSavedSettings
            ? resolvedSettings as IAutomationOriginatedEventBehavior
            : CreateDefaultSettings(trigger?.SettingsType) as IAutomationOriginatedEventBehavior;

        if (behaviorConfig is null)
        {
            return false;
        }

        behavior = behaviorConfig.OnAutomationOriginated;
        return behavior switch
        {
            AutomationOriginatedEventBehavior.SkipAlways => true,
            AutomationOriginatedEventBehavior.SkipOnCycle => originChain.Contains(automationId),
            _ => false,
        };
    }

    // A fresh instance carries the settings type's declared defaults. TriggerBase-derived
    // triggers constrain TSettings to new(); a provider implementing ITrigger directly may
    // not, so a settings type without a parameterless constructor gets no default.
    private static object? CreateDefaultSettings(Type? settingsType)
    {
        if (settingsType is null
            || !typeof(IAutomationOriginatedEventBehavior).IsAssignableFrom(settingsType)
            || settingsType.GetConstructor(Type.EmptyTypes) is null)
        {
            return null;
        }

        return Activator.CreateInstance(settingsType);
    }

    private object? GetTypedOutput(TriggerEventState triggerEvent, ITrigger trigger)
    {
        if (triggerEvent.TypedOutputAttempted)
        {
            return triggerEvent.TypedOutput;
        }

        triggerEvent.TypedOutput = DeserializeTypedOutput(triggerEvent.Message.OutputData, trigger.OutputType);
        triggerEvent.TypedOutputAttempted = true;

        return triggerEvent.TypedOutput;
    }

    private object? DeserializeTypedOutput(string? outputData, Type? outputType)
    {
        if (string.IsNullOrEmpty(outputData) || outputType is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(outputData, outputType, JsonOptions.Default);
        }
        catch (JsonException ex)
        {
            // A deserialization failure shouldn't silently suppress automations. Log and
            // fall through — automations with settings filters will behave as if no filter
            // was configured rather than being dropped.
            _logger.LogWarning(ex,
                "Failed to deserialize trigger output as {OutputType} for filtering — automations with configured settings will fire unfiltered",
                outputType.FullName);
            return null;
        }
    }

    /// <summary>
    /// What the automations that matched one event share while they are started one by one.
    /// </summary>
    private sealed class TriggerEventState
    {
        public required TriggerEventMessage Message { get; init; }

        public required ITrigger? Trigger { get; init; }

        public required Dictionary<string, object?>? OutputData { get; init; }

        /// <summary>Gets a value indicating whether an error in one automation would affect others.</summary>
        public required bool MatchedSeveral { get; init; }

        /// <summary>
        /// Gets or sets the typed output. Only needed when at least one automation has configured
        /// trigger settings, or when a dispatch authoriser needs to inspect the payload, so
        /// <see cref="GetTypedOutput"/> deserializes it on first use to keep the common
        /// no-filter / no-authoriser path cheap.
        /// </summary>
        public object? TypedOutput { get; set; }

        public bool TypedOutputAttempted { get; set; }

        /// <summary>
        /// Gets the resolved service account per workspace. Avoids repeating the
        /// IUserService.GetAsync round-trip when several published automations subscribe to the
        /// same trigger from the same workspace.
        /// </summary>
        public Dictionary<Guid, IUser?> ServiceAccounts { get; } = [];

        /// <summary>
        /// Gets the narrowing results so far. A narrowing authoriser's answer depends only on the
        /// service account and the output it is given (see
        /// <see cref="IOutputNarrowingTriggerDispatchAuthorizer"/>), so automations sharing a service
        /// account reuse it instead of repeating one node lookup per batch item.
        /// </summary>
        public Dictionary<NarrowingCacheKey, NarrowingCacheEntry> NarrowingResults { get; } = [];
    }
}
