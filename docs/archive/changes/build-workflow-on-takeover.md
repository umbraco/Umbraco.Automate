# Let any server take over a run, even of an automation it never ran

> **Status:** Shipped in #812 into `v18/dev`. Three follow-ups still open and one filed (below); the v19 and v17 ports are to come.

Branch `v18/feature/build-workflow-on-takeover`, cut from `v18/dev`. Source: tracker issue #799.

## Problem

On a site with several servers, one server can't finish another server's runs if it hasn't run
that automation since it started. When the other server stops, those runs stay on Running. The
log fills with "is not registered" errors and the workflow goes into the outbox over and over:
9,657 errors in 5 minutes on the site where this was seen.

## Repro

`TwoNodeTakeoverTests.NodeStopsBetweenPasses_TheSurvivorCompletesTheRun`, without the lines in
`StartRunOnBAsync` that register the definition on node A:

1. Start node B, start a run on it, then start node A.
2. Stop node B between two steps.
3. Expected: node A runs the second step and the run completes. Actual: the run stays on Running
   until the test times out.

## Cause

WorkflowCore keeps workflow definitions in memory. A server adds one only at startup, for the runs
in flight at that moment
(`Umbraco.Automate/src/Umbraco.Automate.Core/Execution/WorkflowDefinitionRecovery.cs`), or when it
starts a run itself (`AutomationExecutor.StartRunAsync`). For an unknown definition,
`WorkflowExecutor.Execute` logs an error and returns without changing the instance. The instance
is still due, so WorkflowCore saves it and queues it again at once.

Found on the way, and needed for this fix:

- **A postponed instance would pile up wake-ups.** `EFCoreWorkflowPersistenceProvider.ScheduleCommand`
  adds a row every time. WorkflowCore's own EF provider keeps one per item, with a unique index.
  An instance that is postponed again and again would gain one more message on every round.
- **"Due" is off by the server's UTC offset.** `EFCoreWorkflowPersistenceProvider.GetRunnableInstances`
  gets local time from WorkflowCore's poller and compares it with UTC ticks. East of UTC a postponed
  instance counts as due at once; west of UTC, hours late.
- **The startup fallback registers the wrong version.** When the version's snapshot is gone,
  recovery compiles the current automation under the old workflow ID. The instance asks for the old
  version number, so it still isn't found.

A missing package doesn't stop a definition from building. `WorkflowCompiler` swaps the step for
`UnavailableStepBody`, which fails when it runs. For a run taken over during a rolling deployment
that would fail a run another server can finish.

## Approach

Put a decorator around WorkflowCore's `IWorkflowExecutor`. Only `WorkflowConsumer` and
WorkflowCore's synchronous runner execute instances, and both go through it. It has the instance
already, so a known definition costs one dictionary lookup. For an unknown one it calls code shared
with `WorkflowDefinitionRecovery`, and then:

| Outcome | What happens |
| --- | --- |
| Built, or registered by someone else meanwhile | Execute as normal |
| Automation deleted | Terminate the instance. Its run ends as Failed if it still exists; deleting an automation in the backoffice removes its runs too |
| Can't be built here: a step type isn't installed, its version is gone, or compiling fails | Leave it for another server: move `NextExecution` ahead and log one warning per definition per interval, next to the compiler's own warning for each missing step type |
| Error while loading the automation | Log it and try again after the same interval |

Moving `NextExecution` is what stops the loop: WorkflowCore's poller, on any server, picks the
instance up once it is due. Returning early without that is what causes the flood today. Throwing
isn't an option, because WorkflowCore then calls the persistence provider with no result.

## Tasks

- [x] Keep wake-ups for postponed instances on time and single: `GetRunnableInstances` compares in
      UTC, and `ScheduleCommand` skips a future command when the same item already has one that is
      still ahead and no later
- [x] Build an unknown definition before the engine executes an instance, with the four outcomes
      above, sharing the build code with `WorkflowDefinitionRecovery` and the "already registered"
      handling with `AutomationExecutor`; cover each outcome in `TwoNodeTakeoverTests`

## Out of scope

- A unique index on the scheduled command table. That needs a migration.
- What startup recovery does with a missing step type (it registers the definition and the step
  fails when it runs) or a definition that fails to compile (it terminates the instance).

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 23-12-2026: A run whose automation version was cleaned up is left for another server, not ended,
  because a running server may still have that version in memory (change-build, plan, agent)
- 23-12-2026: The retry interval is `Execution:DefaultRetryInterval` (30 seconds), but at least twice
  the poll interval, so WorkflowCore schedules the retry instead of queueing it in memory
  (change-build, plan, agent)

- 23-12-2026: A missing step type counts as can't be built on a takeover only; startup recovery still registers it and the step fails when it runs (change-build, task 2, agent)
- 23-12-2026: Startup recovery leaves runs whose automation version is gone; it used to register a definition nothing could use (change-build, task 2, agent)
- 23-12-2026: WorkflowCompiler's missing-step warning now says the step cannot run on this server, not that it will fail when it runs (change-build, task 2, agent)
- 23-12-2026: The new executor is a singleton, unlike WorkflowCore's own registration, because it remembers what it could not build (change-build, task 2, agent)

- 23-12-2026: The retry interval also applies after a failed database read, so a site with a long
  `DefaultRetryInterval` waits that long before it tries again (change-build, task 2, agent)
- 23-12-2026: Leaving a run whose version is gone on Running, and using `DefaultRetryInterval`: agreed. The version cleanup itself is a separate issue, #816 (Rick)

## Follow-ups

- When an automation is deleted while a run of it waits, a server that already knows the workflow
  still runs the steps that are left
- `InMemoryWorkflowPersistenceProvider.GetRunnableEvents` compares local time with UTC; only unit
  tests use that class
- Version cleanup can delete an automation version that a waiting run still needs: #816
- In a rolling deployment, a server that restarts without a step's package registers a definition
  whose step fails, so it can fail another server's run when it picks it up

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/812, comments read 23-12-2026 at the start

- Repro: with the registration lines removed, the test times out after 30 seconds.
- Task 1: `f21f9028`. Red 3 of 24, then green 24/24 in WorkflowPersistenceProviderTests; in-memory provider 12/12; TwoNodeTakeoverTests 3/3; review passed in round 1
- Task 2: `e77d7516`. Unit 58/58 and integration 20/20 in the touched classes; the step-type test passes 12 of 12 repeats and fails without postponing. Two demo servers on one SQL Server database in Distributed mode, server B killed while 8 runs waited: before, 8 runs stuck, 2,941 'not registered' errors and 4,301 queue rows in 75 seconds; after, 8 runs completed on server A with no errors. A step type only B has: runs waited with one warning pair per definition per 30 to 40 seconds, and completed once B was back. A deleted automation: instance terminated
- Finish: unit 3,226 of 3,226 and integration 471 of 471. Whole-branch review passed; its test limit
  and wording suggestions are in the last `refactor` commit.
