[Plan folder](https://github.com/umbraco/Umbraco.Automate/blob/60a931c84301ebb8a5c2fa95340cc17b6f49cd0b/docs/plans/left-to-right-canvas/README.md) | [Spec](https://github.com/umbraco/Umbraco.Automate/blob/60a931c84301ebb8a5c2fa95340cc17b6f49cd0b/docs/plans/left-to-right-canvas/SPEC.md)

> [!IMPORTANT]
> **6 choices were made without you.** Please check each one.
>
> **1. Behavior: which saves clear the old-layout notice**\
> Plan said: every save from the new canvas marks the automation as left to right\
> Built: [every save from the automation workspace does](https://github.com/umbraco/Umbraco.Automate/blob/60a931c84301ebb8a5c2fa95340cc17b6f49cd0b/Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Client/src/automation/workspace/automation/automation-workspace.context.ts#L124), so just renaming an old automation also removes the notice, without tidying it
>
> - **A. Keep it** *(recommended)*. Tidy up stays in the canvas controls
> - B. Only mark it when the canvas itself was changed
>
> **2. Behavior: inserting a step on a line**\
> Plan said: steps after it move along the flow to make room\
> Built: [the new step takes the next step's place](https://github.com/umbraco/Umbraco.Automate/blob/60a931c84301ebb8a5c2fa95340cc17b6f49cd0b/Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Client/src/automation/workspace/automation/canvas/utils/insert-placement.ts#L30), and that step and everything after it move 360 px along
>
> - **A. Keep it** *(recommended)*. "+" on a connected exit already worked this way
> - B. Only move steps that would overlap
>
> **3. Behavior: a new step isn't always level with its exit**\
> Plan said: a step added with "+" lands level with the exit's row\
> Built: [it lands lower in the same column when that spot is taken](https://github.com/umbraco/Umbraco.Automate/blob/60a931c84301ebb8a5c2fa95340cc17b6f49cd0b/Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Client/src/automation/workspace/automation/canvas/nodes/AddActionButton.tsx#L67). Tidy up does the same for an If's False step, because the two rows are closer together than two steps are tall
>
> - **A. Keep it** *(recommended)*. Steps never overlap
> - B. Always level, and let them overlap
>
> **4. Behavior: fitting the view keeps the bottom clear**\
> Plan said: nothing about the MiniMap covering steps. You asked for a fix, not how\
> Built: [a fixed 180 px at the bottom](https://github.com/umbraco/Umbraco.Automate/blob/60a931c84301ebb8a5c2fa95340cc17b6f49cd0b/Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Client/src/automation/workspace/automation/canvas/AutomationCanvas.tsx#L50), so a fitted canvas is about 9% smaller than before
>
> - **A. Keep it** *(recommended)*
> - B. Fit to the full height, and let the MiniMap cover steps
>
> **5. UI: where a line's toolbar opens**\
> Plan said: nothing about the line toolbar\
> Built: [beside the line, near the pointer](https://github.com/umbraco/Umbraco.Automate/blob/60a931c84301ebb8a5c2fa95340cc17b6f49cd0b/Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Client/src/automation/workspace/automation/canvas/edges/AutomationEdge.tsx#L112), clear of steps, handles, "+" and other lines. Opening it on the line made a click hit a button instead of selecting the line
>
> - **A. Keep it** *(recommended)*
> - B. Always open it at the middle of the line
>
> ![Line toolbar open beside a hovered line](https://github.com/user-attachments/assets/8ee699db-ae1f-4f98-83b1-883edcc2debe)
>
> **6. UI: a selected line's toolbar covers the "+"**\
> Plan said: nothing about the line toolbar\
> Built: [it rests at the middle of the line](https://github.com/umbraco/Umbraco.Automate/blob/60a931c84301ebb8a5c2fa95340cc17b6f49cd0b/Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Client/src/automation/workspace/automation/canvas/edges/AutomationEdge.tsx#L229) while the line is selected. On the 80 px lines Tidy up makes, that covers both handles and the step's "+" until you click away
>
> - **A. Rest it beside the line, as on hover** *(recommended)*. A small fix, not in this PR yet
> - B. Keep it
>
> ![A selected line, its toolbar covering both handles and the "+"](https://github.com/user-attachments/assets/2ba24903-a07c-4a2c-a3b6-263241f166cd)

## Why the change

The automation canvas ran top to bottom while branches left sideways, so automations read in two directions and filled a narrow strip of a wide screen; now everything runs left to right, mirrored for right-to-left languages.

## What it looks like

**Where to find it:**
- Editor: Automate › any automation › Design tab
- Run view: Automate › any automation › Runs tab › a run › Canvas tab

**Who can see it:** anyone who can open the automation today. Access rules don't change.

The same automation before, and after **Tidy up**:

| Before | After |
|---|---|
| ![The canvas running top to bottom](https://github.com/user-attachments/assets/398832ab-9f1a-4f76-89bf-2510b5425146) | ![The canvas running left to right, tidied](https://github.com/user-attachments/assets/7175c4c5-4702-4fe9-bb1a-f473bf7295fc) |

An automation saved before this change opens with its steps where they were, and a notice offering Tidy up:

![An old automation with the top-to-bottom notice](https://github.com/user-attachments/assets/a431b819-64b0-4e9f-9943-81bb102884c3)

Tidy up arranges the steps and fits the view. Nothing is saved until the author saves:

![Clicking Tidy up on an old automation](https://github.com/user-attachments/assets/edcc0238-d342-4f48-a969-a27021a661bb)

Right to left:

![The canvas mirrored, running right to left](https://github.com/user-attachments/assets/478a34a3-ff8c-4127-8602-c4b615cf47cb)

A run, read-only:

![A run on the left-to-right canvas](https://github.com/user-attachments/assets/a5d7e83b-91aa-4689-b25f-0c1ab43d07d0)

## How to verify

1. Open an automation saved before this change. Its steps haven't moved, lines now join steps at the sides, the notice shows, and nothing is marked as unsaved.
2. Click **Tidy up** in the notice or the bottom-left controls. The steps line up left to right and the workspace has unsaved changes. Discard, and every step goes back.
3. Tidy up again, save and reopen. The layout is kept and the notice is gone.
4. Hover a step and use its "+", then insert a step on a line. The new step lands to the right, and later steps move right to make room.
5. Hover a line: its toolbar opens beside it. Click the line once and press Delete: the line is removed.
6. In the browser console, set `dir="rtl"` on the `ua-automation-canvas` element. The canvas mirrors, and dragging and connecting still work.
7. Open a run's Canvas tab. It has no Tidy up, no notice and no "+".

## Good to know

- **Release waits for CMS 19.1.** Until then no released CMS lays Arabic or Hebrew out right to left, so that side has only been tested by setting `dir` by hand.
- **The notice stays until the automation is saved,** as the spec says. After Tidy up on a 1440 × 900 screen it can cover steps, as the last frame of the recording shows.
- **The "+" stays clickable for 0.3 s after the pointer leaves a step.** This has only been tested in Chromium.
- **Two acceptance tests fail locally:** `automation.library-element-triggers.spec.ts` :330 and :366. Saving an element once starts two runs. This PR changes no server code. CI runs the whole suite here, on a fresh database.

## Change outline

The server and the Management API don't change. The saved canvas state gains two values:

```diff
 canvasState (JSON, opaque to the server)
 ├── viewport
 │   ├── x, y, zoom
+│   └── direction        "ltr" | "rtl": only restored in the same direction
 ├── triggerPosition
+└── layout               "horizontal": missing means an old, top-to-bottom layout
```

Positions are saved the same way in both directions and mirrored only inside the canvas:

```diff
 ua-automation-canvas                 # reads the backoffice direction
 └── AutomationCanvas                 # mirrors positions for right to left
+    ├── Tidy up button               # layoutAutomation(): columns by longest path
     ├── TriggerNode, ActionNode      # handles on the start and end sides
     ├── If, Approval, loop, Switch, outcomes
+    │   └── NodeExitRows             # one row per exit, on the end side
     └── AutomationEdge
+        └── placeToolbar()           # beside the line, clear of everything else
```

<details>
<summary>Checked and fine (5)</summary>

- Positions are mirrored in the canvas component, not in the model functions the architecture named, because only the canvas knows its direction.
- The run view no longer shows the line toolbar. It did before, though a run is read-only.
- The notice is hidden for a new automation, or one with no trigger and no steps.
- A saved canvas state that can't be read is replaced on the next save. The canvas couldn't use it anyway.
- Placement and layout checks are component tests beside the canvas code, on the test runner from #680. The end-to-end specs keep the full journeys.

</details>

**Before merge:** once you've tested this, run `/pr-ready` to archive its plan and mark this ready for review.

🤖 Generated with [Claude Code](https://claude.com/claude-code)

<!-- described-at: 60a931c84301ebb8a5c2fa95340cc17b6f49cd0b -->

