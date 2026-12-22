# Share the required check that Automate's picker wrappers each repeat

> **Status:** Shipped in #761 into `v18/dev`. Nothing left; the v19 and v17 ports are #762 and #763.

Branch `v18/feature/picker-required-mixin`, cut from `v18/dev`. Source: tracker issue #716.

## Problem

Four of Automate's picker wrappers each carry their own copy of the same "required" code: the
`mandatory`, `mandatoryMessage` and `readonly` properties, and the `valueMissing` validator
that reads them. A fix to one copy is easily missed in the others. Editors see no difference
today, and must see none after this change.

## Cause

The same lines are in each of these, under
`Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Client/src/core/components/`:

- `document-type-picker/document-type-picker.element.ts`
- `media-type-picker/media-type-picker.element.ts`
- `media-key-picker/media-key-picker.element.ts`
- `element-key-picker/element-key-picker.element.ts`

The validator is identical in all four:
`() => !this.readonly && !!this.mandatory && !this.value`, with `mandatoryMessage` as its message.

## Approach

Add one mixin, `UaPickerRequiredMixin`, in `core/mixins/picker-required.mixin.ts` (the first
file in that folder). It holds the three properties and the validator, and the four elements
extend it instead of declaring them. Property types, defaults, attributes, the reflected
`readonly`, the message and the validity all stay as they are. Each element keeps what is its
own: its config, its `addFormControlElement` call and its rendering.

A mixin rather than a base element, because it matches how `UmbFormControlMixin` is already
applied in these files. It stays internal: nothing under `core/components` is exported from
`src/index.ts`, and the mixin isn't either.

## Tasks

- [x] Add component tests that pin the required check on the media key and element key pickers,
      which have none today (mandatory and empty is invalid), and see them pass on the old code.
      Then add the mixin with its own component test (mandatory and empty, mandatory and filled,
      mandatory, empty and readonly, not mandatory and empty, a custom message), and move the
      four pickers onto it. The document type and media type picker tests pass unchanged.

## Out of scope

- The binding editors, the bindable editor, `input-email-address` and `input-service-account`:
  each checks something different.
- `core/components/settings-form`, which another change is working on.
- Exporting the mixin from the package.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 22-12-2026: `media-type-picker`'s note that the CMS input has no `readonly` moves to its class comment, because the property it sat on moves to the mixin (change-build, plan, agent)
- 22-12-2026: UaPickerRequiredMixin applies UmbFormControlMixin itself, so an element extends UaPickerRequiredMixin(UmbLitElement) and keeps value typed string | undefined (change-build, task 1, agent)
- 22-12-2026: The media key and element key pickers had no component tests, so each got three for the required check, written and passing before the refactor (change-build, plan, agent)

## Follow-ups

None.

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/761

- Task 1: `8f51cac4`. Client npm test: 30 passed on the old element code with the new media key and element key picker tests; mixin test failed before the mixin existed; 40 passed after, document type and media type picker tests unchanged. Review PASS round 1 (its two suggestions folded in). Demo site https://localhost:44307, old build then new build, all four pickers in step settings: saved empty (refused, 'This field is required'), filled, cleared and saved again (refused), filled and saved (closes), plus the live picker in 24 combinations of required, read-only, value and message: results identical. Existing acceptance tests for empty and required fields: 11 passed on the new build. Demo site stopped
