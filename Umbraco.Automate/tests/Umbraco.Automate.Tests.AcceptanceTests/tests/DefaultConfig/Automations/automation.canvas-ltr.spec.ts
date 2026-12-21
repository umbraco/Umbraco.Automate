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
 * Stories LTR-1, LTR-2 and LTR-3 (docs/plans/left-to-right-canvas/STORIES.md): the canvas reads
 * left to right, opening an automation changes nothing, and new steps land along the flow.
 */
const { actions, handles, outcomes, canvasLabels } = ConstantHelper;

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

test.describe('Feature: every step reads left to right', () => {
  test.describe('Scenario: plain action', () => {
    let stepId: string;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedOneStep(umbracoAutomateApi, automateWorkspace.id, delay('plain', { x: 300, y: 100 }));
      stepId = seeded.ids.plain;
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('the input handle is on the left edge', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.handleSide(stepId, 'target')).toBe('left');
    });

    test('the output handle is on the right edge', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.handleSide(stepId, 'source')).toBe('right');
    });
  });

  test.describe('Scenario: trigger', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedOneStep(umbracoAutomateApi, automateWorkspace.id, delay('plain', { x: 300, y: 100 }));
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('the trigger output handle is on the right edge', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.triggerHandleSide()).toBe('right');
    });
  });

  test.describe('Scenario: If', () => {
    let stepId: string;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const step = automationStep(actions.if, 'branch', { conditions: { groups: [] } }, { x: 300, y: 100 });
      const seeded = await seedOneStep(umbracoAutomateApi, automateWorkspace.id, step);
      stepId = seeded.ids.branch;
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('shows the rows True and False, top to bottom', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.exitRowLabels(stepId)).toEqual([canvasLabels.ifTrue, canvasLabels.ifFalse]);
    });

    test('puts each row handle on the right edge', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.handleSides(stepId, 'source')).toEqual(['right', 'right']);
    });
  });

  test.describe('Scenario: Request approval', () => {
    let stepId: string;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const step = automationStep(actions.requestApproval, 'approval', {}, { x: 300, y: 100 });
      const seeded = await seedOneStep(umbracoAutomateApi, automateWorkspace.id, step);
      stepId = seeded.ids.approval;
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('shows the rows Approved and Rejected, top to bottom', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.exitRowLabels(stepId)).toEqual([canvasLabels.approved, canvasLabels.rejected]);
    });

    test('puts each row handle on the right edge', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.handleSides(stepId, 'source')).toEqual(['right', 'right']);
    });
  });

  test.describe('Scenario: loop containers', () => {
    let stepId: string;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const step = automationStep(actions.forEach, 'repeater', { collection: '', runParallel: false }, { x: 300, y: 100 });
      const seeded = await seedOneStep(umbracoAutomateApi, automateWorkspace.id, step);
      stepId = seeded.ids.repeater;
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('shows the rows Body and Done, top to bottom', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.exitRowLabels(stepId)).toEqual([canvasLabels.body, canvasLabels.done]);
    });

    test('puts each row handle on the right edge', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.handleSides(stepId, 'source')).toEqual(['right', 'right']);
    });
  });

  test.describe('Scenario: Switch', () => {
    let stepId: string;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const step = switchStep('router', ['news', 'blog'], { x: 300, y: 100 });
      const seeded = await seedOneStep(umbracoAutomateApi, automateWorkspace.id, step);
      stepId = seeded.ids.router;
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('shows the rows news, blog and default, top to bottom', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.exitRowLabels(stepId)).toEqual(['news', 'blog', 'default']);
    });

    test('puts each row handle on the right edge', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.handleSides(stepId, 'source')).toEqual(['right', 'right', 'right']);
    });
  });

  test.describe('Scenario: actions with outcomes', () => {
    let stepId: string;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const step = automationStep(actions.getContent, 'lookup', {}, { x: 300, y: 100 });
      const seeded = await seedOneStep(umbracoAutomateApi, automateWorkspace.id, step, [
        { handle: outcomes.success, alias: 'onFound' },
        { handle: outcomes.notFound, alias: 'onNotFound' }
      ]);
      stepId = seeded.ids.lookup;
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('shows one row per outcome, each with its handle on the right edge', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.handleSides(stepId, 'source')).toEqual(['right', 'right']);
    });
  });

  test.describe('Scenario: saved connections keep their exit', () => {
    let ifId: string;
    let targetId: string;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      // Saved by the top-to-bottom canvas: target below the If, no layout marker.
      const step = automationStep(actions.if, 'branch', { conditions: { groups: [] } }, { x: 250, y: 200 });
      const seeded = await seedOneStep(umbracoAutomateApi, automateWorkspace.id, step, [{ handle: handles.ifTrue, alias: 'onTrue' }], undefined);
      ifId = seeded.ids.branch;
      targetId = seeded.ids.onTrue;
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('the line leaves from the True row', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.edgeSourceRowLabel(ifId, targetId)).toBe(canvasLabels.ifTrue);
    });
  });

  test.describe('Scenario: sad path - no top or bottom handles', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const steps = [
        delay('plain', { x: 300, y: 100 }),
        automationStep(actions.if, 'branch', { conditions: { groups: [] } }, { x: 300, y: 300 }),
        automationStep(actions.requestApproval, 'approval', {}, { x: 300, y: 500 }),
        automationStep(actions.forEach, 'repeater', { collection: '', runParallel: false }, { x: 300, y: 700 }),
        switchStep('router', ['news'], { x: 300, y: 900 }),
        automationStep(actions.getContent, 'lookup', {}, { x: 300, y: 1100 })
      ];
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas LTR all types'), automateWorkspace.id, {
        trigger: manualTrigger(),
        steps,
        connections: [automationConnection('trigger', steps[0])],
        canvasState: horizontalCanvasState()
      });
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
    });

    test('no handle sits on a top or bottom edge', async ({ umbracoAutomateUi }) => {
      const sides = await umbracoAutomateUi.automate.allHandleSides();
      expect(sides.filter((side: string) => side === 'top' || side === 'bottom')).toEqual([]);
    });
  });
});

test.describe('Feature: opening an automation changes nothing', () => {
  test.describe('Scenario: steps stay where they were saved', () => {
    let saved: any;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const a = delay('first', { x: 320, y: 40 });
      const b = delay('second', { x: 700, y: 260 });
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas LTR open'), automateWorkspace.id, {
        trigger: manualTrigger(),
        steps: [a, b],
        connections: [automationConnection('trigger', a), automationConnection(a, b)],
        canvasState: horizontalCanvasState()
      });
      saved = await umbracoAutomateApi.automations.getById(id);
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
    });

    test('every step is at its saved position', async ({ umbracoAutomateUi }) => {
      const rendered: Record<string, { x: number; y: number }> = {};
      for (const step of saved.steps) {
        const rect = await umbracoAutomateUi.automate.nodeFlowRect(step.id);
        rendered[step.id] = { x: rect.x, y: rect.y };
      }
      expect(rendered).toEqual(Object.fromEntries(saved.steps.map((s: any) => [s.id, s.position])));
    });
  });

  test.describe('Scenario: controls and MiniMap corners', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const seeded = await seedOneStep(umbracoAutomateApi, automateWorkspace.id, delay('plain', { x: 300, y: 100 }));
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
    });

    test('the canvas controls sit in the bottom-left corner', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.canvasControlsCorner()).toBe('bottom-left');
    });

    test('the MiniMap sits in the bottom-right corner', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.miniMapCorner()).toBe('bottom-right');
    });
  });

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

  test.describe('Scenario: "+" on an exit row', () => {
    let ifRect: any;
    let falseRowY: number;
    let addedRect: any;

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const step = automationStep(actions.if, 'branch', { conditions: { groups: [] } }, { x: 300, y: 100 });
      const seeded = await seedOneStep(umbracoAutomateApi, automateServiceAccountWorkspace.id, step);
      const ifId = seeded.ids.branch;
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.addActionFromNode(ifId, await umbracoAutomateApi.catalogue.getStepTypeName(actions.delay), handles.ifFalse);
      const { added } = await addDelayAndSave(umbracoAutomateUi, umbracoAutomateApi, seeded.id, seeded.saved);
      ifRect = await umbracoAutomateUi.automate.nodeFlowRect(ifId);
      falseRowY = await umbracoAutomateUi.automate.exitRowFlowY(ifId, handles.ifFalse);
      addedRect = await umbracoAutomateUi.automate.nodeFlowRect(added.id);
    });

    test('the new step sits to the right of the If step', async () => {
      expect(addedRect.x).toBeGreaterThanOrEqual(ifRect.x + ifRect.width);
    });

    test('the new step is level with the False row', async () => {
      expect(Math.abs(addedRect.y + addedRect.height / 2 - falseRowY)).toBeLessThanOrEqual(1);
    });
  });

  test.describe('Scenario: "+" on an exit row where being level would overlap another step', () => {
    let ifRect: any;
    let falseRowY: number;
    let addedRect: any;
    let overlapping: string[];

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      // The True step sits level with the If step, as Tidy up leaves it, so the spot level with the
      // False row (a short way below the True row) is taken.
      const step = automationStep(actions.if, 'branch', { conditions: { groups: [] } }, { x: 300, y: 100 });
      const seeded = await seedOneStep(umbracoAutomateApi, automateServiceAccountWorkspace.id, step, [{ handle: handles.ifTrue, alias: 'onTrue' }]);
      const ifId = seeded.ids.branch;
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.addActionFromNode(ifId, await umbracoAutomateApi.catalogue.getStepTypeName(actions.delay), handles.ifFalse);
      const { added } = await addDelayAndSave(umbracoAutomateUi, umbracoAutomateApi, seeded.id, seeded.saved);
      ifRect = await umbracoAutomateUi.automate.nodeFlowRect(ifId);
      falseRowY = await umbracoAutomateUi.automate.exitRowFlowY(ifId, handles.ifFalse);
      addedRect = await umbracoAutomateUi.automate.nodeFlowRect(added.id);
      // The seeded If step sits near the trigger, so only pairs of steps count.
      overlapping = (await umbracoAutomateUi.automate.overlappingNodes()).filter((pair) => !pair.includes('__trigger__'));
    });

    test('the new step sits to the right of the If step', async () => {
      expect(addedRect.x).toBeGreaterThanOrEqual(ifRect.x + ifRect.width);
    });

    test('the new step sits below the False row', async () => {
      expect(addedRect.y + addedRect.height / 2).toBeGreaterThan(falseRowY + 1);
    });

    test('the new step overlaps no other step', async () => {
      expect(overlapping).toEqual([]);
    });
  });

  test.describe("Scenario: a second branch from Parallel's Body", () => {
    let firstRect: any;
    let addedRect: any;
    let overlapping: string[];

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const step = automationStep(actions.parallel, 'fanOut', {}, { x: 300, y: 200 });
      const seeded = await seedOneStep(umbracoAutomateApi, automateServiceAccountWorkspace.id, step, [{ handle: handles.body, alias: 'firstBranch' }]);
      await openCanvas(umbracoUi, umbracoAutomateUi, seeded.id);
      await umbracoAutomateUi.automate.addActionFromNode(seeded.ids.fanOut, await umbracoAutomateApi.catalogue.getStepTypeName(actions.delay), handles.body);
      const { added } = await addDelayAndSave(umbracoAutomateUi, umbracoAutomateApi, seeded.id, seeded.saved);
      firstRect = await umbracoAutomateUi.automate.nodeFlowRect(seeded.ids.firstBranch);
      addedRect = await umbracoAutomateUi.automate.nodeFlowRect(added.id);
      overlapping = await umbracoAutomateUi.automate.overlappingNodes();
    });

    test("the new step sits below the first branch's step", async () => {
      expect(addedRect.y).toBeGreaterThanOrEqual(firstRect.y + firstRect.height);
    });

    test('the new step overlaps no other step', async () => {
      expect(overlapping).toEqual([]);
    });
  });

  test.describe('Scenario: inserting into a line moves later steps right', () => {
    let before: any;
    let after: any;
    let rectA: any;
    let rectBBefore: any;
    let rectNew: any;
    let rectBAfter: any;
    let overlapsWithNewStep: string[];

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
      rectA = await umbracoAutomateUi.automate.nodeFlowRect(ids.a);
      rectBBefore = await umbracoAutomateUi.automate.nodeFlowRect(ids.b);
      await umbracoAutomateUi.automate.clickEdgeInsert(ids.a, ids.b);
      await umbracoAutomateUi.automate.chooseActionInPicker(await umbracoAutomateApi.catalogue.getStepTypeName(actions.delay));
      let added: any;
      ({ after, added } = await addDelayAndSave(umbracoAutomateUi, umbracoAutomateApi, id, before));
      rectNew = await umbracoAutomateUi.automate.nodeFlowRect(added.id);
      rectBAfter = await umbracoAutomateUi.automate.nodeFlowRect(ids.b);
      overlapsWithNewStep = (await umbracoAutomateUi.automate.overlappingNodes()).filter((pair) => pair.includes(added.id));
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

    test('the new step is level with where B was', async () => {
      expect(rectNew.y).toBeCloseTo(rectBBefore.y, 0);
    });

    test("the new step sits to the right of A's right edge", async () => {
      expect(rectNew.x).toBeGreaterThanOrEqual(rectA.x + rectA.width);
    });

    test("the new step sits to the left of B's new left edge", async () => {
      expect(rectNew.x + rectNew.width).toBeLessThanOrEqual(rectBAfter.x);
    });

    test('the new step overlaps no other step', async () => {
      expect(overlapsWithNewStep).toEqual([]);
    });
  });

  test.describe('Scenario: inserting into a line after Tidy up', () => {
    let rectA: any;
    let rectNew: any;
    let rectBAfter: any;
    let overlapsWithNewStep: string[];

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const a = delay('a', { x: 300, y: 100 });
      const b = delay('b', { x: 400, y: 400 });
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas LTR tidy insert'), automateServiceAccountWorkspace.id, {
        trigger: manualTrigger(),
        steps: [a, b],
        connections: [automationConnection('trigger', a), automationConnection(a, b)],
        canvasState: horizontalCanvasState()
      });
      const before = await umbracoAutomateApi.automations.getById(id);
      const ids = Object.fromEntries(before.steps.map((s: any) => [s.alias, s.id]));
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
      await umbracoAutomateUi.automate.tidyUp();
      rectA = await umbracoAutomateUi.automate.nodeFlowRect(ids.a);
      await umbracoAutomateUi.automate.clickEdgeInsert(ids.a, ids.b);
      await umbracoAutomateUi.automate.chooseActionInPicker(await umbracoAutomateApi.catalogue.getStepTypeName(actions.delay));
      const { added } = await addDelayAndSave(umbracoAutomateUi, umbracoAutomateApi, id, before);
      rectNew = await umbracoAutomateUi.automate.nodeFlowRect(added.id);
      rectBAfter = await umbracoAutomateUi.automate.nodeFlowRect(ids.b);
      overlapsWithNewStep = (await umbracoAutomateUi.automate.overlappingNodes()).filter((pair) => pair.includes(added.id));
    });

    test('the new step sits to the right of A', async () => {
      expect(rectNew.x).toBeGreaterThanOrEqual(rectA.x + rectA.width);
    });

    test('B sits to the right of the new step', async () => {
      expect(rectBAfter.x).toBeGreaterThanOrEqual(rectNew.x + rectNew.width);
    });

    test('the new step overlaps no other step', async () => {
      expect(overlapsWithNewStep).toEqual([]);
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

  test.describe("Scenario: a line's toolbar on a tidied branching layout keeps clear of the pointer and its neighbours", () => {
    // Tidy up lays If's rows 32px apart and the next column 80px away, so a toolbar set off a short
    // line lands on the line, "+" or steps next to it unless it is placed with them in mind.
    async function seedTidied(umbracoUi: any, umbracoAutomateUi: any, api: any, workspaceId: string) {
      const branch = automationStep(actions.if, 'branch', { conditions: { groups: [] } }, { x: 300, y: 100 });
      const onTrue = delay('onTrue', { x: 700, y: 100 });
      const onFalse = delay('onFalse', { x: 700, y: 400 });
      const fanOut = automationStep(actions.parallel, 'fanOut', {}, { x: 300, y: 700 });
      const first = delay('first', { x: 700, y: 700 });
      const second = delay('second', { x: 700, y: 1000 });
      const id = await api.automations.create(uniqueName('Canvas LTR toolbar clear'), workspaceId, {
        trigger: manualTrigger(),
        steps: [branch, onTrue, onFalse, fanOut, first, second],
        connections: [
          automationConnection('trigger', branch),
          automationConnection('trigger', fanOut),
          automationConnection(branch, onTrue, handles.ifTrue),
          automationConnection(branch, onFalse, handles.ifFalse),
          automationConnection(fanOut, first, handles.body),
          automationConnection(fanOut, second, handles.body)
        ],
        canvasState: horizontalCanvasState()
      });
      const saved = await api.automations.getById(id);
      const ids = Object.fromEntries(saved.steps.map((x: any) => [x.alias, x.id]));
      await openCanvas(umbracoUi, umbracoAutomateUi, id);
      await umbracoAutomateUi.automate.tidyUp();
      return ids;
    }

    const lines = (ids: Record<string, string>) => [
      { line: [ids.branch, ids.onFalse] as [string, string], where: { fromStart: 20 } },
      { line: [ids.fanOut, ids.second] as [string, string], where: { fromEnd: 10 } },
      { line: [ids.fanOut, ids.second] as [string, string], where: { riser: true } }
    ];

    for (const index of [0, 1, 2]) {
      test.describe(`Scenario: hovering ${['the lower exit row line near its handle', 'the last stub of a stepped line', 'the riser of a stepped line'][index]}`, () => {
        let ids: Record<string, string>;
        let measured: { pointerInsideToolbar: boolean; overlaps: string[] };

        test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
          ids = await seedTidied(umbracoUi, umbracoAutomateUi, umbracoAutomateApi, automateServiceAccountWorkspace.id);
          const spot = lines(ids)[index];
          measured = await umbracoAutomateUi.automate.hoverEdgeAndMeasureToolbar(spot.line[0], spot.line[1], spot.where);
        });

        test('the toolbar does not hold the pointer', async () => {
          expect(measured.pointerInsideToolbar).toBe(false);
        });

        test('the toolbar overlaps no step, handle or "+" button', async () => {
          expect(measured.overlaps).toEqual([]);
        });

        test('the first click on that spot selects the line', async ({ umbracoAutomateUi }) => {
          const spot = lines(ids)[index];
          await umbracoAutomateUi.page.mouse.move(0, 0);
          await expect(umbracoAutomateUi.page.locator('.ua-edge__actions--visible')).toHaveCount(0);
          await umbracoAutomateUi.automate.clickEdgeOnce(spot.line[0], spot.line[1], spot.where);
          await expect(umbracoAutomateUi.automate.canvasEdge(spot.line[0], spot.line[1])).toHaveClass(/selected/, { timeout: 2000 });
        });
      });
    }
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
