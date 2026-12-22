# Don't start an automation for events from before it was published

> **Status:** Shipped in #772 into `v18/dev`. The v19 and v17 ports are #775 and #776.

Branch `v18/feature/skip-events-before-publish`, on top of
`v18/feature/sqlite-write-lock` (#743). Source: tracker issue #742.

## Problem

A trigger event waits in the outbox until the dispatcher's next poll (500 ms by default, longer
with a backlog or a retry). It then starts every automation that is published at that moment. So
an automation can run for something that happened before it was published.

## Repro

1. Have one published automation on Content Saved, so events for that trigger are recorded.
2. Hold the dispatcher back (a long `Umbraco:Automate:Outbox:PollInterval`), and save a content item.
3. Publish a second automation on Content Saved before the event is dispatched.
4. Expected: the second automation doesn't run. Actual: it runs.
5. Save the content item again. The second automation runs, before and after the fix.

## Cause

- `Dispatch/TriggerEventHandler.cs`, the `matching` query: it filters on the automation's status
  when the event is dispatched, and never looks at when the event was raised. The handler is only
  given the message body, so it can't tell.
- Same cause elsewhere: none. Every other start goes straight to `IAutomationExecutor` (see
  "What was checked", 4).

## Approach

When an automation goes from not published to published, `AutomationService.PublishAutomationAsync`
stores the outbox's newest message ID on it, in a new nullable column `PublishedAfterMessageId`,
and when it did so, in `PublishMarkerSetUtc`. `TriggerEventHandler` leaves out automations whose marker is at or above the message's ID.

- Publishing an automation that is already published leaves the marker alone, or events still
  waiting when someone publishes an edit would be lost. Unpublishing and publishing again moves it.
- A message ID rather than a time, because clocks on different servers can disagree.
- No marker, or an empty outbox at publish time: the automation runs, as today.
- The message reaches the handler through a new overload on the internal `IMessageHandler`,
  `HandleAsync(OutboxMessage, CancellationToken)`, which defaults to the existing body-only one.
- The skipped automations are taken out before the matches are counted, because a rate-limited
  event is only retried when it matched a single automation.
- If the outbox's numbering ever starts again from 1 (see "What was checked", 1), every new event
  would sit below the marker and be dropped without a word. So an event created more than 10 minutes
  after the marker was set runs whatever its ID is. Both times are already loaded.
- **When servers' clocks differ:** the ID decides what is skipped, and the time can only turn a skip
  into a run, so a wrong clock never causes a skip on its own. Up to 10 minutes apart changes
  nothing. If the server that raised the event is more than 10 minutes ahead of the one that
  published, an event from before publishing can still start the automation, as it does today. If it
  is behind, the ID still gives the right answer. Only when the numbering has also restarted does a
  clock that is behind matter: the 10 minutes last longer by the difference.

## What was checked

1. **IDs only go up.** SQLite: the table is created with `AUTOINCREMENT`, so an ID isn't reused
   after its row is deleted, and clean-up can't restart the numbering, even when it empties the
   table. SQL Server: `IDENTITY` never goes back; it can leave gaps after a restart, which is
   harmless. Clean-up uses `DELETE`, which doesn't reset either. What does restart it: someone
   running `TRUNCATE TABLE` (SQL Server), deleting from `sqlite_sequence`, or copying the
   automations to a new database without the outbox. The created-time check above covers those: at
   worst, events from the first 10 minutes after a publish are lost if the restart falls in them.
   An empty outbox gives no marker: nothing is waiting, so there is nothing to skip.
2. **Transactions.** An ID is handed out when the event is written, so an ID at or below the marker
   was written before the marker was read. An event whose transaction is still open at publish time
   isn't visible with row versioning (Azure SQL's default), so it gets an ID above the marker
   and runs, unless a later event was already committed. With SQL Server's default locking
   the read waits for that transaction, and the event is then known to be from before. Publishing and
   raising in one transaction: events written before the publish are skipped, later ones run. The
   CMS sends "saved" and "published" notifications when the outermost scope completes, so those are
   written last, and run.
   **Between reading the newest ID and committing the publish:** when Automate shares
   Umbraco's SQLite database, #743's write lock is taken first, so nothing else can commit there.
   SQL Server, and a SQLite database of its own, have no such lock. A message committed in that gap
   gets a higher ID than the marker, so it runs if it is dispatched after the publish commits.
   **Known limit:** two publishes of the same unpublished automation at the same moment, without that
   lock, can both store a marker. An event raised between the two is then skipped.
3. **The marker doesn't travel.** It is an `internal` property left out of JSON, so version snapshots,
   exports and Deploy don't have it. Only `SaveMetadataAsync` (publish and unpublish) writes the
   column. Creating or saving an automation, which is what import, copying, rollback and
   Deploy do, never does, so a new automation starts without one and a saved one keeps its own.
4. **Which starts go through the outbox.** Notification triggers (content, media, members, elements
   and any a package adds), scheduled ticks and webhooks do. Run now, replay and Start Automation
   call the executor directly and don't change. A scheduled tick or webhook is only accepted while
   its automation is published, so it is only skipped when that automation is unpublished and
   published again before the event is dispatched.
5. **Performance.** No extra query per event: the handler already loads every automation and the
   dispatcher already has the message. Publishing adds one `MAX` on the outbox's primary key.

## Tasks

- [x] Store the marker: `Automation.PublishedAfterMessageId` and `PublishMarkerSetUtc`, the columns, migrations for SQL Server
      and SQLite, written only by `SaveMetadataAsync`, and `IOutboxStore.GetNewestMessageIdAsync`.
      Tests for what writes it, what doesn't carry it, the numbering after a clean-up, and an
      upgrade of an existing database.
- [x] Give the handler the message and skip automations published after it. Tests for an event below,
      at and above the marker, no marker, a shared event, a rate limit, and restarted numbering.
- [x] Set the marker in `PublishAutomationAsync` when the automation wasn't published. Tests through
      the real outbox store, dispatcher and handler: an event waiting at publish, a republish with
      an event waiting, unpublish and publish again, no marker. Add the rule to
      `docs/engineering-spec.md`.

## Out of scope

- Changing when an event is written, or how the dispatcher polls.
- Code that sets `Status` to published through `UpdateAutomationAsync` instead of publishing. It
  behaves as today.

## Decisions

- 22-12-2026: Kept in the change-build lane although it adds a migration (maintainer, approved approach).
- 22-12-2026: Added an overload to `IMessageHandler` instead of changing its method (change-build,
  agent). About 20 tests call the body-only method, and three open PRs rewrite those tests.
- 22-12-2026: Added the created-time check for restarted numbering (change-build, agent). Without it,
  truncating a flooded outbox (#627) would silently stop every automation already published.
- 22-12-2026: That check has its own column, so the migration adds two, not one (change-build, agent,
  from review). `DateModified` was tried first, but every draft save moves it, so each edit after a
  restart would have dropped more events.

## Follow-ups

None so far.

## Log

- SQL Server, on LocalDB with a throwaway test (22-12-2026): the upgrade keeps the row with a null
  marker; numbering carries on after every row is deleted and restarts at 1 after `TRUNCATE`; with
  an insert transaction open, the newest-ID read waits under default locking and returns the older
  ID with row versioning.
- Overlap with community PR #628: `IOutboxStore.cs` and `EFCoreOutboxStore.cs` each gain one method here
  (`GetNewestMessageIdAsync`), next to the ones that PR adds. No shared lines are changed.
- Task 1: `7e329f28`. Its tests fail without the storage code (8 of 11) and pass with it.
- Task 2: `d3705e32`. The six skip tests fail without the handler change and pass with it. The
  restarted-numbering test failed against the first version of the check.
- Review of tasks 1 and 2: passed, after one finding (the check for restarted numbering) was fixed.
- Acceptance specs `automation.library-element-triggers.spec.ts` :330 and :366 carry no workaround on
  v18 or v19, so there is nothing to remove. v17 doesn't have the file. They only hit the bug when
  another published automation already listens for Element Saved, which is why CI passes.
- Repro on the v18 demo site (22-12-2026, SQLite, through the Management API, poll interval 8 s so the
  event is still waiting), same database before and after, so the upgrade ran on a real site too:

  | Case | Runs before | Runs after |
  | --- | --- | --- |
  | Element saved, then the automation published | 1 | 0 |
  | Element saved, then an edit of the published automation published | 1 | 1 |
  | Element saved, then unpublished and published again | 1 | 0 |
  | Specs :330 and :366, with another automation on Element Saved | both fail (2 runs, 1 expected) | both pass |

- Whole-branch review: passed. Its suggestions (wording, one assertion, an unused project reference,
  the known limit above) are in.
- Task 3: `a1a791f4`. Five of the nine end-to-end tests and five unit tests fail without the marker being
  set, and pass with it. The nine also pass on SQL Server (LocalDB), run by hand. So does a message
  committed by another connection while the publish transaction is open, with row versioning on and off.
