import { memo, useCallback } from "react";
import {
    BaseEdge,
    EdgeLabelRenderer,
    getSmoothStepPath,
    useReactFlow,
    type EdgeProps,
} from "@xyflow/react";
import type { EdgeFilterData } from "../types.js";
import { useCanvasDirection } from "../direction-context.js";
import { toLogicalPosition } from "../utils/logical-space.js";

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
            // The view saves this as a step position, so it must be logical; a logical position is
            // the node's start edge, so centre a 200px-wide node on the midpoint there.
            const mid = toLogicalPosition({ x: (sourceX + targetX) / 2, y: (sourceY + targetY) / 2 }, direction);
            const detail = {
                position: { x: mid.x - 100, y: mid.y },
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
            <BaseEdge id={id} path={edgePath} markerEnd={markerEnd} interactionWidth={20} />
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
            <EdgeLabelRenderer>
                <div
                    className="ua-edge__actions ua-action-bar"
                    style={{
                        position: "absolute",
                        transform: `translate(-50%, -50%) translate(${labelX}px, ${labelY + (label ? 16 : 0)}px)`,
                        pointerEvents: "all",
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
        </>
    );
}

export default memo(AutomationEdge);
