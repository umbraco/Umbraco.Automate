# Send the failure alert for runs that recovery fails

> **Status:** Shipped in #811 into `v18/dev`. Two follow-ups still open (below); the v19 and v17 ports are to come.

Branch `v18/feature/recovered-run-alerts`, cut from `v18/dev`. Source: #798.

## Problem

When a server stops partway through a run, Automate later marks that run Failed. Nobody is told:
a notification channel set to alert on failure stays silent, and so does any package that listens
for completed runs. The run only shows up as failed to someone who opens the run list.

## Repro

1. Publish an automation with an email channel that notifies on Failed, and a step that takes a while.
2. Run it, and kill the site's process while the step is running.
3. Start the site again. The run is marked Failed with "Recovered after application restart —
   workflow was interrupted".
4. Expected: the failure email. Actual: nothing is sent.

## Cause

`InterruptedRuns.FailRunsAsync` fails these runs with set-based updates and never publishes
`AutomationRunCompletedNotification`, which `RunCompletedNotificationDispatcher` sends alerts from.
All three callers share it, and this change fixes all three:

- `EFCoreStuckRunRecovery`, when a site starts
- `EFCoreAbandonedRunCleanup`, every hour
- `EFCoreWorkflowLockStore`, when a server takes over from one that died

## Approach

`FailRunsAsync` stores an outbox message for each run it failed, in the same transaction, so a
crash straight afterwards loses nothing. It updates the runs one at a time: the count of a
single-row update says whether this server was the one that failed that run, which the count of a
set-based update can't. It writes the message row itself, because `DatabaseOutbox` uses its own
connection and refuses messages when the outbox is over its limit. A new message handler loads
the run and publishes `AutomationRunCompletedNotification`, so alerts and other listeners behave
as for any failed run.

The circuit breaker ignores these failures, both when the notification arrives and when it later
looks back at recent runs: a server that stopped says nothing about the automation. They are
recognised by their fixed error text. No column or migration is added.

## Tasks

- [x] Leave runs failed by recovery out of the circuit breaker, on arrival and in its look-back
- [x] Queue a message with each run recovery fails, and publish the completed notification from it

## Out of scope

- The "Recovered" alert on the next success. It follows from the run counting as failed, and stays.
- Runs that were failed by recovery before this change. They get no alert afterwards.
- Which runs recovery fails, and when.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 23-12-2026: The circuit breaker doesn't count these failures (Rick)
- 23-12-2026: The look-back leaves these runs out in GetRecentTerminalStatusesAsync itself, with no new parameter. Other callers of the public service method get the same answer; the breaker is the only one in this repo (change-build, task 1, agent)
- 23-12-2026: Runs are failed one per statement, in ID order, instead of all at once. Slower for a large batch, but the only plain way to know which runs this server failed (change-build, task 2, agent)
- 23-12-2026: Workflow instances are still ended in a statement of their own, before the transaction that fails the runs and stores the messages. In one transaction, a server joining meanwhile could still pick the instance up (change-build, task 2, agent)
- 23-12-2026: Startup recovery now fails runs 500 at a time, as the hourly clean-up already did, so no transaction gets too large. All their instances are ended first (change-build, task 2, agent)
- 23-12-2026: The alert is sent by a server that may run automations, as for any failed run. If a server's engine didn't start, its alerts wait for a restart or another server (change-build, task 2, agent)
- 23-12-2026: A listener that throws is logged and the message is not delivered again, so alerts already sent aren't repeated. An alert lost to such an error stays lost, as for other runs (change-build, task 2, agent)
- 23-12-2026: The handler sends nothing when the run has another outcome by then, because a server that was thought dead but wasn't has already reported that outcome (change-build, task 2, agent)
- 23-12-2026: A run that had finished, but whose server stopped before saving that, is still marked failed and now sends an alert too: accepted (Rick)

## Follow-ups

- The failed-run metric (`AutomateMetrics.RunFailed`) isn't raised for these runs either
- Alerts are sent one at a time on the outbox loop, so many interrupted runs and a slow mail server
  or webhook hold up new work on that server. A run that fails before it starts does the same today

## Log

- Task 1: `69e29e58`. New tests fail without the change and pass with it: 3 look-back tests on SQLite, 1 breaker test. Reviewer passed in one round
- Task 2: `c7780c4e`. 89 related integration tests and 6 handler tests pass, and 19 fail without the queueing. Reviewer passed after two rounds. SQL Server LocalDB, with and without READ_COMMITTED_SNAPSHOT: three clean-ups at once over 1,500 runs queued one message each. Demo site killed mid-step and restarted: one failure email, automation still Healthy with the breaker set to trip on one failure, and a real script failure did disable its automation
- Whole-branch review: `485cbd64`. Passed. Two points taken: startup recovery now ends every instance before it fails the first batch of runs, with a test that fails on the earlier version, and the comments and settings texts are more exact. SQL Server LocalDB again on this version, with and without READ_COMMITTED_SNAPSHOT: three startup recoveries at once, and three clean-ups at once, over 3,300 runs each, queued one message per run
