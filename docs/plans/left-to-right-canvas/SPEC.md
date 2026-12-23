# Spec: Left-to-right automation canvas

## Endpoints
None. The Management API, its models and the saved data shape are unchanged. `canvasState` stays an opaque JSON string to the server.

## Rules
- **R1** Every step takes lines in on its inline-start edge (left in LTR) and sends lines out on its inline-end edge (right in LTR). No handle sits on a top or bottom edge.
- **R2** A step with more than one exit shows one row per exit, each with its handle on the inline-end edge: If (True, False), Request approval (Approved, Rejected), For each, While and Parallel (Body, Done), Switch (its cases) and actions that declare outcomes (their outcomes).
- **R3** Handle ids don't change, so every saved connection opens attached to the same exit as before.
- **R4** Opening an automation never moves a step. Each step opens at its saved position, laid out left to right (or right to left, per R11).
- **R5** Opening an automation, of any age, in either direction, never marks it as having unsaved changes.
- **R6** Tidy up arranges every step:
  - Columns follow the longest path from the trigger, so a step with several incoming lines sits right of all of them.
  - A branching step's children run top to bottom in the order of its exit rows.
  - Each child is centred on the row it hangs off, unless that would overlap the step above it in the same column.
  - Columns are 80 px apart and rows 40 px apart. No two steps overlap.
  - Steps that no line reaches from the trigger are placed after the connected ones.
  - The view then fits the whole automation.
- **R7** Tidy up is an unsaved change like a drag. The workspace shows unsaved changes, nothing is saved, and Discard puts every step back where it was.
- **R8** Tidy up isn't offered on a read-only canvas (the run view).
- **R9** An automation has an old layout when its `canvasState` is empty or has no `"layout": "horizontal"`. Every save from the new canvas writes that marker. Automations created through the Management API or imported from v17/v18 export files without it count as old.
- **R10** A step added with a "+" button lands on the inline-end side of the exit it was added from, level with that exit's row. Adding a second step from the same exit places it below the first, clear of other steps.
- **R11** The direction follows the backoffice: the document's `dir`, set from the user's language. In right to left, the trigger sits on the right, lines run leftwards, and a step's saved x is measured from its right edge. The saved numbers are the same in both directions, so an automation saved in one direction opens correctly in the other.
- **R12** A step inserted into an existing line moves the downstream steps along the flow (to the inline end) to make room, not down.
- **R13** The saved viewport is restored only when it was saved in the same direction. Otherwise the canvas fits the view.
- **R14** Controls (zoom in, zoom out, fit view, lock, Tidy up) sit in the inline-start bottom corner. The MiniMap sits in the inline-end bottom corner.
- **R15** Every new string is localized: "Tidy up" (as the button's `title` and `aria-label`), the old-layout notice, and the Body and Done row labels.

## Automation editor: Design view
Opens from an automation in the Automation section tree, Design tab.

![Left-to-right canvas mockup](./mockups/canvas-ltr.png)

[Mockup source](./mockups/canvas-ltr.html)

| When | The screen |
|---|---|
| A step is hovered | Its "+" shows beyond the end edge, level with the exit (shown on Get content) |
| Tidy up is clicked | Steps move to their tidy positions and the view fits. The workspace shows unsaved changes |
| Save after tidying | Saved like any edit. A published automation shows "unpublished changes" until it's published again |
| A new automation | The trigger placeholder, as today. Tidy up with only a trigger just fits the view |

A tidy can't be undone except by discarding unsaved changes, which also drops any other unsaved edits. The workspace's usual leave-without-saving prompt applies.

## Automation editor: an old layout
The Design tab of an automation saved by the top-to-bottom canvas, or created without a layout.

![Old layout in the left-to-right canvas mockup](./mockups/canvas-old-layout.png)

[Mockup source](./mockups/canvas-old-layout.html)

| When | The screen |
|---|---|
| It opens | Steps at their saved positions, with the new side handles. The notice, "This automation is laid out top to bottom." with a Tidy up button, shows at the top centre of the canvas. It has no close button |
| Tidy up (notice or Controls) | As in the Design view. The notice stays until the automation is saved |
| It's saved, tidied or not | The marker is written. The notice doesn't come back |

## Automation editor: right to left
The Design tab, with the user's backoffice language set to Arabic or Hebrew (CMS 17.10, 18.5 or 19.1 and later).

![Right-to-left canvas mockup](./mockups/canvas-rtl.png)

[Mockup source](./mockups/canvas-rtl.html)

Everything above applies, mirrored. Automate ships English strings only, so its own labels (Design, Trigger, Body, Done, Tidy up, Save) stay English inside the right-to-left layout. Step names are whatever the author typed. Dragging, connecting, dropping on the pane and Tidy up behave as they do left to right (R11).

## Run view
The Canvas tab of a run, opened from an automation's Runs tab.

![Run view mockup](./mockups/run-view-ltr.png)

[Mockup source](./mockups/run-view-ltr.html)

The same canvas, read-only, in the user's direction. The taken path is green and skipped steps are dashed, as today. It draws the automation's saved positions, with no Tidy up, no notice and no "+" buttons (R8).

## Targets
- A trigger plus 5 steps, tidied, fits the canvas of a 1440 × 900 window without panning, at zoom 0.5 or more (React Flow's minimum).
- Tidy up's layout of 100 steps finishes within 50 ms on a typical laptop, so it needs no waiting state. Click to settled, including React Flow's render and the fit to view, stays under about 100 ms, which still reads as instant.
- Tidy up is a real button: reachable with Tab, has a localized `aria-label`, and works with Enter or Space.
- The canvas passes the existing acceptance tests unchanged, apart from tests that assert top-to-bottom placement.
