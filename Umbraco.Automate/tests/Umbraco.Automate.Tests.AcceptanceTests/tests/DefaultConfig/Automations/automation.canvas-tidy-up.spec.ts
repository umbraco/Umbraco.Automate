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
 * Stories LTR-4, LTR-5 and LTR-6 (docs/plans/left-to-right-canvas/STORIES.md): Tidy up arranges
 * the automation, is an ordinary unsaved edit, and is offered by a notice on old layouts.
 *
 * Where Tidy up puts every step (columns, rows, the 80 px and 40 px gaps of SPEC rule R6, the fit)
 * is checked in the canvas component tests; these journeys need the real backoffice.
 */
const { actions, canvasLabels } = ConstantHelper;
const COLUMN_GAP = 80;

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
