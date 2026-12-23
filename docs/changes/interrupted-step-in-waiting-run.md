# A step cut short is no longer run again when another branch is waiting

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

- [ ] Fail a run with a step cut short, also when another branch waits, and cancel its waiting steps

## Out of scope

- Failing only the branch of the step that was cut short. Rick chose to fail the run.
- What startup recovery does for runs without a waiting branch.
- v17 and v19.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

## Follow-ups

## Log
