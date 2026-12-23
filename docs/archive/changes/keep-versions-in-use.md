# Version cleanup keeps the versions that unfinished runs still use

> **Status:** Shipped in #827 into `v18/dev`. The follow-up below shipped in #830; the v19 and v17 ports are to come.

Branch `v18/feature/keep-versions-in-use`, cut from `v18/dev`. Source: tracker issue #816.

## Problem

Version cleanup can delete the version of an automation that an unfinished run still needs. After a
restart, or on another server, the workflow can't be built any more. The run stays on Running or
Suspended until someone cancels it. It mostly affects runs that wait a long time, such as for an
approval, while the automation is still being edited.

## Repro

On the demo site, with `Umbraco:Automate:VersionCleanup:MaxVersionsPerEntity` set to 1:

1. Publish an automation with a Request Approval step and run it. The run waits.
2. Edit and publish the automation three more times.
3. Wait for the version cleanup, 10 minutes after the site started, then restart the site.
4. Approve the step.
5. Expected: the run completes. Actual: it doesn't continue, and the log says that the version is gone.

Do the same with a run that a webhook started after the automation was edited and published again. The
version on that run's row is wrong, see Cause.

## Cause

- `AutomationVersionableEntityAdapter.GetProtectedVersionsAsync` returns only the published version of
  each automation. `EntityVersionService.CleanupVersionsAsync` deletes the others by age and by count.
- **The version on the run row is not always the one the engine runs.** `AutomationExecutor` stores
  `PublishedVersion ?? Version`, but builds the workflow from `Version`. A version's snapshot is saved
  before it is published, so it still names the version that was published before it. A run that a
  trigger starts from version 2 says version 1. Seen on the demo site: run row 1, workflow instance 2.
  The same happens with Run now while the automation has unpublished changes.

## Approach

The automation adapter also protects every version that a run with status Pending, Running or Suspended
uses. Both cleanups already leave protected versions alone. Once a run has ended, its version is cleaned
up as before.

The version comes from the run's workflow instance, because that is what the engine asks for after a
restart. Only a run without an instance falls back to the version on its row. Protecting the row's
version alone would keep the wrong snapshot. Correcting what the executor stores would not help runs that
are already waiting when a site upgrades.

One DISTINCT query reads the pairs. It finds the runs through the existing index on `Status` and each
instance by its primary key, so no migration is needed. The adapter asks `IAutomationRunService`, as
repositories are only used by their own service. The new member has a default implementation, like the
two before it, so existing implementations still compile.

The published versions are read before the runs. A run that starts in between then uses a version that is
in the first list, or one that is newer than it.

## Tasks

- [x] Protect the versions of unfinished runs from the version cleanup, and correct the texts that say
  only published versions are kept

## Out of scope

- The version that the executor stores on the run row, see Follow-ups.
- What happens when a version is gone already. That is still needed for versions deleted earlier.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 23-12-2026: The version is read from the workflow instance, not from `AutomationRun.AutomationVersion`
  as the approved plan says, because that can be another version (change-build, plan, agent)
- 23-12-2026: The new member on `IAutomationRunService` is public with a default implementation, instead
  of a separate internal service (change-build, plan, agent)
- 23-12-2026: The adapter doesn't remove duplicates between the published versions and those in use,
  because the cleanup puts them in a set (change-build, task 1, agent)
- 23-12-2026: Reading the version from the workflow instance and the public member are agreed. The wrong
  version on the run row is fixed in its own PR (Rick)

## Follow-ups

- The run row can hold the wrong version (`AutomationExecutor` stores `PublishedVersion ?? Version`), so
  the run view can show another version's number and trigger. Its steps are always right. Storing `automation.Version`
  would also protect the right version in the moment before the workflow instance is linked to its run,
  and for the rare run where storing that link failed

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/827

- 23-12-2026: Before the fix, on the demo site with the scheduled cleanup job: it deleted 8 versions,
  including the ones that both waiting runs used. After a restart and approval, both runs stayed Suspended.
- 23-12-2026: After the fix, same steps: it deleted 5 versions and kept the ones in use, version 2 for the
  run whose row says 1. After a restart and approval, both runs completed.
- 23-12-2026: Reviewer: FAIL in round 1 (two wrong texts), PASS in round 2.
- Task 1: `a6a723ad`. 14 of 16 new integration tests failed before the fix. All 3,247 unit and 550 integration tests pass
