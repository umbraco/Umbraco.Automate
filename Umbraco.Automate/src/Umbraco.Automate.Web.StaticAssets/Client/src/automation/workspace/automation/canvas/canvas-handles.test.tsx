import { expect } from "@open-wc/testing";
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

// Stories LTR-1 and LTR-7: every step takes its line in on the inline-start edge and sends its
// exits out on the inline-end edge, in both directions.
describe("canvas handles", () => {
    afterEach(unmountCanvases);

    const at = { x: 300, y: 100 };

    describe("left to right", () => {
        it("puts a plain step's input handle on the left edge", async () => {
            const canvas = await renderCanvas({ steps: [delayStep("plain", at)], connections: [connect("trigger", "plain")] });

            expect(canvas.handleSides("plain", "target")).to.deep.equal(["left"]);
        });

        it("puts a plain step's output handle on the right edge", async () => {
            const canvas = await renderCanvas({ steps: [delayStep("plain", at)], connections: [connect("trigger", "plain")] });

            expect(canvas.handleSides("plain", "source")).to.deep.equal(["right"]);
        });

        it("puts the trigger's output handle on the right edge", async () => {
            const canvas = await renderCanvas({ steps: [delayStep("plain", at)], connections: [connect("trigger", "plain")] });

            expect(canvas.handleSides(TRIGGER_NODE_ID, "source")).to.deep.equal(["right"]);
        });

        it("shows If as the rows True and False, each handle on the right edge", async () => {
            const canvas = await renderCanvas({ steps: [ifStep("branch", at)], connections: [] });

            expect(canvas.exitRowLabels("branch")).to.deep.equal(["True", "False"]);
            expect(canvas.handleSides("branch", "source")).to.deep.equal(["right", "right"]);
        });

        it("shows Request approval as the rows Approved and Rejected, each handle on the right edge", async () => {
            const canvas = await renderCanvas({ steps: [step("approval", ACTIONS.requestApproval, at)], connections: [] });

            expect(canvas.exitRowLabels("approval")).to.deep.equal(["Approved", "Rejected"]);
            expect(canvas.handleSides("approval", "source")).to.deep.equal(["right", "right"]);
        });

        it("shows a loop container as the rows Body and Done, each handle on the right edge", async () => {
            const canvas = await renderCanvas({
                steps: [step("repeater", ACTIONS.forEach, at, { collection: "", runParallel: false })],
                connections: [],
            });

            expect(canvas.exitRowLabels("repeater")).to.deep.equal(["Body", "Done"]);
            expect(canvas.handleSides("repeater", "source")).to.deep.equal(["right", "right"]);
        });

        it("shows Switch as the rows news, blog and default, each handle on the right edge", async () => {
            const canvas = await renderCanvas({ steps: [switchStep("router", ["news", "blog"], at)], connections: [] });

            expect(canvas.exitRowLabels("router")).to.deep.equal(["news", "blog", "default"]);
            expect(canvas.handleSides("router", "source")).to.deep.equal(["right", "right", "right"]);
        });

        it("shows one row per outcome of an action that declares outcomes, each handle on the right edge", async () => {
            const canvas = await renderCanvas({
                steps: [step("lookup", ACTIONS.getContent, at), delayStep("onFound", { x: 650, y: 100 })],
                connections: [connect("trigger", "lookup"), connect("lookup", "onFound", "success")],
            });

            expect(canvas.handleSides("lookup", "source")).to.deep.equal(["right", "right"]);
        });

        it("draws a saved line from the exit it was saved on", async () => {
            // Saved by the top-to-bottom canvas: target below the If, no layout marker.
            const canvas = await renderCanvas({
                steps: [ifStep("branch", { x: 250, y: 200 }), delayStep("onTrue", { x: 650, y: 100 })],
                connections: [connect("trigger", "branch"), connect("branch", "onTrue", "true")],
                canvasState: { viewport: { x: 0, y: 0, zoom: 1 } },
            });

            const path = canvas.edge(1).querySelector<SVGPathElement>("path.react-flow__edge-interaction")!;
            const matrix = path.getScreenCTM()!;
            const start = path.getPointAtLength(0);
            const point = { x: matrix.a * start.x + matrix.c * start.y + matrix.e, y: matrix.b * start.x + matrix.d * start.y + matrix.f };
            const nearest = Array.from(canvas.node("branch").querySelectorAll(".react-flow__handle.source"))
                .map((handle) => {
                    const box = handle.getBoundingClientRect();
                    return {
                        distance: Math.hypot(box.left + box.width / 2 - point.x, box.top + box.height / 2 - point.y),
                        label: handle.closest(".ua-node__switch-case")?.querySelector(".ua-node__switch-case-label")?.textContent?.trim(),
                    };
                })
                .sort((a, b) => a.distance - b.distance)[0];

            expect(nearest.label).to.equal("True");
        });

        it("puts no handle on a top or bottom edge of any step type", async () => {
            const steps = [
                delayStep("plain", { x: 300, y: 100 }),
                ifStep("branch", { x: 300, y: 300 }),
                step("approval", ACTIONS.requestApproval, { x: 300, y: 500 }),
                step("repeater", ACTIONS.forEach, { x: 300, y: 700 }, { collection: "", runParallel: false }),
                switchStep("router", ["news"], { x: 300, y: 900 }),
                step("lookup", ACTIONS.getContent, { x: 300, y: 1100 }),
            ];
            const canvas = await renderCanvas({ steps, connections: [connect("trigger", "plain")] });

            expect(canvas.allHandleSides().filter((side) => side === "top" || side === "bottom")).to.deep.equal([]);
        });
    });

    describe("right to left", () => {
        it("puts the If step's input handle on its right edge", async () => {
            const canvas = await renderCanvas({
                steps: [ifStep("branch", { x: 320, y: 100 })],
                connections: [connect("trigger", "branch")],
                direction: "rtl",
            });

            expect(canvas.handleSides("branch", "target")).to.deep.equal(["right"]);
        });

        it("puts the If step's True and False handles on its left edge", async () => {
            const canvas = await renderCanvas({
                steps: [ifStep("branch", { x: 320, y: 100 })],
                connections: [connect("trigger", "branch")],
                direction: "rtl",
            });

            expect(canvas.handleSides("branch", "source")).to.deep.equal(["left", "left"]);
        });

        it("puts the trigger to the right of the first step", async () => {
            // The trigger sits at its default spot (x 250), so the step goes clear of it, further along the flow.
            const canvas = await renderCanvas({
                steps: [delayStep("s1", { x: 640, y: 50 })],
                connections: [connect("trigger", "s1")],
                direction: "rtl",
            });

            const trigger = canvas.screenRect(TRIGGER_NODE_ID);
            const first = canvas.screenRect("s1");
            expect(trigger.x).to.be.at.least(first.x + first.width);
        });
    });

    describe("controls and MiniMap corners (R14)", () => {
        const steps = [delayStep("plain", at)];
        const connections = [connect("trigger", "plain")];

        it("puts the controls bottom-left and the MiniMap bottom-right in left to right", async () => {
            const canvas = await renderCanvas({ steps, connections });

            expect(canvas.corner(".react-flow__controls")).to.equal("bottom-left");
            expect(canvas.corner(".react-flow__minimap")).to.equal("bottom-right");
        });

        it("puts the controls bottom-right and the MiniMap bottom-left in right to left", async () => {
            const canvas = await renderCanvas({ steps, connections, direction: "rtl" });

            expect(canvas.corner(".react-flow__controls")).to.equal("bottom-right");
            expect(canvas.corner(".react-flow__minimap")).to.equal("bottom-left");
        });
    });
});
