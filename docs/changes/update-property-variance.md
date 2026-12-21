# Update Property actions honour the property's own variation

Branch `v18/feature/update-property-variance`, cut from `v18/dev`. Source: tracker issue #575.

## Problem

Update Content Property, Update Media Property and Update Element Property fail when they
write an invariant property on a culture-variant type. The step errors with
`NotSupportedException` ("culture variation is disabled"), whether Culture is blank or set.
A Segment given for a property that doesn't vary by segment fails the same way. Editors
can't use these actions on common properties of multilingual sites, such as a shared
`customSchema` field on a variant library element.

## Repro

1. Create a document type that varies by culture, with an invariant Textstring property
   `invariantText`. Create and save a document of that type.
2. Build an automation with a Manual trigger and an Update Content Property step: the
   document's key, Property Alias `invariantText`, Value `Hello`, Culture blank.
3. Run it. Expected: the step succeeds and the property holds `Hello`. Actual: the step
   fails with `NotSupportedException`.

Unit specs reproduce it by asserting the culture and segment passed to `SetValue` for an
invariant property on a culture-variant type.

## Cause

`NormaliseCulture` picks the culture from the **content type's** variation, never the
property's. The raw `Segment` setting is passed straight through.

- `Umbraco.Automate/src/Umbraco.Automate.Core/Actions/BuiltIn/UpdateContentPropertyAction.cs:157-158`, `:210`
- Same cause: `UpdateMediaPropertyAction.cs` (same lines). Fixed here, same fix.
- Same cause: `UpdateElementPropertyAction.cs` (same lines). Fixed here, same fix.
- Not the same cause: Create Content and Create Element already guard each property with
  `PropertyType.VariesByCulture()` (#357/#358). The Get actions read through a
  `VariationContext`. Create Media passes no culture at all (it has no Culture setting),
  which is a different gap; see Follow-ups.

## Approach

In each of the three actions, look the property up on the item (`Properties.TryGetValue`)
once it is known to exist, and derive the culture and segment from its `PropertyType`: the
requested culture (or the item's first available culture when blank) only when
`PropertyType.VariesByCulture()`, and the segment only when `PropertyType.VariesBySegment()`;
otherwise `null`. The same values feed the previous-value `GetValue`, the output `Culture`
and `Segment`, and the `DescribeUpdate` log line. Each action keeps its own copy for now:
#578 folds the three into a shared helper later, so building one here would collide with it.

## Tasks

- [x] Update Content Property: derive culture and segment from the property type, with specs in `UpdateContentPropertyActionTests` (invariant property on a culture-variant type with Culture blank and with Culture set; Segment on a property that doesn't vary by segment; variant property still gets the requested and fallback culture)
- [x] Update Media Property: same change and specs in `UpdateMediaPropertyActionTests`
- [x] Update Element Property: same change and specs in `UpdateElementPropertyActionTests`

## Out of scope

- A shared variation helper across the actions (#578).
- Create Media's lack of any culture handling (follow-up).
- A culture-variant property on an item with no available cultures (existing behaviour,
  unchanged).
- Validating that a requested culture exists on the item.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

## Follow-ups

- Create Media's Properties write every value with no culture, so a culture-variant property on a culture-variant media type throws on create. Needs a Culture setting or a default-culture rule; separate cause.

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/685 (draft)

Demo site: none during tasks; a copy of the main checkout's `demos/v18` SQLite demo is started once at Finish with `dotnet run --launch-profile DemoSite --urls https://localhost:<free port>` for the end-to-end Repro.

- Task 1: `c9b82df8`. UpdateContentPropertyActionTests: 6 new/changed specs red before the fix (invariant property on culture-variant type with blank and set Culture, Segment on non-segment property, segment-variant property), 21/21 green after; reviewer PASS in 1 round (culture trim removed); no demo site during tasks, end-to-end Repro runs at Finish
- Task 2: `102c15cd`. UpdateMediaPropertyActionTests: 7 specs red before the fix, 22/22 green after; reviewer PASS in 1 round; no demo site during tasks, smoke is the specs red-before/green-after, end-to-end Repro runs at Finish
- Task 3: `199d54c9`. UpdateElementPropertyActionTests: 7 specs red before the fix, 57/57 green after across Element and Content suites; one extra spec added to UpdateContentPropertyActionTests (RequestedCulture_OutputsNoCulture) so all three suites match; reviewer PASS in 1 round; no demo site during tasks, smoke is the specs red-before/green-after, end-to-end Repro runs at Finish
