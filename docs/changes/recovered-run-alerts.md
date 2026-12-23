# Send the failure alert for runs that recovery fails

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
- [ ] Queue a message with each run recovery fails, and publish the completed notification from it

## Out of scope

- The "Recovered" alert on the next success. It follows from the run counting as failed, and stays.
- Runs that were failed by recovery before this change. They get no alert afterwards.
- Which runs recovery fails, and when.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 23-12-2026: The circuit breaker doesn't count these failures (Rick)
- 23-12-2026: The look-back leaves these runs out in GetRecentTerminalStatusesAsync itself, with no new parameter. Other callers of the public service method get the same answer; the breaker is the only one in this repo (change-build, task 1, agent)

## Follow-ups

- The failed-run metric (`AutomateMetrics.RunFailed`) isn't raised for these runs either
- Alerts are sent one at a time on the outbox loop, so many interrupted runs and a slow mail server
  or webhook hold up new work on that server. A run that fails before it starts does the same today

## Log

- Task 1: `69e29e58`. New tests fail without the change and pass with it: 3 look-back tests on SQLite, 1 breaker test. Reviewer passed in one round
