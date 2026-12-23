# Brief: Left-to-right automation canvas

The automation canvas runs top to bottom, but branches already leave steps sideways, so a real automation reads in two directions and fills a narrow strip down a wide screen. Automation authors in the backoffice want it to read left to right like other workflow tools, mirrored to right to left when their backoffice language is right to left.

## Why now
- Screen space: a tall, narrow graph leaves most of a wide screen empty, and long automations need constant scrolling.
- Mixed directions today: the main flow goes down, but outcome exits and Switch cases leave from the right, while If, Approval and loop exits leave from the bottom.
- Users and customers have asked for it.
- Other workflow tools read left to right, so that's what authors expect.

## Done when
- Every step on the canvas connects in one direction: in from the left, out to the right. No exit leaves from the bottom.
- The editor, the read-only run view and the version history snapshot all draw left to right.
- A step added from a "+" button or by dropping onto a line lands to the right of the step before it.
- An existing automation's connection points move to the left and right edges straight away, wherever its steps were saved.
- An existing automation can be arranged left to right without the author dragging steps by hand. This can be a "Tidy up" action, an automatic tidy, or both (see Unknowns).
- A tidy is an ordinary unsaved change: the author saves it or discards it. Tidying on its own never saves, adds a version or flags an automation as changed.
- When the backoffice is right to left (Arabic or Hebrew), the canvas is mirrored: the trigger sits on the right and the flow runs leftwards.
- A straight chain of 5 steps after the trigger fits a 1440 px wide screen at zoom 0.5 or more without scrolling.

## Must work with
- Umbraco 19 (`v19/dev`) first, in a 19.x minor. A later port to v17 and v18 may follow, so the design shouldn't rely on anything only v19 has without saying so.
- The backoffice's own direction, set from the user's language. CMS PR [#24566](https://github.com/umbraco/Umbraco-CMS/pull/24566) makes Arabic and Hebrew lay out right to left. It merged on 08-12-2026 into the CMS `v17/dev`, `v18/dev` and `main` branches, which their `version.json` files put at 17.10, 18.5 and 19.1. None of those is released yet, so on CMS 19.0 an Arabic backoffice still lays out left to right.
- Automations saved, exported or published on any earlier version, including v17 and v18 exports imported into v19.
- Umbraco.Deploy.Automate moving automations between environments.
- React Flow (`@xyflow/react` 12), which the canvas is built on.

## What a re-layout touches
Checked on `v19/dev`. These are the effects of saving a tidied layout. An automatic tidy has to avoid causing them on its own.

- **A new version.** Every save writes a full snapshot to version history, so each tidy that's saved adds one entry.
- **"Unpublished changes" on published automations.** The tree flags a published automation as changed whenever its draft version is newer than the published one (`automation-tree.server.data-source.ts:151`). Positions don't change how it runs, but the flag stays until someone publishes again.
- **The hand-placed layout is gone.** The canvas has no undo. Before saving, discarding changes brings the old layout back. After saving, the only way back is restoring an older version from history.
- **Past runs change too.** The run view draws a run using the automation as it is now, not the version that ran (`run-workspace.context.ts:75`). Tidying an automation changes how every earlier run of it looks. This is already true for any edit.
- **Other environments.** Positions travel in export files and through Deploy. A layout tidied in one environment shows as a change to deploy. Not checked in the Deploy.Automate code.
- **Tidying when the editor opens.** If a tidy on open counts as an edit, every untouched automation shows as changed. That was bug #481 for the viewport, fixed in #482.

## Unknowns
- **Tidy up action, automatic tidy, or both.** An automatic tidy saves authors a step, but it has to know an old layout from one an author arranged on purpose. It also has to avoid the effects above. A "Tidy up" action is simpler, but every old automation looks odd until someone uses it.
- **Layout quality.** Nothing lays out the graph today: every step keeps the x/y it was dropped at. Tidy up has to cope with Switch steps with many cases, loop containers, approval branches and several lines into one step.
- **Right to left in React Flow.** React Flow has no right-to-left mode. Its coordinates always grow to the right. Mirroring may mean flipping the coordinates, flipping the drawing, or something else, and node text must still read normally. Saved positions should mean the same thing whichever direction the author uses.
- **Branch labels on the side.** If/else, Approved/Rejected and Body/Done are labelled by where their exit sits on the bottom edge today. On the right edge they need to stay readable and in a sensible order.
- **Tests and docs.** Acceptance test helpers and docs screenshots assume the current layout and will need updating.

## Not doing
- **v17 and v18 for now.** Built on v19 first. A port may follow once it has proved itself there.
- **A choice of direction.** Left to right replaces top to bottom for everyone. No per-automation or per-user switch.
