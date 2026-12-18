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
 * Story LTR-8 (docs/plans/left-to-right-canvas/STORIES.md): the run view draws the automation
 * the same way the editor does, at its saved positions, with no editing tools.
 *
 * Runs need an execution identity, so these specs use `automateServiceAccountWorkspace`.
 *
 * Pending until the left-to-right canvas is built: PLAN task T13 turns them from `test.fixme`
 * to `test`. The geometry helpers come from PLAN task T1.
 */
const { actions } = ConstantHelper;

const delay = (alias: string, position: { x: number; y: number }) =>
  automationStep(actions.delay, alias, { duration: '00:00:01' }, position);

/* trigger → first → second, published and run to completion; opens the run's Canvas tab. */
async function openCompletedRun(api: any, umbracoUi: any, umbracoAutomateUi: any, workspaceId: string, canvasState?: string) {
  const first = delay('first', { x: 320, y: 100 });
  const second = delay('second', { x: 640, y: 160 });
  const id = await api.automations.create(uniqueName('Canvas run view'), workspaceId, {
    trigger: manualTrigger(),
    steps: [first, second],
    connections: [automationConnection('trigger', first), automationConnection(first, second)],
    canvasState
  });
  const runId = await api.automations.publishAndRunUntil(id, 'Completed');
  const saved = await api.automations.getById(id);
  await umbracoUi.goToBackOffice();
  await umbracoAutomateUi.goToUrl(umbracoAutomateUi.automate.runWorkspaceUrl(runId, 'canvas'));
  await umbracoAutomateUi.automate.waitForCanvas();
  return saved;
}

test.describe('Feature: the run view draws the same direction', () => {
  test.describe('Scenario: saved positions, left to right', () => {
    let saved: any;

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      saved = await openCompletedRun(umbracoAutomateApi, umbracoUi, umbracoAutomateUi, automateServiceAccountWorkspace.id, horizontalCanvasState());
    });

    test('every step is at its saved position', async ({ umbracoAutomateUi }) => {
      const rendered: Record<string, { x: number; y: number }> = {};
      for (const step of saved.steps) {
        const rect = await umbracoAutomateUi.automate.nodeFlowRect(step.id);
        rendered[step.id] = { x: rect.x, y: rect.y };
      }
      expect(rendered).toEqual(Object.fromEntries(saved.steps.map((s: any) => [s.id, s.position])));
    });

    test('inputs are on the left and exits on the right', async ({ umbracoAutomateUi }) => {
      const sides: string[] = [];
      for (const step of saved.steps) {
        sides.push(await umbracoAutomateUi.automate.handleSide(step.id, 'target'));
        sides.push(await umbracoAutomateUi.automate.handleSide(step.id, 'source'));
      }
      expect(sides).toEqual(['left', 'right', 'left', 'right']);
    });
  });

  test.describe('Scenario: edge case - no Tidy up', () => {
    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      await openCompletedRun(umbracoAutomateApi, umbracoUi, umbracoAutomateUi, automateServiceAccountWorkspace.id, horizontalCanvasState());
    });

    test('the canvas controls have no Tidy up button', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.tidyUpControl()).toHaveCount(0);
    });
  });

  test.describe('Scenario: edge case - no notice on an old layout', () => {
    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      await openCompletedRun(umbracoAutomateApi, umbracoUi, umbracoAutomateUi, automateServiceAccountWorkspace.id, undefined);
    });

    test('no old-layout notice is shown', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.oldLayoutNotice()).toHaveCount(0);
    });
  });

  test.describe('Scenario: edge case - no "+" buttons', () => {
    let firstId: string;

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const saved = await openCompletedRun(umbracoAutomateApi, umbracoUi, umbracoAutomateUi, automateServiceAccountWorkspace.id, horizontalCanvasState());
      firstId = umbracoAutomateApi.automations.stepByAlias(saved, 'first').id;
      await umbracoAutomateUi.automate.canvasNode(firstId).hover({ force: true });
    });

    test('hovering a step shows no "+" button', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.addActionButton(firstId)).toHaveCount(0);
    });
  });

  test.describe('Scenario: edge case - no line toolbar', () => {
    let firstId: string;
    let secondId: string;

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const saved = await openCompletedRun(umbracoAutomateApi, umbracoUi, umbracoAutomateUi, automateServiceAccountWorkspace.id, horizontalCanvasState());
      firstId = umbracoAutomateApi.automations.stepByAlias(saved, 'first').id;
      secondId = umbracoAutomateApi.automations.stepByAlias(saved, 'second').id;
      await umbracoAutomateUi.automate.hoverEdge(firstId, secondId);
    });

    test('hovering a line shows no Insert, Filter or Delete toolbar', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.page.locator('.ua-edge__actions')).toHaveCount(0);
    });
  });
});
