import { expect } from "@open-wc/testing";
import type { StepConfigurationModel, StepConnectionModel } from "../../../../api/types.gen.js";
import {
    ACTIONS,
    connect,
    delayStep,
    ifStep,
    renderCanvas,
    step,
    switchStep,
    TRIGGER_NODE_ID,
    unmountCanvases,
} from "./canvas-test-harness.js";
import type { CanvasDirection } from "./types.js";

// Stories LTR-4 and LTR-7 (rule R6): Tidy up arranges every step left to right (right to left in
// an RTL backoffice), then fits the view. Rendered with the real canvas, pressing its control.
// The gaps are rule R6, written out rather than imported, so changing the layout's constants fails these.
const COLUMN_GAP = 80;
const ROW_GAP = 40;
// The canvas of the backoffice at a 1440 x 900 window, as measured with Playwright (the old e2e viewport):
// the pane is 1140 x 716, so the fit tests render at that size.
const PANE = { width: 1140, height: 716 };

describe("canvas Tidy up", () => {
    afterEach(unmountCanvases);

    const here = { x: 250, y: 250 };

    /** trigger → s1 → … → sN, scattered top to bottom as the old canvas left them. */
    function chain(count: number): { steps: StepConfigurationModel[]; connections: StepConnectionModel[] } {
        const steps = Array.from({ length: count }, (_, i) => delayStep(`s${i + 1}`, { x: 250 + (i % 2) * 120, y: 200 + i * 180 }));
        const connections = [connect("trigger", "s1"), ...steps.slice(1).map((s, i) => connect(`s${i + 1}`, s.id))];
        return { steps, connections };
    }

    /** A branching automation, so the tidied layout is tall as well as wide. */
    function branching() {
        const steps = [
            switchStep("router", ["news", "blog"], here),
            ifStep("inner", here),
            delayStep("innerTrue", here),
            delayStep("innerFalse", here),
            step("repeater", ACTIONS.forEach, here, { collection: "", runParallel: false }),
            delayStep("loopBody", here),
            delayStep("loopDone", here),
            delayStep("fallback", here),
        ];
        const connections = [
            connect("trigger", "router"),
            connect("router", "inner", "news"),
            connect("inner", "innerTrue", "true"),
            connect("inner", "innerFalse", "false"),
            connect("router", "repeater", "blog"),
            connect("repeater", "loopBody", "body"),
            connect("repeater", "loopDone", "done"),
            connect("router", "fallback", "default"),
        ];
        return { steps, connections };
    }

    it("turns a chain into one row", async () => {
        const { steps, connections } = chain(6);
        const canvas = await renderCanvas({ steps, connections });

        await canvas.tidyUp();

        const rects = canvas.flowRects();
        const ids = [TRIGGER_NODE_ID, ...steps.map((s) => s.id)];
        expect(new Set(ids.map((id) => rects[id].y + rects[id].height / 2)).size).to.equal(1);
    });

    it("runs the chain left to right, 80 px apart", async () => {
        const { steps, connections } = chain(6);
        const canvas = await renderCanvas({ steps, connections });

        await canvas.tidyUp();

        const rects = canvas.flowRects();
        const ordered = [TRIGGER_NODE_ID, ...steps.map((s) => s.id)].map((id) => rects[id]);
        const gaps = ordered.slice(1).map((r, i) => r.x - (ordered[i].x + ordered[i].width));
        expect(gaps).to.deep.equal(Array(6).fill(COLUMN_GAP));
    });

    describe("branches follow the exit rows", () => {
        // Seeded in the opposite order to the rows, so a tidy has to reorder them.
        const steps = [
            switchStep("router", ["news", "blog"], { x: 250, y: 200 }),
            delayStep("onDefault", { x: 100, y: 400 }),
            delayStep("onBlog", { x: 300, y: 400 }),
            delayStep("onNews", { x: 500, y: 400 }),
        ];
        const connections = [
            connect("trigger", "router"),
            connect("router", "onNews", "news"),
            connect("router", "onBlog", "blog"),
            connect("router", "onDefault", "default"),
        ];

        it("puts the news, blog and default steps in that order from top to bottom", async () => {
            const canvas = await renderCanvas({ steps, connections });

            await canvas.tidyUp();

            const rects = canvas.flowRects();
            const ys = ["onNews", "onBlog", "onDefault"].map((id) => rects[id].y);
            expect(ys).to.deep.equal([...ys].sort((a, b) => a - b));
        });

        it("puts the three steps in the column right of the Switch step", async () => {
            const canvas = await renderCanvas({ steps, connections });

            await canvas.tidyUp();

            const rects = canvas.flowRects();
            expect(["onNews", "onBlog", "onDefault"].map((id) => rects[id].x)).to.deep.equal(
                Array(3).fill(rects.router.x + rects.router.width + COLUMN_GAP),
            );
        });
    });

    it("puts a merge right of all its inputs", async () => {
        const steps = [
            ifStep("branch", here),
            delayStep("short", here),
            delayStep("long1", here),
            delayStep("long2", here),
            delayStep("publish", here),
        ];
        const canvas = await renderCanvas({
            steps,
            connections: [
                connect("trigger", "branch"),
                connect("branch", "short", "true"),
                connect("short", "publish"),
                connect("branch", "long1", "false"),
                connect("long1", "long2"),
                connect("long2", "publish"),
            ],
        });

        await canvas.tidyUp();

        const rects = canvas.flowRects();
        const tooClose = ["short", "long2"].filter((id) => rects.publish.x < rects[id].x + rects[id].width + COLUMN_GAP);
        expect(tooClose).to.deep.equal([]);
    });

    describe("children are centred on their exit row", () => {
        // Seeded far from their rows (True well below, False well above the If step), so only a tidy can satisfy these.
        const steps = [
            ifStep("branch", here),
            delayStep("onTrue", { x: 400, y: 600 }),
            delayStep("onFalse", { x: 400, y: -400 }),
        ];
        const connections = [
            connect("trigger", "branch"),
            connect("branch", "onTrue", "true"),
            connect("branch", "onFalse", "false"),
        ];

        it("centres the True step vertically on its row", async () => {
            const canvas = await renderCanvas({ steps, connections });

            await canvas.tidyUp();

            const rect = canvas.flowRects().onTrue;
            expect(Math.abs(Math.round(rect.y + rect.height / 2 - canvas.exitRowFlowY("branch", "true")))).to.be.at.most(1);
        });

        it("puts the False step centred on its row or below it", async () => {
            const canvas = await renderCanvas({ steps, connections });

            await canvas.tidyUp();

            const rect = canvas.flowRects().onFalse;
            expect(Math.round(rect.y + rect.height / 2 - canvas.exitRowFlowY("branch", "false"))).to.be.at.least(0);
        });
    });

    describe("nothing overlaps", () => {
        it("leaves no two steps overlapping", async () => {
            const { steps, connections } = branching();
            const canvas = await renderCanvas({ steps, connections });

            await canvas.tidyUp();

            expect(canvas.overlappingNodes()).to.deep.equal([]);
        });

        it("leaves every pair of steps in the same column at least 40 px apart", async () => {
            const { steps, connections } = branching();
            const canvas = await renderCanvas({ steps, connections });

            await canvas.tidyUp();

            expect(canvas.sameColumnPairsCloserThan(ROW_GAP)).to.deep.equal([]);
        });
    });

    it("places a step no line reaches from the trigger below the connected steps", async () => {
        const { steps, connections } = chain(3);
        const canvas = await renderCanvas({ steps: [...steps, delayStep("orphan", { x: 50, y: 50 })], connections });

        await canvas.tidyUp();

        const rects = canvas.flowRects();
        const lowestConnectedBottom = Math.max(...[TRIGGER_NODE_ID, "s1", "s2", "s3"].map((id) => rects[id].y + rects[id].height));
        expect(rects.orphan.y).to.be.at.least(lowestConnectedBottom);
    });

    describe("the view fits", () => {
        it("brings every step into view from a viewport saved far away", async () => {
            const { steps, connections } = chain(4);
            const canvas = await renderCanvas({
                steps,
                connections,
                canvasState: { layout: "horizontal", viewport: { x: -2500, y: -1800, zoom: 1, direction: "ltr" } },
                viewport: { x: -2500, y: -1800, zoom: 1, direction: "ltr" },
            });

            await canvas.tidyUp();

            expect(canvas.nodesOutsideView()).to.deep.equal([]);
        });

        it("fits a trigger plus 5 steps into the canvas at zoom 0.5 or more", async () => {
            const { steps, connections } = chain(5);
            const canvas = await renderCanvas({ steps, connections, ...PANE });

            await canvas.tidyUp();

            expect(canvas.nodesOutsideView(), "steps outside the view").to.deep.equal([]);
            expect(canvas.zoom()).to.be.at.least(0.5);
        });

        for (const direction of ["ltr", "rtl"] as CanvasDirection[]) {
            it(`leaves room for the MiniMap (${direction})`, async () => {
                const { steps, connections } = branching();
                const canvas = await renderCanvas({ steps, connections, direction, ...PANE });

                await canvas.tidyUp();

                expect(canvas.nodesUnderMiniMap()).to.deep.equal([]);
            });
        }
    });

    describe("right to left (R11)", () => {
        it("puts the 4 nodes in one row", async () => {
            // Saved top to bottom, so the tidy has to move every step.
            const steps = [1, 2, 3].map((n) => delayStep(`s${n}`, { x: 320 * n, y: 100 }));
            const canvas = await renderCanvas({
                steps,
                connections: [connect("trigger", "s1"), connect("s1", "s2"), connect("s2", "s3")],
                direction: "rtl",
                canvasState: { viewport: { x: 0, y: 0, zoom: 1 } },
            });

            await canvas.tidyUp();

            const centres = [TRIGGER_NODE_ID, "s1", "s2", "s3"].map((id) => {
                const box = canvas.screenRect(id);
                return Math.round(box.y + box.height / 2);
            });
            expect(new Set(centres).size).to.equal(1);
        });

        it("runs the nodes from right to left in chain order", async () => {
            const steps = [1, 2, 3].map((n) => delayStep(`s${n}`, { x: 320 * n, y: 100 }));
            const canvas = await renderCanvas({
                steps,
                connections: [connect("trigger", "s1"), connect("s1", "s2"), connect("s2", "s3")],
                direction: "rtl",
                canvasState: { viewport: { x: 0, y: 0, zoom: 1 } },
            });

            await canvas.tidyUp();

            const ids = [TRIGGER_NODE_ID, "s1", "s2", "s3"];
            const order = [...ids].sort((a, b) => canvas.screenRect(b).x - canvas.screenRect(a).x);
            expect(order).to.deep.equal(ids);
        });

        it("fits every step into view when the saved viewport was saved in the other direction", async () => {
            const steps = [1, 2, 3].map((n) => delayStep(`s${n}`, { x: 320 * n, y: 100 }));
            const viewport = { x: 40, y: 40, zoom: 1, direction: "ltr" as const };
            const canvas = await renderCanvas({
                steps,
                connections: [connect("trigger", "s1"), connect("s1", "s2"), connect("s2", "s3")],
                direction: "rtl",
                canvasState: { layout: "horizontal", viewport },
                viewport,
            });

            expect(canvas.nodesOutsideView()).to.deep.equal([]);
        });
    });
});
