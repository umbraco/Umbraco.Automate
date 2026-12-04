import { memo, useCallback } from "react";
import {
    BaseEdge,
    EdgeLabelRenderer,
    getSmoothStepPath,
    useReactFlow,
    type EdgeProps,
} from "@xyflow/react";
import type { EdgeFilterData } from "../types.js";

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

    const onDelete = () => {
        deleteElements({ edges: [{ id }] });
    };

    const edgeData = data as EdgeFilterData | undefined;
    const hasFilter = edgeData?.filter && edgeData.filter.groups.length > 0;
    const filterCount = hasFilter
        ? edgeData!.filter!.groups.reduce((total, group) => total + group.conditions.length, 0)
        : 0;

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
            const detail = {
                position: {
                    x: (sourceX + targetX) / 2 - 100,
                    y: (sourceY + targetY) / 2,
                },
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
        [source, target, sourceHandleId, targetHandleId, sourceX, sourceY, targetX, targetY],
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
                    // A filtered connection keeps its action bar visible so the filter is never hidden.
                    className={`ua-edge__actions ua-action-bar${hasFilter ? " ua-edge__actions--filtered" : ""}`}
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
                        title={hasFilter ? `Edit filter (${filterCount} ${filterCount === 1 ? "condition" : "conditions"})` : "Add filter"}
                        type="button"
                    >
                        <uui-icon name="icon-filter"></uui-icon>
                        {filterCount > 0 && <span className="ua-edge__filter-count">{filterCount}</span>}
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
