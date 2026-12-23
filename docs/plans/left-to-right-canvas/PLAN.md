# Plan: Left-to-right automation canvas

**15 tasks in 7 areas.** Everything is frontend plus Playwright acceptance specs. Build from `v19/dev` and ship the whole feature in one PR. The release waits for CMS 19.1, so right to left can be checked with a real Arabic backoffice user first.

Paths are relative to `Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Client/src/automation/workspace/automation/` unless they start with `Umbraco.Automate/`, `run/` or `lang/`. Specs live in `Umbraco.Automate/tests/Umbraco.Automate.Tests.AcceptanceTests/tests/DefaultConfig/Automations/`, one file per story area:

| Spec file | Stories |
|---|---|
| `automation.canvas-ltr.spec.ts` | LTR-1, LTR-2, LTR-3 |
| `automation.canvas-tidy-up.spec.ts` | LTR-4, LTR-5, LTR-6 |
| `automation.canvas-rtl.spec.ts` | LTR-7 |
| `automation.canvas-run-view.spec.ts` | LTR-8 |
| `automation.canvas-localization.spec.ts` | LTR-9 |

They start as `test.fixme`. A task turns its criteria green by changing `test.fixme` to `test`, and only for the criteria it names. Every acceptance run builds the frontend first (`npm run build` at the repo root) and runs against the demo site, because the site serves the compiled bundle.

## Setup

- [x] **T1** - story: LTR-1 to LTR-9 (test support for every criterion). Add what the pending specs call, so no spec inlines a locator. In the acceptance project's `lib/helpers/`:
  - `AutomateUiHelper` handles: `handleSide(stepId, 'source' | 'target', handleId?)` (`left`, `right`, `top` or `bottom`, from the handle's box against the node's), `handleSides(stepId, 'source')` in row order, `triggerHandleSide()`, `allHandleSides()`, `exitRowLabels(stepId)` top to bottom, `exitRowFlowY(stepId, handleId)`, `edgeSourceRowLabel(sourceId, targetId)`.
  - Geometry, in unzoomed canvas units read from React Flow's node transforms: `nodeFlowRect(stepId)`, `triggerFlowRect()`, `nodeFlowPositions()` (by step id), `overlappingNodes()`, `sameColumnPairsCloserThan(px)`, `nodesOutsideView()`, `canvasZoom()`.
  - Gestures: `dragNode(stepId, { dx, dy })`, `dropNewStepOnPane(stepId, handleId, point)` returning the drop point in canvas units, `tabTo(locator)`.
  - Tidy up and the notice: `tidyUpControl()`, `tidyUp()`, `oldLayoutNotice()`, `oldLayoutTidyUpButton()`, `clickOldLayoutTidyUp()`.
  - Chrome: `canvasControlsCorner()` and `miniMapCorner()` (`bottom-left` or `bottom-right`).
  - Direction: `setCanvasDirection('rtl' | 'ltr')` sets `dir` on `ua-automation-canvas`, then calls the existing `reattachCanvas()` so the canvas reads it again.
  - Workspace: `hasUnsavedChanges()`, `leaveAndDiscard()`.
  - `ConstantHelper.canvasLabels` (`ifTrue`, `ifFalse`, `approved`, `rejected`, `body`, `done`, `tidyUp`, `oldLayoutNotice`) and `ConstantHelper.actions.parallel`.
  - `AutomationBuilder.horizontalCanvasState(direction = 'ltr', viewport?)` returning the `canvasState` JSON, and a `canvasState` option on `AutomationApiHelper.create()` (the create endpoint already takes it).
  Acceptance: `npx tsc --noEmit` passes in the acceptance project; `npx playwright test --list` lists all five files; the existing suite still passes against today's canvas.
  depends-on: none. parallel-group: A

## Core

- [x] **T2** - story: LTR-7 (AC1–AC7). Add `CanvasState.layout` and `viewport.direction` and a `CanvasDirection` type in `canvas/types.ts`, and `canvas/utils/logical-space.ts` with `toFlowPosition()`, `toLogicalPosition()` and `toLogicalRect()` for a direction (RTL: flow x = −logical x). No caller yet.
  Acceptance: the frontend builds; no behaviour change on the demo site.
  depends-on: none. parallel-group: A

- [x] **T3** - story: LTR-7 (AC2). Add `canvas/direction-context.ts` (`CanvasDirectionContext`, `startSide()`/`endSide()` returning a React Flow `Position`). In `canvas/ua-automation-canvas.element.ts`, read `this.localize.dir()` when the canvas mounts and on a language change, and pass it to `AutomationCanvas`, which provides the context. Nodes don't read it yet.
  Acceptance: the frontend builds; with `dir="rtl"` set on the element and the canvas re-attached, React DevTools shows the context as `rtl`.
  depends-on: none. parallel-group: A

- [x] **T4** - story: LTR-2 (AC1, AC3, AC4), LTR-7 (AC1, AC3, AC4, AC7). Convert at the one seam:
  - `canvas/utils/model-to-flow.ts`: positions through `toFlowPosition`; add `isOldLayout(canvasState)`, true when `layout` isn't `"horizontal"` or the state is empty.
  - `canvas/utils/flow-to-model.ts`: positions through `toLogicalPosition`; always write `"layout": "horizontal"` and `viewport.direction`.
  - `canvas/AutomationCanvas.tsx`: `nodeOrigin={[1, 0]}` in RTL; restore the saved viewport only when its direction matches, otherwise fit the view (R13). Opening still emits no change (#482).
  Acceptance: LTR-2 AC1, AC3, AC4 and LTR-7 AC3, AC4, AC7 go green.
  depends-on: T1, T2, T3. parallel-group: B

- [x] **T5** - story: LTR-4 (AC1–AC6). Add `canvas/utils/layout.ts` with the pure `layoutAutomation(nodes, edges, sizes)`: exits sorted by row index, column = longest path from the trigger (memoised, cycle-guarded), depth-first order from the trigger taking exits in row order, columns 80 px apart, each child centred on its exit row's y and at least 40 px below the column's last node, unreachable steps afterwards. Returns logical positions. No caller yet.
  Acceptance: the frontend builds; T9 proves it through LTR-4.
  depends-on: T2. parallel-group: B

## Nodes

- [x] **T6** - story: LTR-1 (AC9), LTR-7 (AC2). Move `canvas/canvas.styles.css` to logical properties (`inset-inline-*`, `padding-inline-*`, `border-inline-start` for the stripe, the "+" button), add the exit-row rules that `NodeExitRows` will use, and remove the bottom-pair rules (30% / 70%).
  Acceptance: the frontend builds; Switch and outcome rows look as they do today in LTR on the demo site.
  depends-on: none. parallel-group: A

- [x] **T7** - story: LTR-1 (AC3–AC8), LTR-9 (AC1, Body and Done). Add `canvas/nodes/NodeExitRows.tsx` (label, end-side handle, "+" per row) and move `IfNode`, `ApprovalNode`, `ContainerNode`, `SwitchNode` and `ActionOutcomeExits` onto it. Their target handles move to the start side. Handle ids don't change. Add the Body and Done keys to `lang/en.ts`; True, False, Approved and Rejected reuse `exitTrue`/`exitFalse`/`exitApproved`/`exitRejected`. Rows keep the `.ua-node__switch-case` / `.ua-node__switch-case-label` classes. In `canvas/canvas.styles.css`, delete `.ua-node__handle-labels*` and drop the `ua-node__add-action--right` class and its rule.
  Acceptance: LTR-1 AC3–AC8 go green, and LTR-9 AC1 for Body and Done.
  depends-on: T1, T3, T6. parallel-group: C

- [x] **T8** - story: LTR-1 (AC1, AC2, AC9), LTR-7 (AC2). `ActionNode` and `TriggerNode` take their handles from `startSide()`/`endSide()`. `ActionNode` keeps rendering `ActionOutcomeExits` unchanged.
  Acceptance: LTR-1 AC1 and AC2 and LTR-7 AC2 go green, and LTR-1 AC9 once T7 is in too.
  depends-on: T3, T4, T6. parallel-group: C

## Canvas controls

- [x] **T9** - story: LTR-2 (AC2), LTR-4 (AC1–AC8), LTR-5 (AC1–AC5), LTR-7 (AC5, AC6), LTR-9 (AC2). In `canvas/AutomationCanvas.tsx`:
  - `<Controls>` at the inline-start bottom corner, `<MiniMap>` at the inline-end.
  - A Tidy up `ControlButton` (`icon-wand`, `title` and `aria-label` from `uaCanvas_tidyUp`), hidden when `readOnly`. It measures nodes and exit rows (`internals.handleBounds`), calls `layoutAutomation()`, sets the nodes through `toFlowPosition`, emits through `onCanvasChange` like a drag, then fits the view.
  - `ua-automation-canvas` gets a public `tidyUp()` that does the same, for the notice.
  Add `uaCanvas_tidyUp` to `lang/en.ts`. In `canvas/canvas.styles.css`, delete the legacy `.ua-node:has(> .react-flow__handle-bottom) > .ua-node__add-action` rule, since no node renders a bottom source handle after T7 and T8.
  Acceptance: LTR-2 AC2, LTR-4 AC1–AC8, LTR-5 AC1–AC5, LTR-7 AC5 and AC6, and LTR-9 AC2 go green.
  depends-on: T4, T5, T7, T8

## Placement

- [x] **T10** - story: LTR-3 (AC1, AC2, AC3, AC5). In `canvas/nodes/AddActionButton.tsx`, `computeNewNodePosition` places in logical space: right of the source and level with its exit row, below an existing branch via `findFreePosition` when the row already has a step, and a drop on empty canvas puts the step's inline-start top corner at the pointer. Remove the bottom-handle branch. `placement.ts` stays as it is, fed logical rects.
  Acceptance: LTR-3 AC1, AC2, AC3 and AC5 go green.
  depends-on: T4, T7. parallel-group: D

- [x] **T11** - story: LTR-3 (AC4). In `views/automation-workflow-workspace-view.element.ts`, `#shiftDownstreamSteps` moves downstream steps along x instead of y, and `#moveClearOfOtherSteps` clears along y.
  Acceptance: LTR-3 AC4 goes green.
  depends-on: T4. parallel-group: D

## Old layouts and the run view

- [x] **T12** - story: LTR-6 (AC1–AC7), LTR-9 (AC1, the notice). In `views/automation-workflow-workspace-view.element.ts`, show the notice ("This automation is laid out top to bottom." from `uaCanvas_oldLayoutNotice`, with a Tidy up button that calls `tidyUp()`) when `isOldLayout()` is true for the **persisted** canvas state, so it stays until a save. No close button. Hidden when read-only. Add `uaCanvas_oldLayoutNotice` to `lang/en.ts`. Matches `mockups/canvas-old-layout.png`.
  Acceptance: LTR-6 AC1–AC7 and LTR-9 AC1 go green.
  depends-on: T9, T11. parallel-group: E

- [x] **T13** - story: LTR-8 (AC1–AC4). `run/workspace/run/views/run-canvas-view.element.ts` passes the direction through and stays read-only: no Tidy up, no notice, no "+". Saved positions only, never tidied. Matches `mockups/run-view-ltr.png`.
  Acceptance: LTR-8 AC1–AC4 go green.
  depends-on: T9. parallel-group: E

## Wire and finish

- [x] **T14** - **wire: left-to-right canvas into the automation workspace and run view.** story: LTR-2 (AC3, AC4), LTR-4 (AC8), LTR-7 (AC1–AC6). Build the frontend and start the demo site (`/demo-site-management`). By hand, in LTR and with `dir="rtl"`: open an old automation and a new one (nothing marked changed), tidy, save, reopen, discard, insert on a line, and open a run. Time Tidy up on a 100-step automation in DevTools: it must take under 50 ms. Compare each screen with its mockup in `mockups/`.
  Acceptance: every step above behaves as the specs say on the running demo site, with no console errors; the timing is recorded in `BUILD-LOG.md`.
  depends-on: T10, T12, T13

- [x] **T15** - story: LTR-3 (AC2). Update existing specs that assume top to bottom. `automation.canvas.spec.ts` ("false handle sits right of centre") now expects the new step level with the False row, right of the If step. Check `outcomes.get-content.spec.ts`'s overlap test still holds, and fix its top-to-bottom assumptions, red since T8: `:220` expects a bottom handle on a plain action (now the inline-end side), and `:438`, `:508`, `:529` can't select the line because `seedGetContent` puts the markers under Get Content (seed them right of it, x about 650).
  Acceptance: the whole acceptance suite passes, including all five new spec files with no `test.fixme` left.
  depends-on: T14

- [x] **T16** - story: LTR-1, LTR-3, LTR-7 (geometry ACs already covered by e2e). Rebase `v19/feature/left-to-right-canvas` onto `v19/dev` to pick up #680 (Web Test Runner component tests, `npm test` in the Client folder; see "Backoffice client" in `CLAUDE.md`, and `canvas/nodes/add-action-button.test.tsx` for rendering React Flow with measured nodes). Then move the geometry specs in `automation.canvas-ltr.spec.ts`, `automation.canvas-tidy-up.spec.ts` and `automation.canvas-rtl.spec.ts` (placement, layout, line toolbar position) into component tests next to the canvas code. Keep a few e2e journeys per file: open, add a step, tidy, save and reopen, in LTR and RTL. Decided by the user 21-12-2026; must land before the canvas PR merges.
  Acceptance: `npm test` passes with the moved cases, each removed e2e case has a component test asserting the same thing, the kept e2e journeys pass, and the acceptance suite is no slower than after T15.
  depends-on: T15
