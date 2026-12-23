import { memo, useCallback } from "react";
import { Handle, useReactFlow, type NodeProps } from "@xyflow/react";
import type { ActionNodeData } from "../types.js";
import { startSide, useCanvasDirection } from "../direction-context.js";
import { useLocalizeString } from "../localize-context.js";
import NodeExitRows from "./NodeExitRows.js";
import { APPROVED_OUTCOME, REJECTED_OUTCOME } from "../utils/model-to-flow.js";

/**
 * Request Approval node. Unlike a plain action it has two source handles, so the approved and
 * rejected paths can be wired to different steps without an If in between. The handle ids are the
 * outcome names the step body returns — see RequestApprovalAction.ApprovedOutcome / RejectedOutcome.
 */
function ApprovalNode({ data, id }: NodeProps) {
    const nodeData = data as ActionNodeData;
    const { deleteElements } = useReactFlow();
    const direction = useCanvasDirection();
    const localize = useLocalizeString();

    const dispatchSettingsOpen = useCallback(
        (target: HTMLElement) => {
            const event = new CustomEvent("ua:node-settings-open", {
                bubbles: true,
                composed: true,
                detail: { nodeId: id, nodeType: "action" },
            });
            target.closest(".react-flow")?.dispatchEvent(event);
        },
        [id],
    );

    const onSettingsClick = useCallback(
        (e: React.MouseEvent) => {
            e.stopPropagation();
            dispatchSettingsOpen(e.target as HTMLElement);
        },
        [dispatchSettingsOpen],
    );

    const onDoubleClick = useCallback(
        (e: React.MouseEvent) => {
            e.stopPropagation();
            dispatchSettingsOpen(e.currentTarget as HTMLElement);
        },
        [dispatchSettingsOpen],
    );

    const onDeleteClick = useCallback(
        (e: React.MouseEvent) => {
            e.stopPropagation();
            deleteElements({ nodes: [{ id }] });
        },
        [id, deleteElements],
    );

    return (
        <div className="ua-node ua-node--approval" onDoubleClick={onDoubleClick}>
            <Handle type="target" position={startSide(direction)} />
            <div className="ua-node__header">
                {nodeData.icon && (
                    <span className="ua-node__icon">
                        <uui-icon name={nodeData.icon}></uui-icon>
                    </span>
                )}
                <span className="ua-node__type">{nodeData.label}</span>
                {!nodeData.runStatus && (
                    <div className="ua-node__actions ua-action-bar">
                        <button
                            className="ua-action-bar__btn"
                            onClick={onSettingsClick}
                            title="Settings"
                            type="button"
                        >
                            <uui-icon name="icon-edit"></uui-icon>
                        </button>
                        <button
                            className="ua-action-bar__btn ua-action-bar__btn--danger"
                            onClick={onDeleteClick}
                            title="Delete"
                            type="button"
                        >
                            <uui-icon name="icon-trash"></uui-icon>
                        </button>
                    </div>
                )}
            </div>
            <div className="ua-node__body">
                {nodeData.stepAlias && (
                    <code className="ua-node__step-alias" title={`Step alias — id: ${id}`}>
                        {nodeData.stepAlias}
                    </code>
                )}
            </div>
            <NodeExitRows
                nodeId={id}
                rows={[
                    { handleId: APPROVED_OUTCOME, label: localize("#uaRun_exitApproved"), showAdd: !nodeData.runStatus },
                    { handleId: REJECTED_OUTCOME, label: localize("#uaRun_exitRejected"), showAdd: !nodeData.runStatus },
                ]}
            />
        </div>
    );
}

export default memo(ApprovalNode);
