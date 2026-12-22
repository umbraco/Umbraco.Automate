import { memo, useCallback, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore } from "react";
import {
    BaseEdge,
    EdgeLabelRenderer,
    getSmoothStepPath,
    useReactFlow,
    useStore,
    useStoreApi,
    type EdgeProps,
} from "@xyflow/react";
import type { CanvasDirection, EdgeFilterData } from "../types.js";
import { useCanvasDirection } from "../direction-context.js";
import { useCanvasReadOnly } from "../read-only-context.js";
import { DEFAULT_NODE_WIDTH } from "../utils/placement.js";
import { toLogicalPosition } from "../utils/logical-space.js";

// Grace period so the pointer can travel between the line and its toolbar without it hiding.
const TOOLBAR_HIDE_DELAY_MS = 300;
// While another line's toolbar is open, how long the pointer must stay on a line before it takes
// over: crossing the 20 px hit band at 200 px/s, on the way to that toolbar, takes about 100 ms.
const TAKEOVER_DELAY_MS = 150;

// One line owns the toolbar at a time, so two lines whose bands or toolbars overlap (branch rows
// 32px apart) can't both claim the pointer. A line the pointer only crosses doesn't take it over.
let activeEdgeId: string | undefined;
const activeListeners = new Set<() => void>();
function setActiveEdge(id: string | undefined) {
    if (activeEdgeId === id) return;
    activeEdgeId = id;
    activeListeners.forEach((l) => l());
}
function subscribeActiveEdge(listener: () => void) {
    activeListeners.add(listener);
    return () => {
        activeListeners.delete(listener);
    };
}
const getActiveEdge = () => activeEdgeId;

// The toolbar opens where the pointer meets the line, not at its midpoint, and never under the
// pointer: a click on the line must select it, not press a button. A selected line's toolbar stays
// on screen, so it rests beside the line too: where the hover put it, else placed from the midpoint.
// Either way it may not rest on a handle or a "+", which must stay clickable.
//
// Placement rule: try candidate boxes around the point of the line nearest the pointer, oriented by
// the segment the POINTER is on (above/below a horizontal run; along, then beside, a riser), and take
// the first one that does not contain the pointer (plus a margin), crosses no node (padded for its
// handles and "+" button) and no other line's hit band. If none is clear, take the one that overlaps
// least. All in flow space, so it holds in right to left, where flow x is negated.
const EDGE_INTERACTION_WIDTH = 20;
const HIT_HALF = EDGE_INTERACTION_WIDTH / 2;
const POINTER_CLEARANCE = HIT_HALF + 2;
const SAMPLE_STEP = 6;
const TANGENT_STEP = 4;
const FALLBACK_SIZE = { width: 86, height: 28 };
// A node's handles and "+" button stick out of its box: the "+" ends 28px past the inline-end edge.
const NODE_PAD_END = 30;
const NODE_PAD_START = 6;
const NODE_PAD_SIDE = 6;
// Cost of one sampled point of another line inside a candidate, against one px² of node overlap.
const OTHER_LINE_COST = 60;
// Outweighs any node overlap: a resting toolbar takes a handle or a "+" only if every spot does.
const KEEP_CLEAR_COST = 1_000_000;
// A resting toolbar would rather overlap a step than hide another line.
const RESTING_LINE_WEIGHT = 20;

type Rect = { left: number; top: number; right: number; bottom: number };
type Size = { width: number; height: number };

function centredRect(cx: number, cy: number, size: Size, grow = 0): Rect {
    return {
        left: cx - size.width / 2 - grow,
        right: cx + size.width / 2 + grow,
        top: cy - size.height / 2 - grow,
        bottom: cy + size.height / 2 + grow,
    };
}
function overlapArea(a: Rect, b: Rect) {
    const w = Math.min(a.right, b.right) - Math.max(a.left, b.left);
    const h = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top);
    return w > 0 && h > 0 ? w * h : 0;
}
function contains(rect: Rect, x: number, y: number) {
    return x > rect.left && x < rect.right && y > rect.top && y < rect.bottom;
}

function nodeObstacles(store: ReturnType<typeof useStoreApi>, direction: CanvasDirection): Rect[] {
    const obstacles: Rect[] = [];
    for (const node of store.getState().nodeLookup.values()) {
        if (node.hidden) continue;
        const width = node.measured.width ?? node.width ?? 0;
        const height = node.measured.height ?? node.height ?? 0;
        const { x, y } = node.internals.positionAbsolute;
        const rtl = direction === "rtl";
        obstacles.push({
            left: x - (rtl ? NODE_PAD_END : NODE_PAD_START),
            right: x + width + (rtl ? NODE_PAD_START : NODE_PAD_END),
            top: y - NODE_PAD_SIDE,
            bottom: y + height + NODE_PAD_SIDE,
        });
    }
    return obstacles;
}

// Points of the other lines near `region`, to test a candidate against their hit bands.
function otherLinePoints(own: SVGPathElement, region: Rect): { x: number; y: number }[] {
    const points: { x: number; y: number }[] = [];
    const paths = own.closest(".react-flow__viewport")?.querySelectorAll<SVGPathElement>("path.react-flow__edge-interaction");
    paths?.forEach((path) => {
        if (path === own) return;
        const box = path.getBBox();
        if (box.x > region.right || box.x + box.width < region.left || box.y > region.bottom || box.y + box.height < region.top) return;
        const total = path.getTotalLength();
        for (let at = 0; at <= total; at += SAMPLE_STEP) {
            const point = path.getPointAtLength(at);
            if (contains(region, point.x, point.y)) points.push(point);
        }
    });
    return points;
}

// The handles and "+" buttons as rendered, in flow space.
function handlesAndAddButtons(path: SVGPathElement): Rect[] {
    const matrix = path.getScreenCTM()?.inverse();
    const found = path.closest(".react-flow")?.querySelectorAll(".react-flow__handle, .ua-node__add-action");
    if (!matrix || !found) return [];
    return Array.from(found, (el) => {
        const box = el.getBoundingClientRect();
        const from = new DOMPoint(box.left, box.top).matrixTransform(matrix);
        const to = new DOMPoint(box.right, box.bottom).matrixTransform(matrix);
        return { left: from.x, top: from.y, right: to.x, bottom: to.y };
    });
}

/** `pointer` and the result are in flow space. `keepClear` is given for a resting toolbar. */
function placeToolbar(
    path: SVGPathElement,
    pointer: { x: number; y: number },
    size: Size,
    nodes: Rect[],
    sideSign: 1 | -1,
    keepClear?: Rect[],
) {
    const total = path.getTotalLength();
    let at = 0;
    let bestDistance = Infinity;
    for (let sample = 0; sample <= total + SAMPLE_STEP; sample += SAMPLE_STEP) {
        const clamped = Math.min(sample, total);
        const point = path.getPointAtLength(clamped);
        const distance = Math.hypot(point.x - pointer.x, point.y - pointer.y);
        if (distance < bestDistance) {
            at = clamped;
            bestDistance = distance;
        }
    }
    const anchor = path.getPointAtLength(at);
    const before = path.getPointAtLength(Math.max(at - TANGENT_STEP, 0));
    const after = path.getPointAtLength(Math.min(at + TANGENT_STEP, total));
    const horizontal = Math.abs(after.x - before.x) >= Math.abs(after.y - before.y);

    const { width: w, height: h } = size;
    // Offsets that clear the pointer's margin (1px spare), so the first candidate is never rejected for it.
    const away = POINTER_CLEARANCE + 1 + h / 2;
    const beside = POINTER_CLEARANCE + 1 + w / 2;
    const along = POINTER_CLEARANCE + 1 + (horizontal ? w : h) / 2;
    const centres: { x: number; y: number }[] = [];
    if (horizontal) {
        for (const dx of [0, -w / 2, w / 2, -w, w]) {
            centres.push({ x: anchor.x + dx, y: anchor.y - away }, { x: anchor.x + dx, y: anchor.y + away });
        }
        centres.push({ x: anchor.x + along, y: anchor.y }, { x: anchor.x - along, y: anchor.y });
    } else {
        for (const dy of [0, h, 2 * h]) {
            centres.push({ x: anchor.x, y: anchor.y + along + dy }, { x: anchor.x, y: anchor.y - along - dy });
        }
        for (const dy of [0, h, -h]) {
            centres.push({ x: anchor.x + sideSign * beside, y: anchor.y + dy }, { x: anchor.x - sideSign * beside, y: anchor.y + dy });
        }
    }

    const region: Rect = centredRect(anchor.x, anchor.y, { width: 6 * w, height: 6 * h });
    let others: { x: number; y: number }[] | undefined;
    let best: { x: number; y: number } | undefined;
    let bestCost = Infinity;
    for (const centre of centres) {
        if (contains(centredRect(centre.x, centre.y, size, POINTER_CLEARANCE), pointer.x, pointer.y)) continue;
        const box = centredRect(centre.x, centre.y, size);
        let cost = nodes.reduce((sum, node) => sum + overlapArea(box, node), 0);
        cost += KEEP_CLEAR_COST * (keepClear?.reduce((sum, rect) => sum + overlapArea(box, rect), 0) ?? 0);
        // A resting toolbar stays there, so it weighs the other lines even where it overlaps a step.
        const lineWeight = keepClear ? RESTING_LINE_WEIGHT : 1;
        if (cost === 0 || keepClear) {
            others ??= otherLinePoints(path, region);
            const band = centredRect(centre.x, centre.y, size, HIT_HALF);
            const crossed = others.filter((p) => contains(band, p.x, p.y)).length;
            cost += lineWeight * OTHER_LINE_COST * crossed;
        }
        if (cost === 0) return centre;
        if (cost < bestCost) {
            best = centre;
            bestCost = cost;
        }
    }
    return best;
}

function AutomationEdge({
    id,
    source,
    target,
    sourceHandleId,
    targetHandleId,
    sourceX,
    sourceY,
    targetX,
    targetY,
    sourcePosition,
    targetPosition,
    label,
    data,
    markerEnd,
    selected,
}: EdgeProps) {
    const [edgePath, labelX, labelY] = getSmoothStepPath({
        sourceX,
        sourceY,
        sourcePosition,
        targetX,
        targetY,
        targetPosition,
    });

    const { deleteElements } = useReactFlow();
    const direction = useCanvasDirection();
    const readOnly = useCanvasReadOnly();
    const store = useStoreApi();
    const toolbarRef = useRef<HTMLDivElement>(null);
    const lineRef = useRef<SVGGElement>(null);

    // The toolbar renders in EdgeLabelRenderer's portal, outside the edge's DOM, so CSS :hover on
    // the edge can't reach it; visibility is driven from state instead.
    const hideTimer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
    // A per-edge snapshot, so a change re-renders only the two edges whose state flips.
    const isActive = useSyncExternalStore(subscribeActiveEdge, () => activeEdgeId === id);
    // The chosen spot, as an offset from the midpoint so it follows a moving line, and the shape of
    // the line it was chosen for.
    const [anchor, setAnchor] = useState<{ dx: number; dy: number; path: string } | undefined>(undefined);
    const toolbarSize = () =>
        toolbarRef.current
            ? { width: toolbarRef.current.offsetWidth, height: toolbarRef.current.offsetHeight }
            : FALLBACK_SIZE;
    const linePath = () => lineRef.current?.querySelector<SVGPathElement>("path.react-flow__edge-interaction");
    const sideSign = direction === "rtl" ? -1 : 1;
    const anchorTo = (spot: { x: number; y: number } | undefined) =>
        setAnchor(spot && { dx: spot.x - labelX, dy: spot.y - labelY, path: edgePath });
    // Placing is too costly to repeat on every frame of a drag, or for every line of a large
    // selection: the offset holds until the drop, and only a line selected on its own gets one.
    const dragging = useStore((s) => !!(s.nodeLookup.get(source)?.dragging || s.nodeLookup.get(target)?.dragging));
    const oneOfMany = useStore((s) => !!selected && s.edges.some((edge) => edge.selected && edge.id !== id));
    const selectedAlone = !!selected && !oneOfMany;
    // A selected line with no spot for its present shape (keyboard or box selection, or it has moved).
    useLayoutEffect(() => {
        const path = linePath();
        if (selectedAlone && !dragging && anchor?.path !== edgePath && path) {
            const midpoint = { x: labelX, y: labelY };
            const nodes = nodeObstacles(store, direction);
            anchorTo(placeToolbar(path, midpoint, toolbarSize(), nodes, sideSign, handlesAndAddButtons(path)));
        }
    }, [selectedAlone, dragging, anchor, edgePath]);
    const engage = useCallback(() => {
        clearTimeout(hideTimer.current);
        setActiveEdge(id);
    }, [id]);
    const openAt = (clientX: number, clientY: number) => {
        // Only the first touch places the toolbar; coming back onto the line from it keeps it put.
        // A selected line's toolbar is already on screen, so it must not move away from a pointer
        // that meets the line on the way to it.
        const path = linePath();
        const matrix = path?.getScreenCTM();
        if (!selectedAlone && getActiveEdge() !== id && path && matrix) {
            const pointer = new DOMPoint(clientX, clientY).matrixTransform(matrix.inverse());
            anchorTo(placeToolbar(path, pointer, toolbarSize(), nodeObstacles(store, direction), sideSign));
        }
        engage();
    };
    // A line waiting to take over from another, and where the pointer last was on it.
    const takeover = useRef<{ timer: ReturnType<typeof setTimeout>; x: number; y: number } | undefined>(undefined);
    const cancelTakeover = () => {
        clearTimeout(takeover.current?.timer);
        takeover.current = undefined;
    };
    const takeOverNow = () => {
        const waiting = takeover.current;
        if (!waiting) return;
        cancelTakeover();
        openAt(waiting.x, waiting.y);
    };
    // The timer calls the latest render's version, not the one that started it.
    const takeOverRef = useRef(takeOverNow);
    takeOverRef.current = takeOverNow;
    const onLineEnter = (e: React.MouseEvent) => {
        const active = getActiveEdge();
        if (active === undefined || active === id) {
            openAt(e.clientX, e.clientY);
            return;
        }
        const timer = setTimeout(() => takeOverRef.current(), TAKEOVER_DELAY_MS);
        takeover.current = { timer, x: e.clientX, y: e.clientY };
    };
    const onLineMove = (e: React.MouseEvent) => {
        if (takeover.current) Object.assign(takeover.current, { x: e.clientX, y: e.clientY });
    };
    const onLineLeave = () => {
        cancelTakeover();
        release();
    };
    const release = () => {
        clearTimeout(hideTimer.current);
        hideTimer.current = setTimeout(() => {
            if (getActiveEdge() === id) setActiveEdge(undefined);
            // A selected line keeps its spot, unless that spot rests on a handle or a "+".
            const path = linePath();
            const toolbar =
                anchor && centredRect(labelX + anchor.dx, labelY + anchor.dy, toolbarSize());
            const covers = !!path && !!toolbar && handlesAndAddButtons(path).some((r) => overlapArea(toolbar, r) > 0);
            if (!selectedAlone || covers) setAnchor(undefined);
        }, TOOLBAR_HIDE_DELAY_MS);
    };
    useEffect(
        () => () => {
            clearTimeout(hideTimer.current);
            clearTimeout(takeover.current?.timer);
            if (getActiveEdge() === id) setActiveEdge(undefined);
        },
        [id],
    );
    // Several selected lines show none: resting unplaced, they would cover handles and "+" buttons.
    const showToolbar = selectedAlone || isActive;
    // A hidden toolbar rests on the midpoint.
    const offset = showToolbar ? anchor : undefined;
    const toolbarAt = { x: labelX + (offset?.dx ?? 0), y: labelY + (offset?.dy ?? 0) };

    const onDelete = () => {
        deleteElements({ edges: [{ id }] });
    };

    const edgeData = data as EdgeFilterData | undefined;
    const hasFilter = edgeData?.filter && edgeData.filter.groups.length > 0;

    const onFilterClick = useCallback(() => {
        const detail = {
            source,
            sourceHandle: sourceHandleId ?? null,
            target,
            targetHandle: targetHandleId ?? null,
            filter: edgeData?.filter ?? null,
        };
        document.dispatchEvent(new CustomEvent("ua:edge-filter-open", { detail }));
    }, [source, sourceHandleId, target, targetHandleId, edgeData?.filter]);

    const onInsertClick = useCallback(
        (e: React.MouseEvent) => {
            e.stopPropagation();
            // Fallback position only: the midpoint in logical space, centred as a default-width node.
            // A logical position is the node's start edge, hence the half-width shift.
            const mid = toLogicalPosition({ x: (sourceX + targetX) / 2, y: (sourceY + targetY) / 2 }, direction);
            const detail = {
                position: { x: mid.x - DEFAULT_NODE_WIDTH / 2, y: mid.y },
                insertBetween: {
                    sourceStepId: source,
                    sourceHandle: sourceHandleId ?? null,
                    targetStepId: target,
                    targetHandle: targetHandleId ?? null,
                },
            };
            const event = new CustomEvent("ua:add-node-request", {
                detail,
                bubbles: true,
                composed: true,
            });
            (e.currentTarget as HTMLElement).closest(".react-flow")?.dispatchEvent(event);
        },
        [source, target, sourceHandleId, targetHandleId, sourceX, sourceY, targetX, targetY, direction],
    );

    return (
        <>
            <g
                ref={lineRef}
                onMouseEnter={onLineEnter}
                onMouseMove={onLineMove}
                onMouseLeave={onLineLeave}
                // A click selects at once, so it opens this line's toolbar at once too.
                onClick={takeOverNow}
            >
                <BaseEdge id={id} path={edgePath} markerEnd={markerEnd} interactionWidth={EDGE_INTERACTION_WIDTH} />
            </g>
            {label && (
                // Rendered as a plain HTML label rather than an SVG <textPath> along the edge —
                // textPath follows the path's actual draw direction, so a path running right-to-left
                // or bottom-to-top (e.g. a container's body handle looping back to an earlier node)
                // renders the text upside down. A fixed-position label sidesteps that entirely.
                <EdgeLabelRenderer>
                    <div
                        className={`ua-edge__label${edgeData?.notTaken ? " ua-edge__label--not-taken" : ""}`}
                        style={{
                            position: "absolute",
                            transform: `translate(-50%, -50%) translate(${labelX}px, ${labelY}px)`,
                            pointerEvents: "none",
                        }}
                    >
                        {label}
                    </div>
                </EdgeLabelRenderer>
            )}
            {!readOnly && (
            <EdgeLabelRenderer>
                <div
                    ref={toolbarRef}
                    className={`ua-edge__actions ua-action-bar${showToolbar ? " ua-edge__actions--visible" : ""}`}
                    onMouseEnter={engage}
                    onMouseLeave={release}
                    onFocus={engage}
                    onBlur={release}
                    style={{
                        position: "absolute",
                        transform: `translate(-50%, -50%) translate(${toolbarAt.x}px, ${toolbarAt.y}px)`,
                        pointerEvents: showToolbar ? "all" : "none",
                    }}
                >
                    <button
                        className="ua-action-bar__btn"
                        onClick={onInsertClick}
                        title="Insert action"
                        type="button"
                    >
                        <uui-icon name="icon-add"></uui-icon>
                    </button>
                    <button
                        className={`ua-action-bar__btn${hasFilter ? " ua-action-bar__btn--active" : ""}`}
                        onClick={onFilterClick}
                        title={hasFilter ? "Edit filter" : "Add filter"}
                        type="button"
                    >
                        <uui-icon name="icon-filter"></uui-icon>
                    </button>
                    <button
                        className="ua-action-bar__btn ua-action-bar__btn--danger"
                        onClick={onDelete}
                        title="Delete connection"
                        type="button"
                    >
                        <uui-icon name="icon-trash"></uui-icon>
                    </button>
                </div>
            </EdgeLabelRenderer>
            )}
        </>
    );
}

export default memo(AutomationEdge);
