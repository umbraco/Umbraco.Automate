import { expect, waitUntil } from "@open-wc/testing";
import {
    ACTIONS,
    connect,
    delayStep,
    ifStep,
    renderCanvas,
    settled,
    step,
    unmountCanvases,
    type EdgeSpot,
    type HoveredEdge,
} from "./canvas-test-harness.js";
import type { CanvasDirection } from "./types.js";

// Story LTR-3 (and LTR-7 for right to left): a line's toolbar opens where the pointer meets the
// line and never holds the pointer, a step, a handle or a "+" button, so the first click on a line
// selects it. Tidy up lays If's rows 32 px apart and the next column 80 px away, so a toolbar set
// off a short line lands on the line, "+" or steps next to it unless it is placed with them in mind.
describe("canvas line toolbar", () => {
    afterEach(unmountCanvases);

    /** A tidied branching layout: If with two rows, and Parallel with two branches, each in its own column. */
    function tidiedBranching(direction: CanvasDirection) {
        const steps = [
            ifStep("branch", { x: 300, y: 100 }),
            delayStep("onTrue", { x: 700, y: 100 }),
            delayStep("onFalse", { x: 700, y: 400 }),
            step("fanOut", ACTIONS.parallel, { x: 300, y: 700 }),
            delayStep("first", { x: 700, y: 700 }),
            delayStep("second", { x: 700, y: 1000 }),
        ];
        const connections = [
            connect("trigger", "branch"),
            connect("trigger", "fanOut"),
            connect("branch", "onTrue", "true"),
            connect("branch", "onFalse", "false"),
            connect("fanOut", "first", "body"),
            connect("fanOut", "second", "body"),
        ];
        return renderCanvas({ steps, connections, direction }).then(async (canvas) => {
            await canvas.tidyUp();
            return canvas;
        });
    }

    // Edge indexes in the connections above.
    const lowerExitRow = 3;
    const secondBranch = 5;

    const spots: { name: string; edge: number; where: EdgeSpot; directions: CanvasDirection[] }[] = [
        { name: "the lower exit row line near its handle", edge: lowerExitRow, where: { fromStart: 20 }, directions: ["ltr"] },
        { name: "the last stub of a stepped line", edge: secondBranch, where: { fromEnd: 10 }, directions: ["ltr", "rtl"] },
        { name: "the riser of a stepped line", edge: secondBranch, where: { riser: true }, directions: ["ltr", "rtl"] },
    ];

    for (const direction of ["ltr", "rtl"] as CanvasDirection[]) {
        for (const spot of spots.filter((s) => s.directions.includes(direction))) {
            describe(`hovering ${spot.name} (${direction})`, () => {
                let hovered: HoveredEdge;
                let canvas: Awaited<ReturnType<typeof tidiedBranching>>;

                beforeEach(async () => {
                    canvas = await tidiedBranching(direction);
                    hovered = await canvas.hoverEdge(spot.edge, spot.where);
                });

                it("does not hold the pointer in the toolbar", () => {
                    expect(hovered.pointerInsideToolbar).to.be.false;
                });

                it('overlaps no step, handle or "+" button', () => {
                    expect(hovered.overlaps).to.deep.equal([]);
                });

                it("lets the first click on that spot select the line", async () => {
                    // What the click reaches is the line itself, not a toolbar button.
                    expect(hovered.elementAtPointer?.closest(".react-flow__edge")).to.equal(canvas.edge(spot.edge));
                    hovered.elementAtPointer!.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));

                    await waitUntil(() => canvas.edge(spot.edge).classList.contains("selected"), "the line was not selected");
                });
            });
        }
    }

    describe("a short line next to a selected step", () => {
        it("leaves the Delete connection button clickable", async () => {
            // A gap of about 40 px, so the toolbar centred on the line would overlap both steps.
            const canvas = await renderCanvas({
                steps: [delayStep("a", { x: 300, y: 100 }), delayStep("b", { x: 630, y: 100 })],
                connections: [connect("trigger", "a"), connect("a", "b")],
            });
            // A selected step is raised above the others, and must not cover the toolbar's end nearest it.
            canvas.node("b").dispatchEvent(new MouseEvent("click", { bubbles: true }));
            await waitUntil(() => canvas.node("b").classList.contains("selected"), "the step was not selected");

            await canvas.hoverEdge(1, { fraction: 0.8 });

            const button = canvas.container.querySelector<HTMLElement>('.ua-edge__actions--visible [title="Delete connection"]')!;
            const box = button.getBoundingClientRect();
            const atButton = document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2);
            expect(atButton?.closest('[title="Delete connection"]')).to.equal(button);
        });
    });

    describe("coming back to a selected line", () => {
        it("keeps its toolbar where it is when the pointer meets the line beside it", async () => {
            const canvas = await renderCanvas({
                steps: [delayStep("a", { x: 300, y: 100 }), delayStep("b", { x: 900, y: 100 })],
                connections: [connect("trigger", "a"), connect("a", "b")],
            });
            const path = canvas.edge(1).querySelector("path.react-flow__edge-interaction")!;
            const position = () => {
                const box = canvas.container.querySelector(".ua-edge__actions--visible")!.getBoundingClientRect();
                return `${Math.round(box.x)},${Math.round(box.y)}`;
            };
            await canvas.hoverEdge(1, { fraction: 0.5 });
            const hoveredAt = position();
            path.dispatchEvent(new MouseEvent("click", { bubbles: true }));
            await waitUntil(() => canvas.edge(1).classList.contains("selected"), "the line was not selected");
            path.dispatchEvent(new MouseEvent("mouseout", { bubbles: true, relatedTarget: document.body }));
            await waitUntil(() => position() !== hoveredAt, "the toolbar did not go back to its resting spot");
            await settled(position);
            const resting = position();

            await canvas.hoverEdge(1, { fraction: 0.15 });

            expect(position()).to.equal(resting);
        });
    });

    describe("a line hovered near its start", () => {
        it("leaves the source step's exit handle free to drag a new line from", async () => {
            const canvas = await renderCanvas({
                steps: [delayStep("a", { x: 300, y: 100 }), delayStep("b", { x: 900, y: 100 })],
                connections: [connect("trigger", "a"), connect("a", "b")],
            });
            // Meet the line 20 px from A's exit: the toolbar opens there and must leave the handle free.
            const hovered = await canvas.hoverEdge(1, { fromStart: 20 });
            const handle = canvas.node("a").querySelector(".react-flow__handle.source")!.getBoundingClientRect();

            const atHandle = document.elementFromPoint(handle.x + handle.width / 2, handle.y + handle.height / 2);

            expect(hovered.overlaps.includes("react-flow__handle") && atHandle?.closest(".ua-edge__actions")).to.not.be.ok;
            expect(atHandle?.closest(".react-flow__handle")).to.not.equal(null);
        });
    });
});
