# An error in a connection's filter ends the run and says why

> **Status:** Shipped in #785 into `v18/dev`. Two follow-ups are filed (below); the v19 and v17 ports are #789 and #788.

Branch `v18/feature/filter-error-fails-run`, cut from `v18/dev`. Source: tracker issue #778.

## Problem

When the filter on a connection throws an error, the run doesn't say what went wrong. Under Retry,
the default error behaviour, it is worse: the whole step is retried, so an action that already
finished runs again every 30 seconds, without end, and the step's own retry limit isn't applied. A
failing filter after a Send Email step sends the email again each time.

## Repro

1. Manual automation: a Log step with the alias `first`, connected to a second Log step. Give the
   connection the filter `${ steps.first.message | truncate:-1 }` Equals `x`.
2. Publish it and choose Run now.
3. Expected: the run is Failed, its error names the connection, and the first step ran once.
   Actual: the run stays Running and the first step runs again every 30 seconds.

The same filter on the connection from the trigger (such as `${ trigger.method | truncate:-1 }` on a webhook trigger):
expected, a Failed run that names the connection. Actual: Run now answers with a 500 and the run stays
Running with nothing to run it. It can't be terminated either. An automatic trigger's message is
retried, each retry adding another run.

## Cause

- `Execution/FilteredConnectionOutcome.cs`, `FilteredOutcomeStepBody.RunAsync`: the filters are
  checked after the step's body has run, in the same engine step. An error there makes the engine
  retry, or on resume re-run, the body as well.
- `Execution/AutomateRetryHandler.cs`: a filter's error is retried like any other, and nothing
  counts the attempts, because `ActionStepBody.SelectFailureToThrow` never sees it.
- `Execution/RunFinalizer.cs`: takes the run's error from a failed step, and there isn't one. Under
  Compensate the run even ends as Completed.
- Same cause, fixed here: a container's Done connection and connections into a container's body
  (`Execution/ControlFlow/ContainerBranchEdge.cs`), and If and Switch exits. These steps have no
  error behaviour of their own, so they always retried, without a limit. While, If, Switch and an
  empty For Each also added a step row for each retry.
- Same kind, other path, fixed here: `AutomationExecutor.EvaluateTriggerFilter` lets the error out
  after the run record is created.

## Approach

**Never run finished work twice.** Before `FilteredOutcomeStepBody` checks the filters it records on
the execution pointer that the body is done and with which outcome. If the engine comes back to the
step after a filter threw (a resume or a retry), the body is skipped and only the filters are
checked. This is a small persistence object next to `SleepPersistenceData`. It doesn't cover a site
that stops in the middle of a step: WorkflowCore stores nothing from that pass, for any step.

**End the run.** A new WorkflowCore step middleware, `ConnectionFilterErrorMiddleware`, catches
`ConnectionFilterException` from any step, which covers ordinary connections, Done connections and
connections into a body in one place. Under Retry it throws it on as a
`NonRetryableStepFailureException`, which `AutomateRetryHandler` already ends the run on. Terminate,
Suspend and Compensate get the error as it is, so they behave as chosen. Steps without an error
behaviour (If, Switch, containers) count as Retry, as they do in the engine.

**Say why.** The middleware adds the message to the log of the step the connection leaves from, which
stays Completed, and puts it on the execution pointer. `RunFinalizer` uses that as the run's error,
fails a Compensate run that has one, and also shows it on a run the error suspended; resuming clears
it. A container that has no step row yet gets one, so there is a log to add it to.

**A database failure is not the filter's fault.** A filter can load a large step output from the
database. When the error is, or wraps, a `DbException`, the check alone is retried under Retry, within
the step's retry limit (the default limit for If, Switch and containers), then it ends the run.

**Trigger.** `EvaluateTriggerFilter` names the connection as the other paths do, and the executor
fails the run through `FailRunBeforeStartAsync`.

The obvious other way, a flag on `FilteredOutcomeStepBody` alone, would miss connections into a
container's body, which the containers check themselves.

## Tasks

- [x] End the run when the filter on a connection between steps throws, without running the step's
  work again, and show the error on the run and in the step's log. Covers ordinary connections, If
  and Switch exits, Done connections and connections into a For Each, While and Parallel body; all
  four error behaviours; resume; parallel branches; cancellation; a database failure while checking.
- [x] Fail the run before it starts when the filter on a connection from the trigger throws.

## Out of scope

- Other errors after the run record is created, such as a compile error, and everything in
  `TriggerEventHandler`: #698 covers those.
- The wording of the error, beyond what #734 set.
- Errors from bindings that aren't on a connection's filter, such as an If step's own condition.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 22-12-2026: A connection filter's error ends the run at once under Retry; the step stays Completed, the run's error names the connection, and the step's log has it too (change-build, plan, user)
- 22-12-2026: A run suspended by a filter's error doesn't run the finished step again when resumed; only the filter is checked again (change-build, plan, agent)
- 22-12-2026: A run suspended by a filter's error shows the error while it is suspended, because every step on it says Completed (change-build, plan, agent)
- 22-12-2026: A database failure while a filter is checked is retried within the step's retry limit, without running the step again (change-build, plan, agent)
- 22-12-2026: The error of a filter whose own call timed out counts as the filter's error; only cancelling the run's own token doesn't. Otherwise such a filter would be retried without end (change-build, task 1, agent)
- 22-12-2026: While, For Each and Parallel get a Completed step row when a connection into their body fails before they wrote one, so there is a log to show the error in (change-build, task 1, agent)
- 22-12-2026: When several filters fail in parallel branches under Compensate, the run shows the first error (change-build, task 1, agent)
- 22-12-2026: Accepted: connections into a container's body share one limit for database retries over the whole loop (change-build, task 1, agent)
- 22-12-2026: Accepted: a filter that uses `previous` in a parallel branch and is checked again can see another branch's step as `previous`. Steps in parallel branches should refer to each other by alias already (change-build, task 1, agent)
- 22-12-2026: Accepted: terminating a run that a filter's error suspended keeps the filter's error on the Cancelled run (change-build, task 1, agent)
- 22-12-2026: A Start Automation step reports the other automation as started when that automation's trigger filter throws, as it already does for a filter with an unknown alias; the failed run shows the error (change-build, task 2, agent)

## Follow-ups

- Resuming a run starts the engine before the run is saved as Running. If the engine is faster, the run can say Running while its workflow is suspended, and it can't be resumed again. Not new, and unlikely. Filed as #796.
- When a step or a filter ends the run, an approval waiting in another branch stays Waiting for input. Not new. Filed as #797.

## Log

Demo site: https://127.0.0.1:44301, `dotnet run --launch-profile DemoSite` in `demos/v18/Umbraco.Automate.DemoSite`.

- Before the fix, on the demo site: the step before a throwing filter ran 3 times in 75 seconds with the run still Running (`run-before.png`); a throwing filter on a trigger connection answered Run now with a 500 and left the run Running (`trigger-before.png`). Click path: Automation > Runs > the run.
- Task 1: `8beba13a`. 23 of 28 engine tests failed before the fix. Review: FAIL on a leftover line in the staged copy only, then PASS. Demo site, Management API: a throwing filter after a step, on an If exit and on a Done connection each end the run as Failed at once with every step run once; with Suspend the run is Suspended with the error, and resuming doesn't run the step again. `run-after.png` and `step-log-after.png` (Automation > Runs > the run > Details)
- Task 2: `79dea47f`. 7 unit tests and 1 integration test failed before the fix. Review: PASS. Demo site: Run now answers 202 and the one run is Failed with the error (`trigger-after.png`)
- Final source: unit 3153 and integration 387 pass
