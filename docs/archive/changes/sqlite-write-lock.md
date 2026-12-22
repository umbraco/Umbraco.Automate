# Stop saves hanging on SQLite

> **Status:** Shipped in #771 into `v18/dev`. The CMS half of #743 and the follow-up below are still open; the v19 and v17 ports are #773 and #774.

Branch `v18/feature/sqlite-write-lock`, cut from `v18/dev`. Source: tracker issue #743. Approach approved by the user.

## Problem

On a SQLite site where Automate shares the Umbraco database, saving, publishing or deleting an
automation, connection, workspace or workspace group sometimes hangs for 30 seconds and then
fails with "database is locked". Nothing is really holding the database. The acceptance suite
hits it at random, and leaves test users and workspaces behind when it does.

## Repro

1. Run the demo site on SQLite without `Cache=Shared` in the connection string (CMS 19's default).
2. Delete a workspace while another connection commits between the delete's first read and its
   first write. To force it, add a `WorkspaceDeletingNotification` handler that tries once to
   commit a change on its own connection, with a 1-second timeout, and ignores a "locked" error.
   With the fix the handler is locked out and the delete succeeds. A handler that lets that error
   through still fails the delete (see the third Decision).
3. Expected: the workspace is deleted. Actual: the request hangs for 30 s, then returns a 500.
   The error is `SQLite Error 5`, extended code 517 (`SQLITE_BUSY_SNAPSHOT`).

## Cause

A service opens an Umbraco scope, reads, then writes. SQLite fixes the transaction's view of the
database at the first read. If any other connection commits before the first write, that write can
never succeed, however long it waits. Automate's repositories join the scope's transaction through
`AmbientDbContextFactory`, and no service takes the write lock before it reads.

- `AutomationService`: create, update, publish, unpublish, delete
- `ConnectionService`: create, update, delete
- `WorkspaceService`: create, update, delete
- `WorkspaceGroupService`: create, update, delete

`CircuitBreakerService` and `RunFinalizer` don't have the problem. They read and write outside any
scope, so each statement commits on its own, and their scopes only publish a notification.

## Approach

One internal helper takes SQLite's write lock as the first statement of each scope above. It runs
an update on `umbracoLock` that matches no rows: SQLite still takes the write lock, and nothing
changes. Other writers then wait for each other briefly, which SQLite handles well, instead of
failing. It does nothing on SQL Server, without a scope, or when Automate has its own database.

The obvious other way is a lock row of Automate's own in `umbracoLock`, taken with
`EagerWriteLock`. That needs a migration, breaks saves while the row is missing, and would make
saves wait for each other on SQL Server, which doesn't have the bug.

## Tasks

- [x] Take SQLite's write lock before the first read in the automation, connection, workspace and workspace group services, with a forced-race regression test for each
- [x] Share one service account across the acceptance suite, run every clean-up step even if one fails, and check delete responses

## Out of scope

- The same problem in the CMS's own user and user group saves, and its login. That needs a CMS fix.
- The CMS refusing to delete a user who has saved or published content.
- `CircuitBreakerService` and `RunFinalizer`, for the reason under Cause.

## Decisions

- 22-12-2026: No lock row, so there is no migration. A missing row can't break a save, on an upgraded or restored site or with migrations deferred. `umbracoLock` itself is in every Umbraco database, and the helper only runs when Automate uses that database (change-build, agent)
- 22-12-2026: SQLite only. SQL Server runs no extra statement and gains no lock (change-build, agent)
- 22-12-2026: The lock is taken before the "saving", "publishing" and "deleting" notifications, not after. Handlers often read, and a read before the lock brings the bug back. The cost, on SQLite only: a third-party handler that writes to the same database on its own separate connection, outside the Umbraco scope, now waits for the command timeout and fails every time. That worked before when nothing had been read in the scope yet: creating and updating automations and workspaces, creating connections (and updating them without OpenIddict installed), and creating, updating and deleting workspace groups. For the other operations it already made the save fail. No handler in Automate or its add-ons does this (change-build, agent)
- 22-12-2026: On SQLite, publishing holds the lock while the publish checks run, so a slow third-party check delays other writers. Before, any commit during a check made the publish fail (change-build, agent)
- 22-12-2026: Nested scopes keep a gap. If a caller opened a scope and read in it before calling Automate, the snapshot is already fixed and the lock can't help, so the save can still fail. A caller that has already written, such as a Deploy restore, holds the lock and isn't affected (change-build, agent)
- 22-12-2026: The shared service account is never deleted, so one test user stays on the site. Deleting it would fail as soon as an automation had saved or published content. The five Library specs that test restricted permissions keep their own accounts (change-build, task 2, agent)
- 22-12-2026: In the acceptance tests, a failed delete of an automation, workspace or connection fails the test. A failed delete of a CMS item only warns, because the CMS half of the problem isn't fixed here and shouldn't fail an unrelated spec (change-build, task 2, agent)

## Follow-ups

- `CreateElementAction` opens a scope around two CMS calls that read before they write, so it can fail the same way on SQLite. The CMS's own editing services do this too.

## Log

- 22-12-2026: Task 1 done in edef109e. Verified: 18 forced-race tests, all passing with the lock. One per operation (14) failed with SQLite error 5, extended 517, without the lock. Four more, for a handler that reads, failed when the lock was taken after the notification. Unit 3071 and integration 327 pass. Reviewer: PASS after one round of findings.
- 22-12-2026: Forced race through the Management API on the demo site, old and new `Umbraco.Automate.Core.dll`, three times per operation: all 14 operations returned 500 (error 5) every time before, and all succeeded every time after.
- 22-12-2026: Task 2 done in 081b3b70. Verified with one full run on SQLite without `Cache=Shared`, before and after both tasks (212 tests, CI settings): server 500s 17 to 0, failed tests 7 to 0, retried 4 to 2, users left 11 to 1 (the shared account), workspaces left 5 to 0, 27 minutes to 9. The two retries were UI timing, with no server error. Reviewer: PASS after one round of findings.
- 22-12-2026: All .NET test projects pass: unit 3071, integration 327, CMS integration 5, OpenIddict 152, Slack 28.
- 22-12-2026: The CMS refusing to delete a user who has saved content was reproduced on plain CMS 18.4.0 and 19.0.0, on both SQLite and SQL Server.
