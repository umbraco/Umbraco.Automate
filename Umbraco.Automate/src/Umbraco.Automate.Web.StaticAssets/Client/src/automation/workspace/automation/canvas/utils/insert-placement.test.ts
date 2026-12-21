import { expect } from "@open-wc/testing";
import type { StepConfigurationModel, StepConnectionModel } from "../../../../../api/types.gen.js";
import { insertBetween } from "../canvas-test-model.js";
import { moveClearOfOtherSteps } from "./insert-placement.js";
import { DEFAULT_NODE_HEIGHT, type Point } from "./placement.js";

const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";

function step(id: string, position: Point): StepConfigurationModel {
    return {
        id,
        alias: id,
        actionAlias: "umbracoAutomate.delay",
        name: id,
        settings: {},
        inputMappings: {},
        position,
        errorBehavior: "Terminate",
    };
}

function conn(source: string, target: string): StepConnectionModel {
    return { sourceStepId: source, targetStepId: target, sourceHandle: null, targetHandle: null, outcome: null };
}

const position = (steps: StepConfigurationModel[], id: string) => steps.find((s) => s.id === id)!.position;

describe("insert-placement", () => {
    describe("inserting into a line moves later steps along the flow", () => {
        const before = [step("a", { x: 300, y: 100 }), step("b", { x: 660, y: 100 }), step("c", { x: 1020, y: 100 })];
        const connections = [conn(EMPTY_GUID, "a"), conn("a", "b"), conn("b", "c")];
        const after = insertBetween(before, connections, "a", "b").steps;

        it("moves B to the right", () => {
            expect(position(after, "b").x).to.be.greaterThan(position(before, "b").x);
        });

        it("moves C to the right", () => {
            expect(position(after, "c").x).to.be.greaterThan(position(before, "c").x);
        });

        it("moves neither B nor C down", () => {
            expect([position(after, "b").y, position(after, "c").y]).to.deep.equal([
                position(before, "b").y,
                position(before, "c").y,
            ]);
        });

        it("puts the new step level with where B was", () => {
            expect(position(after, "added").y).to.equal(position(before, "b").y);
        });
    });

    describe("moveClearOfOtherSteps", () => {
        it("nudges a step that lands on a sibling down until it is clear", () => {
            const steps = [step("sibling", { x: 600, y: 100 }), step("landed", { x: 600, y: 100 })];

            const moved = moveClearOfOtherSteps(steps, "landed");

            expect(position(moved, "landed").y).to.be.greaterThan(100 + DEFAULT_NODE_HEIGHT);
        });
    });
});
