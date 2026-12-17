import { expect } from '@playwright/test';
import {
  test,
  ConstantHelper,
  automationConnection,
  automationStep,
  horizontalCanvasState,
  manualTrigger,
  uniqueName
} from '../../../lib/index';

/**
 * Story LTR-7 (docs/plans/left-to-right-canvas/STORIES.md): the canvas mirrors for
 * right-to-left languages.
 *
 * No released CMS sets a right-to-left language yet (#24566 lands in 19.1), so these specs set
 * `dir="rtl"` on `ua-automation-canvas` with `setCanvasDirection()`, which re-attaches the canvas
 * so it reads the direction again. `UmbLocalizationController.dir()` reads the host's own `dir`
 * first, so this is the path a user's language takes.
 *
 * Pending until the left-to-right canvas is built: each task in PLAN.md turns its criteria from
 * `test.fixme` to `test`. The direction and geometry helpers come from PLAN task T1.
 */
const { actions } = ConstantHelper;

const delay = (alias: string, position: { x: number; y: number }) =>
  automationStep(actions.delay, alias, { duration: '00:00:01' }, position);

/* Opens the automation's Design tab in the given direction. */
async function openCanvas(umbracoUi: any, umbracoAutomateUi: any, id: string, direction: 'ltr' | 'rtl' = 'rtl') {
  await umbracoUi.goToBackOffice();
  await umbracoAutomateUi.goToUrl(umbracoAutomateUi.automate.automationEditUrl(id));
  await umbracoAutomateUi.automate.waitForCanvas();
  if (direction === 'rtl') await umbracoAutomateUi.automate.setCanvasDirection('rtl');
}

/* trigger → s1 → … → sN, laid out left to right in logical space. */
async function seedChain(api: any, workspaceId: string, count: number, canvasState: string | undefined = horizontalCanvasState()) {
  const steps = Array.from({ length: count }, (_, i) => delay(`s${i + 1}`, { x: 320 * (i + 1), y: 100 }));
  const connections = [automationConnection('trigger', steps[0]), ...steps.slice(1).map((s, i) => automationConnection(steps[i], s))];
  const id = await api.automations.create(uniqueName('Canvas RTL'), workspaceId, { trigger: manualTrigger(), steps, connections, canvasState });
  const saved = await api.automations.getById(id);
  const ids: Record<string, string> = Object.fromEntries(saved.steps.map((s: any) => [s.alias, s.id]));
  return { id, ids, saved };
}

test.describe('Feature: the canvas mirrors for right-to-left languages', () => {
  test.describe('Scenario: the trigger is on the right', () => {
    let triggerRect: any;
    let stepRect: any;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedChain(umbracoAutomateApi, automateWorkspace.id, 1);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      triggerRect = await umbracoAutomateUi.automate.triggerNode.boundingBox();
      stepRect = await umbracoAutomateUi.automate.canvasNode(seeded.ids.s1).boundingBox();
    });

    test.fixme('the trigger sits to the right of the first step', async () => {
      expect(triggerRect.x).toBeGreaterThanOrEqual(stepRect.x + stepRect.width);
    });
  });

  test.describe('Scenario: handles are mirrored', () => {
    let ifId: string;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const branch = automationStep(actions.if, 'branch', { conditions: { groups: [] } }, { x: 320, y: 100 });
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas RTL If'), automateWorkspace.id, {
        trigger: manualTrigger(),
        steps: [branch],
        connections: [automationConnection('trigger', branch)],
        canvasState: horizontalCanvasState()
      });
      ifId = umbracoAutomateApi.automations.stepByAlias(await umbracoAutomateApi.automations.getById(id), 'branch').id;
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
    });

    test.fixme("the If step's input handle is on its right edge", async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.handleSide(ifId, 'target')).toBe('right');
    });

    test.fixme("the If step's True and False handles are on its left edge", async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.handleSides(ifId, 'source')).toEqual(['left', 'left']);
    });
  });

  test.describe('Scenario: dragging along the flow', () => {
    let before: number;
    let after: number;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedChain(umbracoAutomateApi, automateWorkspace.id, 1);
      before = seeded.saved.steps[0].position.x;
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.dragNode(seeded.ids.s1, { dx: -150, dy: 0 });
      await umbracoAutomateUi.automate.clickSave();
      await expect.poll(async () => (await umbracoAutomateApi.automations.getById(seeded.id)).steps[0].position.x).not.toBe(before);
      after = (await umbracoAutomateApi.automations.getById(seeded.id)).steps[0].position.x;
    });

    test.fixme("dragging a step 150 px left increases its saved x", async () => {
      expect(after).toBeGreaterThan(before);
    });
  });

  test.describe('Scenario: saved in one direction, opened in the other', () => {
    let ltrOrder: string[];
    let rtlOrder: string[];
    let ltrGaps: number[];
    let rtlGaps: number[];

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedChain(umbracoAutomateApi, automateWorkspace.id, 3);
      const aliases = ['s1', 's2', 's3'];

      // Save once from right to left, so the stored state comes from an RTL backoffice.
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id, 'rtl');
      await umbracoAutomateUi.automate.dragNode(seeded.ids.s2, { dx: 0, dy: 40 });
      await umbracoAutomateUi.automate.clickSave();
      const rtlBoxes: any[] = [];
      for (const alias of aliases) rtlBoxes.push({ alias, ...(await umbracoAutomateUi.automate.canvasNode(seeded.ids[alias]).boundingBox()) });

      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id, 'ltr');
      const ltrBoxes: any[] = [];
      for (const alias of aliases) ltrBoxes.push({ alias, ...(await umbracoAutomateUi.automate.canvasNode(seeded.ids[alias]).boundingBox()) });

      rtlOrder = [...rtlBoxes].sort((a: any, b: any) => b.x - a.x).map((b) => b.alias);
      ltrOrder = [...ltrBoxes].sort((a: any, b: any) => a.x - b.x).map((b) => b.alias);
      rtlGaps = rtlBoxes.slice(1).map((b: any, i) => Math.round(Math.abs(b.x - (rtlBoxes[i] as any).x)));
      ltrGaps = ltrBoxes.slice(1).map((b: any, i) => Math.round(Math.abs(b.x - (ltrBoxes[i] as any).x)));
    });

    test.fixme('the steps keep the same order along the flow', async () => {
      expect(ltrOrder).toEqual(rtlOrder);
    });

    test.fixme('no step moves relative to the others', async () => {
      expect(ltrGaps).toEqual(rtlGaps);
    });
  });

  test.describe('Scenario: controls and MiniMap corners', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedChain(umbracoAutomateApi, automateWorkspace.id, 1);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test.fixme('the canvas controls sit in the bottom-right corner', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.canvasControlsCorner()).toBe('bottom-right');
    });

    test.fixme('the MiniMap sits in the bottom-left corner', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.miniMapCorner()).toBe('bottom-left');
    });
  });

  test.describe('Scenario: Tidy up runs leftwards', () => {
    let order: string[];
    let rows: number;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      // Saved top to bottom, so the tidy has to move every step.
      const seeded = await seedChain(umbracoAutomateApi, automateWorkspace.id, 3, undefined);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.tidyUp();
      const boxes: any[] = [{ alias: 'trigger', ...(await umbracoAutomateUi.automate.triggerNode.boundingBox()) }];
      for (const alias of ['s1', 's2', 's3']) boxes.push({ alias, ...(await umbracoAutomateUi.automate.canvasNode(seeded.ids[alias]).boundingBox()) });
      order = [...boxes].sort((a: any, b: any) => b.x - a.x).map((b) => b.alias);
      rows = new Set(boxes.map((b: any) => Math.round(b.y + b.height / 2))).size;
    });

    test.fixme('the 4 nodes sit in one row', async () => {
      expect(rows).toBe(1);
    });

    test.fixme('the nodes run from right to left in chain order', async () => {
      expect(order).toEqual(['trigger', 's1', 's2', 's3']);
    });
  });

  test.describe('Scenario: edge case - a viewport saved in the other direction', () => {
    let outside: string[];

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const canvasState = horizontalCanvasState('ltr', { x: 40, y: 40, zoom: 1 });
      const seeded = await seedChain(umbracoAutomateApi, automateWorkspace.id, 3, canvasState);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      outside = await umbracoAutomateUi.automate.nodesOutsideView();
    });

    test.fixme('the canvas fits every step into view', async () => {
      expect(outside).toEqual([]);
    });
  });
});
