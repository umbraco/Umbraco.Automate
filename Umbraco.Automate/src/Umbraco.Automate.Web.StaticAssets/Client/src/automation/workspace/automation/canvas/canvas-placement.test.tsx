import { expect } from "@open-wc/testing";
import {
    ACTIONS,
    connect,
    delayStep,
    ifStep,
    renderCanvas,
    step,
    TRIGGER_NODE_ID,
    unmountCanvases,
    type RenderOptions,
} from "./canvas-test-harness.js";

// Stories LTR-2 and LTR-3: opening an automation moves nothing, and a step added with "+" lands
// along the flow, level with the exit it was added from.
describe("canvas placement", () => {
    afterEach(unmountCanvases);

    /**
     * Presses "+" on a step (or one of its exit rows), then renders the canvas again with a step at
     * the position the canvas asked for, wired to that exit, so the test measures the rendered step.
     */
    async function addThrough(options: RenderOptions, source: string, handle?: string) {
        const before = await renderCanvas(options);
        const position = await before.clickAdd(source, handle);
        unmountCanvases();
        return renderCanvas({
            ...options,
            steps: [...options.steps, delayStep("added", position)],
            connections: [...options.connections, connect(source, "added", handle ?? null)],
        });
    }

    describe("opening an automation", () => {
        it("puts every step at its saved position", async () => {
            const steps = [delayStep("first", { x: 320, y: 40 }), delayStep("second", { x: 700, y: 260 })];
            const canvas = await renderCanvas({
                steps,
                connections: [connect("trigger", "first"), connect("first", "second")],
            });

            const rects = canvas.flowRects();
            expect({ first: { x: rects.first.x, y: rects.first.y }, second: { x: rects.second.x, y: rects.second.y } }).to.deep.equal({
                first: { x: 320, y: 40 },
                second: { x: 700, y: 260 },
            });
        });

        it("puts every step at its saved position in right to left too, measured from the start edge", async () => {
            const canvas = await renderCanvas({
                steps: [delayStep("first", { x: 320, y: 40 })],
                connections: [connect("trigger", "first")],
                direction: "rtl",
            });

            // A node's saved x is its inline-start (right) edge, so flow x is minus logical x.
            const rect = canvas.flowRects().first;
            expect(rect.x + rect.width).to.equal(-320);
        });
    });

    describe('"+" on a plain step', () => {
        it("places the new step to the right of the source, level with it", async () => {
            const canvas = await addThrough(
                { steps: [delayStep("plain", { x: 300, y: 100 })], connections: [connect("trigger", "plain")] },
                "plain",
            );

            const rects = canvas.flowRects();
            expect(rects.added.x).to.be.at.least(rects.plain.x + rects.plain.width);
            expect(rects.added.y).to.equal(rects.plain.y);
        });
    });

    describe('"+" on an exit row', () => {
        const ifOptions: RenderOptions = {
            steps: [ifStep("branch", { x: 300, y: 100 })],
            connections: [connect("trigger", "branch")],
        };

        it("places the new step to the right of the If step, level with the False row", async () => {
            const canvas = await addThrough(ifOptions, "branch", "false");

            const rects = canvas.flowRects();
            expect(rects.added.x).to.be.at.least(rects.branch.x + rects.branch.width);
            expect(Math.abs(rects.added.y + rects.added.height / 2 - canvas.exitRowFlowY("branch", "false"))).to.be.at.most(1);
        });

        it("places it below the row, clear of every other step, when being level would overlap one", async () => {
            // The True step sits level with the If step, as Tidy up leaves it, so the spot level with
            // the False row (a short way below the True row) is taken.
            const canvas = await addThrough(
                {
                    steps: [ifStep("branch", { x: 300, y: 100 }), delayStep("onTrue", { x: 650, y: 100 })],
                    connections: [connect("trigger", "branch"), connect("branch", "onTrue", "true")],
                },
                "branch",
                "false",
            );

            const rects = canvas.flowRects();
            expect(rects.added.x).to.be.at.least(rects.branch.x + rects.branch.width);
            expect(rects.added.y + rects.added.height / 2).to.be.greaterThan(canvas.exitRowFlowY("branch", "false") + 1);
            // The seeded If step sits near the trigger, so only pairs of steps count.
            expect(canvas.overlappingNodes().filter((pair) => !pair.includes(TRIGGER_NODE_ID))).to.deep.equal([]);
        });

        it("places a second branch from Parallel's Body below the first branch's step, overlapping none", async () => {
            const canvas = await addThrough(
                {
                    steps: [step("fanOut", ACTIONS.parallel, { x: 300, y: 200 }), delayStep("firstBranch", { x: 650, y: 100 })],
                    connections: [connect("trigger", "fanOut"), connect("fanOut", "firstBranch", "body")],
                },
                "fanOut",
                "body",
            );

            const rects = canvas.flowRects();
            expect(rects.added.y).to.be.at.least(rects.firstBranch.y + rects.firstBranch.height);
            expect(canvas.overlappingNodes()).to.deep.equal([]);
        });
    });

    describe('"+" in right to left', () => {
        it("places the new step past the source's end edge, which is its left edge", async () => {
            const canvas = await addThrough(
                { steps: [delayStep("plain", { x: 300, y: 100 })], connections: [connect("trigger", "plain")], direction: "rtl" },
                "plain",
            );

            const added = canvas.screenRect("added");
            const source = canvas.screenRect("plain");
            expect(added.right).to.be.at.most(source.left);
            expect(added.top).to.equal(source.top);
        });
    });
});
