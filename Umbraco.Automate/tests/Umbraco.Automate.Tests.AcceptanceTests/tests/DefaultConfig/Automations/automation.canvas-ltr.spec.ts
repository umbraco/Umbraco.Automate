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
 *
 * Pending until the left-to-right canvas is built: each task in PLAN.md turns its criteria from
 * `test.fixme` to `test`. The geometry helpers (`handleSide`, `handleSides`, `exitRowLabels`,
 * `allHandleSides`, `nodeFlowRect(s)`, `canvasControlsCorner`, `miniMapCorner`,
 * `hasUnsavedChanges`, `dropNewStepOnPane`) and `horizontalCanvasState` come from PLAN task T1.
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

    test.beforeEach(async ({ automateServiceAccountWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const a = delay('a', { x: 300, y: 100 });
      const b = delay('b', { x: 620, y: 100 });
      const c = delay('c', { x: 940, y: 100 });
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

    test.fixme('B moves to the right', async () => {
      expect(position(after, 'b').x).toBeGreaterThan(position(before, 'b').x);
    });

    test.fixme('C moves to the right', async () => {
      expect(position(after, 'c').x).toBeGreaterThan(position(before, 'c').x);
    });

    test.fixme('neither B nor C moves down', async () => {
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
});
