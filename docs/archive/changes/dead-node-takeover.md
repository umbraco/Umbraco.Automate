# Fail runs abandoned by a node that died, instead of repeating their steps

> **Status:** Shipped in #786 into `v18/dev`. Four follow-ups are filed (below); the v19 and v17 ports are #790 and #791.

Branch `v18/feature/dead-node-takeover`, cut from `v18/dev`. Source: issue #670.

## Problem

On a site with two or more nodes, a node that dies in the middle of a step leaves its run
behind. About 30 seconds later another node picks the run up and runs the interrupted step
again, so an email, HTTP request or AI call can happen twice. Some other leftovers (a run whose
workflow has already ended, a step whose run is over) stay "Running" until a node restarts.

## Repro

1. Start two nodes, A and B, on one database in `Distributed` mode, with a short lease.
2. Start an automation whose HTTP Request step calls an endpoint that counts calls and waits.
3. While B is in that step, kill B's process.
4. Expected: the endpoint is called once, the run is Failed and its workflow instance is
   Terminated. Actual: A calls the endpoint again once B's lease has expired.

## Cause

- `EFCoreWorkflowLockStore.TryAcquireAsync` treats a lease that expired and a lease that was
  released as the same thing. A release sets `ExpiresUtc` to `DateTime.MinValue`, so a lease
  that expired without that means its owner stopped partway through a pass. The engine then
  re-runs the step that pass was in. Both ways in (the runnable poller and the outbox stale
  claim) go through `WorkflowLockProvider.AcquireLock`.
- The only recovery that fails such runs, `RecoverStuckRunsAsync`, runs once at startup
  (`WorkflowHostLifecycle.cs`).
- Same cause: runs whose instance has ended, and steps whose run has ended, are only cleaned up
  by that startup pass. Fixed here (task 2).

## Approach

Catch it at the takeover. When the lock store takes over a lease that expired unreleased from
another owner, it looks up whether the lock ID is an automation run's workflow instance. If it
is, and startup recovery would have failed the run, it terminates the instance and fails the run
and its interrupted steps in the same transaction as the takeover. The engine then loads a
Terminated instance and skips it. One transaction means a failure halfway leaves the lease
abandoned, so the next attempt tries again, and two surviving nodes can't both do it. A periodic
`RecoverStuckRunsAsync` was the obvious other way, but it counts the node's own heartbeat as
another live node, and it races the engine for the expired lease.

The queries startup recovery uses (which runs may still resume, and the terminate and fail
statements) move to a shared helper, so both paths follow one rule. No migration.

## Tasks

- [x] Fail an abandoned run when its lease is taken over, with the two-node test that shows the step running once
- [x] Clean up runs whose instance has ended, and steps whose run has ended, from a recurring background job

## Out of scope

- PR #626 (runs created while startup recovery is running), PR #624 (step run status index) and
  PR #628 (outbox flood). This change leaves the lines they touch alone.
- Runs with one step waiting or sleeping and another interrupted. Startup recovery lets these
  resume today, and the takeover follows the same rule.
- Publishing the completed notification for runs failed this way. Startup recovery doesn't
  publish it, and the takeover doesn't either.
- A run whose node died before its workflow instance ID was saved to the run.
- A node that shuts down cleanly in the middle of a step. It hands its leases back while the step
  may still be running, so another node can still repeat that step.

## Decisions

- 22-12-2026: The failure is done in the same transaction as taking the lease, so two survivors cannot both do it (change-build, task 1, agent)
- 22-12-2026: A live node whose renewals failed for longer than the lease loses its run to the survivor: the run is Failed and no further step runs. Its in-flight step still finishes once (change-build, task 1, agent)
- 22-12-2026: No completed notification is published, the same as startup recovery (change-build, task 1, agent)
- 22-12-2026: Acquiring a lease ignores cancellation once it has started, and a renewal no longer revives a released lease: either would leave a lease nobody holds, which would now fail a healthy run (change-build, task 1, agent)
- 22-12-2026: The clean-up is its own hourly job. RunCleanupBackgroundJob runs every 12 hours and stops when run retention is off, and OutboxCleanupBackgroundJob stops when outbox retention is off (change-build, task 2, agent)
- 22-12-2026: A step whose run has ended is left alone while a node holds the lease on the run's instance, because a cancelled run's step can still be finishing there (change-build, task 2, agent)
- 22-12-2026: A run whose workflow finished but whose final status was never saved is marked Failed within about an hour, as startup recovery already does at the next restart (change-build, task 2, agent)
- 22-12-2026: A finished run with no completion time is aged from its start time (change-build, task 2, agent)
- 22-12-2026: A node whose clock is ahead by about 20 seconds or more (default settings) takes over, and now fails, runs another node is still executing. Before, it repeated their steps. The LeaseDuration docs now say clocks must agree (change-build, whole-change review, agent)
- 22-12-2026: A lock taken again on the same node while it is being released keeps being renewed; it used to run out (change-build, whole-change review, agent)

## Follow-ups

- A clean shutdown in the middle of a step can still make another node repeat it. Filed as #800.
- A node that has never run an automation can't take it over: it logs "is not registered" over and over. Filed as #799.
- Two first triggers of an automation at the same moment can fail with "already registered". Done in #792.
- Steps waiting for approval stay on the pending approvals list after their run has failed. Filed as #797.
- Runs failed by recovery send no failure alert. Filed as #798.

## Log

- Task 1: `5f73aa7d`. Two-node test red before (step ran on both nodes), green after; Integration 390, Unit 3115 passed. Two demo site processes on one SQL Server LocalDB database: before, the survivor repeated the HTTP call 7 s after the kill; after, one call, run Failed, instance Terminated
- Task 2: `17b49acf`. Integration 419, Unit 3115 passed. Unfixed and fixed sites side by side on SQL Server LocalDB with leftovers planted after startup: the unfixed site left the run and steps Running, the fixed one failed them on the job's first pass, 5 minutes after start
- Whole-change review: `9bccd520`. Unit 3115, Integration 421 passed. The two-process check and the hourly job were repeated on SQL Server LocalDB with both tasks committed: one call, run Failed, instance Terminated; leftovers cleaned.
