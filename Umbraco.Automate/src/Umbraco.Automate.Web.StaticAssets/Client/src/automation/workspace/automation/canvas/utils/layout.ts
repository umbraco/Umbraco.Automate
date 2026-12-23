/**
 * Tidy up: a layered left-to-right layout for an automation. Pure, with no React Flow runtime or
 * DOM, and deterministic for the same input. It works in logical space (x grows along the flow),
 * so a position it returns is a node's inline-start top corner in every direction; the canvas
 * converts the result with `toFlowPosition`.
 */
import type { Point } from "./placement.js";
import { DEFAULT_NODE_HEIGHT, DEFAULT_NODE_WIDTH } from "./placement.js";
import { TRIGGER_NODE_ID } from "./model-to-flow.js";

/** Space between two columns, measured from one column's widest node to the next column. */
export const COLUMN_GAP = 80;
/** Space between two nodes stacked in the same column. */
export const ROW_GAP = 40;

/**
 * The measured size of one node. `exitY` maps a source handle id to the y of that exit row's
 * centre, relative to the node's top. An exit missing from the map (or an edge with no
 * `sourceHandle`) leaves from the node's vertical centre. Exit order is the order of these y
 * values.
 */
export interface LayoutNodeSize {
    width: number;
    height: number;
    exitY?: Readonly<Record<string, number>>;
}

export interface LayoutNode {
    id: string;
}

export interface LayoutEdge {
    source: string;
    target: string;
    sourceHandle?: string | null;
}

interface Exit {
    target: string;
    /** Centre of the exit row, relative to the source node's top. */
    y: number;
}

/**
 * Arranges the nodes left to right and returns a logical position per node id.
 *
 * - Column = the longest path from the trigger. Back edges (cycles) are ignored.
 * - Nodes are placed in a depth-first walk that takes each node's exits in row order. A child is
 *   centred on its exit row, then pushed below the lowest node already in its column.
 * - Nodes the trigger can't reach are laid out afterwards, each group below everything placed so far.
 */
export function layoutAutomation(
    nodes: readonly LayoutNode[],
    edges: readonly LayoutEdge[],
    sizes: ReadonlyMap<string, LayoutNodeSize>,
): Map<string, Point> {
    const ids = new Set(nodes.map((n) => n.id));
    const sizeOf = (id: string) => {
        const size = sizes.get(id);
        return { width: size?.width ?? DEFAULT_NODE_WIDTH, height: size?.height ?? DEFAULT_NODE_HEIGHT };
    };

    // Exits per node, in row order (a stable sort keeps edge order within one row).
    const exits = new Map<string, Exit[]>();
    const hasIncoming = new Set<string>();
    for (const edge of edges) {
        if (edge.source === edge.target || !ids.has(edge.source) || !ids.has(edge.target)) continue;
        const size = sizes.get(edge.source);
        const y = (edge.sourceHandle != null ? size?.exitY?.[edge.sourceHandle] : undefined) ?? sizeOf(edge.source).height / 2;
        const list = exits.get(edge.source);
        if (list) list.push({ target: edge.target, y });
        else exits.set(edge.source, [{ target: edge.target, y }]);
        hasIncoming.add(edge.target);
    }
    for (const list of exits.values()) list.sort((a, b) => a.y - b.y);

    // Roots: the trigger first, then unreachable groups. A group starts at a node nothing points
    // to; a group that is only a cycle starts at its first node.
    const roots: string[] = [];
    if (ids.has(TRIGGER_NODE_ID)) roots.push(TRIGGER_NODE_ID);
    const visited = new Set<string>();
    const column = new Map<string, number>();

    const columnsFrom = (root: string): string[] => {
        // Depth-first, taking exits in row order. Postorder, reversed, is a topological order
        // once edges back to a node still on the stack (cycles) are dropped.
        const state = new Map<string, "open" | "done">();
        const post: string[] = [];
        const forward = new Map<string, string[]>();
        const walk = (id: string) => {
            state.set(id, "open");
            visited.add(id);
            const targets: string[] = [];
            for (const exit of exits.get(id) ?? []) {
                if (visited.has(exit.target) && !state.has(exit.target)) continue; // another group's node
                if (state.get(exit.target) === "open") continue; // back edge
                targets.push(exit.target);
                if (!state.has(exit.target)) walk(exit.target);
            }
            forward.set(id, targets);
            state.set(id, "done");
            post.push(id);
        };
        walk(root);
        column.set(root, 0);
        const order = post.reverse();
        for (const id of order) {
            const base = column.get(id) ?? 0;
            for (const target of forward.get(id) ?? []) {
                column.set(target, Math.max(column.get(target) ?? 0, base + 1));
            }
        }
        return order;
    };

    // Columns for every group first; each group then gets its own x offsets and y block below.
    const groups: string[][] = [];
    const startGroup = (root: string) => groups.push(columnsFrom(root));
    if (roots.length) startGroup(TRIGGER_NODE_ID);
    for (const node of nodes) {
        if (!visited.has(node.id) && !hasIncoming.has(node.id)) startGroup(node.id);
    }
    for (const node of nodes) {
        if (!visited.has(node.id)) startGroup(node.id);
    }

    // Each group has its own columns, so each gets its own x offsets. The trigger's group keeps
    // whatever y centring gives it (it can go negative); every other group is laid out the same
    // way, then moved down as a whole so its top sits below everything placed so far.
    const positions = new Map<string, Point>();
    let bottom = Number.NEGATIVE_INFINITY;
    groups.forEach((group, index) => {
        const members = new Set(group);
        const widths: number[] = [];
        for (const id of group) {
            const c = column.get(id) ?? 0;
            widths[c] = Math.max(widths[c] ?? 0, sizeOf(id).width);
        }
        const columnX: number[] = [];
        let x = 0;
        for (let c = 0; c < widths.length; c++) {
            columnX[c] = x;
            x += (widths[c] ?? 0) + COLUMN_GAP;
        }

        const local = new Map<string, Point>();
        const columnBottom: number[] = [];
        const place = (id: string, preferredY: number) => {
            const c = column.get(id) ?? 0;
            const y = Math.max(preferredY, (columnBottom[c] ?? Number.NEGATIVE_INFINITY) + ROW_GAP);
            columnBottom[c] = y + sizeOf(id).height;
            local.set(id, { x: columnX[c], y });
            for (const exit of exits.get(id) ?? []) {
                if (local.has(exit.target) || !members.has(exit.target)) continue;
                place(exit.target, y + exit.y - sizeOf(exit.target).height / 2);
            }
        };
        place(group[0], 0);

        let top = Number.POSITIVE_INFINITY;
        for (const point of local.values()) top = Math.min(top, point.y);
        const shift = index === 0 ? 0 : bottom + ROW_GAP - top;
        for (const [id, point] of local) {
            const y = point.y + shift;
            positions.set(id, { x: point.x, y });
            bottom = Math.max(bottom, y + sizeOf(id).height);
        }
    });

    return positions;
}
