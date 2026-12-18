import { Handle } from "@xyflow/react";
import { endSide, useCanvasDirection } from "../direction-context.js";
import AddActionButton from "./AddActionButton.js";

export interface NodeExitRow {
    /** Source handle id. Saved connections refer to it, so it never changes with the label. */
    handleId: string;
    /** Text shown on the row; already localized. */
    label: string;
    /** Hover text; defaults to the label. */
    title?: string;
    /** Marks an outcome the step no longer declares. */
    missing?: boolean;
    /** Whether the row gets a "+" (when the node is editable). */
    showAdd?: boolean;
}

interface NodeExitRowsProps {
    nodeId: string;
    rows: readonly NodeExitRow[];
}

/**
 * The exit rows of a multi-exit node (If, Approval, loops, Switch, actions with outcomes): one
 * row per exit, each with its label, its source handle on the node's end edge and its "+".
 * The row classes keep the `switch-case` names the acceptance helpers locate rows by.
 */
export default function NodeExitRows({ nodeId, rows }: NodeExitRowsProps) {
    const direction = useCanvasDirection();

    return (
        <div className="ua-node__switch-cases">
            {rows.map((row) => (
                <div
                    key={row.handleId}
                    className={row.missing ? "ua-node__switch-case ua-node__switch-case--missing" : "ua-node__switch-case"}
                >
                    <span className="ua-node__switch-case-label" title={row.title ?? row.label}>
                        {row.label}
                    </span>
                    <Handle type="source" position={endSide(direction)} id={row.handleId} />
                    {row.showAdd && <AddActionButton nodeId={nodeId} sourceHandle={row.handleId} />}
                </div>
            ))}
        </div>
    );
}
