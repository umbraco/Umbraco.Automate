import type { Node, Edge } from "@xyflow/react";
import type {
    TriggerConfigurationModel,
    StepConfigurationModel,
    StepConnectionModel,
} from "../../../../../api/types.gen.js";
import type { CanvasDirection, CanvasState, TriggerNodeData, ActionNodeData } from "../types.js";
import { toLogicalPosition } from "./logical-space.js";
import { HORIZONTAL_LAYOUT } from "./layout-marker.js";
import { ANY_RESULT_HANDLE, TRIGGER_NODE_ID } from "./model-to-flow.js";

/** The inverse of `toFlowNodes`: React Flow positions back to the saved (logical) ones. */
export function toLogicalNodes(nodes: readonly Node[], direction: CanvasDirection): Node[] {
    if (direction === "ltr") return nodes as Node[];
    return nodes.map((node) => ({ ...node, position: toLogicalPosition(node.position, direction) }));
}

export function flowToTrigger(
    nodes: Node[],
    currentTrigger: TriggerConfigurationModel | null,
): TriggerConfigurationModel | null {
    const triggerNode = nodes.find((n) => n.id === TRIGGER_NODE_ID);
    if (!triggerNode) return null;
    if (!currentTrigger) return null;

    const data = triggerNode.data as TriggerNodeData;
    return {
        triggerAlias: data.triggerAlias,
        settings: data.settings,
    };
}

export function flowToSteps(
    nodes: Node[],
    existingSteps: StepConfigurationModel[],
): StepConfigurationModel[] {
    return nodes
        .filter((n) => n.id !== TRIGGER_NODE_ID)
        .map((node) => {
            const data = node.data as ActionNodeData;
            const existing = existingSteps.find((s) => s.id === node.id);
            return {
                id: node.id,
                actionAlias: data.actionAlias,
                name: data.label,
                alias: existing?.alias ?? null,
                connectionId: existing?.connectionId ?? null,
                connectionBinding: existing?.connectionBinding ?? null,
                settings: data.settings,
                inputMappings: existing?.inputMappings ?? {},
                position: { x: node.position.x, y: node.position.y },
                errorBehavior: existing?.errorBehavior ?? "Terminate",
                retryInterval: existing?.retryInterval ?? null,
                maxRetries: existing?.maxRetries ?? null,
            };
        });
}

const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";

export function flowToConnections(edges: Edge[]): StepConnectionModel[] {
    return edges.map((edge) => {
        const conn: StepConnectionModel & Record<string, unknown> = {
            sourceStepId: edge.source === TRIGGER_NODE_ID ? EMPTY_GUID : edge.source,
            // "Any result" is display-only: an unnamed line is saved with no handle and no outcome.
            sourceHandle: edge.sourceHandle === ANY_RESULT_HANDLE ? null : (edge.sourceHandle ?? null),
            targetStepId: edge.target,
            targetHandle: edge.targetHandle ?? null,
            outcome: edge.sourceHandle === ANY_RESULT_HANDLE ? null : ((edge.label as string) ?? null),
        };
        const filter = (edge.data as Record<string, unknown> | undefined)?.filter as StepConnectionModel["filter"];
        if (filter) {
            conn.filter = filter;
        }
        return conn;
    });
}

export function flowToCanvasState(
    nodes: Node[],
    viewport: { x: number; y: number; zoom: number; direction: CanvasDirection },
    fallbackTriggerPosition?: { x: number; y: number },
): CanvasState {
    const triggerNode = nodes.find((n) => n.id === TRIGGER_NODE_ID);
    return {
        layout: HORIZONTAL_LAYOUT,
        viewport,
        triggerPosition: triggerNode
            ? { x: triggerNode.position.x, y: triggerNode.position.y }
            : fallbackTriggerPosition,
    };
}
