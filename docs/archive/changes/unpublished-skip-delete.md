# Unpublished triggers skip deletes

> **Status:** Shipped in #694 into `v18/dev` on 21-12-2026. One follow-up still open (below).

Branch `v18/feature/unpublished-skip-delete`, cut from `v18/dev`. Source: tracker issue #584
(option B, agreed 21-12-2026).

## Problem

Deleting a published content item or Library element queues a **Content Unpublished**,
**Content Batch Unpublished** or **Element Unpublished** event that can never run. At
dispatch the node is gone, so `NodeScopedTriggerDispatchAuthorizer` skips every automation
with a "node not found" log line. Deleting a published item isn't an unpublish: these
triggers shouldn't queue anything for it.

## Repro

1. On the demo site, publish an automation with a **Content Unpublished** trigger and a
   **Log Message** step.
2. Unpublish a published page: one run starts (control).
3. Delete another published page directly, without the recycle bin
   (`DELETE /umbraco/management/api/v1/document/{id}`).
4. Expected: no event queued, no run, no "skipped by dispatch authoriser
   NodeScopedTriggerDispatchAuthorizer … not found" line in the log. Actual: the event is
   queued and the log line appears.
5. Same for **Element Unpublished** when a published element is deleted, or its element
   type is deleted (`DeleteOfTypes`).

## Cause

The CMS raises the same unpublished notification type on delete as on a real unpublish, with
no flag to tell them apart:

- `PublishableContentServiceBase.Delete` publishes `UnpublishedNotification` for a published,
  non-trashed item, then calls `DeleteLocked` (CMS `release-18.1.0`,
  `src/Umbraco.Core/Services/PublishableContentServiceBase.cs:1777-1786`).
- `ContentService.DeleteOfTypes` (`ContentService.cs:1924-1945`) and
  `ElementService.DeleteOfTypes` (`ElementService.cs:103-111`) do the same per item.
- Same on `release-17.6.0` and `release-19.0.0`.

The triggers map every entity in `UnpublishedEntities`:

- `Triggers/BuiltIn/ContentUnpublishedTrigger.cs` (`MapEvent`). Fixed here.
- `Triggers/BuiltIn/ContentBatchUnpublishedTrigger.cs` (`MapEvent`): same cause, same
  notification. Fixed here, same fix.
- `Triggers/BuiltIn/ElementUnpublishedTrigger.cs` (`MapEvent`). Fixed here.

No other trigger maps an unpublished notification.

## Approach

Skip any entity whose `DeleteDate` is set. `DeleteLocked` deletes the same instance the
notification carries, through `EntityRepositoryBase.Delete` → `PersistDeletedItem`, which
sets `entity.DeleteDate = DateTime.UtcNow` (`EntityRepositoryBase.cs:275`;
`PublishableContentRepositoryBase.PersistDeletedItem` calls the base). `IEntity.DeleteDate`
is documented as null until the instance has been deleted. The notification is deferred
until the scope completes, so by the time `MapEvent` runs the date is set. A real
unpublish, and anything in the recycle bin, still has a null `DeleteDate` and keeps firing.

Why not the other candidates: looking the entity up by key would add a service to each
trigger's public constructor (a public API change needing an `[Obsolete]` proxy) and a
database read per notification. Correlating with `ContentDeletedNotification` in the same
scope can't work: the unpublished notification is handled before the deleted one, and
handlers can't see what's still queued. `DeleteDate` needs no new dependency, costs nothing,
and a unit test can pin it with a fake entity.

The batch trigger drops deleted items from `items`, and queues nothing if none are left.

## Tasks

- [x] Content: skip deleted entities in `ContentUnpublishedTrigger.MapEvent` and
      `ContentBatchUnpublishedTrigger.MapEvent`, with unit tests: a deleted item maps to no
      event; a mix maps only the surviving items (and the batch's `Count` and idempotency
      key cover only those); an all-deleted batch maps to no event; a trashed, undeleted
      item still maps.
- [x] Element: skip deleted entities in `ElementUnpublishedTrigger.MapEvent`, with the same
      unit tests for elements. Then smoke the Repro on the demo site: deleting a published
      page and a published element queues no event and logs no "not found" skip; a real
      unpublish of each still starts a run.

## Out of scope

- Content Deleted and Element Deleted triggers (#679).
- Changing `NodeScopedTriggerDispatchAuthorizer` or authorizing deleted nodes (option A,
  not chosen).
- The trigger docs: they live in UmbracoDocs (`umbraco-automate/concepts/triggers.md`);
  wording is drafted in the PR, not changed here.
- Changing the triggers' UI description text.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 21-12-2026: Detect a delete by `entity.DeleteDate is not null`, not by an entity lookup or
  a same-scope Deleted notification: no constructor change, no extra query, unit-testable
  (issue-resolve runner, agent).
- 21-12-2026: Include `ContentBatchUnpublishedTrigger`, which shares the cause (issue-resolve
  runner, agent).
- 21-12-2026: Kept the DeleteDate check inline in each trigger rather than a shared helper, so the v17 port (no element trigger) stays a clean cherry-pick (change-build, task 2, agent)

## Follow-ups

- An integration test that deletes a published item through `IContentService.Delete` and
  checks the trigger maps nothing, so a CMS change to the notification/`DeleteDate` ordering
  can't silently undo this fix (whole-branch review suggestion; drafted as an issue).

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/694

Demo site: stopped. Worktree copy at `demos/v18/Umbraco.Automate.DemoSite` (SQLite,
`Cache=Shared` dropped). Start with `dotnet run --launch-profile DemoSite --urls
https://localhost:44391` from that folder, after `scripts/build-frontend.ps1`; check the
listener on 44391 is this worktree's process. Login admin@example.com / password1234.

- Task 1: `e3e1e4d1`. unit tests only: ContentUnpublishedTriggerTests + ContentBatchUnpublishedTriggerTests 25 passed (5 red before fix), reviewer PASS round 1; no demo smoke (task 2)
- Task 2: `4c47bbdc`. unit tests only: ElementUnpublishedTriggerTests 42 passed (2 red before fix), reviewer PASS round 1; demo smoke done by the dispatching session
- Smoke (demo site, https://localhost:44391, listener checked as this worktree's exe), Content
  Unpublished and Element Unpublished automations with a Log Message step, driven through the
  Management API. Before the fix (trigger files at `7b3d1124`): deleting a published page and
  a published element each queued an outbox row and logged "skipped by dispatch authoriser
  NodeScopedTriggerDispatchAuthorizer … not found". After: no outbox row and no skip line for
  a deleted page, a deleted element, or two published elements deleted with their element type
  (`DeleteOfTypes`). Unchanged before and after: a real unpublish of a page and of an element
  each started one run; restoring a published element from the recycle bin started one Element
  Unpublished run; moving a published page or element to the recycle bin queued nothing (the
  CMS raises no unpublished notification for a trash).
- Whole-branch review: PASS. Round 1 suggestions fixed in `a65b534c` (recycle bin wording in
  the trigger and test comments, one test name). Unit project 2955 passed (reviewer run).
