# An error in a connection's filter ends the run and says why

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

The same filter on the connection from the trigger (`${ trigger.<field> | truncate:-1 }`):
expected, a Failed run that names the connection. Actual (from reading the code, to be proven by a
test first): the run stays Running with nothing to run it, and an automatic trigger's message is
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
step for any reason (a resume, a retry, a cancelled host), the body is skipped and only the filters
are checked. This is a small persistence object next to `SleepPersistenceData`.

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

- [ ] End the run when the filter on a connection between steps throws, without running the step's
  work again, and show the error on the run and in the step's log. Covers ordinary connections, If
  and Switch exits, Done connections and connections into a For Each, While and Parallel body; all
  four error behaviours; resume; parallel branches; cancellation; a database failure while checking.
- [ ] Fail the run before it starts when the filter on a connection from the trigger throws.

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

## Follow-ups

## Log
