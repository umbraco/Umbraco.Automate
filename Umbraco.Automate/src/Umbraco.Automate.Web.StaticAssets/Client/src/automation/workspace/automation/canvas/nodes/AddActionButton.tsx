import { useCallback } from "react";
import { useReactFlow, type Node, type XYPosition } from "@xyflow/react";
import { useCanvasDirection } from "../direction-context.js";
import { useCanvasReadOnly } from "../read-only-context.js";
import { toLogicalRect } from "../utils/logical-space.js";
import {
    DEFAULT_NODE_HEIGHT,
    DEFAULT_NODE_WIDTH,
    NEW_NODE_GAP,
    NEW_NODE_HEIGHT,
    exitRowCentreY,
    findFreePosition,
    type Rect,
} from "../utils/placement.js";
import { COLUMN_GAP } from "../utils/layout.js";

interface AddActionButtonProps {
    nodeId: string;
    /** Identifier of the source handle this button is attached to (e.g. "true", "false", a switch case name). Null for nodes with a single output. */
    sourceHandle?: string | null;
}

export default function AddActionButton({ nodeId, sourceHandle }: AddActionButtonProps) {
    const { getNode, getNodes, getInternalNode } = useReactFlow();
    const direction = useCanvasDirection();
    const readOnly = useCanvasReadOnly();

    /** A node's rect in logical space: built from its position and measured size, never from absolute internals. */
    const logicalRect = useCallback(
        (node: Node): Rect =>
            toLogicalRect(
                {
                    x: node.position.x,
                    y: node.position.y,
                    width: node.measured?.width ?? node.width ?? DEFAULT_NODE_WIDTH,
                    height: node.measured?.height ?? node.height ?? DEFAULT_NODE_HEIGHT,
                },
                direction,
            ),
        [direction],
    );

    /**
     * Places the new node (in logical space, where x grows along the flow) to the end side of the
     * source, level with the exit row that was clicked, so each output of a multi-output node gets
     * its own spot. When that spot is taken it moves downward until the node no longer overlaps an
     * existing one.
     */
    const computeNewNodePosition = useCallback(
        (node: Node): XYPosition => {
            const source = logicalRect(node);
            const handle = getInternalNode(nodeId)?.internals.handleBounds?.source?.find(
                (h) => h.id != null && h.id === sourceHandle,
            );

            const size = { width: source.width, height: NEW_NODE_HEIGHT };
            const candidate: XYPosition = {
                x: source.x + source.width + COLUMN_GAP,
                // A named exit row centres the new node on the row; a single output stays level with the source.
                y: handle ? source.y + exitRowCentreY(handle) - size.height / 2 : source.y,
            };

            const obstacles = getNodes()
                .filter((n) => n.id !== nodeId)
                .map(logicalRect);

            return findFreePosition(candidate, size, { x: 0, y: size.height + NEW_NODE_GAP }, obstacles);
        },
        [nodeId, sourceHandle, getNodes, getInternalNode, logicalRect],
    );

    const onClick = useCallback(
        (e: React.MouseEvent) => {
            e.stopPropagation();
            const node = getNode(nodeId);
            if (!node) return;
            const event = new CustomEvent("ua:add-node-request", {
                bubbles: true,
                composed: true,
                detail: {
                    position: computeNewNodePosition(node),
                    autoPosition: true,
                    connectFrom: { sourceStepId: nodeId, sourceHandle: sourceHandle ?? null },
                },
            });
            (e.currentTarget as HTMLElement).closest(".react-flow")?.dispatchEvent(event);
        },
        [nodeId, sourceHandle, getNode, computeNewNodePosition],
    );

    if (readOnly) return null;

    return (
        <button
            type="button"
            className="ua-node__add-action"
            onClick={onClick}
            title={sourceHandle ? `Add action — ${sourceHandle}` : "Add action"}
        >
            <uui-icon name="icon-add"></uui-icon>
        </button>
    );
}
