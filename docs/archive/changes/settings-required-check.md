# Refuse an empty required setting, whatever editor it uses

> **Status:** Shipped in #759 into `v18/dev`. The follow-ups below are still open; the v17 port is #764.

Branch `v18/feature/settings-required-check`, cut from `v18/dev`. Source: issue #717.

## Problem

A step, trigger or connection can be saved with a required setting left empty. The settings
form leaves the check to each property editor, and some of Umbraco's own editors ignore the
"mandatory" flag. Umbraco.Automate 19 already refuses the save; 18 and 17 don't.

## Repro

1. Register an action and a connection type whose settings have a `[Required]` field with
   `EditorUiAlias = "Umb.PropertyEditorUi.DocumentTypePicker"`. No built-in step, trigger or
   connection has a required field on an editor that ignores `mandatory`, so this is a
   throwaway type in the demo site, never committed.
2. Add the step to an automation, leave the field empty and choose Save in its settings.
3. Expected: the settings stay open and the field is marked invalid. Actual: they save and close.
4. Do the same with the connection.

## Cause

- `settings-form.element.ts`, `#renderField`: passes `mandatory` to `umb-property` and does
  nothing else. `umb-property` only registers a validator for an editor that is a form control.
  Umbraco's Document Type, Media Type, Media Entity, Date Time and Select editors aren't, on
  17.6 and 18.1.
- Every host of the form goes through this element, so one fix covers steps, triggers,
  connections and webhook authenticators.
- Different cause: `notification-channel-modal.element.ts` has no validation context of its own
  and never validates, on any version line. See Follow-ups.

## Approach

Bring over the check from v19, with two corrections (see Decisions). The settings form keeps one `UaRequiredFieldValidator`
per visible required field, registered with the surrounding validation context, so an empty
value blocks the save whatever the editor does. The form also passes Umbraco's own "empty"
message key as `mandatoryMessage`: the context drops a message with the same type, path and
text, so an editor that does honour `mandatory` still reports the problem once. Wrapping each
CMS editor, as #686 did, would leave the gap open for every editor nobody has wrapped yet.

Undefined, null and "" count as empty. `false`, `0` and an empty list don't.

## Tasks

- [x] Add `UaRequiredFieldValidator` and use it in the settings form, with component tests for: an empty required field, an optional field, a field hidden by `visibleWhen`, an editor that already enforces `mandatory`, an empty list, `false` and `0`, a binding, and the message clearing once the field is filled

## Out of scope

- The picker wrappers' own required check (`core/components/*-picker`), which #716 changes.
- Validating the notification channel dialog.
- Any change on v19. It needs the two corrections too; see Follow-ups.

## Decisions

- 22-12-2026: The validator leads the user to its field when a save is refused. v19's version registers first with an empty focus method, so focus stayed on the Save button for every required setting, including those that worked on v18 (change-build, task 1, agent)
- 22-12-2026: The validator removes only its own message. v19's version also removed the message of an editor that is invalid for another reason, such as a number below its minimum, so the marker on the label vanished on the second save (change-build, task 1, agent)
- 22-12-2026: An empty setting now reads "Value cannot be empty", Umbraco's own translated text, instead of "This field is required", as on v19 (change-build, task 1, agent)

## Follow-ups

- v19 needs the two corrections above.
- The notification channel dialog has no validation context of its own, on v17, v18 and v19. Its required Recipients and URL can be saved empty, and once the automation has been saved, closing the dialog with one empty can block the next save of the automation.
- A CMS editor that isn't a form control shows only the red marker on the label, not the message text, on v17, v18 and v19.
- A step's connection binding field still says "This field is required" (`node-settings-modal.element.ts`), on v17, v18 and v19.

## Log

- Task 1: `30c8d5bc`. 10 of the first 18 component tests failed on the unfixed form; 26/26 pass now, and all 50 client tests. Reviewer: FAIL (focus), FAIL (tab switch), PASS. Demo site on 18.1, with a throwaway step and connection type: an empty required CMS picker saved before and is refused now, for a step, an existing step and a connection; a bound value, 0, an empty list and a hidden field still save; no double message; the marker clears once the field is filled. Existing acceptance specs for required types, the settings form and connections: 8/8
