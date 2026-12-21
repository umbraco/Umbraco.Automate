/**
 * Where steps go when a new step is spliced into an existing connection. Pure, on saved (logical)
 * positions, where x grows along the flow in both directions. Used by the workflow view; split out
 * so the placement can be tested without a workspace.
 */
import type { StepConfigurationModel, StepConnectionModel } from "../../../../../api/types.gen.js";
import { COLUMN_GAP } from "./layout.js";
import {
    DEFAULT_NODE_HEIGHT,
    DEFAULT_NODE_WIDTH,
    NEW_NODE_GAP,
    NEW_NODE_WIDTH,
    findFreePosition,
} from "./placement.js";

/**
 * Room reserved for a step spliced into an existing connection. Node heights are content-driven
 * and not known until React Flow measures the new node, so this is a generous estimate that covers
 * the tallest freshly-added node (a container or branching step with its exit rows).
 */
export const INSERTED_NODE_HEIGHT = 140;

/**
 * Makes room for a step spliced into an existing connection. The new step takes the
 * downstream step's slot, so the downstream step and everything reachable from it move along
 * the flow together until it sits a column gap after the new step (sized as a rendered node,
 * so the gap matches Tidy up's). Positions are logical, so x grows along the flow in
 * both directions. Nodes upstream of the insert point never move.
 */
export function shiftDownstreamSteps(
    steps: StepConfigurationModel[],
    connections: StepConnectionModel[],
    insertedStep: StepConfigurationModel,
    upstreamStepId: string,
    downstreamStepId: string,
): StepConfigurationModel[] {
    const downstreamStep = steps.find((s) => s.id === downstreamStepId);
    if (!downstreamStep) return steps;

    const requiredStart = insertedStep.position.x + NEW_NODE_WIDTH + COLUMN_GAP;
    const shift = requiredStart - downstreamStep.position.x;
    if (shift <= 0) return steps;

    // Walk from the downstream step. The inserted step and the step it was inserted after are
    // excluded, so a cycle back up the graph cannot drag them (or anything above them) down.
    const toShift = new Set<string>([downstreamStepId]);
    const queue = [downstreamStepId];
    for (let i = 0; i < queue.length; i++) {
        for (const conn of connections) {
            if (conn.sourceStepId !== queue[i]) continue;
            const target = conn.targetStepId;
            if (target === insertedStep.id || target === upstreamStepId || toShift.has(target)) continue;
            toShift.add(target);
            queue.push(target);
        }
    }

    return steps.map((s) =>
        toShift.has(s.id) ? { ...s, position: { ...s.position, x: s.position.x + shift } } : s,
    );
}

/**
 * Nudges a spliced-in step down until it clears every other step. An edge insert lands at
 * the connection's midpoint, which can sit on a sibling branch, and the downstream shift only
 * moves steps after it along the flow. Saved positions carry no measured size, so default sizes are used.
 */
export function moveClearOfOtherSteps(steps: StepConfigurationModel[], stepId: string): StepConfigurationModel[] {
    const step = steps.find((s) => s.id === stepId);
    if (!step) return steps;

    const obstacles = steps
        .filter((s) => s.id !== stepId)
        .map((s) => ({ x: s.position.x, y: s.position.y, width: DEFAULT_NODE_WIDTH, height: DEFAULT_NODE_HEIGHT }));
    const position = findFreePosition(
        step.position,
        { width: DEFAULT_NODE_WIDTH, height: INSERTED_NODE_HEIGHT },
        { x: 0, y: INSERTED_NODE_HEIGHT + NEW_NODE_GAP },
        obstacles,
    );
    if (position.x === step.position.x && position.y === step.position.y) return steps;
    return steps.map((s) => (s.id === stepId ? { ...s, position } : s));
}
