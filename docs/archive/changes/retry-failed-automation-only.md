# An error in one automation doesn't start the others again

> **Status:** Shipped in #792 into `v18/dev`. Two follow-ups are filed (below); the v19 and v17 ports are #793 and #794.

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

1. Publish three automations on Content Published: a good one, one that can't start, and another good
   one. To keep the second from starting, make the database refuse to save its runs (a SQL trigger on
   the run table).
2. Publish a content item once.
3. Expected: both good ones run once. Only the second is retried and then given up on.
   Actual: the first runs three times, the third never runs, and the event is dead-lettered for all.

More, through the same code:

- Give the second automation a For Each step whose collection is a configuration key that doesn't
  exist. Expected: one Failed run that says so. Actual: three runs left Running, and the good ones as above.
- Call a webhook, or choose Run now, when the trigger's settings use a configuration key that doesn't
  exist. Expected: a clean answer. Actual: a 500.
- Delete an automation's workspace in the database (the backoffice refuses to), then choose Run now or
  replay one of its runs. Expected: a clean answer. Actual: a 500.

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
- Cancellation, a node that may not run automations, a database that isn't ready and an engine that isn't running aren't one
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
`FailRunBeforeStartAsync`, and the executor returns the run. It isn't retried: most of these errors come
from how the automation is set up, so a retry would only add a Failed run and an alert each time. The run
shows the error and can be replayed. Two cases in which the workflow does exist:

- The queue is full (`OutboxBackpressureException`): the workflow is saved and the engine's poller
  picks it up once the queue has room, so the run goes on.
- Storing the workflow's ID on the run fails: the workflow is already running, so it is only logged.

**Endpoints.** The webhook answers 503 with a fixed text and logs the reason. A sender retries a 503,
while a 401 would tell it that its credential is wrong. Run now answers 400 with the reason. Run now
and replay answer 409 when the workspace is missing.

The obvious other way, one message per automation from the start, would write a message for every
automation on every event to cover a rare error.

## Tasks

- [x] End the run as Failed when anything throws after the run record is made, and don't retry it.
- [x] Retry only the automation that failed when an event matched several. Tests for one failing first,
  in the middle and last; two failing; unpublished, deleted or published again before the retry; the
  same message handled twice; a failed write; a retry that reaches the dead-letter state; what still
  stops the whole message. Add the rule to `docs/engineering-spec.md`.
- [x] Answer 503 from the webhook and 400 from Run now when the trigger's settings don't resolve, and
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
- 22-12-2026: Not retrying an error after the run record is made includes a short database failure while the workflow is being started. Such an event was retried before; now it ends as one Failed run that can be replayed. Retrying it would mean a Failed run for each attempt (change-build, task 1, agent)
- 22-12-2026: A Start Automation step reports the other automation as started when that one can't be compiled or started, as it already does for a filter error; the Failed run shows the error (change-build, task 1, agent)

- 22-12-2026: Whether an automation already has a retry is looked up for every event that isn't aimed at one automation, one indexed query each, because a second delivery can't be told from a first (change-build, task 2, agent)
- 22-12-2026: Accepted: two servers that handle the same message at the same moment can both write a retry for the failed automation, because the key's index isn't unique. It takes a delivery longer than the 5 minutes after which a claim counts as abandoned (change-build, task 2, agent)
- 22-12-2026: The webhook's 503 is logged as an error, and an unauthenticated caller can tell from it that a webhook automation has that ID, as it could from the 500 (change-build, task 3, agent)
- 23-12-2026: Two starts of the same version at the same moment both compiled it, and the second one threw "already registered". With errors no longer retried, that would have lost the event, so the second start now uses the definition the first one registered (review of the PR, agent)

## Follow-ups

- Run now and replay answer 500 when the automation is over its rate limit. Not new. Filed as #801.
- A run whose workflow was saved while the queue was full never gets its workflow instance ID, so it can't be suspended, resumed or terminated from the backoffice. Not new. Filed as #802.

## Log

Demo site: https://127.0.0.1:44306, `dotnet run --launch-profile DemoSite` in `demos/v18/Umbraco.Automate.DemoSite`.

- Before the fix, on the demo site (SQLite), one publish with three automations on Content Published and the
  second one broken: the first ran 3 times, the third never ran, and the one message was dead-lettered after 3
  attempts. With the For Each step, the second also had 3 runs left Running. The webhook and Run now with
  unresolved settings, and Run now and replay with a missing workspace, answered 500.
- Task 1: `5ba2905b`. 7 unit tests and the integration test failed before the fix. Review: FAIL on a run left Running when the caller had already cancelled, then PASS.
- Task 2: `0ef2a030`. 16 unit and 7 integration tests failed before the fix. The integration tests also pass on SQL Server (LocalDB), run by hand. Review: PASS.
- Task 3: `90ef1a23`. 5 controller tests and 1 integration test failed before the fix. Review: PASS.
- After the fix, on the demo site, the same steps: both good automations ran once, and the broken one's own message was dead-lettered after 3 attempts. With the For Each step there is one Failed run that names the missing key, and no retry. The webhook answers 503 without the reason, Run now 400 with it, and Run now and replay 409 for the missing workspace.
- Review of the PR: two starts at once no longer fail the second run. The new unit test failed before the fix.
- Final source: unit 3192 and integration 396 pass
