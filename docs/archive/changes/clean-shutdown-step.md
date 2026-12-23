# A clean shutdown no longer makes a step run twice

> **Status:** Shipped in #815 into `v18/dev`. Three follow-ups still open and one filed (below); the v19 and v17 ports are to come.

Branch `v18/feature/clean-shutdown-step`, cut from `v18/dev`. Source: tracker issue #800.

## Problem

When a server shuts down cleanly in the middle of a step, for example during a deployment, another
server runs that step again. An email or HTTP request can be sent twice. On a site with one server
the step isn't repeated, but the run is always marked Failed after the restart.

## Repro

`CleanShutdownTests`: real servers on one database, started and stopped by `WorkflowHostLifecycle`.

1. Start a run on server B, whose first step is still busy, then start server A.
2. Shut server B down.
3. Expected: the step runs once. Actual: `B:first, A:first`.

## Cause

- `Core/Execution/WorkflowHostLifecycle.cs` stops WorkflowCore as soon as shutdown begins. That cancels
  the running step, and saving the step run and the workflow fails on the same cancelled token.
  WorkflowCore doesn't wait for any of it: `QueueConsumer.Stop` waits for a task that has long ended.
- The workflow's lock is then released all the same, by WorkflowCore's `finally` and by
  `WorkflowLockProvider.Stop`. A released lock tells the next server that it is safe to carry on, so it
  starts from the last saved state: before the step.
- After a restart with no other server, `EFCoreStuckRunRecovery` fails every run that is Running, also
  one that was saved neatly between two steps.

## Approach

**Wait before stopping WorkflowCore, not after.** `WorkflowHostLifecycle` waits up to 20 seconds until
this server holds no workflow locks, and only then stops the engine. The engine's token isn't cancelled
until then, so a step that finishes is saved in the ordinary way. A lock covers the whole pass,
including the save. The wait begins when the application starts stopping, because the .NET host
stops its services one after another within one time limit (30 seconds by default).

| While shutting down | How |
| --- | --- |
| No new step starts | `ShutdownStepMiddleware` leaves the step to be run later |
| No new pass or poll starts | `WorkflowLockProvider` refuses new locks, as if another server held them |
| No workflow definition is built | `DefinitionBuildingWorkflowExecutor` stops loading the automation and leaves the run as it was |
| No new work is taken from the outbox | `ExecutionNodeEligibility` says no, so messages stay for another server |
| Starting servers leave this one's runs alone | The heartbeat goes on until the engine has stopped |

**A step that takes longer** is cancelled. Its lock is expired instead of released, which is what a
crash leaves behind, so the next server marks the run as Failed. The exception for crashes holds here
too, see Out of scope.

**After a restart** a run is carried on if its next pass is scheduled, its lock was released and none of its
steps was cut short.

Waiting around the engine's executor instead would miss the save that follows it.

## Tasks

- [x] Leave a run that was saved between two steps alone at startup, so the engine carries it on
- [x] Give running steps time to finish at shutdown, start nothing new, and leave the lock of a step that
  doesn't finish as after a crash

## Out of scope

- A setting for the 20 seconds.
- Runs with one branch waiting for approval or sleeping while a step in another branch takes longer than
  20 seconds. These resume after a crash, by a rule that #786 left alone, so they do here too, and the
  step is repeated.
- A host that is killed before the 20 seconds are over. The run then fails, as after a crash.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 23-12-2026: A step gets 20 seconds to finish, and a run whose step takes longer fails (change-build, plan, user)
- 23-12-2026: The time counts from when the application starts stopping, not from this service's turn
  to stop (change-build, plan, agent)
- 23-12-2026: A run that stopped between two steps is carried on after a crash too, not only after a
  clean shutdown. The database can't tell the two apart, and no step is repeated either way
  (change-build, plan, agent)
- 23-12-2026: Suspending, resuming or terminating a run is refused by the engine during shutdown, as when
  another server is busy with it (change-build, plan, agent)

- 23-12-2026: A lock that couldn't be released because of a database error is expired at shutdown. The
  save just before it may have failed as well, so its run fails rather than repeats a step
  (change-build, task 2, agent)
- 23-12-2026: Runs with another branch waiting keep the rule for crashes. Changing it would also change
  what happens after a crash, and #813 changes the same lines (change-build, task 2, agent)
- 23-12-2026: Building the definition of another server's run stops as soon as shutdown begins. Loading
  that took longer than the 20 seconds would otherwise have the run marked as Failed, though none of its
  steps was running (change-build, after merging #812, agent)
- 23-12-2026: The limit for runs with another branch waiting is accepted, #824 is about it. Carrying on a
  run between two steps is agreed, also when its version is gone and it stays on Running, see #816 (Rick)

## Follow-ups

- A step is repeated after a crash or a shutdown over 20 seconds if another branch of its run is
  sleeping or waiting for approval: #824
- An approval given in the moment a step starts to wait for it can still be missed at shutdown, if
  looking for it takes longer than 100 ms
- If saving a workflow fails because of a database error, WorkflowCore still releases its lock, so the
  step runs again
- A run that was created but hadn't started its first step is still marked Failed after a restart with
  no other server

## Log

- 23-12-2026: Task 1, aee07d3f. `StuckRunRecoveryTests` pass.
- 23-12-2026: Task 2, ea1a1140. `CleanShutdownTests` failed 5 of 5 before the fix, `B:first, A:first`, and
  pass after it. The parallel branch test passed 25 times in a row.
- 23-12-2026: Full suites on the branch: 3,201 unit and 476 integration tests pass.
- 23-12-2026: Demo site, stopped with Ctrl+C. Nothing running: 0.1 seconds. A 12-second step: ran once, and
  its run completed after the restart. A 45-second step: cancelled after 20.1 seconds, run Failed after the
  restart, step not repeated.
- 23-12-2026: Trial merge with #811, #812 and #813: no text conflicts. `CleanShutdownTests` needs
  `services.ReplaceWorkflowExecutor()` once #812 is in. With it all 532 integration tests pass.
- 23-12-2026: Reviewer: FAIL in round 1 (a flaky test and the limit now under Out of scope), PASS in round 2.
- 23-12-2026: Merged `v18/dev` with #811, #812 and #813, without conflicts. A run that a server can't build
  is handed over at shutdown, also when loading its automation is still going on after the 20 seconds. That
  last case failed the run before the fix.
- 23-12-2026: Full suites after the merge: 3,244 unit and 534 integration tests pass. Reviewer: PASS.
