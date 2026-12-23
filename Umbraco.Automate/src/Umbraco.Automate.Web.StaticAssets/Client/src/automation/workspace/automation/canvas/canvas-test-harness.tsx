/**
 * Test harness for the canvas component tests: renders the real `AutomationCanvas` (real nodes,
 * edges, Controls and MiniMap) in Chromium from a compact description of an automation, waits
 * until React Flow has measured it, and reads geometry back from the DOM the way the acceptance
 * tests do. Not a test file itself, so Web Test Runner doesn't pick it up.
 */
import { createRef } from "react";
import { createRoot, type Root } from "react-dom/client";
import { oneEvent, waitUntil } from "@open-wc/testing";
import "@umbraco-cms/backoffice/external/uui";
import type { Node } from "@xyflow/react";
import type { StepConfigurationModel, StepConnectionModel } from "../../../../api/types.gen.js";
import en from "../../../../lang/en.js";
import AutomationCanvas, { type AutomationCanvasHandle } from "./AutomationCanvas.js";
import type { CanvasChangeDetail, CanvasDirection, CanvasState, CatalogueLookupEntry } from "./types.js";
import {
    TRIGGER_NODE_ID,
    getOutcomeDeclaringNodeIds,
    modelToEdges,
    modelToNodes,
} from "./utils/model-to-flow.js";
import type { Point } from "./utils/placement.js";
import { ACTIONS, EMPTY_GUID, connect, delayStep, ifStep, insertBetween, step, switchStep } from "./canvas-test-model.js";

export { ACTIONS, connect, delayStep, ifStep, insertBetween, step, switchStep };


/**
 * The catalogue entries the canvas draws steps from. Each carries an icon and a name, as the real
 * catalogue does, so a node renders at about the height it has in the backoffice; Get content also
 * declares its static outcomes.
 */
const CATALOGUE: Map<string, CatalogueLookupEntry> = new Map([
    [ACTIONS.delay, { name: "Delay", icon: "icon-timer" }],
    [ACTIONS.if, { name: "If", icon: "icon-split" }],
    [ACTIONS.switch, { name: "Switch", icon: "icon-split" }],
    [ACTIONS.requestApproval, { name: "Request approval", icon: "icon-check" }],
    [ACTIONS.forEach, { name: "For each", icon: "icon-sync" }],
    [ACTIONS.parallel, { name: "Parallel", icon: "icon-split" }],
    [
        ACTIONS.getContent,
        {
            name: "Get content",
            icon: "icon-document",
            outcomes: [
                { key: "success", label: "Success", isDefault: true },
                { key: "notFound", label: "Not found", isDefault: false },
            ],
        },
    ],
    ["umbracoAutomate.manual", { name: "Manual", icon: "icon-play" }],
]);

/** Resolves a `#section_key` the way the backoffice would, from the shipped English strings. */
function localize(value: string): string {
    if (!value.startsWith("#")) return value;
    const [section, key] = value.slice(1).split("_");
    const term = (en as Record<string, Record<string, unknown>>)[section]?.[key];
    return typeof term === "string" ? term : value;
}

export interface RenderOptions {
    steps: StepConfigurationModel[];
    connections: StepConnectionModel[];
    direction?: CanvasDirection;
    canvasState?: CanvasState;
    viewport?: CanvasState["viewport"];
    width?: number;
    height?: number;
}

export interface FlowRect {
    x: number;
    y: number;
    width: number;
    height: number;
}

export type Side = "left" | "right" | "top" | "bottom";

export interface RenderedCanvas {
    container: HTMLElement;
    /** The `.react-flow` element. */
    flow: HTMLElement;
    /** Changes the canvas reported, in order (a tidy reports one once the view has fitted). */
    changes: CanvasChangeDetail[];
    /** Presses the Tidy up control and waits until the layout and the fit have settled. */
    tidyUp: () => Promise<void>;
    node: (id: string) => HTMLElement;
    /** Every node's top-left corner and size in unzoomed canvas units, by id (trigger included). */
    flowRects: () => Record<string, FlowRect>;
    /** A node's box on screen. */
    screenRect: (id: string) => DOMRect;
    zoom: () => number;
    handleSides: (nodeId: string, type: "source" | "target" | "any", handleId?: string) => Side[];
    allHandleSides: () => Side[];
    exitRowLabels: (nodeId: string) => string[];
    /** Vertical centre, in canvas units, of the exit row the handle belongs to. */
    exitRowFlowY: (nodeId: string, handleId: string) => number;
    corner: (selector: string) => string;
    overlappingNodes: () => string[];
    sameColumnPairsCloserThan: (px: number) => string[];
    nodesUnderMiniMap: () => string[];
    nodesOutsideView: () => string[];
    /** Clicks a "+" and returns the logical position the canvas asks for. `handleId` picks an exit row. */
    clickAdd: (nodeId: string, handleId?: string) => Promise<Point>;
    edge: (index: number) => SVGGElement;
    /** Hovers a spot on a line, as the pointer arriving there would, and reports where its toolbar opened. */
    hoverEdge: (index: number, where: EdgeSpot) => Promise<HoveredEdge>;
}

/** A spot on a line: a fraction of the way along it, flow px from either end, or its longest vertical run (a riser). */
export type EdgeSpot = { fraction: number } | { fromStart: number } | { fromEnd: number } | { riser: true };

export interface HoveredEdge {
    /** The pointer, in page coordinates. */
    point: Point;
    /** Whether the toolbar's box holds the pointer, or the line's hit band around it. */
    pointerInsideToolbar: boolean;
    /** The steps, handles and "+" buttons the toolbar overlaps. */
    overlaps: string[];
    /** What a click at the pointer would reach. */
    elementAtPointer: Element | null;
}

/**
 * The test runner has neither the backoffice's fonts nor its icon set, so a Delay step renders about
 * 98 px tall here. In the backoffice it is 114 px (the height `NEW_NODE_HEIGHT` was measured at), so
 * the plain action nodes are padded to that, to keep the geometry the placement code was built on.
 */
const NODE_HEIGHT_IN_BACKOFFICE = 114;

const mounted: { container: HTMLElement; root: Root }[] = [];

/** Unmounts every canvas rendered since the last call. Call from `afterEach`. */
export function unmountCanvases() {
    for (const { container, root } of mounted.splice(0)) {
        root.unmount();
        container.remove();
    }
}

/**
 * A step's id as the backoffice has it, a GUID, so the node's ID chip wraps and the node is about
 * as tall as it is there. Tests name steps by alias; the harness maps both ways.
 */
function guidFor(alias: string): string {
    let hash = 0;
    for (const char of alias) hash = (hash * 31 + char.charCodeAt(0)) >>> 0;
    const hex = (hash.toString(16).padStart(8, "0") + "0123456789abcdef").slice(0, 12);
    return `5a1d0c4e-0000-4000-8000-${hex}`;
}

const nextFrame = () => new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));

/** Resolves once `read()` has returned the same value for `frames` animation frames in a row. */
export async function settled(read: () => string, frames = 12) {
    let last = "";
    let same = 0;
    while (same < frames) {
        await nextFrame();
        const now = read();
        same = now === last ? same + 1 : 0;
        last = now;
    }
}

export async function renderCanvas(options: RenderOptions): Promise<RenderedCanvas> {
    const { steps, connections, direction = "ltr", viewport, width = 1200, height = 680 } = options;
    const container = document.createElement("div");
    // Fixed at the page's top-left, so a point on the canvas can be hit-tested with elementFromPoint.
    container.style.cssText = `position: fixed; top: 0; left: 0; z-index: 10; background: white; width: ${width}px; height: ${height}px;`;
    document.body.appendChild(container);
    if (!document.getElementById("canvas-test-calibration")) {
        const calibration = document.createElement("style");
        calibration.id = "canvas-test-calibration";
        calibration.textContent = `.ua-node--action { min-height: ${NODE_HEIGHT_IN_BACKOFFICE}px; box-sizing: border-box; }`;
        document.head.appendChild(calibration);
    }
    const root = createRoot(container);
    mounted.push({ container, root });

    const toId = (alias: string) => (alias === TRIGGER_NODE_ID || alias === EMPTY_GUID ? alias : guidFor(alias));
    const aliasOf = new Map(steps.map((x) => [guidFor(x.id), x.id]));
    const idSteps = steps.map((x) => ({ ...x, id: toId(x.id) }));
    const idConnections = connections.map((c) => ({
        ...c,
        sourceStepId: toId(c.sourceStepId),
        targetStepId: toId(c.targetStepId),
    }));

    const canvasState: CanvasState = options.canvasState ?? { layout: "horizontal", viewport: { x: 0, y: 0, zoom: 1 } };
    const nodes: Node[] = modelToNodes({ triggerAlias: "umbracoAutomate.manual", settings: {} }, idSteps, canvasState, CATALOGUE);
    const edges = modelToEdges(idConnections, getOutcomeDeclaringNodeIds(nodes));
    const changes: CanvasChangeDetail[] = [];
    const handle = createRef<AutomationCanvasHandle>();

    root.render(
        <AutomationCanvas
            ref={handle}
            nodes={nodes}
            edges={edges}
            direction={direction}
            viewport={viewport ? { ...viewport, direction: viewport.direction } : undefined}
            localize={localize}
            onCanvasChange={(detail) => changes.push(detail)}
        />,
    );

    const flow = () => container.querySelector<HTMLElement>(".react-flow")!;
    const nodeEls = () => Array.from(container.querySelectorAll<HTMLElement>(".react-flow__node"));
    const ready = () =>
        nodeEls().length === nodes.length &&
        nodeEls().every((n) => n.offsetWidth > 0 && n.offsetHeight > 0) &&
        container.querySelectorAll(".react-flow__edge").length === edges.length &&
        nodeEls().every((n) => n.querySelectorAll(".react-flow__handle").length > 0);
    await waitUntil(ready, "the canvas was not measured");
    const viewportTransform = () =>
        getComputedStyle(container.querySelector(".react-flow__viewport")!).transform;
    await settled(viewportTransform);

    const nameOf = (id: string) => aliasOf.get(id) ?? id;
    const node = (alias: string) => container.querySelector<HTMLElement>(`.react-flow__node[data-id="${toId(alias)}"]`)!;
    const zoom = () => new DOMMatrixReadOnly(viewportTransform()).a;
    const flowRects = () =>
        Object.fromEntries(
            nodeEls().map((n) => {
                const matrix = new DOMMatrixReadOnly(getComputedStyle(n).transform);
                return [nameOf(n.dataset.id!), { x: matrix.m41, y: matrix.m42, width: n.offsetWidth, height: n.offsetHeight }];
            }),
        ) as Record<string, FlowRect>;

    const sidesOf = (els: HTMLElement[], type: "source" | "target" | "any", handleId?: string, byRow = false) => {
        const found: { side: Side; y: number }[] = [];
        for (const el of els) {
            const nodeBox = el.getBoundingClientRect();
            const selector = `.react-flow__handle${type === "any" ? "" : `.${type}`}${handleId ? `[data-handleid="${handleId}"]` : ""}`;
            for (const h of Array.from(el.querySelectorAll(selector))) {
                const box = h.getBoundingClientRect();
                if (box.width === 0 || box.height === 0) throw new Error("A handle has a zero-size box.");
                const cx = box.left + box.width / 2;
                const cy = box.top + box.height / 2;
                const distances: [number, Side][] = [
                    [Math.abs(cx - nodeBox.left), "left"],
                    [Math.abs(cx - nodeBox.right), "right"],
                    [Math.abs(cy - nodeBox.top), "top"],
                    [Math.abs(cy - nodeBox.bottom), "bottom"],
                ];
                distances.sort((a, b) => a[0] - b[0]);
                found.push({ side: distances[0][1], y: cy });
            }
        }
        if (byRow) found.sort((a, b) => a.y - b.y);
        return found.map((f) => f.side);
    };

    const waitForFit = async (before: number) => {
        await waitUntil(() => changes.length > before, "Tidy up did not report a change");
        await settled(viewportTransform);
    };

    return {
        container,
        flow: flow(),
        changes,
        async tidyUp() {
            const before = changes.length;
            container.querySelector<HTMLButtonElement>('[data-action="tidy-up"]')!.click();
            await waitForFit(before);
        },
        node,
        flowRects,
        screenRect: (id) => node(id).getBoundingClientRect(),
        zoom,
        handleSides: (nodeId, type, handleId) => sidesOf([node(nodeId)], type, handleId, true),
        allHandleSides: () => sidesOf(nodeEls(), "any"),
        exitRowLabels: (nodeId) =>
            Array.from(node(nodeId).querySelectorAll<HTMLElement>(".ua-node__switch-case"))
                .map((row) => ({
                    y: row.getBoundingClientRect().top,
                    text: row.querySelector(".ua-node__switch-case-label")?.textContent?.trim() ?? "",
                }))
                .sort((a, b) => a.y - b.y)
                .map((row) => row.text),
        exitRowFlowY(nodeId, handleId) {
            const el = node(nodeId);
            const handleEl = el.querySelector(`.react-flow__handle.source[data-handleid="${handleId}"]`);
            if (!handleEl) throw new Error(`Step ${nodeId} has no exit "${handleId}".`);
            const box = (handleEl.closest(".ua-node__switch-case") ?? handleEl).getBoundingClientRect();
            const offset = box.top + box.height / 2 - el.getBoundingClientRect().top;
            return flowRects()[nodeId].y + offset / zoom();
        },
        corner(selector) {
            const pane = flow().getBoundingClientRect();
            const box = flow().querySelector(selector)!.getBoundingClientRect();
            const vertical = box.y + box.height / 2 < pane.y + pane.height / 2 ? "top" : "bottom";
            const horizontal = box.x + box.width / 2 < pane.x + pane.width / 2 ? "left" : "right";
            return `${vertical}-${horizontal}`;
        },
        overlappingNodes() {
            const rects = Object.entries(flowRects());
            const pairs: string[] = [];
            for (let i = 0; i < rects.length; i++) {
                for (let j = i + 1; j < rects.length; j++) {
                    const [ia, a] = rects[i];
                    const [ib, b] = rects[j];
                    const apart = a.x + a.width <= b.x || b.x + b.width <= a.x || a.y + a.height <= b.y || b.y + b.height <= a.y;
                    if (!apart) pairs.push(`${ia}|${ib}`);
                }
            }
            return pairs;
        },
        sameColumnPairsCloserThan(px) {
            const rects = Object.entries(flowRects());
            const pairs: string[] = [];
            for (let i = 0; i < rects.length; i++) {
                for (let j = i + 1; j < rects.length; j++) {
                    const [ia, a] = rects[i];
                    const [ib, b] = rects[j];
                    if (Math.abs(a.x - b.x) > 1) continue;
                    const [upperId, upper, lower] = a.y <= b.y ? [ia, a, b] : [ib, b, a];
                    const lowerId = upperId === ia ? ib : ia;
                    if (lower.y - (upper.y + upper.height) < px) pairs.push(`${upperId}|${lowerId}`);
                }
            }
            return pairs;
        },
        nodesUnderMiniMap() {
            const map = flow().querySelector(".react-flow__minimap")!.getBoundingClientRect();
            return nodeEls()
                .filter((n) => {
                    const box = n.getBoundingClientRect();
                    return box.left < map.right && box.right > map.left && box.top < map.bottom && box.bottom > map.top;
                })
                .map((n) => nameOf(n.dataset.id!));
        },
        nodesOutsideView() {
            const view = flow().getBoundingClientRect();
            const slack = 1;
            return nodeEls()
                .filter((n) => {
                    const box = n.getBoundingClientRect();
                    return (
                        box.left < view.left - slack ||
                        box.top < view.top - slack ||
                        box.right > view.right + slack ||
                        box.bottom > view.bottom + slack
                    );
                })
                .map((n) => nameOf(n.dataset.id!));
        },
        async clickAdd(nodeId, handleId) {
            const el = node(nodeId);
            const scope = handleId
                ? Array.from(el.querySelectorAll<HTMLElement>(".ua-node__switch-case")).find((row) =>
                      row.querySelector(`.react-flow__handle[data-handleid="${handleId}"]`),
                  )
                : el;
            const button = scope?.querySelector<HTMLButtonElement>(".ua-node__add-action");
            if (!button) throw new Error(`No "+" on ${nodeId}${handleId ? ` (${handleId})` : ""}.`);
            const requested = oneEvent(flow(), "ua:add-node-request");
            button.click();
            return (((await requested) as CustomEvent).detail as { position: Point }).position;
        },
        edge: (index) => container.querySelector<SVGGElement>(`.react-flow__edge[data-id="edge-${index}"]`)!,
        async hoverEdge(index, where) {
            const path = container.querySelector<SVGPathElement>(
                `.react-flow__edge[data-id="edge-${index}"] path.react-flow__edge-interaction`,
            )!;
            const point = pointOnPath(path, where);
            path.dispatchEvent(
                new MouseEvent("mouseover", { bubbles: true, clientX: point.x, clientY: point.y, relatedTarget: document.body }),
            );
            await waitUntil(() => container.querySelectorAll(".ua-edge__actions--visible").length === 1, "no toolbar opened");
            const toolbar = container.querySelector<HTMLElement>(".ua-edge__actions--visible")!;
            // Wait until the toolbar has stopped moving, so the box is where it will stay.
            await settled(() => {
                const r = toolbar.getBoundingClientRect();
                return `${r.x},${r.y}`;
            }, 18);
            const box = toolbar.getBoundingClientRect();
            // The line's hit band is 20 flow px wide, so 10 flow px either side of the pointer.
            const band = 10 * path.getScreenCTM()!.a;
            const overlaps = Array.from(container.querySelectorAll(".react-flow__node, .react-flow__handle, .ua-node__add-action"))
                .map((el) => ({ name: el.className.toString().split(" ")[0], r: el.getBoundingClientRect() }))
                .filter(({ r }) => r.width > 0 && r.left < box.right && box.left < r.right && r.top < box.bottom && box.top < r.bottom)
                .map(({ name }) => name);
            return {
                point,
                overlaps,
                pointerInsideToolbar:
                    point.x > box.x - band && point.x < box.right + band && point.y > box.y - band && point.y < box.bottom + band,
                elementAtPointer: document.elementFromPoint(point.x, point.y),
            };
        },
    };
}

/** A point on a line, in page coordinates. */
function pointOnPath(path: SVGPathElement, spot: EdgeSpot): Point {
    const total = path.getTotalLength();
    let at = total / 2;
    if ("fraction" in spot) at = total * spot.fraction;
    else if ("fromStart" in spot) at = spot.fromStart;
    else if ("fromEnd" in spot) at = total - spot.fromEnd;
    else {
        let runStart = 0;
        let best = { length: 0, mid: total / 2 };
        for (let length = 1; length <= total + 1; length++) {
            const here = path.getPointAtLength(Math.min(length, total));
            const was = path.getPointAtLength(length - 1);
            if (Math.abs(here.x - was.x) > 0.5 || length > total) {
                if (length - 1 - runStart > best.length) best = { length: length - 1 - runStart, mid: (length - 1 + runStart) / 2 };
                runStart = length;
            }
        }
        at = best.mid;
    }
    const onPath = path.getPointAtLength(at);
    const matrix = path.getScreenCTM()!;
    return {
        x: matrix.a * onPath.x + matrix.c * onPath.y + matrix.e,
        y: matrix.b * onPath.x + matrix.d * onPath.y + matrix.f,
    };
}

export { TRIGGER_NODE_ID };
