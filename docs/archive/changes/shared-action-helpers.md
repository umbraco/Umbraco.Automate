# Share the helpers the content, media and element actions each copy

> **Status:** Shipped in #705 into `v18/dev` on 22-12-2026. One follow-up still open (below).

Branch `v18/feature/shared-action-helpers`, cut from `v18/dev`. Source: tracker issue #578.

## Problem

Every built-in content, media and element action keeps its own private copy of the same few
helpers. A fix to one copy (like the culture fix for the Update Property actions in #575, or
the referenced-item mapping in #577) has to be repeated by hand in each, and it's easy to miss
one. Maintainers want one place to change.

Copies on `v18/dev` before this change:

| Helper | Copies | Where |
| --- | --- | --- |
| `OperationResultType` → error category | 6 | Create Content/Media/Element (save), Update Content/Media/Element Property |
| Publish status → error category | 2 | Publish Content, Publish Element |
| Unpublish status → error category | 2 | Unpublish Content, Unpublish Element (Element maps two extra variance statuses) |
| Move status → error category | 2 | Move Content, Move Media |
| `DescribeUpdate` | 3 | Update Content/Media/Element Property (Media has no ", saved as a draft") |
| `NormaliseCulture` over published items | 6 | Get Content/Media/Element and their Get Property actions |
| `ResolveCulture` / `ResolveSegment` over `IContentBase` (was `NormaliseCulture` before #575) | 3 + 3 | Update Content/Media/Element Property |
| `ParseCultures` | 4 | 2 for publish (schedule models), 2 for unpublish (case-insensitive set) |
| Acting-user key fallback | 12 | Create ×3, Move ×2, Update Property ×3, Publish ×2, Unpublish ×2 |

## Approach

Add one `internal static class BuiltInActionHelpers` in `Actions/BuiltIn` and move the actions
onto it one family at a time. Each helper is a straight copy of the code the actions have
today, so nothing changes for anyone running an automation. Where copies differ, the helper
keeps every caller's behaviour:

- `DescribeUpdate` takes a `savedAsDraft` flag: true for content and elements, false for media.
- The unpublish mapper holds the Unpublish Content set (with #577's
  `CannotUnpublishWhenReferenced => Validation`). Unpublish Element checks its two extra
  variance statuses first and then calls the shared mapper.
- The Update Property actions keep #575's rule (the property's variation decides, not the
  type's) through `ResolvePropertyCulture(requested, propertyType, IContentBase)` and
  `ResolvePropertySegment(requested, propertyType)`. The Get actions' published-item
  `NormaliseCulture(requested, IPublishedElement)` is a separate helper, since it reads the
  type's variation and published cultures.
- The acting-user helper throws the same `InvalidOperationException` with the same message.

A shared helper class over a base class for the actions: the actions already derive from
`ActionBase<TSettings, TOutput>`, which is public, and a new base would change public API.

Planned helper surface (all `internal static`):

```
BuiltInActionHelpers
├── GetActingUserKey(IBackOfficeSecurityAccessor, ActionContext) : Guid
├── MapSaveErrorCategory(OperationResultType) : StepRunErrorCategory
├── MapPublishErrorCategory(ContentPublishingOperationStatus) : StepRunErrorCategory
├── MapUnpublishErrorCategory(ContentPublishingOperationStatus) : StepRunErrorCategory
├── MapMoveErrorCategory(ContentEditingOperationStatus) : StepRunErrorCategory
├── DescribeUpdate(alias, item, requestedCulture, culture, segment, savedAsDraft) : string
├── NormaliseCulture(string?, IPublishedElement) : string?
├── ResolvePropertyCulture(string?, IPropertyType, IContentBase) : string?
├── ResolvePropertySegment(string?, IPropertyType) : string?
├── ParsePublishCultures(string?) : List<CulturePublishScheduleModel>
└── ParseUnpublishCultures(string?) : HashSet<string>?
```

The existing action specs stay as they are and must stay green; the helper gets its own specs.
Verified end to end by running one action from each family on the demo site.

## Tasks

- [x] Add `BuiltInActionHelpers` with every helper above, copied from the actions' current code, and specs for each in `BuiltInActionHelpersTests` (no callers yet)
- [x] Get family: move Get Content/Media/Element and Get Content/Media/Element Property onto `NormaliseCulture`, deleting their copies
- [x] Create and Move family: move Create Content/Media/Element onto `MapSaveErrorCategory` and `GetActingUserKey`, and Move Content/Media onto `MapMoveErrorCategory` and `GetActingUserKey`, deleting their copies (Create Element's own `ContentEditingOperationStatus` mapper stays: it's unique)
- [x] Update Property family: move Update Content/Media/Element Property onto `MapSaveErrorCategory`, `DescribeUpdate`, `ResolvePropertyCulture`, `ResolvePropertySegment` and `GetActingUserKey`, deleting their copies
- [x] Publish family: move Publish/Unpublish Content and Publish/Unpublish Element onto `ParsePublishCultures`/`ParseUnpublishCultures`, `MapPublishErrorCategory`/`MapUnpublishErrorCategory` and `GetActingUserKey`, deleting their copies

## Out of scope

- Any change in behaviour, including making the copies that differ agree (Media's log line,
  Unpublish Element's extra variance statuses).
- Any change to public API. Public action classes keep their constructors and members.
- Other actions' user lookups (Send Email, Notify Editor) and the Management API controllers'
  current-user lookups, which don't share this fallback.
- Create Element's `ContentEditingOperationStatus` mapper, which has no copy.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 21-12-2026: Families split by what the actions do (Get, Create and Move, Update Property, Publish) rather than by content/media/element, so each task moves every copy of the helpers it touches at once (change-build, plan, agent)
- 21-12-2026: Folded in the Move status mapper (2 identical copies): same cause, same fix, no behaviour change (change-build, plan, agent)
- 21-12-2026: DescribeUpdate takes the pre-formatted item string; ResolvePropertyCulture takes IContentBase; NormaliseCulture takes IPublishedElement (change-build, task 1, agent)

## Follow-ups

- Unpublish Content maps `CannotPublishInvariantWhenVariant` and `CannotPublishVariantWhenNotVariant` to Unknown, Unpublish Element to Validation. Deciding which is right is a behaviour change, so it's a separate issue.

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/705 (draft)
Demo site: none during tasks; started once at Finish for the combined smoke of every family (`demos/v18/Umbraco.Automate.DemoSite`, `dotnet run --launch-profile DemoSite`, port from `git wdp-port`)

- Task 1: `4a09f29b`. BuiltInActionHelpers specs 73/73 pass; reviewer (opus) PASS, round 1; demo smoke deferred to Finish
- Task 2: `08f692aa`. Get family specs 150/150 pass (full unit suite 3052/3052 in review); reviewer (opus) PASS, round 1; demo smoke deferred to Finish
- Task 3: `58ec2742`. 239 filtered unit tests green (Create/Move Content/Media, Create Element, BuiltInActionHelpers), full unit suite 3052/3052 per reviewer; review PASS round 1; demo smoke deferred to Finish
- Task 4: `2eb798db`. 155 filtered unit tests green (Update Content/Media/Element Property, BuiltInActionHelpers), full unit suite 3052/3052 per reviewer; review PASS round 2 (round 1: Media cref needed its Models using); demo smoke deferred to Finish
- Task 5: `c67bb55e`. 118 filtered unit tests green (Publish/Unpublish Content and Element, BuiltInActionHelpers); reviewer (opus) PASS, round 1; demo smoke deferred to Finish
- Finish: full unit suite 3054/3054. Whole-feature review (opus) PASS, no findings. Copies after: every shared helper 0 private copies left; two mappers stay on purpose (Create Element's editing-status mapper, Unpublish Element's two extra variance statuses, which then delegate to the shared mapper).
- Finish smoke (v18 demo site, SQLite, `DisableUnpublishWhenReferenced=true`, runs via the manual-trigger endpoint): Create Content completed; Update Content Property on an invariant property of a culture-variant type, Culture blank, completed with "Updated 'invText' on 'Target' (...), saved as a draft" and no culture note; on the variant property, Culture blank, logged "...; no culture was given, so en-US was used"; Publish Content (en-US, da) completed; Unpublish Content on a referenced page failed with CannotUnpublishWhenReferenced, category Validation, 1 attempt, still published; Update Element Property, Get Element and Publish Element completed; Get Content with Culture blank returned en-US.
