# Enforce "required" on Create Content's Content Type and Create Media's Media Type

> **Status:** Shipped in #686 into `v18/dev` on 22-12-2026. One follow-up still open (below).

Branch `v18/feature/content-type-required`, cut from `v18/dev`. Source: tracker issue #576.

## Problem

An editor can save a Create Content step with Content Type left empty, or a Create Media step
with Media Type left empty. The step saves without complaint and only fails when the
automation runs, far from where the mistake was made.

## Repro

1. Log in to the backoffice, open Automate, and open an automation.
2. Add a Create Content step, leave Content Type empty, and save the step.
3. Expected: the field shows "This field is required" and the step settings modal stays open.
   Actual: the step saves.
4. Same with a Create Media step and its Media Type field.

## Cause

Both fields use a CMS property editor UI that ignores `mandatory`. Each one is a plain
`UmbLitElement` with no `valueMissing` validator, and its `min` check only fails once
something is picked (CMS `release-18.1.0`,
`property-editor-ui-document-type-picker.element.ts` and
`property-editor-ui-media-type-picker.element.ts`).

- `Umbraco.Automate/src/Umbraco.Automate.Core/Actions/BuiltIn/CreateContentSettings.cs:33`:
  `Umb.PropertyEditorUi.DocumentTypePicker`.
- Same cause: `Umbraco.Automate/src/Umbraco.Automate.Core/Actions/BuiltIn/CreateMediaSettings.cs:32`:
  `Umb.PropertyEditorUi.MediaTypePicker`. Fixed here, same fix.
- Automate's own `ua-document-type-picker` (`Constants.EditorUiAliases.DocumentTypePicker`,
  added for Create Element in #574) enforces `mandatory`, but reads only `validationLimit`
  and `onlyPickElementTypes`. Create Content's config uses `onlyPickDocumentTypes`, so a bare
  alias swap would let element types into the picker.
- Checked and not affected: the required fields on `Umb.PropertyEditorUi.DocumentPicker`
  (Get Content, Move Content, Publish Content and others) — the CMS document picker passes
  `mandatory` on as `required`. The media key fields use Automate's own `MediaKeyPicker`.
  The type filters on Find Content, Find Media and the content and media triggers are
  optional, so ignoring `mandatory` doesn't matter there.

## Approach

Point both fields at Automate wrappers that enforce `mandatory`, as #574 did for Create
Element. Teach `ua-document-type-picker` the CMS's `onlyPickDocumentTypes` key and pass it on
to `umb-input-document-type` as `documentTypesOnly`, setting it only when
`onlyPickElementTypes` is off, because the CMS input throws if both are set. Add a matching
`ua-media-type-picker` (`Constants.EditorUiAliases.MediaTypePicker`) that wraps
`umb-input-media-type` the same way. Both aliases are additions, so nothing public breaks.
The alternative, a server-side check on save, would still let the modal close with the field
empty, which is the behaviour the rest of the settings form avoids.

## Tasks

- [x] Create Content: teach `ua-document-type-picker` `onlyPickDocumentTypes` (as
      `documentTypesOnly`, never alongside `elementTypesOnly`), switch
      `CreateContentSettings.ContentType` to `Constants.EditorUiAliases.DocumentTypePicker`
      keeping its config, update the alias's doc comment in `Constants.cs`, add a unit spec
      pinning the alias, and component tests for the wrapper's flags and required check
- [x] Create Media: add `ua-media-type-picker` with its manifest and
      `Constants.EditorUiAliases.MediaTypePicker`, switch `CreateMediaSettings.MediaType` to
      it keeping its config, add a unit spec pinning the alias, and component tests for its
      required check
- [x] Acceptance tests (Automate > automation > step settings modal): saving Create Content
      with Content Type empty shows "This field is required" and the picker offers no element
      types; saving Create Media with Media Type empty shows "This field is required"

## Out of scope

- Changing the optional type filters on Find Content, Find Media or the triggers to the
  wrappers.
- A server-side required check on step save.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 21-12-2026: When both onlyPickElementTypes and onlyPickDocumentTypes are set, element types win and onlyPickDocumentTypes is ignored (change-build, task 1, agent)
- 21-12-2026: umb-input-media-type has no readonly at CMS 18.1.0: readonly property kept for contract, only skips the required check, not passed to the input (change-build, task 2, agent)
- 21-12-2026: (b) asserts the element type is listed disabled (CMS documentTypesOnly is client-side filter), not absent (change-build, task 3, agent)

## Follow-ups

- Pull the shared required-check code in Automate's picker wrappers (document type, media type, media key, element key) into one mixin; the new media type picker repeats about 45 lines of the document type picker (drafted as an issue, not filed)

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/686

Demo site: https://localhost:44396 (`dotnet run --launch-profile DemoSite --urls https://localhost:44396` from `demos/v18/Umbraco.Automate.DemoSite`; log `C:/Users/RickButterfield/AppData/Local/Temp/claude/273a0af82e0cac3d/b2c00960-dcd0-43f6-9b84-206e2d754f59/scratchpad/demo-576.log`). Login admin@example.com / password1234.

- Task 1: `55adfae8`. Review PASS round 1; unit CreateContent+CreateElement 104 passed (reviewer full suite 2947 passed); client npm test 19 passed incl. 4 new document-type-picker WTR specs against real CMS input; tsc clean; component-test smoke (acceptance is task 3)
- Task 2: `c84f2973`. Review PASS round 1; unit CreateMediaActionTests 25 passed; client npm test 24 passed incl. 5 new media-type-picker WTR specs against real CMS input; tsc clean; alias spec red-first; component-test smoke (acceptance is task 3)
- Task 3: `a7d0b6a0`. Acceptance spec automation.type-required.spec.ts (3 tests) against demo :44396. Pre-fix site (old PID 38392, pre-fix server+bundle): (a) Create Content Content Type empty FAILED (layout not invalid, step saved), (c) Create Media Media Type empty FAILED (same), (b) element types not selectable PASSED (CMS input already excluded them; regression guard). Rebuilt frontend (bundle has ua-media-type-picker), restarted site on fixed code (new PID 53148, worktree exe): all 3 PASS (also 3x repeat by reviewer), existing Create Element 'reports Element Type as required when saved empty' PASS; tsc clean; review FAIL round 1 (tolerant element-type assertion) fixed to unconditional disabled check, re-run 4 passed
- Whole-feature review: PASS (no findings above Suggestion; build 0 errors, unit 2948 passed, client 24 passed, tsc clean; confirmed editor UI alias comes from the C# attribute at schema build time, so existing steps switch without a migration; task 3's round-1 fix re-checked and holds). Demo site stopped.
