# The integration tests share one workflow engine host

> **Status:** Shipped in #756 into `v18/dev`. Ported to v19 in #757 and v17 in #758.

Branch `v18/feature/shared-engine-test-host`, cut from `v18/feature/filter-error-names-connection`
(#753). Source: tracker issue #735. Tests only: no product code changes.

## Problem

Twelve test classes in `Umbraco.Automate.Tests.Integration` each build their own WorkflowCore
host, with about 100 lines of the same setup copied between them. A new service the engine needs
has to be added in every copy.

## Approach

A new `WorkflowEngineHost` holds the setup, taken from `ActionRoutingHarness`: a real WorkflowCore
host and compiler on its own in-memory database, and a trigger handler to start runs with. Each
class starts its own and passes only what differs: its actions, its control-flow steps, engine
options and extra services. `ActionRoutingHarness` stays as a thin layer on top, so the five
classes that use it don't change.

What each class registered before, it still registers. The differences that matter:

| Class | Keeps |
| --- | --- |
| ApprovalOutcome | Fast event polling and no grey list (the WorkflowCore 3.9.0 lost event), and the repository hook that proves the approval event race is fixed |
| TerminalStepFailure | The same event workaround, Automate's retry handler, the real persistence provider with `RunFinalizer`, and the run cancellation step middleware |
| RunCancellation | The run cancellation step middleware and its own longer timeout |
| StepOutputOffload | The 512-byte inline limit |
| `ActionRoutingHarness` | Automate's retry handler, the lowercase filter and the optional retry interval |

The other classes use WorkflowCore's stock retry handler today and keep it.

## Tasks

- [x] Add `WorkflowEngineHost`, put `ActionRoutingHarness` on it and move the twelve classes over:
  ApprovalOutcome, ForEachIterationState, LoopConnectionFilter, LoopControlFlowCondition,
  ManualTriggerLogMessage, ManualTriggerRunScript, ParallelContainer, RunCancellation,
  SequentialForEachOrdering, StartAutomationChaining, StepOutputOffload, TerminalStepFailure.
  Same test names before and after, no assertion changed, and the moved classes pass several
  times in a row.

## Out of scope

- The waits. Each class keeps its own polling helpers and timeouts, since they differ in small
  ways and several were tuned for CI.
- `WorkflowCoreDiCompositionTests` and `WorkflowErrorHandlerCompositionTests`: the registration is
  what they test, so they keep building their own.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 22-12-2026: The shared setup is a new class under `ActionRoutingHarness` instead of a bigger
  `ActionRoutingHarness`, because recording branch outcomes and step errors only matters to the
  routing tests (change-build, plan, agent)

- 22-12-2026: The waits stay in each class instead of moving to the host, so every class keeps exactly the polling it had (change-build, task 1, agent)

## Follow-ups

## Log

- Task 1: `6ba6aa4a`. The same 319 integration test names before and after, all passing; no assertion, wait or test attribute changed. The 127 tests on the shared host passed 5 times in a row (36-37 s each). Review: PASS
