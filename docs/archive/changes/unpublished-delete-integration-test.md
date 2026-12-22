# Pin delete-skips-Unpublished with a CMS integration test

> **Status:** Shipped in #720 into `v18/dev`. Not covered: deleting an element type that has published elements.

Branch `v18/feature/unpublished-delete-integration-test`, cut from `v18/dev`. Source: tracker
issue #715, a follow-up from #584's fix (PR #694, ported in #701 and #703).

## Problem

PR #694 stops **Content Unpublished**, **Content Batch Unpublished** and **Element
Unpublished** from queueing an event when a published item is deleted. It spots a delete by
the item's `DeleteDate`, which the CMS sets before the deferred unpublished notification is
handled. The unit tests pin the trigger's side with fake items, but nothing pins the CMS's
side. If a CMS release changes how deletes raise notifications, or when `DeleteDate` is set,
the dropped events silently come back and every one is skipped at dispatch with a "not found"
log line.

## Approach

Add a new NUnit test project, `Umbraco.Automate.Tests.CmsIntegration` (the name v19 already uses for its CMS-hosted tests), on Umbraco's own
integration test package (`Umbraco.Cms.Tests.Integration`, same version as `Umbraco.Cms.Core`)
and `UmbracoIntegrationTest`, so the tests boot a real CMS with a real SQLite database. The
existing `Umbraco.Automate.Tests.Integration` is xUnit with no CMS host, so it can't hold
these. The project follows `umbraco-dotnet-testing`'s setup: a global `[SetUpFixture]` with no
namespace calling `GlobalSetupTeardown`, and its own `appsettings.Tests.json` copied to the
output.

`UmbracoIntegrationTest` runs no composers, so `CustomTestSetup` wires only what the trigger
path needs: Automate's real trigger registration (`RegisterTriggerNotificationHandlers`, which
registers each notification trigger and one `TriggerNotificationHandler<T>` per notification
type, as on a site), `TriggerInfrastructure` and the services the handler takes. Two seams are
replaced: `ITriggerSubscriptionRegistry` answers "subscribed" for every alias, and
`ITriggerDispatcher` is a recording dispatcher. The tests assert on the `TriggerEvent`s the
recording dispatcher received, by trigger alias. That is exactly what would be written to the
outbox (`OutboxTriggerDispatcher` turns each dispatched event into one row), without standing
up Automate's EF schema, WorkflowCore and background jobs in the CMS test host. If the real
registration pulls in triggers whose dependencies can't resolve in this host, fall back to
registering the three unpublished triggers and their handlers explicitly, and record that.

Every test acts only through the CMS's public services (`IContentService`,
`IContentTypeService`, `IElementService`), so the notifications come from the CMS's own scope
and event aggregator, never hand-built. The proof that the tests guard the fix: revert #694's
`DeleteDate` check locally, see the delete tests go red, restore it. Not committed.

Also: add the project to `Umbraco.Automate/Umbraco.Automate.slnx` and the root
`Umbraco.Automate.slnx` (CI runs the root one), to the pipeline's `test_paths` in
`azure-pipelines.yml`, and an `InternalsVisibleTo` for it in `Umbraco.Automate.Core.csproj`
(the registration and handler are internal; the existing test projects already have one each).
New test-only packages (`Umbraco.Cms.Tests.Integration`, NUnit, its adapter) go in central
package management. No production code changes.

## Tasks

- [x] Content: the new test project, its setup and harness (recording dispatcher, subscribed
      registry, real trigger registration), the slnx/pipeline/`InternalsVisibleTo` wiring, and
      content tests through `IContentService`: deleting a published item queues no Content
      Unpublished and no Content Batch Unpublished event; a real unpublish queues one of each
      (control); deleting a content type with published items (`DeleteOfTypes`, through
      `IContentTypeService`) queues neither. Revert the `DeleteDate` check in both content
      triggers and see the delete tests fail, then restore it.
- [x] Element: tests through `IElementService`: deleting a published Library element queues no
      Element Unpublished event; a real unpublish queues one (control). Revert the
      `DeleteDate` check in `ElementUnpublishedTrigger` and see the delete test fail, then
      restore it.

## Out of scope

- Any production code change; the fix itself is #694.
- Asserting on real outbox rows through EF and Automate's schema: the recording dispatcher is
  the seam right before the outbox.
- Moving existing integration tests onto the CMS test base.
- Content Deleted and Element Deleted triggers (#679).
- Element-type `DeleteOfTypes` (covered by #694's manual smoke).

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 22-12-2026: Observe queued events through a recording `ITriggerDispatcher` with an
  all-subscribed `ITriggerSubscriptionRegistry`, not real outbox rows: same boundary, no
  Automate schema or engine in the CMS test host (issue-resolve runner, agent).
- 22-12-2026: A new NUnit project `Umbraco.Automate.Tests.CmsIntegration` rather than mixing
  NUnit into the xUnit integration project (issue-resolve runner, agent).

- 22-12-2026: The real RegisterTriggerNotificationHandlers registration works in the CMS test host; no explicit fallback (change-build, task 1, agent)
- 22-12-2026: The harness removes UmbracoAutomateMigrationPlan: left pending, it holds the runtime at Upgrading, where the trigger handler dispatches nothing (change-build, task 1, agent)
- 22-12-2026: Microsoft.NET.Test.Sdk VersionOverride 18.8.1 in the new project only, NUnit 3.14.0 and adapter 4.6.0: the CMS test package's nuspec and release-18.1.0 tests require them; the xUnit projects stay on 17.13.0 (change-build, task 1, agent)
- 22-12-2026: NewSchemaPerTest on a shared TriggerIntegrationTest base; each test first checks a publish was recorded, so a 'no event' result can't pass on dead wiring (change-build, task 1, agent)
- 22-12-2026: Renamed the project to Umbraco.Automate.Tests.CmsIntegration, the name v19 already uses for its CMS-hosted tests, so the v19 port lands in the existing project (issue-resolve runner, agent)
- 22-12-2026: Element delete goes through IElementService.Delete; IElementEditingService.DeleteAsync ends in the same call (change-build, task 2, agent)

## Follow-ups

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/720

Demo site: not used. The real entry point is the CMS integration test host itself; the
revert-and-fail run is the smoke.

- Task 1: `48cafdb7`. New project Umbraco.Automate.Tests.Integration.Cms: 3 passed. With the DeleteDate check removed from both content triggers: 2 failed (content delete got 1 event, content type delete got 2), unpublish control passed; restored, 3 passed. Reviewer PASS round 1 (reran 3/3). Pre-review checks exit 0. Umbraco.Automate.slnx builds; root slnx build hit disk-full on D: (unrelated to the change).
- Task 2: `1d68420e`. CmsIntegration project: 5 passed. With the DeleteDate check removed from ElementUnpublishedTrigger: 1 failed (element delete got 1 event), element unpublish control passed; restored, 5 passed. Reviewer PASS round 1 (reran 5/5; checked IElementService.Delete → PublishableContentServiceBase.Delete raises ElementUnpublishedNotification before DeleteLocked sets DeleteDate, release-18.1.0). Pre-review checks exit 0. Project renamed to Umbraco.Automate.Tests.CmsIntegration in the commit before this one.
- Whole-branch review: PASS round 1 (no findings; CI wiring matches v19's CmsIntegration project). Full suites not run, per the run's instructions: only the new project's tests.
