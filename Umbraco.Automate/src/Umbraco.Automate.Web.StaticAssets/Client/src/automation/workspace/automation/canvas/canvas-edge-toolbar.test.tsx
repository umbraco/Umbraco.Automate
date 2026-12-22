import { expect, waitUntil } from "@open-wc/testing";
import {
    ACTIONS,
    connect,
    delayStep,
    ifStep,
    renderCanvas,
    settled,
    step,
    switchStep,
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

    type Canvas = Awaited<ReturnType<typeof renderCanvas>>;

    const linePath = (canvas: Canvas, index: number) => canvas.edge(index).querySelector("path.react-flow__edge-interaction")!;

    /** The pointer arriving on or leaving a line, at the middle of its box. */
    function cross(canvas: Canvas, index: number, type: "mouseover" | "mouseout") {
        const box = linePath(canvas, index).getBoundingClientRect();
        const at = { clientX: box.x + box.width / 2, clientY: box.y + box.height / 2 };
        linePath(canvas, index).dispatchEvent(new MouseEvent(type, { bubbles: true, relatedTarget: document.body, ...at }));
    }

    const visibleToolbars = (canvas: Canvas) =>
        Array.from(canvas.container.querySelectorAll<HTMLElement>(".ua-edge__actions--visible"));

    async function select(canvas: Canvas, index: number) {
        linePath(canvas, index).dispatchEvent(new MouseEvent("click", { bubbles: true }));
        await waitUntil(() => canvas.edge(index).classList.contains("selected"), "the line was not selected");
        await waitUntil(() => visibleToolbars(canvas).length === 1, "no toolbar opened");
        return visibleToolbars(canvas)[0];
    }

    /** Every handle and "+" the toolbar overlaps. */
    function overlapsOf(canvas: Canvas, toolbar: HTMLElement) {
        const box = toolbar.getBoundingClientRect();
        return Array.from(canvas.container.querySelectorAll(".react-flow__handle, .ua-node__add-action"))
            .filter((el) => {
                const r = el.getBoundingClientRect();
                return r.width > 0 && r.left < box.right && box.left < r.right && r.top < box.bottom && box.top < r.bottom;
            })
            .map((el) => el.className.toString().split(" ")[0]);
    }

    const twoSteps = (direction: CanvasDirection = "ltr", bx = 900) =>
        renderCanvas({
            steps: [delayStep("a", { x: 300, y: 100 }), delayStep("b", { x: bx, y: 100 })],
            connections: [connect("trigger", "a"), connect("a", "b")],
            direction,
        });

    for (const direction of ["ltr", "rtl"] as CanvasDirection[]) {
        describe(`a selected line as short as Tidy up makes them (${direction})`, () => {
            let canvas: Canvas;

            beforeEach(async () => {
                canvas = await twoSteps(direction);
                await canvas.tidyUp();
            });

            it('covers no handle or "+" when it was selected without a pointer', async () => {
                const toolbar = await select(canvas, 1);

                expect(overlapsOf(canvas, toolbar)).to.deep.equal([]);
            });

            it('covers no handle or "+" once the pointer has moved on from the line it clicked', async () => {
                await canvas.hoverEdge(1, { fraction: 0.5 });
                const toolbar = await select(canvas, 1);
                cross(canvas, 1, "mouseout");
                cross(canvas, 0, "mouseover");
                await waitUntil(() => visibleToolbars(canvas).length === 2, "the other line was not hovered");

                expect(overlapsOf(canvas, toolbar)).to.deep.equal([]);
            });
        });
    }

    describe("a line that is selected before its steps move", () => {
        it('moves its toolbar clear of every handle and "+"', async () => {
            const canvas = await twoSteps();
            const toolbar = await select(canvas, 1);

            await canvas.tidyUp();

            expect(overlapsOf(canvas, toolbar)).to.deep.equal([]);
        });
    });

    describe("coming back to a selected line", () => {
        it("keeps its toolbar where it is when the pointer meets the line beside it", async () => {
            const canvas = await twoSteps();
            const toolbar = await select(canvas, 1);
            const resting = toolbar.style.transform;

            await canvas.hoverEdge(1, { fraction: 0.15 });

            expect(toolbar.style.transform).to.equal(resting);
        });
    });

    describe("going from a selected line to another and straight back", () => {
        it("does not move the selected line's toolbar", async () => {
            const canvas = await twoSteps();
            await canvas.hoverEdge(1, { fraction: 0.2 });
            const toolbar = await select(canvas, 1);
            // All within the hide delay: leave the selected line, cross another, and come back.
            cross(canvas, 1, "mouseout");
            cross(canvas, 0, "mouseover");
            await waitUntil(() => visibleToolbars(canvas).length === 2, "the other line was not hovered");
            const whileAway = toolbar.style.transform;
            cross(canvas, 0, "mouseout");
            cross(canvas, 1, "mouseover");
            await waitUntil(() => visibleToolbars(canvas).length === 1, "the other toolbar did not close");
            await settled(() => toolbar.style.transform);

            expect(toolbar.style.transform).to.equal(whileAway);
        });
    });

    describe("a selected line of a tidied Switch with four cases", () => {
        // From the line to the nearest edge of its toolbar, in canvas px.
        const NEAR = 40;
        const cases = ["News", "Blog", "Events", "Other"];
        let canvas: Canvas;

        beforeEach(async () => {
            canvas = await renderCanvas({
                steps: [
                    switchStep("router", cases, { x: 300, y: 100 }),
                    ...cases.map((name, i) => delayStep(name, { x: 700, y: 100 + i * 200 })),
                ],
                connections: [connect("trigger", "router"), ...cases.map((name) => connect("router", name, name))],
            });
            await canvas.tidyUp();
        });

        /** Selects each line in turn, without the pointer, and collects what `read` finds. */
        async function eachSelected(read: (toolbar: HTMLElement, index: number) => string[]) {
            const found: string[] = [];
            for (let index = 0; index <= cases.length; index++) {
                found.push(...read(await select(canvas, index), index));
                canvas.container.querySelector(".react-flow__pane")!.dispatchEvent(new MouseEvent("click", { bubbles: true }));
                await waitUntil(() => visibleToolbars(canvas).length === 0, "the line was not deselected");
            }
            return found;
        }

        /** How far the line's nearest point is from the toolbar's box, and whether another line crosses it. */
        function measure(toolbar: HTMLElement, index: number) {
            const box = toolbar.getBoundingClientRect();
            const distances = [0, 1, 2, 3, 4].map((i) => {
                const path = linePath(canvas, i) as SVGPathElement;
                const matrix = path.getScreenCTM()!;
                let nearest = Infinity;
                for (let at = 0; at <= path.getTotalLength(); at += 2) {
                    const p = path.getPointAtLength(at).matrixTransform(matrix);
                    const dx = Math.max(box.left - p.x, 0, p.x - box.right);
                    const dy = Math.max(box.top - p.y, 0, p.y - box.bottom);
                    nearest = Math.min(nearest, Math.hypot(dx, dy) / canvas.zoom());
                }
                return nearest;
            });
            return { own: distances[index], onOthers: distances.filter((d, i) => i !== index && d === 0).length };
        }

        it("rests every toolbar near its line", async () => {
            const far = await eachSelected((toolbar, index) => {
                const { own } = measure(toolbar, index);
                return own > NEAR ? [`line ${index}: ${Math.round(own)} px`] : [];
            });

            expect(far).to.deep.equal([]);
        });

        it("rests no toolbar on another line", async () => {
            const onLines = await eachSelected((toolbar, index) => (measure(toolbar, index).onOthers ? [`line ${index}`] : []));

            expect(onLines).to.deep.equal([]);
        });

        it('rests no toolbar on a handle or "+"', async () => {
            const covering = await eachSelected((toolbar, index) => overlapsOf(canvas, toolbar).map((o) => `line ${index}: ${o}`));

            expect(covering).to.deep.equal([]);
        });
    });

    describe("a selected line that runs beside another in a branching automation", () => {
        it("rests its toolbar off the other line", async function () {
            this.timeout(20000);
            const at = { x: 0, y: 0 };
            const canvas = await renderCanvas({
                steps: [
                    ifStep("check", at),
                    switchStep("router", ["News", "Blog", "Events"], at),
                    step("signoff", ACTIONS.requestApproval, at),
                    delayStep("news", at),
                    delayStep("blog", at),
                    delayStep("events", at),
                    step("each", ACTIONS.forEach, at),
                    step("get", ACTIONS.getContent, at),
                    delayStep("body", at),
                    delayStep("done", at),
                    delayStep("found", at),
                    delayStep("missing", at),
                ],
                connections: [
                    connect("trigger", "check"),
                    connect("check", "router", "true"),
                    connect("check", "signoff", "false"),
                    connect("router", "news", "News"),
                    connect("router", "blog", "Blog"),
                    connect("router", "events", "Events"),
                    connect("signoff", "each", "approved"),
                    connect("signoff", "get", "rejected"),
                    connect("each", "body", "body"),
                    connect("each", "done", "done"),
                    connect("get", "found", "success"),
                    connect("get", "missing", "notFound"),
                ],
                width: 1400,
                height: 900,
            });
            await canvas.tidyUp();
            const onOthers: string[] = [];

            for (let index = 0; index < 12; index++) {
                const box = (await select(canvas, index)).getBoundingClientRect();
                for (let other = 0; other < 12; other++) {
                    const path = linePath(canvas, other) as SVGPathElement;
                    const matrix = path.getScreenCTM()!;
                    const band = 10 * canvas.zoom();
                    for (let length = 0; other !== index && length <= path.getTotalLength(); length += 2) {
                        const p = path.getPointAtLength(length).matrixTransform(matrix);
                        if (p.x > box.left - band && p.x < box.right + band && p.y > box.top - band && p.y < box.bottom + band) {
                            onOthers.push(`line ${index} on ${other}`);
                            break;
                        }
                    }
                }
                canvas.container.querySelector(".react-flow__pane")!.dispatchEvent(new MouseEvent("click", { bubbles: true }));
                await waitUntil(() => visibleToolbars(canvas).length === 0, "the line was not deselected");
            }

            expect(onOthers).to.deep.equal([]);
        });
    });

    describe("a line entered while another line's toolbar is open", () => {
        const realSetTimeout = window.setTimeout;
        const realClearTimeout = window.clearTimeout;
        let now: number;
        let timers: Map<number, { run: () => void; at: number }>;
        let canvas: Canvas;
        let first: HTMLElement;

        /** Moves the held clock on, running what falls due, and lets the canvas draw. */
        async function advance(ms: number) {
            now += ms;
            for (const [timer, { run, at }] of [...timers]) {
                if (at > now || !timers.delete(timer)) continue;
                run();
            }
            await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
        }

        const open = () => visibleToolbars(canvas);

        beforeEach(async () => {
            canvas = await twoSteps();
            await canvas.hoverEdge(1, { fraction: 0.5 });
            first = open()[0];
            now = 0;
            timers = new Map();
            let last = 0;
            window.setTimeout = ((run: () => void, ms = 0) => {
                timers.set(++last, { run, at: now + ms });
                return last;
            }) as typeof window.setTimeout;
            window.clearTimeout = ((timer: number) => timers.delete(timer)) as typeof window.clearTimeout;
            cross(canvas, 1, "mouseout");
        });

        afterEach(() => {
            window.setTimeout = realSetTimeout;
            window.clearTimeout = realClearTimeout;
        });

        it("keeps the open toolbar while the pointer only crosses it", async () => {
            cross(canvas, 0, "mouseover");
            await advance(100);
            cross(canvas, 0, "mouseout");
            await advance(100);

            expect(open()).to.deep.equal([first]);
        });

        it("takes over once the pointer stays on it", async () => {
            cross(canvas, 0, "mouseover");
            await advance(150);

            expect(open().map((toolbar) => toolbar === first)).to.deep.equal([false]);
        });

        it("opens its toolbar with the click that selects it", async () => {
            cross(canvas, 0, "mouseover");
            linePath(canvas, 0).dispatchEvent(new MouseEvent("click", { bubbles: true }));
            await advance(0);

            expect([canvas.edge(0).classList.contains("selected"), open().length, open()[0] === first]).to.deep.equal([true, 1, false]);
        });
    });

    describe("several selected lines", () => {
        const original = SVGPathElement.prototype.getTotalLength;
        const modifier = navigator.platform.startsWith("Mac") ? "Meta" : "Control";
        const key = (type: "keydown" | "keyup") =>
            document.dispatchEvent(new KeyboardEvent(type, { key: modifier, code: `${modifier}Left`, bubbles: true }));
        const frame = () => new Promise((resolve) => requestAnimationFrame(resolve));
        let canvas: Canvas;

        beforeEach(async () => {
            canvas = await twoSteps();
            await select(canvas, 0);
            key("keydown");
            await frame();
            linePath(canvas, 1).dispatchEvent(new MouseEvent("click", { bubbles: true }));
            await waitUntil(() => canvas.edge(1).classList.contains("selected"), "the second line was not selected");
            key("keyup");
        });

        afterEach(() => {
            SVGPathElement.prototype.getTotalLength = original;
        });

        it("show no toolbar", async () => {
            await waitUntil(() => visibleToolbars(canvas).length === 0, "a toolbar stayed open");
        });

        it("are not placed again when their steps move", async () => {
            let measured = 0;
            SVGPathElement.prototype.getTotalLength = function () {
                measured++;
                return original.call(this);
            };

            await canvas.tidyUp();

            expect(measured).to.equal(0);
        });
    });

    describe("dragging a step connected to a selected line", () => {
        let canvas: Canvas;
        let toolbar: HTMLElement;
        /** Times a line was measured, which placing a toolbar does and drawing one doesn't. */
        let measured: number;
        const original = SVGPathElement.prototype.getTotalLength;

        const mouse = (target: EventTarget, type: string, x: number, y: number) =>
            target.dispatchEvent(new MouseEvent(type, { bubbles: true, view: window, button: 0, clientX: x, clientY: y }));
        const frame = () => new Promise((resolve) => requestAnimationFrame(resolve));

        /** Drags step b down by 150 px without dropping it, and returns where the pointer is. */
        async function drag() {
            const box = canvas.screenRect("b");
            const x = box.x + box.width / 2;
            const y = box.y + 20;
            mouse(canvas.node("b"), "mousedown", x, y);
            for (let dy = 15; dy <= 150; dy += 15) {
                mouse(window, "mousemove", x, y + dy);
                await frame();
            }
            return { x, y: y + 150 };
        }

        const modifier = navigator.platform.startsWith("Mac") ? "Meta" : "Control";
        const key = (type: "keydown" | "keyup") =>
            document.dispatchEvent(new KeyboardEvent(type, { key: modifier, code: `${modifier}Left`, bubbles: true }));

        beforeEach(async () => {
            canvas = await twoSteps();
            // A step and its line selected together, as box selection leaves them: dragging an
            // unselected step would deselect the line.
            canvas.node("b").dispatchEvent(new MouseEvent("click", { bubbles: true }));
            await waitUntil(() => canvas.node("b").classList.contains("selected"), "the step was not selected");
            key("keydown");
            await frame();
            toolbar = await select(canvas, 1);
            key("keyup");
            measured = 0;
            SVGPathElement.prototype.getTotalLength = function () {
                measured++;
                return original.call(this);
            };
        });

        afterEach(() => {
            mouse(window, "mouseup", 0, 0);
            SVGPathElement.prototype.getTotalLength = original;
        });

        it("does not place the toolbar while the step moves", async () => {
            const before = toolbar.style.transform;

            await drag();

            const held = canvas.edge(1).classList.contains("selected") && toolbar.style.transform !== before;
            expect({ held, measured }).to.deep.equal({ held: true, measured: 0 });
        });

        it("places the toolbar again once the step is dropped", async () => {
            const { x, y } = await drag();

            mouse(window, "mouseup", x, y);

            await waitUntil(() => measured > 0, "the toolbar was not placed again");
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
