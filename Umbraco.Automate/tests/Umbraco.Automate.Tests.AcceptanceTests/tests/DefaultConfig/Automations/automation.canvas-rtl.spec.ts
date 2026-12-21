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
 * The mirrored geometry (handle sides, Tidy up leftwards, the toolbar, corners, the saved viewport)
 * is in the canvas component tests; these journeys save and reopen through the real backoffice.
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
      // The trigger sits at its default spot (x 250, about 190 wide), so the step goes clear of it, further along the flow.
      const step = delay('s1', { x: 640, y: 50 });
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas RTL'), automateWorkspace.id, {
        trigger: manualTrigger(),
        steps: [step],
        connections: [automationConnection('trigger', step)],
        canvasState: horizontalCanvasState()
      });
      const saved = await umbracoAutomateApi.automations.getById(id);
      const seeded = { id, ids: { s1: saved.steps[0].id } };
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      triggerRect = await umbracoAutomateUi.automate.triggerNode.boundingBox();
      stepRect = await umbracoAutomateUi.automate.canvasNode(seeded.ids.s1).boundingBox();
    });

    test('the trigger sits to the right of the first step', async () => {
      expect(triggerRect.x).toBeGreaterThanOrEqual(stepRect.x + stepRect.width);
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

    test("dragging a step 150 px left increases its saved x", async () => {
      expect(after).toBeGreaterThan(before);
    });
  });

  test.describe('Scenario: tidy, save and reopen in right to left', () => {
    let before: Record<string, { x: number; y: number; width: number; height: number }>;
    let reopened: Record<string, { x: number; y: number; width: number; height: number }>;
    let order: string[];
    let rows: number;

    const boxesOf = async (umbracoAutomateUi: any, ids: Record<string, string>) => {
      const boxes: Record<string, any> = {};
      for (const alias of ['s1', 's2', 's3']) boxes[alias] = await umbracoAutomateUi.automate.canvasNode(ids[alias]).boundingBox();
      return boxes;
    };

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      // Scattered top to bottom, as the old canvas left them, so a tidy has to move every step.
      const steps = [1, 2, 3].map((n) => delay(`s${n}`, { x: 250 + ((n - 1) % 2) * 120, y: 200 + (n - 1) * 180 }));
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas RTL tidy'), automateWorkspace.id, {
        trigger: manualTrigger(),
        steps,
        connections: [automationConnection('trigger', steps[0]), automationConnection(steps[0], steps[1]), automationConnection(steps[1], steps[2])]
      });
      const saved = await umbracoAutomateApi.automations.getById(id);
      const ids: Record<string, string> = Object.fromEntries(saved.steps.map((s: any) => [s.alias, s.id]));
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
      before = await boxesOf(umbracoAutomateUi, ids);
      await umbracoAutomateUi.automate.tidyUp();
      await umbracoAutomateUi.automate.clickSave();
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
      // The trigger's position is not saved, so only the steps are compared.
      reopened = await boxesOf(umbracoAutomateUi, ids);
      const aliases = ['s1', 's2', 's3'];
      order = [...aliases].sort((a, b) => reopened[b].x - reopened[a].x);
      rows = new Set(aliases.map((a) => Math.round(reopened[a].y + reopened[a].height / 2))).size;
    });

    test('the steps sit in one row after reopening', async () => {
      expect(rows).toBe(1);
    });

    test('the steps run from right to left in chain order after reopening', async () => {
      expect(order).toEqual(['s1', 's2', 's3']);
    });

    test('the tidy moved the steps', async () => {
      expect(reopened.s2.y).not.toBe(before.s2.y);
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

    test('the steps keep the same order along the flow', async () => {
      expect(ltrOrder).toEqual(rtlOrder);
    });

    test('no step moves relative to the others', async () => {
      expect(ltrGaps).toEqual(rtlGaps);
    });
  });

});
