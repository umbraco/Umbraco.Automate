import { memo, useEffect, useMemo } from "react";
import { useStore, useUpdateNodeInternals } from "@xyflow/react";
import type { ActionNodeData } from "../types.js";
import { useLocalizeString } from "../localize-context.js";
import { buildOutcomeExits, parseConnectedExits } from "../utils/outcome-exits.js";
import NodeExitRows, { type NodeExitRow } from "./NodeExitRows.js";

interface ActionOutcomeExitsProps {
    nodeId: string;
    nodeData: ActionNodeData;
}

const NO_OUTCOMES: NonNullable<ActionNodeData["outcomes"]> = [];

/**
 * The end-edge exits of an action that declares outcomes. Reads which lines currently leave the
 * node straight from the React Flow store; the selector returns a string so the node only
 * re-renders when its own set of connected handles changes, not on every edge or viewport update.
 */
function ActionOutcomeExits({ nodeId, nodeData }: ActionOutcomeExitsProps) {
    const localize = useLocalizeString();
    const updateNodeInternals = useUpdateNodeInternals();

    const connectedKey = useStore((s) =>
        JSON.stringify(
            s.edges
                .filter((e) => e.source === nodeId)
                .map((e) => e.sourceHandle ?? "")
                .sort(),
        ),
    );

    const { exits, hasBothPathsConflict } = useMemo(
        () =>
            buildOutcomeExits(
                nodeData.outcomes ?? NO_OUTCOMES,
                nodeData.outcomesUnknown ?? false,
                parseConnectedExits(JSON.parse(connectedKey) as string[]),
            ),
        [nodeData.outcomes, nodeData.outcomesUnknown, connectedKey],
    );

    // Handles are added and removed as lines and outcomes change; tell React Flow to re-measure
    // them so existing edges re-attach to the right rows.
    const handleSignature = exits.map((e) => e.handleId).join("\u0000");
    useEffect(() => {
        updateNodeInternals(nodeId);
    }, [nodeId, handleSignature, updateNodeInternals]);

    const showAdd = !nodeData.runStatus;

    const rows = exits.map((exit): NodeExitRow => {
        const text =
            exit.kind === "missing"
                ? `${localize("#uaOutcomeExits_missing")}: ${exit.label}`
                : localize(exit.label);
        const label = exit.isDefault ? `${text} ${localize("#uaOutcomeExits_default")}` : text;
        return {
            handleId: exit.handleId,
            label,
            title: exit.tooltip ? localize(exit.tooltip) : label,
            missing: exit.kind === "missing",
            showAdd: showAdd && exit.kind === "declared",
        };
    });

    return (
        <>
            {hasBothPathsConflict && (
                <div className="ua-node__warning" role="alert">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>{localize("#uaOutcomeExits_bothPathsWarning")}</span>
                </div>
            )}
            <NodeExitRows nodeId={nodeId} rows={rows} />
        </>
    );
}

export default memo(ActionOutcomeExits);
