import { expect } from '@playwright/test';
import {
  test,
  ConstantHelper,
  automationConnection,
  automationStep,
  horizontalCanvasState,
  manualTrigger,
  switchStep,
  uniqueName
} from '../../../lib/index';

/**
 * Stories LTR-4, LTR-5 and LTR-6 (docs/plans/left-to-right-canvas/STORIES.md): Tidy up arranges
 * the automation, is an ordinary unsaved edit, and is offered by a notice on old layouts.
 *
 * Pending until the left-to-right canvas is built: each task in PLAN.md turns its criteria from
 * `test.fixme` to `test`. `tidyUp`, `tidyUpControl`, `oldLayoutNotice`, `clickOldLayoutTidyUp`,
 * `nodeFlowRect(s)`, `exitRowFlowY`, `overlappingNodes`, `nodesOutsideView`, `canvasZoom`,
 * `hasUnsavedChanges`, `leaveAndDiscard` and `horizontalCanvasState` come from PLAN task T1.
 *
 * Tidy up's 80 px column gap and 40 px row gap are SPEC rule R6.
 */
const { actions, handles, canvasLabels } = ConstantHelper;
const COLUMN_GAP = 80;
const ROW_GAP = 40;

const delay = (alias: string, position: { x: number; y: number } = { x: 250, y: 250 }) =>
  automationStep(actions.delay, alias, { duration: '00:00:01' }, position);

async function openCanvas(umbracoUi: any, umbracoAutomateUi: any, id: string) {
  await umbracoUi.goToBackOffice();
  await umbracoAutomateUi.goToUrl(umbracoAutomateUi.automate.automationEditUrl(id));
  await umbracoAutomateUi.automate.waitForCanvas();
}

/* Creates the automation and returns its id and step ids by alias. */
async function seed(api: any, workspaceId: string, steps: any[], connections: any[], canvasState?: string) {
  const id = await api.automations.create(uniqueName('Canvas Tidy up'), workspaceId, {
    trigger: manualTrigger(),
    steps,
    connections,
    canvasState
  });
  const saved = await api.automations.getById(id);
  const ids: Record<string, string> = Object.fromEntries(saved.steps.map((s: any) => [s.alias, s.id]));
  return { id, ids, saved };
}

/* trigger → s1 → … → sN, scattered top to bottom as the old canvas left them. */
function chain(count: number) {
  const steps = Array.from({ length: count }, (_, i) => delay(`s${i + 1}`, { x: 250 + (i % 2) * 120, y: 200 + i * 180 }));
  const connections = [automationConnection('trigger', steps[0]), ...steps.slice(1).map((s, i) => automationConnection(steps[i], s))];
  return { steps, connections };
}

test.describe('Feature: Tidy up arranges the automation', () => {
  test.describe('Scenario: a chain becomes one row', () => {
    let rects: any[];

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(6);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      rects = [await umbracoAutomateUi.automate.triggerFlowRect()];
      for (let i = 1; i <= 6; i++) rects.push(await umbracoAutomateUi.automate.nodeFlowRect(seeded.ids[`s${i}`]));
    });

    test('the 7 nodes sit in one row', async () => {
      expect(new Set(rects.map((r) => r.y + r.height / 2)).size).toBe(1);
    });

    test('the nodes run left to right in chain order, 80 px apart', async () => {
      const gaps = rects.slice(1).map((r, i) => r.x - (rects[i].x + rects[i].width));
      expect(gaps).toEqual(Array(6).fill(COLUMN_GAP));
    });
  });

  test.describe('Scenario: branches follow the exit rows', () => {
    let switchRect: any;
    let caseRects: any[];

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const router = switchStep('router', ['news', 'blog'], { x: 250, y: 200 });
      // Seeded in the opposite order to the rows, so a tidy has to reorder them.
      const onDefault = delay('onDefault', { x: 100, y: 400 });
      const onBlog = delay('onBlog', { x: 300, y: 400 });
      const onNews = delay('onNews', { x: 500, y: 400 });
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, [router, onDefault, onBlog, onNews], [
        automationConnection('trigger', router),
        automationConnection(router, onNews, 'news'),
        automationConnection(router, onBlog, 'blog'),
        automationConnection(router, onDefault, 'default')
      ]);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      switchRect = await umbracoAutomateUi.automate.nodeFlowRect(seeded.ids.router);
      caseRects = [];
      for (const alias of ['onNews', 'onBlog', 'onDefault']) caseRects.push(await umbracoAutomateUi.automate.nodeFlowRect(seeded.ids[alias]));
    });

    test('the news, blog and default steps sit in that order from top to bottom', async () => {
      const ys = caseRects.map((r) => r.y);
      expect(ys).toEqual([...ys].sort((a, b) => a - b));
    });

    test('the three steps share the column right of the Switch step', async () => {
      expect(caseRects.map((r) => r.x)).toEqual(Array(3).fill(switchRect.x + switchRect.width + COLUMN_GAP));
    });
  });

  test.describe('Scenario: a merge sits right of all its inputs', () => {
    let publishRect: any;
    let inputRects: any[];

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const branch = automationStep(actions.if, 'branch', { conditions: { groups: [] } });
      const short = delay('short');
      const long1 = delay('long1');
      const long2 = delay('long2');
      const publish = delay('publish');
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, [branch, short, long1, long2, publish], [
        automationConnection('trigger', branch),
        automationConnection(branch, short, handles.ifTrue),
        automationConnection(short, publish),
        automationConnection(branch, long1, handles.ifFalse),
        automationConnection(long1, long2),
        automationConnection(long2, publish)
      ]);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      publishRect = await umbracoAutomateUi.automate.nodeFlowRect(seeded.ids.publish);
      inputRects = [await umbracoAutomateUi.automate.nodeFlowRect(seeded.ids.short), await umbracoAutomateUi.automate.nodeFlowRect(seeded.ids.long2)];
    });

    test('the Publish step is right of every step that leads into it', async () => {
      expect(inputRects.filter((r) => publishRect.x < r.x + r.width + COLUMN_GAP)).toEqual([]);
    });
  });

  test.describe('Scenario: children are centred on their exit row', () => {
    let offsets: number[];

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const branch = automationStep(actions.if, 'branch', { conditions: { groups: [] } });
      // Seeded far from their rows (True well below, False well above the If step), so only a tidy can satisfy the assertions.
      const onTrue = delay('onTrue', { x: 400, y: 600 });
      const onFalse = delay('onFalse', { x: 400, y: -400 });
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, [branch, onTrue, onFalse], [
        automationConnection('trigger', branch),
        automationConnection(branch, onTrue, handles.ifTrue),
        automationConnection(branch, onFalse, handles.ifFalse)
      ]);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      offsets = [];
      for (const [alias, handle] of [['onTrue', handles.ifTrue], ['onFalse', handles.ifFalse]]) {
        const rect = await umbracoAutomateUi.automate.nodeFlowRect(seeded.ids[alias]);
        const rowY = await umbracoAutomateUi.automate.exitRowFlowY(seeded.ids.branch, handle);
        offsets.push(Math.round(rect.y + rect.height / 2 - rowY));
      }
    });

    test('the True step is vertically centred on its row', async () => {
      expect(Math.abs(offsets[0])).toBeLessThanOrEqual(1);
    });

    test('the False step is centred on its row or below it', async () => {
      expect(offsets[1]).toBeGreaterThanOrEqual(0);
    });
  });

  test.describe('Scenario: nothing overlaps', () => {
    let overlapping: string[];
    let tightPairs: string[];

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const router = switchStep('router', ['news', 'blog']);
      const inner = automationStep(actions.if, 'inner', { conditions: { groups: [] } });
      const innerTrue = delay('innerTrue');
      const innerFalse = delay('innerFalse');
      const loop = automationStep(actions.forEach, 'repeater', { collection: '', runParallel: false });
      const loopBody = delay('loopBody');
      const loopDone = delay('loopDone');
      const fallback = delay('fallback');
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, [router, inner, innerTrue, innerFalse, loop, loopBody, loopDone, fallback], [
        automationConnection('trigger', router),
        automationConnection(router, inner, 'news'),
        automationConnection(inner, innerTrue, handles.ifTrue),
        automationConnection(inner, innerFalse, handles.ifFalse),
        automationConnection(router, loop, 'blog'),
        automationConnection(loop, loopBody, handles.body),
        automationConnection(loop, loopDone, handles.done),
        automationConnection(router, fallback, 'default')
      ]);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      overlapping = await umbracoAutomateUi.automate.overlappingNodes();
      tightPairs = await umbracoAutomateUi.automate.sameColumnPairsCloserThan(ROW_GAP);
    });

    test('no two steps overlap', async () => {
      expect(overlapping).toEqual([]);
    });

    test('every pair of steps in the same column is at least 40 px apart', async () => {
      expect(tightPairs).toEqual([]);
    });
  });

  test.describe('Scenario: unconnected steps go after', () => {
    let orphanRect: any;
    let lowestConnectedBottom: number;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(3);
      const orphan = delay('orphan', { x: 50, y: 50 });
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, [...steps, orphan], connections);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      orphanRect = await umbracoAutomateUi.automate.nodeFlowRect(seeded.ids.orphan);
      const connected = [await umbracoAutomateUi.automate.triggerFlowRect()];
      for (const alias of ['s1', 's2', 's3']) connected.push(await umbracoAutomateUi.automate.nodeFlowRect(seeded.ids[alias]));
      lowestConnectedBottom = Math.max(...connected.map((r) => r.y + r.height));
    });

    test('the unreachable step is placed below the connected steps', async () => {
      expect(orphanRect.y).toBeGreaterThanOrEqual(lowestConnectedBottom);
    });
  });

  test.describe('Scenario: the view fits', () => {
    let outside: string[];

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(4);
      // Viewport saved far away from every step, so the automation opens partly off screen.
      const canvasState = horizontalCanvasState('ltr', { x: -2500, y: -1800, zoom: 1 });
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections, canvasState);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      outside = await umbracoAutomateUi.automate.nodesOutsideView();
    });

    test('every step is within the visible canvas', async () => {
      expect(outside).toEqual([]);
    });
  });

  test.describe('Scenario: a long chain still fits a 1440 px screen', () => {
    let outside: string[];
    let zoom: number;

    test.beforeEach(async ({ page, automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      await page.setViewportSize({ width: 1440, height: 900 });
      const { steps, connections } = chain(5);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      outside = await umbracoAutomateUi.automate.nodesOutsideView();
      zoom = await umbracoAutomateUi.automate.canvasZoom();
    });

    test('every step is within the visible canvas', async () => {
      expect(outside).toEqual([]);
    });

    test('the zoom is 0.5 or more', async () => {
      expect(zoom).toBeGreaterThanOrEqual(0.5);
    });
  });

  for (const direction of ['ltr', 'rtl'] as const) {
    test.describe(`Scenario: the fit leaves room for the MiniMap (${direction})`, () => {
      let underMiniMap: string[];

      test.beforeEach(async ({ page, automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
        await page.setViewportSize({ width: 1440, height: 900 });
        // A branching automation, so the tidied layout is tall as well as wide.
        const router = switchStep('router', ['news', 'blog']);
        const inner = automationStep(actions.if, 'inner', { conditions: { groups: [] } });
        const innerTrue = delay('innerTrue');
        const innerFalse = delay('innerFalse');
        const loop = automationStep(actions.forEach, 'repeater', { collection: '', runParallel: false });
        const loopBody = delay('loopBody');
        const loopDone = delay('loopDone');
        const fallback = delay('fallback');
        const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, [router, inner, innerTrue, innerFalse, loop, loopBody, loopDone, fallback], [
          automationConnection('trigger', router),
          automationConnection(router, inner, 'news'),
          automationConnection(inner, innerTrue, handles.ifTrue),
          automationConnection(inner, innerFalse, handles.ifFalse),
          automationConnection(router, loop, 'blog'),
          automationConnection(loop, loopBody, handles.body),
          automationConnection(loop, loopDone, handles.done),
          automationConnection(router, fallback, 'default')
        ]);
        await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
        if (direction === 'rtl') await umbracoAutomateUi.automate.setCanvasDirection('rtl');
        await umbracoAutomateUi.automate.tidyUp();
        underMiniMap = await umbracoAutomateUi.automate.nodesUnderMiniMap();
      });

      test('no step is under the MiniMap', async () => {
        expect(underMiniMap).toEqual([]);
      });
    });
  }
});

test.describe('Feature: Tidy up is an ordinary edit', () => {
  test.describe('Scenario: unsaved changes', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(3);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections, horizontalCanvasState());
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
    });

    test('the workspace reports unsaved changes', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.hasUnsavedChanges()).toBe(true);
    });
  });

  test.describe('Scenario: saving keeps the layout', () => {
    let tidied: Record<string, { x: number; y: number }>;
    let reopened: Record<string, { x: number; y: number }>;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(3);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      tidied = await umbracoAutomateUi.automate.nodeFlowPositions();
      await umbracoAutomateUi.automate.clickSave();
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      reopened = await umbracoAutomateUi.automate.nodeFlowPositions();
    });

    test('every step is at its tidied position', async () => {
      expect(reopened).toEqual(tidied);
    });
  });

  test.describe('Scenario: discarding puts it back', () => {
    let before: Record<string, { x: number; y: number }>;
    let reopened: Record<string, { x: number; y: number }>;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(3);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      before = await umbracoAutomateUi.automate.nodeFlowPositions();
      await umbracoAutomateUi.automate.tidyUp();
      await umbracoAutomateUi.automate.leaveAndDiscard();
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      reopened = await umbracoAutomateUi.automate.nodeFlowPositions();
    });

    test('every step is at its position from before the tidy', async () => {
      expect(reopened).toEqual(before);
    });
  });

  test.describe('Scenario: keyboard', () => {
    let before: Record<string, { x: number; y: number }>;
    let after: Record<string, { x: number; y: number }>;

    test.beforeEach(async ({ page, automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(3);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      before = await umbracoAutomateUi.automate.nodeFlowPositions();
      await umbracoAutomateUi.automate.tabTo(umbracoAutomateUi.automate.tidyUpControl());
      await page.keyboard.press('Enter');
      after = await umbracoAutomateUi.automate.nodeFlowPositions();
    });

    test('pressing Enter on the Tidy up control tidies the automation', async () => {
      expect(after).not.toEqual(before);
    });
  });

  test.describe('Scenario: sad path - not saved by itself', () => {
    let seededPositions: any[];
    let readBack: any[];

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(3);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections);
      seededPositions = seeded.saved.steps.map((s: any) => s.position);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      readBack = (await umbracoAutomateApi.automations.getById(seeded.id)).steps.map((s: any) => s.position);
    });

    test('the API returns the positions from before the tidy', async () => {
      expect(readBack).toEqual(seededPositions);
    });
  });
});

test.describe('Feature: old layouts offer Tidy up', () => {
  /* An automation saved by the top-to-bottom canvas: a viewport, but no layout marker. */
  const oldCanvasState = JSON.stringify({ viewport: { x: 0, y: 0, zoom: 1 } });

  test.describe('Scenario: notice on an old layout', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(2);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections, oldCanvasState);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('the canvas shows the old-layout notice', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.oldLayoutNotice()).toContainText(canvasLabels.oldLayoutNotice);
    });

    test('the notice has a Tidy up button', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.oldLayoutTidyUpButton()).toBeVisible();
    });
  });

  test.describe("Scenario: the notice's button tidies", () => {
    let fromNotice: Record<string, { x: number; y: number }>;
    let fromControl: Record<string, { x: number; y: number }>;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(3);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections, oldCanvasState);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.clickOldLayoutTidyUp();
      fromNotice = await umbracoAutomateUi.automate.nodeFlowPositions();
      await umbracoAutomateUi.automate.leaveAndDiscard();
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      fromControl = await umbracoAutomateUi.automate.nodeFlowPositions();
    });

    test('the automation is tidied as with the Tidy up control', async () => {
      expect(fromNotice).toEqual(fromControl);
    });
  });

  test.describe('Scenario: the notice stays until saved', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(2);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections, oldCanvasState);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.clickOldLayoutTidyUp();
    });

    test('the notice is still shown after Tidy up', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.oldLayoutNotice()).toBeVisible();
    });
  });

  test.describe('Scenario: saving ends the notice', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(2);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections, oldCanvasState);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      // Saving needs a change: rename, so nothing on the canvas moves.
      await umbracoAutomateUi.automate.enterName(uniqueName('Canvas Tidy up renamed'));
      await umbracoAutomateUi.automate.clickSave();
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('no notice is shown after a save without tidying', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.oldLayoutNotice()).toHaveCount(0);
    });
  });

  test.describe('Scenario: automations created through the API', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(2);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections, '');
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('the old-layout notice is shown for an empty canvas state', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.oldLayoutNotice()).toBeVisible();
    });
  });

  test.describe('Scenario: new automations', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const name = uniqueName('Canvas Tidy up new');
      await umbracoUi.goToBackOffice();
      await umbracoAutomateUi.goToUrl(umbracoAutomateUi.automate.automationCreateUrl(ConstantHelper.entityTypes.workspace, automateWorkspace.id));
      await umbracoAutomateUi.automate.waitForCanvas();
      await umbracoAutomateUi.automate.enterName(name);
      await umbracoAutomateUi.automate.clickSave();
      const created = await umbracoAutomateApi.automations.getByName(name);
      await openCanvas(umbracoUi, umbracoAutomateUi, created.id);
    });

    test('no notice is shown after reopening', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.oldLayoutNotice()).toHaveCount(0);
    });
  });

  test.describe('Scenario: a canvas save writes the layout marker', () => {
    let id: string;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      // The server keeps no canvas state for an automation with no trigger or steps, so this one has content.
      const { steps, connections } = chain(2);
      id = (await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections, '')).id;
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
      await umbracoAutomateUi.automate.enterName(uniqueName('Canvas Tidy up saved'));
      await umbracoAutomateUi.automate.clickSave();
    });

    test('the saved canvas state carries the horizontal marker', async ({ umbracoAutomateApi }) => {
      await expect.poll(async () => JSON.parse((await umbracoAutomateApi.automations.getById(id)).canvasState ?? 'null')?.layout).toBe('horizontal');
    });

    test('no notice is shown after reopening', async ({ umbracoUi, umbracoAutomateUi }) => {
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
      await expect(umbracoAutomateUi.automate.oldLayoutNotice()).toHaveCount(0);
    });
  });

  test.describe('Scenario: no close button', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const { steps, connections } = chain(2);
      const seeded = await seed(umbracoAutomateApi, automateWorkspace.id, steps, connections, oldCanvasState);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('the notice has no close button', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.oldLayoutNotice().getByRole('button')).toHaveCount(1);
    });
  });
});
