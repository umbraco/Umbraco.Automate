/**
 * Plain (non-React) builders for the canvas tests: steps, connections and the placement the workflow
 * view applies for a line's Insert button. Shared by the rendered harness and the pure tests.
 */
import type { StepConfigurationModel, StepConnectionModel } from "../../../../api/types.gen.js";
import { moveClearOfOtherSteps, shiftDownstreamSteps } from "./utils/insert-placement.js";
import type { Point } from "./utils/placement.js";

export const ACTIONS = {
    delay: "umbracoAutomate.delay",
    if: "umbracoAutomate.if",
    switch: "umbracoAutomate.switch",
    requestApproval: "umbracoAutomate.requestApproval",
    forEach: "umbracoAutomate.forEach",
    parallel: "umbracoAutomate.parallel",
    getContent: "umbracoAutomate.getContent",
};

export const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";

export function step(
    alias: string,
    actionAlias: string,
    position: Point,
    settings: Record<string, unknown> = {},
): StepConfigurationModel {
    return {
        id: alias,
        alias,
        actionAlias,
        name: alias,
        settings,
        inputMappings: {},
        position,
        errorBehavior: "Terminate",
    };
}

export const delayStep = (alias: string, position: Point) =>
    step(alias, ACTIONS.delay, position, { duration: "00:00:01" });
export const ifStep = (alias: string, position: Point) =>
    step(alias, ACTIONS.if, position, { conditions: { groups: [] } });
export const switchStep = (alias: string, cases: string[], position: Point) =>
    step(alias, ACTIONS.switch, position, { cases: cases.map((Name) => ({ Name, Conditions: { Groups: [] } })) });

/** A connection from the trigger (source "trigger") or a step, through a named handle or none. */
export function connect(source: string, target: string, handle: string | null = null): StepConnectionModel {
    return {
        sourceStepId: source === "trigger" ? EMPTY_GUID : source,
        targetStepId: target,
        sourceHandle: handle,
        targetHandle: null,
        outcome: handle,
    };
}

/**
 * What the workflow view does for a line's Insert button: a new step "added" takes the target's
 * slot, the downstream steps shift along the flow, and the new step moves clear of anything else.
 */
export function insertBetween(
    steps: StepConfigurationModel[],
    connections: StepConnectionModel[],
    sourceId: string,
    targetId: string,
) {
    const target = steps.find((x) => x.id === targetId)!;
    const inserted = delayStep("added", { ...target.position });
    const spliced = connections.flatMap((c) =>
        c.sourceStepId === (sourceId === "trigger" ? EMPTY_GUID : sourceId) && c.targetStepId === targetId
            ? [connect(sourceId, "added"), connect("added", targetId)]
            : [c],
    );
    const shifted = shiftDownstreamSteps([...steps, inserted], spliced, inserted, sourceId, targetId);
    return { steps: moveClearOfOtherSteps(shifted, "added"), connections: spliced };
}

