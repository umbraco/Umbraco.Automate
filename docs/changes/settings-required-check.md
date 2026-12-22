# Refuse an empty required setting, whatever editor it uses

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
- Different cause: `notification-channel-modal.element.ts` has no validation context and never
  validates, on any version line. See Follow-ups.

## Approach

Bring over the check from v19 as it is. The settings form keeps one `UaRequiredFieldValidator`
per visible required field, registered with the surrounding validation context, so an empty
value blocks the save whatever the editor does. The form also passes Umbraco's own "empty"
message key as `mandatoryMessage`: the context drops a message with the same type, path and
text, so an editor that does honour `mandatory` still reports the problem once. Wrapping each
CMS editor, as #686 did, would leave the gap open for every editor nobody has wrapped yet.

Undefined, null and "" count as empty. `false`, `0` and an empty list don't.

## Tasks

- [ ] Add `UaRequiredFieldValidator` and use it in the settings form, with component tests for: an empty required field, an optional field, a field hidden by `visibleWhen`, an editor that already enforces `mandatory`, an empty list, `false` and `0`, a binding, and the message clearing once the field is filled

## Out of scope

- The picker wrappers' own required check (`core/components/*-picker`), which #716 changes.
- Validating the notification channel dialog.
- Any change on v19.

## Decisions

## Follow-ups

- The notification channel dialog never validates, so its required Recipients and URL can be saved empty, on v17, v18 and v19.

## Log

