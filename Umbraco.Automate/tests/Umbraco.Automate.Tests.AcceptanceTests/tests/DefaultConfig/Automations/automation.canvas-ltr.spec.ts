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
 * Stories LTR-2 and LTR-3, the journeys that need the
 * real backoffice: opening changes nothing, a step added with "+", a drop or an insert is saved,
 * and a line's toolbar is used with a real pointer. The geometry (handle sides, placement, the
 * toolbar's position) is in the canvas component tests next to the canvas code.
 */
const { actions } = ConstantHelper;

const delay = (alias: string, position: { x: number; y: number }) =>
  automationStep(actions.delay, alias, { duration: '00:00:01' }, position);

/* Opens the automation's Design tab and waits for the canvas. */
async function openCanvas(umbracoUi: any, umbracoAutomateUi: any, id: string) {
  await umbracoUi.goToBackOffice();
  await umbracoAutomateUi.goToUrl(umbracoAutomateUi.automate.automationEditUrl(id));
  await umbracoAutomateUi.automate.waitForCanvas();
}

/* trigger → one step of the given type, with optional steps on its exits. Returns ids by alias. */
async function seedOneStep(
  api: any,
  workspaceId: string,
  step: ReturnType<typeof automationStep>,
  exits: { handle: string | null; alias: string }[] = [],
  canvasState: string | undefined = horizontalCanvasState()
) {
  const targets = exits.map((exit, index) => delay(exit.alias, { x: 650, y: 100 + index * 200 }));
  const id = await api.automations.create(uniqueName('Canvas LTR'), workspaceId, {
    trigger: manualTrigger(),
    steps: [step, ...targets],
    connections: [
      automationConnection('trigger', step),
      ...exits.map((exit, index) => automationConnection(step, targets[index], exit.handle))
    ],
    canvasState
  });
  const saved = await api.automations.getById(id);
  const ids: Record<string, string> = {};
  for (const s of saved.steps) ids[s.alias] = s.id;
  return { id, ids, saved };
}

test.describe('Feature: opening an automation changes nothing', () => {
  test.describe('Scenario: sad path - no unsaved changes after opening a new layout', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedOneStep(umbracoAutomateApi, automateWorkspace.id, delay('plain', { x: 300, y: 100 }));
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('the workspace reports no unsaved changes', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.hasUnsavedChanges()).toBe(false);
    });
  });

  test.describe('Scenario: sad path - no unsaved changes after opening an old layout', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedOneStep(umbracoAutomateApi, automateWorkspace.id, delay('plain', { x: 250, y: 200 }), [], undefined);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('the workspace reports no unsaved changes', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.hasUnsavedChanges()).toBe(false);
    });
  });
});

test.describe('Feature: new steps land along the flow', () => {
  /* Adds a Delay through the picker and saves; returns the saved automation and the added step. */
  async function addDelayAndSave(umbracoAutomateUi: any, umbracoAutomateApi: any, id: string, before: any) {
    await umbracoAutomateUi.automate.submitNodeSettings();
    await umbracoAutomateUi.automate.clickSave();
    await expect.poll(async () => (await umbracoAutomateApi.automations.getById(id)).steps.length).toBe(before.steps.length + 1);
    const after = await umbracoAutomateApi.automations.getById(id);
    const [added] = umbracoAutomateApi.automations.addedSteps(before, after);
    return { after, added };
  }

  test.describe('Scenario: "+" on a plain step', () => {
    let source: any;
    let sourceRect: any;
    let addedRect: any;

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedOneStep(umbracoAutomateApi, automateServiceAccountWorkspace.id, delay('plain', { x: 300, y: 100 }));
      source = umbracoAutomateApi.automations.stepByAlias(seeded.saved, 'plain');
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.addActionFromNode(source.id, await umbracoAutomateApi.catalogue.getStepTypeName(actions.delay));
      const { added } = await addDelayAndSave(umbracoAutomateUi, umbracoAutomateApi, seeded.id, seeded.saved);
      sourceRect = await umbracoAutomateUi.automate.nodeFlowRect(source.id);
      addedRect = await umbracoAutomateUi.automate.nodeFlowRect(added.id);
    });

    test('the new step sits to the right of the source step', async () => {
      expect(addedRect.x).toBeGreaterThanOrEqual(sourceRect.x + sourceRect.width);
    });

    test('the new step is level with the source step', async () => {
      expect(addedRect.y).toBe(sourceRect.y);
    });
  });

  test.describe('Scenario: a rendered Delay step', () => {
    let rect: any;

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedOneStep(umbracoAutomateApi, automateServiceAccountWorkspace.id, delay('plain', { x: 300, y: 100 }));
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      rect = await umbracoAutomateUi.automate.nodeFlowRect(seeded.ids.plain);
    });

    // The canvas places a new step before it is rendered, using NEW_NODE_HEIGHT (114), and the
    // canvas component tests pad their steps to that height, so it must match the real one.
    test('is 114 px tall', async () => {
      expect(Math.abs(rect.height - 114)).toBeLessThanOrEqual(1);
    });
  });

  test.describe('Scenario: inserting into a line moves later steps right', () => {
    let before: any;
    let after: any;

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const a = delay('a', { x: 300, y: 100 });
      const b = delay('b', { x: 660, y: 100 });
      const c = delay('c', { x: 1020, y: 100 });
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas LTR insert'), automateServiceAccountWorkspace.id, {
        trigger: manualTrigger(),
        steps: [a, b, c],
        connections: [automationConnection('trigger', a), automationConnection(a, b), automationConnection(b, c)],
        canvasState: horizontalCanvasState()
      });
      before = await umbracoAutomateApi.automations.getById(id);
      const ids = Object.fromEntries(before.steps.map((s: any) => [s.alias, s.id]));
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
      await umbracoAutomateUi.automate.clickEdgeInsert(ids.a, ids.b);
      await umbracoAutomateUi.automate.chooseActionInPicker(await umbracoAutomateApi.catalogue.getStepTypeName(actions.delay));
      ({ after } = await addDelayAndSave(umbracoAutomateUi, umbracoAutomateApi, id, before));
    });

    const position = (automation: any, alias: string) => automation.steps.find((s: any) => s.alias === alias).position;

    test('B moves to the right', async () => {
      expect(position(after, 'b').x).toBeGreaterThan(position(before, 'b').x);
    });

    test('C moves to the right', async () => {
      expect(position(after, 'c').x).toBeGreaterThan(position(before, 'c').x);
    });

    test('neither B nor C moves down', async () => {
      expect([position(after, 'b').y, position(after, 'c').y]).toEqual([position(before, 'b').y, position(before, 'c').y]);
    });
  });

  test.describe('Scenario: dropping a line on empty canvas', () => {
    let drop: { x: number; y: number };
    let addedRect: any;

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedOneStep(umbracoAutomateApi, automateServiceAccountWorkspace.id, delay('plain', { x: 300, y: 100 }));
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      drop = await umbracoAutomateUi.automate.dropNewStepOnPane(seeded.ids.plain, undefined, { x: 700, y: 440 });
      await umbracoAutomateUi.automate.chooseActionInPicker(await umbracoAutomateApi.catalogue.getStepTypeName(actions.delay));
      const { added } = await addDelayAndSave(umbracoAutomateUi, umbracoAutomateApi, seeded.id, seeded.saved);
      addedRect = await umbracoAutomateUi.automate.nodeFlowRect(added.id);
    });

    test("the step's top-left corner is at the drop point", async () => {
      expect(Math.hypot(addedRect.x - drop.x, addedRect.y - drop.y)).toBeLessThanOrEqual(2);
    });
  });
  test.describe('Scenario: using the toolbar of a short line next to a selected step', () => {
    let lineIds: string[];

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      // A gap of about 40px, so the toolbar centred on the line overlaps both steps.
      const a = delay('a', { x: 300, y: 100 });
      const b = delay('b', { x: 630, y: 100 });
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas LTR short line'), automateServiceAccountWorkspace.id, {
        trigger: manualTrigger(),
        steps: [a, b],
        connections: [automationConnection('trigger', a), automationConnection(a, b)],
        canvasState: horizontalCanvasState()
      });
      const saved = await umbracoAutomateApi.automations.getById(id);
      const ids = Object.fromEntries(saved.steps.map((s: any) => [s.alias, s.id]));
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
      // A selected step is raised above the others, and must not cover the toolbar's end nearest it.
      // Hovered near that step, clear of the "+" button on the end of the previous step.
      await umbracoAutomateUi.automate.selectCanvasNode(ids.b);
      await umbracoAutomateUi.automate.clickEdgeToolbarButton(ids.a, ids.b, 'Delete connection', 0.8);
      lineIds = [ids.a, ids.b];
    });

    test('the line is deleted', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.canvasEdge(lineIds[0], lineIds[1])).toHaveCount(0);
    });
  });

  test.describe('Scenario: clicking a line selects it', () => {
    let lineIds: string[];

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const a = delay('a', { x: 300, y: 100 });
      const b = delay('b', { x: 900, y: 100 });
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas LTR select line'), automateServiceAccountWorkspace.id, {
        trigger: manualTrigger(),
        steps: [a, b],
        connections: [automationConnection('trigger', a), automationConnection(a, b)],
        canvasState: horizontalCanvasState()
      });
      const saved = await umbracoAutomateApi.automations.getById(id);
      const ids = Object.fromEntries(saved.steps.map((s: any) => [s.alias, s.id]));
      lineIds = [ids.a, ids.b];
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
      // One click, no retry: the toolbar that opens on hover must not sit under the pointer.
      await umbracoAutomateUi.automate.clickEdgeOnce(ids.a, ids.b, { fraction: 0.5 });
    });

    test('the line is selected', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.canvasEdge(lineIds[0], lineIds[1])).toHaveClass(/selected/);
    });

    test('Delete removes the line', async ({ umbracoAutomateUi }) => {
      await umbracoAutomateUi.page.keyboard.press('Delete');
      await expect(umbracoAutomateUi.automate.canvasEdge(lineIds[0], lineIds[1])).toHaveCount(0);
    });
  });

  test.describe('Scenario: dragging a new line from a step whose line is hovered near its start', () => {
    let before: any;
    let after: any;

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const a = delay('a', { x: 300, y: 100 });
      const b = delay('b', { x: 900, y: 100 });
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas LTR handle clear'), automateServiceAccountWorkspace.id, {
        trigger: manualTrigger(),
        steps: [a, b],
        connections: [automationConnection('trigger', a), automationConnection(a, b)],
        canvasState: horizontalCanvasState()
      });
      before = await umbracoAutomateApi.automations.getById(id);
      const ids = Object.fromEntries(before.steps.map((s: any) => [s.alias, s.id]));
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
      // Meet the line 20px from A's exit: the toolbar opens there and must leave the handle free.
      const handle = await umbracoAutomateUi.automate.canvasHandle(ids.a, 'source').first().boundingBox();
      await umbracoAutomateUi.page.mouse.move(handle!.x + handle!.width / 2 + 20, handle!.y + handle!.height / 2);
      await expect(umbracoAutomateUi.page.locator('.ua-edge__actions--visible')).toHaveCount(1);
      await umbracoAutomateUi.automate.dropNewStepOnPane(ids.a, undefined, { x: 700, y: 440 });
      await umbracoAutomateUi.automate.chooseActionInPicker(await umbracoAutomateApi.catalogue.getStepTypeName(actions.delay));
      ({ after } = await addDelayAndSave(umbracoAutomateUi, umbracoAutomateApi, id, before));
    });

    test('a step is added', async () => {
      expect(after.steps.length).toBe(before.steps.length + 1);
    });
  });
});
