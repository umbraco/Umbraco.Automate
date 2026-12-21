import { expect, oneEvent, waitUntil } from "@open-wc/testing";
import { createRoot, type Root } from "react-dom/client";
import { ReactFlow, useNodesState, type Node, type ReactFlowInstance } from "@xyflow/react";
import type { StepConfigurationModel } from "../../../../../api/types.gen.js";
import { nodeTypes } from "./node-types.js";
import { modelToNodes } from "../utils/model-to-flow.js";
import { DEFAULT_NODE_HEIGHT, NEW_NODE_GAP, overlaps, type Point, type Rect } from "../utils/placement.js";

const TRIGGER_ID = "__trigger__";

/** Wires node state the way the real canvas does, so React Flow writes measured sizes onto the nodes. */
function Canvas({ initialNodes, onInit }: { initialNodes: Node[]; onInit: (flow: ReactFlowInstance) => void }) {
    const [nodes, , onNodesChange] = useNodesState(initialNodes);
    return <ReactFlow nodes={nodes} edges={[]} nodeTypes={nodeTypes} onNodesChange={onNodesChange} onInit={onInit} />;
}

function step(position: Point): StepConfigurationModel {
    return {
        id: "a",
        alias: "a",
        actionAlias: "my.action",
        name: "Existing step",
        settings: {},
        inputMappings: {},
        position,
        errorBehavior: "Terminate",
    };
}

// Renders the real canvas nodes in React Flow, in a real browser, so the "+" button places
// against measured node sizes, exactly as it does in the backoffice.
describe("AddActionButton", () => {
    const mounted: { container: HTMLElement; root: Root }[] = [];

    afterEach(() => {
        for (const { container, root } of mounted.splice(0)) {
            root.unmount();
            container.remove();
        }
    });

    /** Renders the trigger plus any steps, waits until React Flow has measured them all. */
    async function renderCanvas(steps: StepConfigurationModel[]) {
        const container = document.createElement("div");
        container.style.cssText = "width: 1200px; height: 800px;";
        document.body.appendChild(container);
        const root = createRoot(container);
        mounted.push({ container, root });

        const nodes = modelToNodes({ triggerAlias: "umbracoAutomate.contentPublished", settings: {} }, steps, {
            viewport: { x: 0, y: 0, zoom: 1 },
            triggerPosition: { x: 250, y: 50 },
        });
        let flow: ReactFlowInstance | undefined;
        root.render(<Canvas initialNodes={nodes} onInit={(instance) => (flow = instance)} />);

        await waitUntil(() => {
            const current = flow?.getNodes() ?? [];
            return (
                current.length === nodes.length &&
                current.every((n) => (n.measured?.width ?? 0) > 0 && (n.measured?.height ?? 0) > 0)
            );
        }, "nodes were not measured");

        return { container, flow: flow! };
    }

    /** Clicks the trigger's "+" and returns the position it asks for. */
    async function clickTriggerAdd(container: HTMLElement): Promise<Point> {
        const flowElement = container.querySelector(".react-flow")!;
        const button = container.querySelector<HTMLButtonElement>(
            `.react-flow__node[data-id="${TRIGGER_ID}"] .ua-node__add-action`,
        )!;
        const requested = oneEvent(flowElement, "ua:add-node-request");
        button.click();
        return (((await requested) as CustomEvent).detail as { position: Point }).position;
    }

    it("places a new step clear of a step already sitting where it would land", async () => {
        // Where "+" lands on an empty canvas, whichever way the flow runs.
        const empty = await renderCanvas([]);
        const landing = await clickTriggerAdd(empty.container);

        // The same canvas with a step already at that spot.
        const { container, flow } = await renderCanvas([step(landing)]);
        const trigger = flow.getNode(TRIGGER_ID)!;
        const existing = flow.getNode("a")!;
        const existingRect: Rect = {
            ...existing.position,
            width: existing.measured!.width!,
            height: existing.measured!.height!,
        };
        const footprint = (at: Point): Rect => ({
            x: at.x - NEW_NODE_GAP / 2,
            y: at.y - NEW_NODE_GAP / 2,
            width: trigger.measured!.width! + NEW_NODE_GAP,
            height: DEFAULT_NODE_HEIGHT + NEW_NODE_GAP,
        });

        const position = await clickTriggerAdd(container);

        expect(existingRect.width, "React Flow measured the existing step").to.be.greaterThan(0);
        expect(overlaps(footprint(landing), existingRect), "the landing spot is taken").to.be.true;
        expect(overlaps(footprint(position), existingRect), "the requested position is clear of the existing step").to
            .be.false;
    });
});
