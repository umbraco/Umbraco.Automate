# An error in one automation doesn't start the others again

Branch `v18/feature/retry-failed-automation-only`, on top of
`v18/feature/filter-error-fails-run` (#778, PR #785). Source: tracker issue #698.

## Problem

One event can start several automations. When one of them can't be started, the whole event fails:
the automations after it miss the event, and each retry starts the ones before it again. After three
attempts the event is given up on for all of them. So one broken automation can send another one's
email three times.

An error after the run record is made, such as a step that can't be compiled, also leaves a run that
says Running for ever, one more for each retry.

## Repro

1. Publish two automations on Content Published. Make the second one fail to start: break its stored
   published version in the database, so reading it throws.
2. Publish a content item once.
3. Expected: the first automation runs once. Only the second is retried and then given up on.
   Actual: the first runs three times, and the event is dead-lettered for both.

Two more, through the same code:

- Give the second automation a While step whose settings use a configuration key that doesn't exist.
  Expected: one Failed run that says so. Actual: three runs left Running, and the first automation
  runs three times.
- Call a webhook, or choose Run now, when the trigger's settings use a configuration key that doesn't
  exist. Expected: a clean answer. Actual: a 500.

## Cause

- `Dispatch/TriggerEventHandler.cs`, `HandleEventAsync`: one loop over the matching automations, and
  any error but a rate limit or unresolved trigger settings leaves it. `Messaging/OutboxDispatcher.cs`
  then retries the message, which is the event for all of them. This covers reading the published
  version, the trigger's settings check, the dispatch authorisers and the executor, a missing
  workspace included.
- `Execution/AutomationExecutor.cs`, `ExecuteAsync`: the run is saved as Running before the workflow
  is compiled and started, and nothing ends it when one of those throws.
- `WebhookEndpointController.cs` and `TriggerAutomationController.cs`: neither catches
  `SettingsResolutionException`. The webhook's authenticator settings have the same gap.
- `TriggerAutomationController.cs` and `ReplayRunController.cs`: a missing workspace is a 500 too.

## Approach

**Retry only the automation that failed.** When an event matched several automations and one throws,
`TriggerEventHandler` logs it, writes a new outbox message with the same event aimed at that
automation only (`TargetAutomationId`), and carries on with the next. The new message is retried and
dead-lettered on its own.

- One match, or a message that is already aimed at one automation: the error is thrown on, so the
  message itself is retried, as today.
- Cancellation, a node that may not run automations and an engine that isn't running aren't one
  automation's error. They still stop the whole message.
- The new message has everything the first one had: payload, initiator and the chain of automations
  that caused the event. It also carries the first message's ID and created time, and the check for
  events from before publishing uses those. Otherwise an automation that was unpublished and published
  again in between could start for an event from before.
- Its idempotency key is made from the first message's ID and the automation's ID. When a message is
  handled again (the site stopped before it was marked as done), the automations that already have a
  message of their own are left out, so they can't start from both.
- It is written straight to the outbox store, not through `IOutbox`. `IOutbox` refuses new messages
  when the queue is full, and this one replaces work that was already accepted.
- If it can't be written, the error is thrown on and the whole message is retried, so the event isn't lost.

**End the run.** Any error after the run record is made ends the run as Failed through
`FailRunBeforeStartAsync`, and the executor returns the run. It isn't retried: these errors come from
how the automation is set up, so a retry would only add a Failed run and an alert each time. The run
shows the error and can be replayed. Two cases in which the workflow does exist:

- The queue is full (`OutboxBackpressureException`): the workflow is saved and the engine's poller
  picks it up later, so the run goes on.
- Storing the workflow's ID on the run fails: the workflow is already running, so it is only logged.

**Endpoints.** The webhook answers 503 with a fixed text and logs the reason. A sender retries a 503,
while a 401 would tell it that its credential is wrong. Run now answers 400 with the reason. Run now
and replay answer 409 when the workspace is missing.

The obvious other way, one message per automation from the start, would write a message for every
automation on every event to cover a rare error.

## Tasks

- [ ] End the run as Failed when anything throws after the run record is made, and don't retry it.
- [ ] Retry only the automation that failed when an event matched several. Tests for one failing first,
  in the middle and last; two failing; unpublished, deleted or published again before the retry; the
  same message handled twice; a failed write; a retry that reaches the dead-letter state; what still
  stops the whole message. Add the rule to `docs/engineering-spec.md`.
- [ ] Answer 503 from the webhook and 400 from Run now when the trigger's settings don't resolve, and
  409 from Run now and replay when the workspace is missing.

## Out of scope

- Rate limits: an automation over its limit is still skipped when the event matched others.
- Trigger settings that don't resolve during dispatch: still skipped (#676).
- A workspace or service account that can't be found before the authorisers run: still skipped.
- A site that stops in the middle of an event: the automations it had already started run again when
  the event is handled again, as today.
- How the dispatcher polls, claims and counts messages (community PR #628 changes that).

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 22-12-2026: Retry only the automation that failed, with a message of its own (maintainer, approved approach)
- 22-12-2026: An error after the run record is made isn't retried (change-build, plan, agent)
- 22-12-2026: The retry is due at once and gets the full number of attempts, so with the first try that is one more than for a single automation (change-build, plan, agent)
- 22-12-2026: A rate limit still skips the automation when the event matched others, because the issue leaves it out and a burst would double the outbox (change-build, plan, agent)
- 22-12-2026: Cancelling the start itself leaves the run Running, as today. Startup recovery ends it (change-build, plan, agent)

## Follow-ups

## Log
