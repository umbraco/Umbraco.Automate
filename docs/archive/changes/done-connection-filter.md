# A filter on a container's Done connection decides whether the next step runs

> **Status:** Shipped in #748 into `v18/dev`. One follow-up still open (below); the test for a filter that throws once came with #753. The v19 and v17 ports are #750 and #751.

Branch `v18/feature/done-connection-filter`, cut from `v18/dev`. Source: tracker issue #731.

## Problem

An editor can add a filter to the connection from a For Each, While or Parallel step's **Done**
exit to the next step. The canvas saves it, but the next step runs whether or not the condition
is met. Filters on every other connection work.

## Repro

1. Manual automation: For Each over a small list, with a Log step in its body.
2. Connect the For Each's Done exit to another Log step, and add a filter to that connection
   that isn't met, such as `no` Equals `yes`.
3. Publish it and choose Run now.
4. Expected: the Done step doesn't run and the run completes. Actual: the Done step runs.

The guard is an engine test that drives a real WorkflowCore host through `WorkflowCompiler`.

## Cause

- `Umbraco.Automate.Core/Execution/WorkflowCompiler.cs`: `WireTransitions` skips every
  connection that starts at a container. `WireContainerChildren` then wires the Done step with a
  plain `ValueOutcome`, which has no filter. By then the filter is already gone: `GraphAnalyzer`
  reduces the Done connection to a target step ID.
- Not affected: filters on connections into a container's body (`ContainerBranchEdge`), and on
  connections from any other step (`FilteredConnectionOutcome`, added in #687).

## Approach

`GraphAnalyzer` picks which Done connection counts, so it also hands over that connection's
filter in `ContainerScope`. `WireContainerChildren` wires the Done step with a
`FilteredConnectionOutcome` when there is a filter. `ControlFlowWorkflowStep` already wraps its
body for such outcomes (`ConnectionFilteringWorkflowStep`), and `FilteredOutcomeStepBody` only
evaluates once the body proceeds, which a container does once, when it has finished. The filter
sees the iteration context the container itself runs in, so a container nested in a loop can read
the outer loop's `loop.*`. When the filter isn't met no next step is started, and the run (or the
outer iteration) completes.

Without a filter, and for containers saved before the Done handle existed (their next step comes
from convergence), the plain `ValueOutcome` stays exactly as it is.

Looking the filter up again in the compiler was the other way. It would repeat the "first Done
connection wins" rule in a second place.

## Tasks

- [x] Evaluate the filter on the Done connection. Engine tests: For Each, While and Parallel,
  each with the filter met and not met, and a container nested in a For Each whose Done filter
  reads the outer `loop.item`. Compiler and graph tests: only the picked Done connection's filter
  counts, and a container with no Done connection keeps its plain outcome. Update
  `docs/control-flow-architecture.md`.

## Out of scope

- Naming the connection when its filter throws (#734, built on top of this).
- Filters on connections that legacy containers converge through.
- Showing filtered-out steps as skipped in the run panel.
- Any public API change: everything touched is internal.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 22-12-2026: The engine tests reuse ActionRoutingHarness, which now also registers For Each, While and Parallel, instead of copying another host setup (change-build, task 1, agent)
- 22-12-2026: A Done filter that throws makes the container retry, as a throwing filter already does on an If or Switch step; before, it was ignored (change-build, task 1, agent)

## Follow-ups

- Test a Done filter that throws once and then passes: the body isn't run again and the Done step runs once. Fits #734.
- Each retry after a throwing filter adds another Completed row to the run for a While (and for a For Each with nothing to loop over), as If and Switch already do.

## Log

Demo site: https://localhost:44303, `dotnet run --launch-profile DemoSite` in `demos/v18/Umbraco.Automate.DemoSite`, now stopped.

- Task 1: `a750ff51`. New engine tests ContainerDoneFilterTests: 5 failed / 4 passed on the old code (the Done step ran although its filter wasn't met), 9/9 after. Full suites after: unit 3077/3077, integration 313/313. Demo site, through the Management API with a real login, before: the step after the For Each ran with an unmet filter, and a nested For Each's Done step ran for all three outer items; after: it didn't run, and the nested one ran for beta only; every run Completed. Review (task and whole change): PASS, round 1.
