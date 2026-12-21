import { expect } from "@open-wc/testing";
import {
    connect,
    delayStep,
    insertBetween,
    renderCanvas,
    unmountCanvases,
    type RenderOptions,
} from "./canvas-test-harness.js";

// Story LTR-3 (rule R12): a step inserted into a line takes the target's slot and the downstream
// steps move along the flow. The view's placement is applied to saved positions, then the result is
// rendered, so the boxes measured are the rendered ones.
describe("canvas insert into a line", () => {
    afterEach(unmountCanvases);

    /** Renders the canvas, applies the Insert button's placement, and renders again with the new step. */
    async function insertAndRender(options: RenderOptions, source: string, target: string, tidy = false) {
        const before = await renderCanvas(options);
        let steps = options.steps;
        if (tidy) {
            await before.tidyUp();
            const rects = before.flowRects();
            steps = steps.map((s) => ({ ...s, position: { x: rects[s.id].x, y: rects[s.id].y } }));
        }
        const rectsBefore = before.flowRects();
        const inserted = insertBetween(steps, options.connections, source, target);
        unmountCanvases();
        const after = await renderCanvas({ ...options, steps: inserted.steps, connections: inserted.connections });
        return { rectsBefore, after, rects: after.flowRects() };
    }

    describe("a line between steps saved at 300, 660 and 1020", () => {
        const options: RenderOptions = {
            steps: [delayStep("a", { x: 300, y: 100 }), delayStep("b", { x: 660, y: 100 }), delayStep("c", { x: 1020, y: 100 })],
            connections: [connect("trigger", "a"), connect("a", "b"), connect("b", "c")],
        };

        it("puts the new step level with where B was", async () => {
            const { rectsBefore, rects } = await insertAndRender(options, "a", "b");

            expect(rects.added.y).to.be.closeTo(rectsBefore.b.y, 0.5);
        });

        it("puts the new step to the right of A's right edge", async () => {
            const { rects } = await insertAndRender(options, "a", "b");

            expect(rects.added.x).to.be.at.least(rects.a.x + rects.a.width);
        });

        it("puts the new step to the left of B's new left edge", async () => {
            const { rects } = await insertAndRender(options, "a", "b");

            expect(rects.added.x + rects.added.width).to.be.at.most(rects.b.x);
        });

        it("overlaps no other step", async () => {
            const { after } = await insertAndRender(options, "a", "b");

            expect(after.overlappingNodes().filter((pair) => pair.includes("added"))).to.deep.equal([]);
        });
    });

    describe("a line after Tidy up", () => {
        const options: RenderOptions = {
            steps: [delayStep("a", { x: 300, y: 100 }), delayStep("b", { x: 400, y: 400 })],
            connections: [connect("trigger", "a"), connect("a", "b")],
        };

        it("puts the new step to the right of A", async () => {
            const { rects } = await insertAndRender(options, "a", "b", true);

            expect(rects.added.x).to.be.at.least(rects.a.x + rects.a.width);
        });

        it("puts B to the right of the new step", async () => {
            const { rects } = await insertAndRender(options, "a", "b", true);

            expect(rects.b.x).to.be.at.least(rects.added.x + rects.added.width);
        });

        it("overlaps no other step", async () => {
            const { after } = await insertAndRender(options, "a", "b", true);

            expect(after.overlappingNodes().filter((pair) => pair.includes("added"))).to.deep.equal([]);
        });
    });
});
