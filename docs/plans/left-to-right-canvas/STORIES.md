# Stories: Left-to-right automation canvas

**9 stories, 51 criteria.** Story ids are used by `PLAN.md` and the spec files, so never renumber them.

The right-to-left specs set `dir="rtl"` on the `ua-automation-canvas` element before it mounts, because no released CMS sets Arabic or Hebrew to right to left until 19.1 (#24566). `UmbLocalizationController.dir()` reads the host's own `dir` first, so this is the path a user's language takes. The 50 ms target for 100 steps is timed by hand in the wire task, not as a spec, because a timing assertion on a shared CI agent would flake.

**Canvas**

- [LTR-1](#ltr-1-every-step-reads-left-to-right) Every step reads left to right, 9 criteria
- [LTR-2](#ltr-2-opening-an-automation-changes-nothing) Opening an automation changes nothing, 4 criteria
- [LTR-3](#ltr-3-new-steps-land-along-the-flow) New steps land along the flow, 5 criteria

**Tidy up**

- [LTR-4](#ltr-4-tidy-up-arranges-the-automation) Tidy up arranges the automation, 8 criteria
- [LTR-5](#ltr-5-tidy-up-is-an-ordinary-edit) Tidy up is an ordinary edit, 5 criteria
- [LTR-6](#ltr-6-old-layouts-offer-tidy-up) Old layouts offer Tidy up, 7 criteria

**Right to left**

- [LTR-7](#ltr-7-the-canvas-mirrors-for-right-to-left-languages) The canvas mirrors for right-to-left languages, 7 criteria

**Run view**

- [LTR-8](#ltr-8-the-run-view-draws-the-same-direction) The run view draws the same direction, 4 criteria

**Localization**

- [LTR-9](#ltr-9-new-labels-are-localized) New labels are localized, 2 criteria

<details>
<summary>Ready and Done</summary>

**Ready:** the role, capability and value are all stated and mean something. Given/When/Then criteria cover the happy path, and sad paths have their own heading. What's out of scope is stated (in `BRIEF.md`). The story passes INVEST.

**Done:** every criterion passes as an executable Playwright acceptance spec, sad paths included. The reviewer has passed the task. The built screens match the mockups in `mockups/`. The smoke test on the demo site has run in both directions.

</details>

---

## LTR-1: Every step reads left to right

As an automation author,
I want every step to take its line in on the left and send its exits out on the right,
so that an automation reads in one direction and uses the width of my screen.

**Happy path**

AC1 — Plain action
  Given an automation with a trigger and a Log message step
  When  I open its Design tab
  Then  the Log message step's input handle is on its left edge and its output handle is on its right edge

AC2 — Trigger
  Given an automation with a trigger
  When  I open its Design tab
  Then  the trigger's output handle is on its right edge

AC3 — If
  Given an automation with an If step
  When  I open its Design tab
  Then  the If step shows the rows True and False, top to bottom, each with its handle on the right edge

AC4 — Request approval
  Given an automation with a Request approval step
  When  I open its Design tab
  Then  the step shows the rows Approved and Rejected, top to bottom, each with its handle on the right edge

AC5 — Loop containers
  Given an automation with a For each step
  When  I open its Design tab
  Then  the step shows the rows Body and Done, top to bottom, each with its handle on the right edge

AC6 — Switch
  Given an automation with a Switch step whose cases are news, blog and default
  When  I open its Design tab
  Then  the step shows the rows news, blog and default, top to bottom, each with its handle on the right edge

AC7 — Actions with outcomes
  Given an automation with an action that declares the outcomes found and notFound
  When  I open its Design tab
  Then  the step shows one row per outcome, each with its handle on the right edge

AC8 — Saved connections keep their exit
  Given an automation saved by the top-to-bottom canvas, with a line from an If step's true exit to a Log message step
  When  I open its Design tab
  Then  that line leaves from the If step's True row

**Edge cases**

AC9 — No top or bottom handles
  Given an automation using every step type: trigger, plain action, If, Request approval, For each, Switch, and an action with outcomes
  When  I open its Design tab
  Then  no handle on the canvas sits on a node's top or bottom edge

## LTR-2: Opening an automation changes nothing

As an automation author,
I want an automation to open exactly as it was saved,
so that looking at an automation never leaves it with changes I didn't make.

**Happy path**

AC1 — Steps stay where they were saved
  Given a saved automation whose steps have known positions
  When  I open its Design tab
  Then  every step is at its saved position

AC2 — Controls and MiniMap corners
  Given a saved automation
  When  I open its Design tab
  Then  the canvas controls sit in the bottom-left corner and the MiniMap in the bottom-right corner

**Sad path**

AC3 — No unsaved changes after opening a new layout
  Given an automation saved by the new canvas
  When  I open its Design tab and leave it without touching anything
  Then  the workspace reports no unsaved changes

AC4 — No unsaved changes after opening an old layout
  Given an automation saved by the top-to-bottom canvas
  When  I open its Design tab and leave it without touching anything
  Then  the workspace reports no unsaved changes

## LTR-3: New steps land along the flow

As an automation author,
I want new steps to appear to the right of where I added them,
so that the automation keeps reading left to right as I build it.

**Happy path**

AC1 — "+" on a plain step
  Given an automation with a trigger and a Log message step with nothing after it
  When  I click the Log message step's "+" and choose an action
  Then  the new step sits to the right of the Log message step, level with it

AC2 — "+" on an exit row
  Given an automation with an If step whose False exit has nothing after it
  When  I click the "+" on the False row and choose an action
  Then  the new step sits to the right of the If step, level with the False row, or below it if being level would overlap another step

AC3 — A second branch from Parallel's Body
  Given an automation with a Parallel step that already has one step on its Body exit
  When  I click the "+" on the Body row and choose an action
  Then  the new step sits below the first branch's step, overlapping no other step

AC4 — Inserting into a line moves later steps right
  Given an automation with the steps A, then B, then C in a row
  When  I insert a new step on the line between A and B
  Then  the new step takes the place of B, and B and C move to the right to make room, and neither moves down

AC5 — Dropping a line on empty canvas
  Given an automation with a Log message step
  When  I drag from its output handle and drop on empty canvas
  Then  the step I choose is placed with its top-left corner at the drop point

## LTR-4: Tidy up arranges the automation

As an automation author,
I want one action that arranges my automation left to right,
so that I don't have to drag every step into place by hand.

**Happy path**

AC1 — A chain becomes one row
  Given an automation with a trigger followed by 6 steps in a chain
  When  I click Tidy up
  Then  the 7 nodes sit in one row, left to right in chain order, 80 px apart

AC2 — Branches follow the exit rows
  Given an automation with a Switch step whose cases news, blog and default each lead to a different step
  When  I click Tidy up
  Then  the news, blog and default steps sit in that order from top to bottom, in the column right of the Switch step

AC3 — A merge sits right of all its inputs
  Given an automation where two branches of different lengths both lead into a Publish step
  When  I click Tidy up
  Then  the Publish step is in a column to the right of every step that leads into it

AC4 — Children are centred on their exit row
  Given an automation with an If step whose True and False exits each lead to one step
  When  I click Tidy up
  Then  the True step is vertically centred on its row, and the False step is centred on its row or below it, never overlapping the True step

AC5 — Nothing overlaps
  Given an automation with a Switch, an If inside one of its branches, and a For each in another
  When  I click Tidy up
  Then  no two steps overlap and every pair of steps in the same column is at least 40 px apart

AC6 — Unconnected steps go after
  Given an automation with a step that no line reaches from the trigger
  When  I click Tidy up
  Then  that step is placed below the connected steps

AC7 — The view fits
  Given an automation that's partly off screen
  When  I click Tidy up
  Then  every step is within the visible canvas

AC8 — A long chain still fits a 1440 px screen
  Given a 1440 × 900 window and an automation with a trigger followed by 5 steps in a chain
  When  I click Tidy up
  Then  every step is within the visible canvas at a zoom of 0.5 or more

## LTR-5: Tidy up is an ordinary edit

As an automation author,
I want Tidy up to behave like any other change I make on the canvas,
so that I decide whether to keep the new layout.

**Happy path**

AC1 — Unsaved changes
  Given a saved automation with no unsaved changes
  When  I click Tidy up
  Then  the workspace reports unsaved changes

AC2 — Saving keeps the layout
  Given an automation I've just tidied
  When  I save it and reopen it
  Then  every step is at its tidied position

AC3 — Discarding puts it back
  Given an automation I've just tidied
  When  I leave the workspace and discard the changes, then reopen it
  Then  every step is at its position from before the tidy

AC4 — Keyboard
  Given the Design tab of an automation
  When  I Tab to the canvas control labelled "Tidy up" and press Enter
  Then  the automation is tidied

**Sad path**

AC5 — Not saved by itself
  Given an automation I've just tidied
  When  I read it through the Management API without saving
  Then  the API returns the positions from before the tidy

## LTR-6: Old layouts offer Tidy up

As an automation author opening an automation built with the old canvas,
I want to be told it's laid out top to bottom and offered Tidy up,
so that I can switch it to the new layout when I'm ready.

**Happy path**

AC1 — Notice on an old layout
  Given an automation whose canvas state has no layout marker
  When  I open its Design tab
  Then  the canvas shows the notice "This automation is laid out top to bottom." with a Tidy up button

AC2 — The notice's button tidies
  Given an automation showing the old-layout notice
  When  I click the notice's Tidy up button
  Then  the automation is tidied, as with the Tidy up control

AC3 — The notice stays until saved
  Given an automation showing the old-layout notice
  When  I click Tidy up
  Then  the notice is still shown

AC4 — Saving ends the notice
  Given an automation showing the old-layout notice
  When  I save it, without tidying, and reopen it
  Then  no notice is shown

AC5 — Automations created through the API
  Given an automation created through the Management API with an empty canvas state
  When  I open its Design tab
  Then  the old-layout notice is shown

AC6 — New automations
  Given a new automation created and saved from the canvas
  When  I reopen it
  Then  no notice is shown

**Edge cases**

AC7 — No close button
  Given an automation showing the old-layout notice
  When  I look at the notice
  Then  it has no close button

## LTR-7: The canvas mirrors for right-to-left languages

As an automation author whose backoffice language is right to left,
I want the canvas to run right to left,
so that automations read in the same direction as the rest of my backoffice.

**Happy path**

AC1 — The trigger is on the right
  Given a right-to-left backoffice and an automation with a trigger followed by a Log message step
  When  I open its Design tab
  Then  the trigger sits to the right of the Log message step

AC2 — Handles are mirrored
  Given a right-to-left backoffice and an automation with an If step
  When  I open its Design tab
  Then  the If step's input handle is on its right edge and its True and False handles are on its left edge

AC3 — Dragging along the flow
  Given a right-to-left backoffice and an open automation
  When  I drag a step 150 px to the left and save
  Then  the step's saved x position has increased

AC4 — Saved in one direction, opened in the other
  Given an automation saved from a right-to-left backoffice
  When  I open it in a left-to-right backoffice
  Then  its steps keep the same order along the flow, mirrored, with no step moved relative to the others

AC5 — Controls and MiniMap corners
  Given a right-to-left backoffice
  When  I open an automation's Design tab
  Then  the canvas controls sit in the bottom-right corner and the MiniMap in the bottom-left corner

AC6 — Tidy up runs leftwards
  Given a right-to-left backoffice and an automation with a trigger followed by 3 steps in a chain
  When  I click Tidy up
  Then  the 4 nodes sit in one row, from right to left in chain order

**Edge cases**

AC7 — A viewport saved in the other direction
  Given an automation whose viewport was saved from a left-to-right backoffice
  When  I open it in a right-to-left backoffice
  Then  the canvas fits every step into view instead of restoring the saved viewport

## LTR-8: The run view draws the same direction

As someone checking what an automation did,
I want the run view to draw the automation the same way the editor does, without editing tools,
so that I can follow the run's path without changing anything.

**Happy path**

AC1 — Saved positions, left to right
  Given a completed run of an automation saved by the new canvas
  When  I open the run's Canvas tab
  Then  every step is at its saved position, with inputs on the left and exits on the right

**Edge cases**

AC2 — No Tidy up
  Given a completed run
  When  I open the run's Canvas tab
  Then  the canvas controls have no Tidy up button

AC3 — No notice on an old layout
  Given a completed run of an automation saved by the top-to-bottom canvas
  When  I open the run's Canvas tab
  Then  no old-layout notice is shown

AC4 — No "+" buttons
  Given a completed run
  When  I hover a step on the run's Canvas tab
  Then  no "+" button is shown

## LTR-9: New labels are localized

As an automation author whose backoffice isn't in English,
I want the canvas's new labels to come from the backoffice's translations,
so that they can be translated like everything else.

**Happy path**

AC1 — Text, not keys
  Given an automation with a For each step and an old layout
  When  I open its Design tab
  Then  the Body and Done rows, the notice and the Tidy up control's label all show their English text, not a localization key

AC2 — The Tidy up control is labelled
  Given the Design tab of an automation
  When  I look at the Tidy up control
  Then  its `title` and `aria-label` are both "Tidy up"
