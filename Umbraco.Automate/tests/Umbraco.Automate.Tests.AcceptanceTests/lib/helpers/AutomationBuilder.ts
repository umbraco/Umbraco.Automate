import { randomUUID } from 'crypto';
import { ConstantHelper } from './ConstantHelper';

/** A step as the management API takes it (StepConfigurationModel). */
export type AutomationStep = {
  id: string;
  actionAlias: string;
  name: string;
  alias: string;
  connectionId: string | null;
  settings: Record<string, unknown>;
  inputMappings: Record<string, unknown>;
  position: { x: number; y: number };
  errorBehavior: 'Terminate' | 'Retry' | 'Suspend' | 'Compensate';
  retryInterval: string | null;
  maxRetries: number | null;
};

/** A connection between two steps, as the management API takes it (StepConnectionModel). */
export type AutomationConnection = {
  sourceStepId: string;
  sourceHandle: string | null;
  targetStepId: string;
  targetHandle: string | null;
  outcome: string | null;
  filter: null;
};

/**
 * Builds a step for seeding an automation through the API.
 *
 * The **alias** is how a spec finds the step again. The server does not keep the id sent on
 * create — it assigns its own and rewires the connections — so read the automation back and
 * look steps up with `AutomationApiHelper.stepByAlias` rather than holding on to `step.id`.
 * The id is still needed here, to wire the connections in the same request.
 */
export function automationStep(
  actionAlias: string,
  alias: string,
  settings: Record<string, unknown> = {},
  position: { x: number; y: number } = { x: 250, y: 250 }
): AutomationStep {
  return {
    id: randomUUID(),
    actionAlias,
    name: alias,
    alias,
    connectionId: null,
    settings,
    inputMappings: {},
    position,
    errorBehavior: 'Terminate',
    retryInterval: null,
    maxRetries: null
  };
}

/**
 * A Switch step with one case per name. The settings field is camelCase (`cases`), but each case
 * keeps the PascalCase shape the editor saves (`Name`, `Conditions.Groups`), and the canvas reads
 * `Name` for the exit labels.
 */
export function switchStep(
  alias: string,
  caseNames: string[],
  position: { x: number; y: number } = { x: 250, y: 250 }
): AutomationStep {
  const cases = caseNames.map((Name) => ({ Name, Conditions: { Groups: [] } }));
  return automationStep(ConstantHelper.actions.switch, alias, { cases }, position);
}

/**
 * Connects two steps. Pass `'trigger'` as the source for the trigger's output, which the API
 * represents as the empty Guid. `sourceHandle` is the branch (`true`/`false`, `approved`/
 * `rejected`, `body`/`done`, a Switch case); the canvas saves it as the outcome too.
 */
export function automationConnection(
  source: AutomationStep | 'trigger',
  target: AutomationStep,
  sourceHandle: string | null = null
): AutomationConnection {
  return {
    sourceStepId: source === 'trigger' ? ConstantHelper.emptyGuid : source.id,
    sourceHandle,
    targetStepId: target.id,
    targetHandle: null,
    outcome: sourceHandle,
    filter: null
  };
}

/** The Manual trigger — runnable on demand and with no settings, so the simplest to publish. */
export function manualTrigger() {
  return { triggerAlias: ConstantHelper.triggers.manual, settings: {} };
}

/** A Library element trigger (`ConstantHelper.triggers.elementSaved`, ...), with the given settings. */
export function elementTrigger(triggerAlias: string, settings: Record<string, unknown> = {}) {
  return { triggerAlias, settings };
}

/** The Content Saved trigger, with no content type filter. Its output carries `contentKey` for steps to bind. */
export function contentSavedTrigger() {
  return { triggerAlias: ConstantHelper.triggers.contentSaved, settings: {} };
}

/**
 * The `canvasState` JSON an automation saved by the left-to-right canvas carries: the
 * `layout: "horizontal"` marker, and the viewport with the direction it was saved in. Without
 * `viewport` the key is left out, so the canvas fits the view on open. Pass `undefined` as the
 * `canvasState` option of `create()` for an automation saved by the old top-to-bottom canvas.
 */
export function horizontalCanvasState(
  direction: 'ltr' | 'rtl' = 'ltr',
  viewport?: { x: number; y: number; zoom: number }
): string {
  return JSON.stringify({
    layout: 'horizontal',
    ...(viewport ? { viewport: { ...viewport, direction } } : {})
  });
}
