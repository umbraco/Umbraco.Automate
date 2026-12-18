import { memo, useCallback, useEffect, useRef, useState, useSyncExternalStore } from "react";
import {
    BaseEdge,
    EdgeLabelRenderer,
    getSmoothStepPath,
    useReactFlow,
    type EdgeProps,
} from "@xyflow/react";
import type { EdgeFilterData } from "../types.js";
import { useCanvasDirection } from "../direction-context.js";
import { useCanvasReadOnly } from "../read-only-context.js";
import { DEFAULT_NODE_WIDTH } from "../utils/placement.js";
import { toLogicalPosition } from "../utils/logical-space.js";

// Grace period so the pointer can travel between the line and its toolbar without it hiding.
const TOOLBAR_HIDE_DELAY_MS = 300;

// One line owns the toolbar at a time: a line the pointer enters takes it over at once, so two
// lines whose bands or toolbars overlap (branch rows 32px apart) can't both claim the pointer.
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

// The toolbar opens where the pointer meets the line, not at its midpoint: a midpoint can sit under
// a node or among other lines' toolbars, out of reach of a pointer that found the line elsewhere.
// It keeps clear of both ends (half the toolbar's ~86px width, a handle's radius and a margin, along
// the path) so it never covers the handle a connection drag starts from; a line too short for that
// falls back to its midpoint.
const ANCHOR_SAMPLE_STEP = 6;
const ANCHOR_END_CLEARANCE = 43 + 5 + 4;
function nearestPointOnPath(path: SVGPathElement, clientX: number, clientY: number) {
    const matrix = path.getScreenCTM();
    if (!matrix) return undefined;
    const target = new DOMPoint(clientX, clientY).matrixTransform(matrix.inverse());
    const total = path.getTotalLength();
    let bestAt = 0;
    let bestDistance = Infinity;
    for (let at = 0; at <= total + ANCHOR_SAMPLE_STEP; at += ANCHOR_SAMPLE_STEP) {
        const clamped = Math.min(at, total);
        const point = path.getPointAtLength(clamped);
        const distance = Math.hypot(point.x - target.x, point.y - target.y);
        if (distance < bestDistance) {
            bestAt = clamped;
            bestDistance = distance;
        }
    }
    const anchorAt =
        total < ANCHOR_END_CLEARANCE * 2
            ? total / 2
            : Math.min(Math.max(bestAt, ANCHOR_END_CLEARANCE), total - ANCHOR_END_CLEARANCE);
    const anchor = path.getPointAtLength(anchorAt);
    return { x: anchor.x, y: anchor.y };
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

    // The toolbar renders in EdgeLabelRenderer's portal, outside the edge's DOM, so CSS :hover on
    // the edge can't reach it; visibility is driven from state instead.
    const hideTimer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
    // A per-edge snapshot, so a change re-renders only the two edges whose state flips.
    const isActive = useSyncExternalStore(subscribeActiveEdge, () => activeEdgeId === id);
    const [anchor, setAnchor] = useState<{ x: number; y: number } | undefined>(undefined);
    const engage = useCallback(() => {
        clearTimeout(hideTimer.current);
        setActiveEdge(id);
    }, [id]);
    const engageFromLine = useCallback(
        (e: React.MouseEvent<SVGGElement>) => {
            // Only the first touch places the toolbar; coming back onto the line from it keeps it put.
            if (getActiveEdge() !== id) {
                const path = e.currentTarget.querySelector<SVGPathElement>("path.react-flow__edge-interaction");
                setAnchor(path ? nearestPointOnPath(path, e.clientX, e.clientY) : undefined);
            }
            engage();
        },
        [id, engage],
    );
    const release = useCallback(() => {
        clearTimeout(hideTimer.current);
        hideTimer.current = setTimeout(() => {
            if (getActiveEdge() === id) setActiveEdge(undefined);
            setAnchor(undefined);
        }, TOOLBAR_HIDE_DELAY_MS);
    }, [id]);
    useEffect(
        () => () => {
            clearTimeout(hideTimer.current);
            if (getActiveEdge() === id) setActiveEdge(undefined);
        },
        [id],
    );
    const showToolbar = !!selected || isActive;
    const toolbarAt = anchor && isActive ? anchor : { x: labelX, y: labelY };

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
            <g onMouseEnter={engageFromLine} onMouseLeave={release}>
                <BaseEdge id={id} path={edgePath} markerEnd={markerEnd} interactionWidth={20} />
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
