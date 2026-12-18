import { forwardRef, useCallback, useEffect, useImperativeHandle, useRef } from "react";
import {
    ReactFlow,
    Background,
    Controls,
    ControlButton,
    MiniMap,
    useNodesState,
    useEdgesState,
    addEdge,
    type OnConnect,
    type Viewport,
    type Node,
    type Edge,
    type ReactFlowInstance,
    type ColorMode,
    type Connection,
    type FitViewOptions,
} from "@xyflow/react";
import { LocalizeContext, type LocalizeString } from "./localize-context.js";
import { CanvasReadOnlyContext } from "./read-only-context.js";
import { CanvasDirectionContext } from "./direction-context.js";
import { nodeTypes } from "./nodes/node-types.js";
import AutomationEdge from "./edges/AutomationEdge.js";
import type { CanvasChangeDetail, AddNodeRequestDetail, ActionNodeData, CanvasDirection } from "./types.js";
import { ANY_RESULT_HANDLE, BODY_HANDLE, PARALLEL_ALIAS, toFlowNodes } from "./utils/model-to-flow.js";
import { toLogicalNodes } from "./utils/flow-to-model.js";
import { toFlowPosition, toLogicalPosition } from "./utils/logical-space.js";
import { layoutAutomation, type LayoutNodeSize } from "./utils/layout.js";
import { exitRowCentreY } from "./utils/placement.js";

// In right to left a node's position is its right (inline-start) edge, as it is its left edge in
// left to right, so a node keeps the same logical position in both.
const LTR_NODE_ORIGIN: [number, number] = [0, 0];
const RTL_NODE_ORIGIN: [number, number] = [1, 0];

const defaultLocalize: LocalizeString = (value) => value;

const edgeTypes = {
    automation: AutomationEdge,
};

const defaultEdgeOptions = {
    type: "automation",
    animated: true,
};

// The bottom padding keeps the MiniMap (150 px tall plus its 15 px margin) clear of the fitted nodes,
// in both directions: it sits in a bottom corner either way.
const FIT_VIEW_OPTIONS: FitViewOptions = { padding: { x: "15%", top: "15%", bottom: "180px" }, maxZoom: 0.85 };

/** What the host element can ask of a mounted canvas. */
export interface AutomationCanvasHandle {
    /** Arranges the nodes left to right (an ordinary unsaved change). Does nothing when read-only. */
    tidyUp: () => void;
}

/** A saved viewport remembers the direction it was saved in; a missing one predates right to left. */
type SavedViewport = Viewport & { direction?: CanvasDirection };

interface AutomationCanvasProps {
    /** Nodes at their saved (logical) positions; the canvas converts them for its direction. */
    nodes: Node[];
    edges: Edge[];
    viewport?: SavedViewport;
    colorMode?: ColorMode;
    readOnly?: boolean;
    /** Reading direction from the user's language; defaults to left-to-right. */
    direction?: CanvasDirection;
    /** Backoffice localization for node labels; defaults to showing text untranslated. */
    localize?: LocalizeString;
    onCanvasChange?: (detail: CanvasChangeDetail) => void;
    onAddNodeRequest?: (detail: AddNodeRequestDetail) => void;
    onDeleteRequest?: (nodes: Node[]) => Promise<boolean>;
}

const AutomationCanvas = forwardRef<AutomationCanvasHandle, AutomationCanvasProps>(function AutomationCanvas({
    nodes: externalNodes,
    edges: externalEdges,
    viewport,
    colorMode = "light",
    readOnly = false,
    direction = "ltr",
    localize,
    onCanvasChange,
    onAddNodeRequest,
    onDeleteRequest,
}, ref) {
    const [nodes, setNodes, onNodesChange] = useNodesState(toFlowNodes(externalNodes, direction));
    const [edges, setEdges, onEdgesChange] = useEdgesState(externalEdges);
    const rfInstance = useRef<ReactFlowInstance | null>(null);

    // Sync external prop changes into internal state.
    // This handles new nodes/edges added from outside React (e.g. modal picker).
    useEffect(() => {
        setNodes(toFlowNodes(externalNodes, direction));
    }, [externalNodes, direction, setNodes]);

    useEffect(() => {
        setEdges(externalEdges);
    }, [externalEdges, setEdges]);

    const emitChange = useCallback(
        (updatedNodes: Node[], updatedEdges: Edge[]) => {
            if (!onCanvasChange || !rfInstance.current) return;
            const vp = rfInstance.current.getViewport();
            onCanvasChange({
                nodes: toLogicalNodes(updatedNodes, direction),
                edges: updatedEdges,
                viewport: { ...vp, direction },
            });
        },
        [onCanvasChange, direction],
    );

    const handleNodesChange: typeof onNodesChange = useCallback(
        (changes) => {
            onNodesChange(changes);

            // Only emit for user-initiated changes (drag complete, remove).
            // Ignore React Flow internals like dimensions, select, and fitView positioning.
            const isUserChange = changes.some(
                (c) =>
                    c.type === "remove" ||
                    (c.type === "position" && c.dragging === false && c.position != null),
            );
            if (!isUserChange) return;

            queueMicrotask(() => {
                setNodes((currentNodes) => {
                    setEdges((currentEdges) => {
                        emitChange(currentNodes, currentEdges);
                        return currentEdges;
                    });
                    return currentNodes;
                });
            });
        },
        [onNodesChange, setNodes, setEdges, emitChange],
    );

    const handleEdgesChange: typeof onEdgesChange = useCallback(
        (changes) => {
            onEdgesChange(changes);

            const isUserChange = changes.some((c) => c.type === "remove");
            if (!isUserChange) return;

            queueMicrotask(() => {
                setEdges((currentEdges) => {
                    setNodes((currentNodes) => {
                        emitChange(currentNodes, currentEdges);
                        return currentNodes;
                    });
                    return currentEdges;
                });
            });
        },
        [onEdgesChange, setNodes, setEdges, emitChange],
    );

    // Keep refs to the latest edges/nodes so isValidConnection and onConnect can read them
    // without useStore (which requires being inside the ReactFlow provider).
    const edgesRef = useRef(edges);
    edgesRef.current = edges;
    const nodesRef = useRef(nodes);
    nodesRef.current = nodes;

    // Parallel's body handle fans out to many branches, so unlike every other handle it must
    // accept more than one outgoing edge — the branches it spawns, not a single replaceable path.
    const isParallelBranchHandle = useCallback(
        (sourceId: string | null | undefined, sourceHandle: string | null | undefined) => {
            if (sourceHandle !== BODY_HANDLE) return false;
            const sourceNode = nodesRef.current.find((n) => n.id === sourceId);
            return (sourceNode?.data as ActionNodeData | undefined)?.actionAlias === PARALLEL_ALIAS;
        },
        [],
    );

    // Returns a predicate for the edges a new connection replaces. Each source handle carries one
    // outgoing connection (an If/Switch/Approval outcome, a container's done handle, a plain step's
    // output), so drawing from an occupied handle moves that connection. Parallel's body handle is
    // the exception: it adds another branch alongside the existing ones. Incoming connections are
    // never replaced, so several branches can converge on one shared downstream step — the server
    // compiles these merges (WorkflowCompiler.TopologicalSort counts in-degree).
    const replacedBy = useCallback(
        (connection: Edge | Connection) => {
            if (isParallelBranchHandle(connection.source, connection.sourceHandle)) return () => false;
            return (e: Edge) =>
                e.source === connection.source && (e.sourceHandle ?? null) === (connection.sourceHandle ?? null);
        },
        [isParallelBranchHandle],
    );

    // Reject self-loops, exact duplicates of an existing connection, and anything that would close
    // a cycle. Merges (a step with several incoming connections) are allowed.
    const isValidConnection = useCallback(
        (connection: Edge | Connection) => {
            if (connection.source === connection.target) return false;

            // "Any result" only displays a legacy unnamed line; no new unnamed line may be drawn
            // from a step that declares outcomes. (Drawing from a named exit is how it's done.)
            if (connection.sourceHandle === ANY_RESULT_HANDLE) return false;

            const isDuplicate = edgesRef.current.some(
                (e) =>
                    e.source === connection.source &&
                    e.target === connection.target &&
                    (e.sourceHandle ?? null) === (connection.sourceHandle ?? null) &&
                    (e.targetHandle ?? null) === (connection.targetHandle ?? null),
            );
            if (isDuplicate) return false;

            // Walk every path forward from the target. If any reaches the source, the new
            // connection would close a cycle. Edges this connection replaces are left out, since
            // they will be gone once it is made.
            const isReplaced = replacedBy(connection);
            const successors = new Map<string, string[]>();
            for (const e of edgesRef.current) {
                if (isReplaced(e)) continue;
                const targets = successors.get(e.source);
                if (targets) targets.push(e.target);
                else successors.set(e.source, [e.target]);
            }

            const stack = [connection.target];
            const visited = new Set<string>();
            while (stack.length > 0) {
                const current = stack.pop()!;
                if (current === connection.source) return false;
                if (visited.has(current)) continue;
                visited.add(current);
                stack.push(...(successors.get(current) ?? []));
            }
            return true;
        },
        [replacedBy],
    );

    const onConnect: OnConnect = useCallback(
        (params) => {
            setEdges((eds) => {
                // Move the source handle's existing connection (see replacedBy). Other edges into
                // the target are kept, so branches can rejoin on a shared step.
                const isReplaced = replacedBy(params);
                const filtered = eds.filter((e) => !isReplaced(e));

                // Auto-label edges from named handles (If: true/false, Switch: case names)
                const label = params.sourceHandle ?? undefined;
                const updated = addEdge({ ...params, type: "automation", animated: true, label }, filtered);
                setNodes((currentNodes) => {
                    emitChange(currentNodes, updated);
                    return currentNodes;
                });
                return updated;
            });
        },
        [setEdges, setNodes, emitChange, replacedBy],
    );

    // Track the source of a connection drag for drop-to-add.
    const connectStartRef = useRef<{ nodeId: string; handleId: string | null } | null>(null);

    const onConnectStart = useCallback((_event: MouseEvent | TouchEvent, params: { nodeId: string | null; handleId: string | null }) => {
        connectStartRef.current = { nodeId: params.nodeId ?? "", handleId: params.handleId };
    }, []);

    const onConnectEnd = useCallback(
        (event: MouseEvent | TouchEvent) => {
            if (!onAddNodeRequest || !rfInstance.current || !connectStartRef.current) return;
            // Dropping a drag from "Any result" on the pane would add a step on a new unnamed line.
            if (connectStartRef.current.handleId === ANY_RESULT_HANDLE) {
                connectStartRef.current = null;
                return;
            }

            // If the drop landed on a handle, onConnect already handled it.
            const target = (event as MouseEvent).target as HTMLElement | null;
            if (target?.closest(".react-flow__handle")) return;

            const clientX = "changedTouches" in event ? event.changedTouches[0].clientX : (event as MouseEvent).clientX;
            const clientY = "changedTouches" in event ? event.changedTouches[0].clientY : (event as MouseEvent).clientY;

            const position = toLogicalPosition(
                rfInstance.current.screenToFlowPosition({ x: clientX, y: clientY }),
                direction,
            );
            const { nodeId, handleId } = connectStartRef.current;
            connectStartRef.current = null;

            onAddNodeRequest({
                position,
                connectFrom: { sourceStepId: nodeId, sourceHandle: handleId },
            });
        },
        [onAddNodeRequest, direction],
    );

    const onInit = useCallback((instance: ReactFlowInstance) => {
        rfInstance.current = instance;
    }, []);

    // Persist viewport changes (pan/zoom) — onMoveEnd fires after the user finishes
    // panning or zooming, so the saved viewport survives reload. React Flow passes a
    // null event for programmatic moves (e.g. the mount-time fitView), which must not
    // be treated as a user change or the workspace reports unsaved changes on load.
    const handleMoveEnd = useCallback(
        (event: MouseEvent | TouchEvent | null, vp: Viewport) => {
            if (!onCanvasChange || !event) return;
            setNodes((currentNodes) => {
                setEdges((currentEdges) => {
                    onCanvasChange({
                        nodes: toLogicalNodes(currentNodes, direction),
                        edges: currentEdges,
                        viewport: { ...vp, direction },
                    });
                    return currentEdges;
                });
                return currentNodes;
            });
        },
        [onCanvasChange, direction, setNodes, setEdges],
    );

    // Tidy up: measure every node and exit row, lay the automation out in logical space, set the
    // nodes, then fit the view. The change is emitted once the view has fitted (see the effect
    // below), so the saved viewport matches the tidied nodes.
    const pendingTidyEmit = useRef(false);

    const tidyUp = useCallback(() => {
        const instance = rfInstance.current;
        if (readOnly || !instance) return;

        const current = nodesRef.current;
        const sizes = new Map<string, LayoutNodeSize>();
        for (const node of current) {
            const internal = instance.getInternalNode(node.id);
            // An unmeasured node gets no entry, so the layout falls back to its default size.
            const { width, height } = internal?.measured ?? {};
            if (!internal || width === undefined || height === undefined) continue;
            // Handle bounds are relative to the node's top, in canvas units. The centre of an exit
            // row's handle is the centre of its row.
            const exitY: Record<string, number> = {};
            for (const handle of internal.internals.handleBounds?.source ?? []) {
                if (handle.id) exitY[handle.id] = exitRowCentreY(handle);
            }
            sizes.set(node.id, { width, height, exitY });
        }

        const positions = layoutAutomation(current, edgesRef.current, sizes);
        pendingTidyEmit.current = true;
        setNodes(
            current.map((node) => {
                const position = positions.get(node.id);
                return position ? { ...node, position: toFlowPosition(position, direction) } : node;
            }),
        );
    }, [readOnly, direction, setNodes]);

    useImperativeHandle(ref, () => ({ tidyUp }), [tidyUp]);

    // Runs after the tidied positions have reached React Flow's store.
    useEffect(() => {
        if (!pendingTidyEmit.current) return;
        pendingTidyEmit.current = false;
        const instance = rfInstance.current;
        if (!instance) return;
        void instance.fitView(FIT_VIEW_OPTIONS).then(() => emitChange(nodesRef.current, edgesRef.current));
    }, [nodes, emitChange]);

    const handleBeforeDelete = useCallback(
        async ({ nodes: nodesToDelete }: { nodes: Node[]; edges: Edge[] }) => {
            if (nodesToDelete.length === 0 || !onDeleteRequest) return true;
            return onDeleteRequest(nodesToDelete);
        },
        [onDeleteRequest],
    );

    const handlePaneClick = useCallback(
        (event: React.MouseEvent) => {
            if (!onAddNodeRequest || !rfInstance.current) return;
            if (event.detail !== 2) return;
            const bounds = (event.target as HTMLElement).closest(".react-flow")?.getBoundingClientRect();
            if (!bounds) return;
            const position = toLogicalPosition(
                rfInstance.current.screenToFlowPosition({ x: event.clientX, y: event.clientY }),
                direction,
            );
            onAddNodeRequest({ position });
        },
        [onAddNodeRequest, direction],
    );

    // Route placeholder-node clicks to the workflow view via a custom event so the user
    // doesn't have to hit the inner button precisely (and React Flow's wrapper doesn't
    // swallow the click during drag detection).
    const handleNodeClick = useCallback(
        (event: React.MouseEvent, node: Node) => {
            if (node.type !== "trigger-placeholder") return;
            const ev = new CustomEvent("ua:add-trigger-request", {
                bubbles: true,
                composed: true,
            });
            (event.target as HTMLElement).closest(".react-flow")?.dispatchEvent(ev);
        },
        [],
    );

    // A viewport saved in the other direction frames the wrong side of the flow, so fit the view.
    const restoredViewport = viewport && (viewport.direction ?? "ltr") === direction ? viewport : undefined;

    return (
        <CanvasDirectionContext.Provider value={direction}>
        <CanvasReadOnlyContext.Provider value={readOnly}>
        <LocalizeContext.Provider value={localize ?? defaultLocalize}>
        <ReactFlow
            className={direction === "rtl" ? "ua-canvas--rtl" : undefined}
            nodes={nodes}
            edges={edges}
            onNodesChange={readOnly ? undefined : handleNodesChange}
            onEdgesChange={readOnly ? undefined : handleEdgesChange}
            onConnect={readOnly ? undefined : onConnect}
            onConnectStart={readOnly ? undefined : onConnectStart}
            onConnectEnd={readOnly ? undefined : onConnectEnd}
            isValidConnection={readOnly ? undefined : isValidConnection}
            onBeforeDelete={readOnly ? undefined : handleBeforeDelete}
            onInit={onInit}
            onMoveEnd={handleMoveEnd}
            onPaneClick={readOnly ? undefined : handlePaneClick}
            onNodeClick={readOnly ? undefined : handleNodeClick}
            nodeTypes={nodeTypes}
            edgeTypes={edgeTypes}
            defaultEdgeOptions={defaultEdgeOptions}
            defaultViewport={restoredViewport}
            fitView={!restoredViewport}
            nodeOrigin={direction === "rtl" ? RTL_NODE_ORIGIN : LTR_NODE_ORIGIN}
            fitViewOptions={FIT_VIEW_OPTIONS}
            colorMode={colorMode}
            deleteKeyCode={readOnly ? null : ["Backspace", "Delete"]}
            nodesConnectable={!readOnly}
            nodesDraggable={!readOnly}
            elementsSelectable
            proOptions={{ hideAttribution: true }}
        >
            <Background />
            <Controls position={direction === "rtl" ? "bottom-right" : "bottom-left"}>
                {!readOnly && (
                    <ControlButton
                        data-action="tidy-up"
                        title={(localize ?? defaultLocalize)("#uaCanvas_tidyUp")}
                        aria-label={(localize ?? defaultLocalize)("#uaCanvas_tidyUp")}
                        onClick={tidyUp}
                    >
                        <uui-icon name="icon-wand"></uui-icon>
                    </ControlButton>
                )}
            </Controls>
            <MiniMap
                position={direction === "rtl" ? "bottom-left" : "bottom-right"}
                nodeColor={(node) => {
                    switch (node.type) {
                        case "trigger": return "#6366f1";
                        case "if": return "#f59e0b";
                        case "switch": return "#8b5cf6";
                        case "approval": return "#0ea5e9";
                        default: return "#3b82f6";
                    }
                }}
                zoomable
                pannable
            />
        </ReactFlow>
        </LocalizeContext.Provider>
        </CanvasReadOnlyContext.Provider>
        </CanvasDirectionContext.Provider>
    );
});

export default AutomationCanvas;
