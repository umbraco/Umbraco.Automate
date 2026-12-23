# A resumed run no longer gets stuck on Running

> **Status:** Shipped in #813 into `v18/dev`. Five follow-ups still open (below); the v19 and v17 ports are to come.

Branch `v18/feature/resume-run-status`, cut from `v18/dev`. Source: tracker issue #796.

## Problem

After you resume a suspended run, it can stay on Running for good although its workflow has already
stopped again. A run that suspended again can't be resumed any more, because only a suspended run
can. A run that finished shows as still running. Terminating a run just as it finishes has the same
fault: the run ends up Cancelled although it completed.

## Repro

It needs very quick timing, so a test makes the engine win the race every time
(`RunLifecycleRaceTests`, on a real WorkflowCore engine):

1. Run an automation whose only step fails, with the error behaviour Suspend. The run is Suspended.
2. Resume it, and let the engine finish its work before Resume saves the run.
3. Expected: Suspended again if the step fails again, Completed if it succeeds. Actual: Running.

For Terminate: let the run complete after Terminate has read it. Expected: Completed. Actual:
Cancelled.

## Cause

- `Core/Runs/AutomationRunService.cs`, `ResumeRunAsync`: resumes the workflow, then saves the run as
  Running from the copy it read before. Whatever `RunFinalizer` saved in between is overwritten.
- Same cause, fixed here: `SuspendRunAsync` and `TerminateRunAsync` in the same class.
- Same cause on the engine's side, fixed here because the fix is the same: `RunFinalizer` (both the
  end of a run and its suspension) and `ActionStepBody` (a step that starts or stops waiting for
  input) read the run, then save it. A Terminate in between was overwritten, so a cancelled run could
  come back as Suspended, Running or Completed.

## Approach

**Change the status only if it is still the expected one.** `IAutomationRunRepository` (internal)
gets `TryUpdateStatusAsync`: one database statement that writes a run's status, error and completion
time only while the stored status is one of those expected, and says whether it did. No migration.

**Resume** checks that the workflow is suspended, changes the run from Suspended to Running, then
resumes the workflow. A run waiting for an approval has a Runnable workflow, so it is refused before
its status changes. If the engine refuses, the run goes back to Suspended with the error it had, but
only while it is still Running. Of two resumes at once, one changes the status; the other is refused
as for a run that isn't suspended. With the outbox full, the engine has already saved the workflow as
runnable and its poller queues it later, so that counts as resumed. After any other error the
workflow decides: still suspended means the run goes back too and the error is passed on.

**Suspend and Terminate** use the same statement, so a run that finished in between keeps its status.

**A stopped server's lock.** A server can stop after it suspended a workflow but before it gave up
its lock. The next server to take that lock fails the run if it is Running, which a run being resumed
now is. `InterruptedRuns.FailAbandonedRunAsync` therefore leaves a run alone when its workflow is
suspended: no step was cut short, so there is nothing to fail.

The obvious other way, holding the workflow's lock around the whole resume, doesn't work: the engine
takes that same lock itself.

## Tasks

- [x] Resume a run without overwriting what the engine did meanwhile, including two resumes at once, a
  run waiting for an approval, a refusal, a full outbox, any other error, and a lock left behind by a
  stopped server.
- [x] Suspend and terminate a run without overwriting a status it reached meanwhile.
- [x] Do the same where the engine itself changes the run's status (`RunFinalizer`, `ActionStepBody`),
  so it can't undo a Terminate.

## Out of scope

- What Suspend does when the engine is busy with the run: it still marks the run Suspended and the
  workflow carries on.
- A server that stops between changing the run to Running and resuming the workflow, a gap of a few
  milliseconds. With no other server running, the run is recovered at the next start like any
  interrupted run. With another one running it stays on Running until someone suspends it, after
  which it can be resumed.
- The steps Terminate cancels, and the notifications it does or doesn't send.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 23-12-2026: Change the status first and put it back if the engine refuses, rather than read the run again after resuming (change-build, plan, user)
- 23-12-2026: A full outbox counts as resumed, instead of a 500 (change-build, plan, user)
- 23-12-2026: Taking over a stopped server's lock no longer fails a run whose workflow is suspended. Otherwise changing the status before resuming would let the resume itself fail the run (change-build, task 1, agent)
- 23-12-2026: When the engine reports an error but the workflow is no longer suspended, that counts as resumed and the error is only logged (change-build, task 1, agent)
- 23-12-2026: When it can't be read whether the workflow was resumed, the run goes back to Suspended, because that corrects itself when the workflow ends and Running doesn't (change-build, task 1, agent)
- 23-12-2026: Terminating a run that ended meanwhile is refused with the answer a finished run gets, and leaves its steps and workflow alone (change-build, task 2, agent)
- 23-12-2026: `RunFinalizer` and `ActionStepBody` use the same check, and send no notification when a user changed the run first (change-build, task 3, agent)
- 23-12-2026: Leaving a suspended run alone when a stopped server's lock is taken over: agreed (Rick)
- 23-12-2026: The gap when a server stops between the two resume steps while another one is running: accepted, no separate issue (Rick)

## Follow-ups

- A resume cut off by a server stopping, with another server running, leaves the run on Running until someone suspends it (see Out of scope).
- A run suspended by a failed step ends as Failed after a resume, even when the step then succeeds, because the first attempt still counts as a failed step.
- Terminate writes back the waiting steps it read earlier, so an approval decided in between shows as cancelled.
- `EFCoreWorkflowPersistenceProvider` treats every database update error as a concurrent save and drops it, so a resume can report success with the workflow still suspended.
- The run window reloads once after Resume, so it keeps showing Running when the run has suspended again a moment later.

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/813

- Task 1: `d2e04c02`. The resume races fail before and pass after, on a real engine. The two-server test fails without the lock change.
- Task 2: `c396f305`, then `25b5cd3c` and `e3171296` from the review. The terminate race fails before and passes after.
- Task 3: `5d3a1248`. Three terminate races against the engine fail before and pass after.
- Whole branch: one review instead of one per task. It failed on two points and passed after they were fixed.
- Full suites pass: 3208 unit, 480 integration, 7 CMS integration. The new queries also passed a throwaway test on SQL Server LocalDB.
- Demo site (SQLite): resume of a failing step, two resumes at once, approval, suspend and terminate all behaved.
