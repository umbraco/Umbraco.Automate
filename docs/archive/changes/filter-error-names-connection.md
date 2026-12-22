# An error in a connection's filter says which connection it is

> **Status:** Shipped in #753 into `v18/dev`. One follow-up still open (below); the v19 and v17 ports are #754 and #755.

Branch `v18/feature/filter-error-names-connection`, cut from `v18/feature/done-connection-filter`
(#748). Source: tracker issue #734.

## Problem

When the filter on a connection throws an error, the step it leaves from fails, and the logged
error is only the filter's own, such as "Specified argument was out of the range of valid values".
On a step with several filtered connections, nobody can tell which filter to fix.

## Repro

1. Manual automation: a Log step whose message is `hello`, with two connections to two more
   steps. Give one connection a filter that throws: `${ steps.<alias>.message | truncate:-1 }`
   Equals `x`. Give the other a filter that works.
2. Publish it, choose Run now, and read the site log.
3. Expected: the "raised error on step" entry names the connection. Actual: it has only the
   filter's own message.

The same goes for a filter on an If or Switch exit, on a container's Done connection, and on a
connection into a container's body.

## Cause

- `Execution/FilteredConnectionOutcome.cs`: `Passes` lets the filter's exception out as it is, and
  the outcome only knows the next step's index.
- Same cause: `Execution/ControlFlow/ContainerBranchEdge.cs`, `AnyEdgePasses`, which For Each,
  While and Parallel use for the connections into their body. Fixed here, same fix.
- Not the same: filters on connections from the trigger. `AutomationExecutor` evaluates those
  before the workflow starts, on another path.

## Approach

A small internal `ConnectionFilterException` wraps what one connection's filter threw. Its message
is `The filter on the connection to 'Send mail' (sendMail2) failed: <the filter's own message>`,
with the original as the inner exception. Step names can repeat but aliases can't, so the message
has both, written as publish validation already writes a step. The compiler knows both and hands
the description to `FilteredConnectionOutcome` and `ContainerBranchEdge`. The original message
stays in the text because WorkflowCore logs and records only the message.

The wrapper must not change what happens next. WorkflowCore never looks at the exception's type;
`AutomateRetryHandler` does, so it judges the inner exception, and so does
`DefaultStepErrorClassifier`. An `OperationCanceledException` is never wrapped.

## Tasks

- [x] Wrap a throwing filter's error in one that names the connection, for ordinary steps, If and
  Switch exits, a container's Done connection and connections into a container's body. Unit tests
  for the message, cancellation, the retry handler and the classifier. Engine tests: the error
  names the right connection, and a Done filter that throws once and then passes runs the Done
  step once without running the body again.

## Out of scope

- Showing the error on the run. Today a run whose filter throws says "Workflow terminated", or
  stays Running under Retry, and the filter's error is only in the site log. See Follow-ups.
- How the failure is handled: error behaviour, retries and categories stay as they are.
- Filters on connections from the trigger.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 22-12-2026: Connections into a container's body are covered too, because they had the same
  unnamed error and take the same small change (change-build, plan, agent)

- 22-12-2026: DefaultStepErrorClassifier unwraps the error as asked in the brief, although no connection filter's error reaches it today; it is a safeguard (change-build, task 1, agent)
- 22-12-2026: A connection into a container's body whose target step no longer exists is named by the step's ID, because such an automation still compiles (change-build, task 1, agent)

## Follow-ups

- A run whose connection filter throws doesn't show why: the run says "Workflow terminated", or
  stays Running under Retry with no limit on retries, and the step shows Completed. Confirmed on a
  v18 demo site.

## Log

Demo site: https://localhost:44303, `dotnet run --launch-profile DemoSite` in `demos/v18/Umbraco.Automate.DemoSite`.

- Task 1: `171bd405`. 4 of the 6 engine tests failed before the fix; unit 3092 and integration 319 pass. Demo site, Management API: a throwing filter after a step, on an If exit, on a Done connection and into a loop body; the site log named none of the connections before and each one after. Run status unchanged. Review: PASS
