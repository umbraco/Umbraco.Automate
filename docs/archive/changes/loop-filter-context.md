# Connection filters inside a loop body see the loop context

> **Status:** Shipped in #687 into `v18/dev`. Four follow-ups still open (below); the v19 and v17 ports are #707 and #706.

Branch `v18/feature/loop-filter-context`, cut from `v18/dev`. Source: tracker issue #638.

## Problem

Inside a For Each (or While, or Parallel) body, a filter on the connection between two body
steps can't see `loop.item`, `loop.index`, or the outputs of earlier steps in the same
iteration. They resolve to an empty string, so the filter gives the wrong answer, the next
step is skipped, and the run still reports Completed. If and Switch conditions inside a loop
body have the same gap.

## Repro

1. Manual automation: a step that returns a collection, then a For Each over it.
2. In the body: Step A, then Step B. On the A → B connection, add the filter
   `${ loop.item.status }` Equals `Meets` (or anything that reads `loop.*`, or
   `${ steps.a.someOutput }`).
3. Run it with an item whose status is `Meets`.
4. Expected: Step B runs. Actual: Step B is skipped, because `loop.item.status` resolved to `""`.

The guard is an engine test that drives a real WorkflowCore host through `WorkflowCompiler`
and asserts that Step B runs for matching items and not for the others.

## Cause

- `Umbraco.Automate.Core/Execution/WorkflowCompiler.cs:367-370` (`WireTransitions`): a
  filtered connection becomes a `ValueOutcome` whose lambda calls
  `BindingDataBuilder.Build(data, null, null, hydrationCache)`. WorkflowCore only gives that
  lambda the workflow data, not the execution pointer, so it has no `ForEachIterationContext`.
  Without one, `BindingDataBuilder` adds no `loop` key and skips the iteration-scoped step
  outputs (layer 2), so both `loop.*` and `steps.<body step>.*` are missing.
- Same cause: `Execution/ControlFlow/IfStepBody.cs:40` and `SwitchStepBody.cs:41` build the
  binding data without `context.Item`. Fixed here.
- Not affected: filters on edges leaving a container (`ContainerBranchEdge`, evaluated by the
  container body with the iteration context) and `ActionStepBody`'s own bindings.

## Approach

The step that a filtered connection leaves evaluates the filter itself, right after its body
runs, where `context.Item` holds the iteration context. `WorkflowCore` calls
`ExecutionResultProcessor.ProcessExecutionResult` with the step's `ExecutionResult` straight
after the body runs, and each outcome's `IStepOutcome.Matches(result, data)` sees only that
result. So:

- In `WireTransitions`, a step with at least one filtered outgoing connection gets a small
  internal `IStepOutcome` (one per connection) in place of `ValueOutcome`, and its workflow
  step (`ActionWorkflowStep` / `ControlFlowWorkflowStep`) wraps its body so that, when the
  body proceeds, it evaluates each filter with
  `BindingDataBuilder.Build(data, context.Item as ForEachIterationContext, collectionCache, hydrationCache, ct)`
  and sets `OutcomeValue` to a record holding the body's outcome plus the connections that
  passed. Each outcome then matches on that, with the same outcome-value rules as
  `ValueOutcome` (null matches any outcome).
- The step's `AfterExecute` puts the plain outcome back on `pointer.Outcome`, so nothing new
  is persisted and an older patch can still read the run.
- Outside a loop `context.Item` is null, so filters there behave exactly as today.
- `IfStepBody` and `SwitchStepBody` pass `context.Item as ForEachIterationContext` and the
  collection cache to `BindingDataBuilder.Build`.

A WorkflowCore step middleware could do the same evaluation, but it runs for every step and
test harnesses that build the engine without it would silently fall back to the bug; keeping
it on Automate's own workflow step classes makes it part of the compiled definition.

## Tasks

- [x] Evaluate filtered connections with the step's iteration context: the outcome type, the
  body wrapper and `AfterExecute` unwrap on `ActionWorkflowStep` and `ControlFlowWorkflowStep`,
  wired from `WireTransitions`. Update the `WorkflowCompilerTests` filter tests and add an
  engine test: a For Each body edge filtered on `loop.item`, `loop.index` and an
  iteration-scoped step output runs the downstream step only for matching items.
- [x] Pass the iteration context and collection cache in `IfStepBody` and `SwitchStepBody`
  (compiler passes `_collectionCache`). Engine tests: an If and a Switch inside a For Each
  whose conditions read `loop.item` route each iteration correctly.

## Out of scope

- Warning when a binding path in a condition doesn't resolve.
- Showing filtered-out steps as skipped in the run panel.
- Filters on a container's Done edge (see Follow-ups).
- Any public API change: everything touched is internal.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 21-12-2026: Filters are evaluated by a wrapper around the step body, set up by Automate's own
  workflow step classes, not inside each step body or a global step middleware, so every step
  type gets it from one place (change-build, plan, agent)
- 21-12-2026: The wrapped outcome carries the set of connections that passed, not a single
  outcome value, because two connections can share an outcome with different filters
  (change-build, plan, agent)
- 21-12-2026: A filter that throws now fails inside the step body (step error behaviour applies; under Retry the completed action re-runs) instead of silently ending the run Completed from the outcome lambda (change-build, task 1, agent)
- 21-12-2026: Filter evaluation uses context.CancellationToken (was None) (change-build, task 1, agent)
- 21-12-2026: Tests for If and Switch live in a new class LoopControlFlowConditionTests that repeats the host setup of LoopConnectionFilterTests rather than sharing a harness (change-build, task 2, agent)

## Follow-ups

- Filters on a container's Done edge look ignored: `WireTransitions` skips container sources and `WireContainerChildren` adds an unfiltered convergence outcome. Not verified by a run; a different cause from this fix.
- Warn when a binding path in a condition doesn't resolve, and show filtered-out steps as skipped in the run panel (the optional extras from #638).
- Name the connection when its filter throws, so the run's error says which filter broke (whole-feature review suggestion).
- A shared engine-host harness for the integration tests that each build their own WorkflowCore host (12 classes now).

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/687

Demo site: per-task smokes used the engine tests (WorkflowCompiler + real WorkflowCore host). The repro was then run on the demo site (`demos/v18/Umbraco.Automate.DemoSite`, `dotnet run --launch-profile DemoSite --urls https://localhost:44397`), now stopped.

- Task 1: `d49d233b`. New engine test LoopConnectionFilterTests (WorkflowCompiler + real WorkflowCore host, the real entry point; no demo site) red on old code (item:beta and index:2 never ran), green after; WorkflowCompilerTests + FilteredOutcomeStepBodyTests 15/15; Execution unit tests 370/370; ForEach/ApprovalOutcome/ActionRouting/Parallel integration 28-42 green; slnx build OK; reviewer PASS round 2
- Task 2: `ea956d1c`. New engine tests LoopControlFlowConditionTests (WorkflowCompiler + real WorkflowCore host, the real entry point; no demo site, coordinator checks separately) red on old code (If routed all items false, Switch all default), green after; with LoopConnectionFilterTests, SequentialForEachOrdering, UnknownBindingFilterControlFlow integration 9/9; If/Switch/WorkflowCompiler unit 21/21; slnx build OK 0 errors; reviewer PASS round 1
- Repro on the demo site: an imported automation (Manual → Run Script returning items a/Meets, b/Fails, c/Meets → For Each → Log A → Log B, filter `${ loop.item.status }` Equals `Meets` on A → B, plus an If on the same condition), published and run with Run now. Before the fix (dce70f14): run Completed, Log B ran 0 times, If false for all three. After (d8fa89b3): Log B ran for a and c only, If true for a and c, false for b.
- Whole-feature review: PASS, no findings above Suggestion. Doc line added to `docs/control-flow-architecture.md`.
