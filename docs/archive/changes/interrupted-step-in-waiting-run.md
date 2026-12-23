# A step cut short is no longer run again when another branch is waiting

> **Status:** Shipped in #828 into `v18/dev`. The follow-ups below are still open; the v19 and v17 ports are to come.

Branch `v18/feature/interrupted-step-in-waiting-run`, cut from `v18/dev`. Source: tracker issue #824.

## Problem

When a server crashes, or shuts down before a running step is done, Automate marks the run as Failed so
that the step isn't run twice. It makes an exception for a run with another branch waiting for an
approval or a delay. That run is kept and the step runs again, so an email or HTTP request can be sent
twice.

## Repro

`InterruptedWaitingRunTests`: real servers on one database.

1. Start a run with two parallel branches on server B: one waits for an approval, the other is busy with
   a long step.
2. Kill server B, or shut it down before the step is done. Start server A before or after that.
3. Expected: the step runs once and the run fails. Actual: `B:long, A:long`.

On a site: the same automation with a step of 45 seconds. Stop the site during the step and start it again.

## Cause

- `Persistence/Runs/InterruptedRuns.cs`, `RunsWithWaitingSteps`: counts every run with a waiting step as
  one that resumes by itself, also when it has a step that was cut short. Startup recovery, the hourly
  clean-up and the takeover of a dead server's lock all use it.
- A run that waits for an approval has the status Suspended. All three only look at runs that are Running
  or Pending, so they never see it.

## Approach

**Fail the run** (Rick, 23-12-2026), like every other interrupted run: one alert, not counted by the
circuit breaker, no step repeated. `InterruptedRuns` keeps the rule in one place for all three.

| Run | Its workflow | A step cut short | What happens |
| --- | --- | --- | --- |
| Running, Pending | any | yes | Fails, now also when a branch waits |
| Suspended | not suspended | yes | Fails (new) |
| Suspended | suspended | yes or no | Left alone: a user or a failed step suspended it |
| Any | any | no | As before |

"Cut short" is a step still Pending or Running. Whether a server is still busy with it is decided as
before, by heartbeats and locks.

The waiting steps of a failed run are cancelled, so an approval leaves the list of pending approvals. An
approval given later finds an ended workflow and starts nothing.

## Tasks

- [x] Fail a run with a step cut short, also when another branch waits, and cancel its waiting steps

## Out of scope

- Failing only the branch of the step that was cut short. Rick chose to fail the run.
- What startup recovery does for runs without a waiting branch.
- v17 and v19.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 23-12-2026: (change-build, task 1, agent) A step row left Running because its result couldn't be saved counts as cut short, even if a retry of the step succeeded. This is the rule for runs without a waiting branch. The effect: one failed save, then a restart days later, fails a healthy waiting run and cancels its approval. Alternative: close the old row on retry, or ignore it when a later attempt exists.
- 23-12-2026: (change-build, task 1, agent) Sleeping steps of the failed run are cancelled with a new text, "Step was sleeping when the run ended". Alternative: leave them Sleeping, as `RunFinalizer` does.
- 23-12-2026: (change-build, task 1, agent) A Suspended run with a cut-short step also fails when its workflow has already ended, not only when it is Runnable. That is the state a recovery that stopped halfway leaves behind. Alternative: Runnable only, and such a run stays Suspended.
- 23-12-2026: (change-build, task 1, agent) The change was written in the session itself, not by the builder agent, because the task said to do the work directly. The reviewer agent checked it.
- 23-12-2026: The rare false alarm after a failed save is accepted, and so are the cancelled sleeping steps
  and failing a Suspended run whose workflow has already ended (Rick)

## Follow-ups

All of these existed before this change.

- A server can crash after a step is saved as Completed but before the workflow's progress is saved.
  With another branch waiting, that step still runs again: nothing on the run shows it was cut short.
- A Suspended run whose workflow has ended, with no step Pending or Running, is found by neither
  startup recovery nor the hourly clean-up. It stays Suspended.
- `RunFinalizer` cancels steps that wait for an approval when a run ends, but leaves sleeping steps
  Sleeping.
- `SubmitApprovalController` answers 200 for a decision on a step that no longer waits. The decision
  does nothing, and the person who gave it isn't told.
- Porting to v17 and v19.

## Log

- PR: https://github.com/umbraco/Umbraco.Automate/pull/828
- Task 1: `a5fd0caa`. Unit 3,244 and integration 560 pass. Demo site, approval and delay runs, Ctrl+C and process kill: before the fix the slow step started again, now it starts once and the run fails. Reviewer: PASS in round 2.
