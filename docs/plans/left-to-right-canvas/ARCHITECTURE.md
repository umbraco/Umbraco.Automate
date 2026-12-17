# Architecture: Left-to-right automation canvas

The canvas keeps saving step positions as it does today. Only how they're read and drawn changes. Positions are read in a "logical" space where x grows along the flow. The workflow and run views turn them into React Flow positions for the current direction and back again. Every node takes its line in on the inline-start edge and sends its exits out on the inline-end edge. A pure `layoutAutomation()` function behind a Tidy up button arranges an automation left to right. Everything is frontend: no server, API or database change.

![How positions flow between the saved automation, the views and the canvas](./diagrams/canvas-flow.svg)

## Decisions
- **Keep saved positions in a logical space and convert at one seam**, not CSS-mirror the canvas. A CSS `scaleX(-1)` on React Flow breaks its pointer maths: a node dragged right would move left. Converting in `modelToNodes` and `flowToSteps` keeps saved data the same in both directions, so an automation saved in Arabic opens correctly in English.
- **Right to left = flow x is minus logical x, plus React Flow's `nodeOrigin={[1, 0]}`**, so a node's saved x is its inline-start (right) edge. The spike proved it in Chromium with React Flow 12.11.1. Dragging follows the pointer, and logical x rises as a node moves leftwards. Connecting works, a dropped node's top-right corner lands at the pointer, and zoom, fit view, the MiniMap and Tidy up all behave.
- **Read the direction from `UmbLocalizationController.dir()`** (`this.localize.dir()` in `ua-automation-canvas`), not a setting of our own. It's what the CMS sets from the user's language (#24566). It exists on 17, 18 and 19, so a later port needs nothing new.
- **Nodes ask a `CanvasDirectionContext` (React) which side is start and which is end.** No node hard-codes `Position.Left` or `Position.Right`. Adding direction to the seven node types once is cheaper than scattering `dir === 'rtl'` checks.
- **One shared exit-rows component (`NodeExitRows`) for every multi-exit node**, not a bottom pair of handles at 30% and 70%. Switch and outcome exits already use rows. If, Approval and the loop containers move onto the same component. One place then owns each row's handle, "+" button and label.
- **Handle ids stay as they are** (`true`, `false`, `approved`, `rejected`, `body`, `done`, case names, outcome keys). Saved connections and the acceptance-test helper `canvasHandle()` find handles by id, so they keep working unchanged.
- **Our own layered layout (`layoutAutomation()`), not dagre or ELK.** In the spike, dagre reversed the exit order on every branching node, so lines crossed at the node. ELK (`elkjs`) is EPL-2.0 or GPL-3.0 licensed and an 8 MB package. The custom layout is about 80 lines, has no dependency, and kept row order on every test graph.
- **The layout places nodes in columns and rows.** Column = the longest path from the trigger, so a merge sits right of all its inputs. Order = a depth-first walk from the trigger, taking exits in row order. Each child is centred on the exit row it hangs off and pushed below whatever is already in its column. Steps not reachable from the trigger are walked afterwards.
- **Tidy up is a `ControlButton` inside React Flow's `<Controls>`**, as you asked, not a toolbar button. It sits with zoom and fit view, which also act on the whole canvas. `<Controls>` sits at the inline-start bottom corner (bottom left in LTR, bottom right in RTL) and the MiniMap at the opposite corner.
- **Tidy up goes through the same change path as a drag** (`onCanvasChange`), so it's an ordinary unsaved change. Nothing new is saved, and leaving, saving and discarding work as they do for any edit.
- **Mark the new layout in `canvasState`** (`"layout": "horizontal"`), not a new column or API field. `canvasState` is already an opaque JSON string to the server, export files and Deploy, so the marker travels everywhere unchanged. Every save from the new canvas writes it. An automation without it has an old layout.
- **Save the viewport with its direction** (`viewport.direction`). A viewport saved in one direction is wrong in the other, so on a mismatch the canvas fits the view instead.
- **Old layouts get a notice and the Tidy up button, not an automatic tidy.** The author decides when their layout changes. The `layout` marker keeps an automatic tidy cheap to add later: tidy on load whenever the marker is missing, with the tidied data made the workspace's "persisted" baseline so it doesn't show as changed.
- **The run view draws saved positions and never tidies**, so it always matches the editor. Runs of an old automation look odd until it's tidied and saved.
- **`layoutAutomation()` is proven by Playwright acceptance tests** that tidy real automations and check the positions. The package has no frontend unit test harness, and this feature doesn't add one.
- **Body and Done get localization keys while their rows are rebuilt.** Today they're hard-coded English. True, False, Approved and Rejected reuse the existing `exitTrue`/`exitFalse`/`exitApproved`/`exitRejected` keys in `en.ts`.
- **No server change, so a later port is a frontend change.** v17 and v18 use the same React Flow major and the same canvas code.

## What changes

**Backoffice** (`Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Client/src/`)

```text
automation/workspace/automation/
├── canvas/
│   ├── AutomationCanvas.tsx          # nodeOrigin + direction context; Controls/MiniMap corners; Tidy up ControlButton, hidden when readOnly
│   ├── ua-automation-canvas.element.ts  # reads this.localize.dir(); passes direction (and a re-render on language change)
│   ├── canvas.styles.css             # physical left/right become logical (stripe, padding, "+" button); bottom-pair rules removed
│   ├── types.ts                      # CanvasState gains layout and viewport.direction; CanvasDirection type
│   ├── direction-context.ts          # new: CanvasDirectionContext, startSide()/endSide() → Position
│   ├── nodes/
│   │   ├── NodeExitRows.tsx          # new: shared exit rows (label, end-side handle, "+"), used by every multi-exit node
│   │   ├── ActionNode.tsx            # start-side target, end-side source
│   │   ├── ActionOutcomeExits.tsx    # renders through NodeExitRows
│   │   ├── IfNode.tsx                # True/False as rows (was bottom pair)
│   │   ├── ApprovalNode.tsx          # Approved/Rejected as rows (was bottom pair)
│   │   ├── ContainerNode.tsx         # Body/Done as rows (was bottom pair)
│   │   ├── SwitchNode.tsx            # cases through NodeExitRows
│   │   ├── TriggerNode.tsx           # end-side source
│   │   └── AddActionButton.tsx       # places along the flow in logical space; bottom-handle branch removed
│   └── utils/
│       ├── layout.ts                 # new: layoutAutomation(), pure
│       ├── logical-space.ts          # new: toFlowPosition()/toLogicalPosition()/toLogicalRect() for a direction
│       ├── model-to-flow.ts          # positions through toFlowPosition; isOldLayout(canvasState)
│       ├── flow-to-model.ts          # positions through toLogicalPosition; writes layout + viewport.direction
│       └── placement.ts              # unchanged maths, fed logical rects
└── views/
    └── automation-workflow-workspace-view.element.ts  # old-layout notice; insert-on-line shifts downstream steps along x
run/workspace/run/views/
└── run-canvas-view.element.ts        # passes direction; read-only (no Tidy up, no notice)
lang/en.ts                            # uaCanvas_tidyUp, uaCanvas_oldLayoutNotice, Body/Done labels
```

**Tests** (`Umbraco.Automate/tests/Umbraco.Automate.Tests.AcceptanceTests/`)

```text
tests/
└── canvas-layout.spec.ts             # new: tidy a branching automation, check columns and row order; old-layout notice; RTL round trip
```

- **Saved data:** existing automations aren't touched until someone saves them. A save writes logical positions, exactly as today, plus the `layout` marker.
- **Unsaved changes:** opening an automation, in either direction and with an old layout or a new one, never marks it changed. The rule from #482 (ignore programmatic moves) still holds.

Not touched: the server and Management API (positions and `canvasState` are opaque to it), migrations (no new column), version history, export/import and Deploy (they carry `canvasState` as a string, so the marker travels with it), the workflow compiler (it ignores positions), and the OpenAPI client (no contract change). There's no version-history canvas either: the brief's "version history snapshot" view doesn't exist, because history is a list, not a drawing.
