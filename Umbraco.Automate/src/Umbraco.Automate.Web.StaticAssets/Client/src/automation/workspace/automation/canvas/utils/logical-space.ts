/**
 * Saved positions live in a logical space where x always grows along the flow (towards the end
 * side). React Flow's space is physical. In left to right the two are the same; in right to left
 * flow x is minus logical x, and the canvas uses `nodeOrigin={[1, 0]}` so a node's position is its
 * inline-start (right) edge in both spaces.
 */
import type { CanvasDirection } from "../types.js";
import type { Point, Rect } from "./placement.js";

function flipX(x: number, direction: CanvasDirection): number {
    // `0 - x` rather than `-x` so a zero never becomes -0
    return direction === "rtl" ? 0 - x : x;
}

/** Converts a saved (logical) position to the position React Flow uses. */
export function toFlowPosition(position: Point, direction: CanvasDirection): Point {
    return { x: flipX(position.x, direction), y: position.y };
}

/** Converts a React Flow position to the position that is saved (logical). */
export function toLogicalPosition(position: Point, direction: CanvasDirection): Point {
    // The flip is its own inverse.
    return { x: flipX(position.x, direction), y: position.y };
}

/**
 * Converts a rect in React Flow space, whose x/y is the node's position (its origin edge, the
 * inline-start edge under `nodeOrigin={[1, 0]}`), to a logical rect that spans from that start
 * edge towards +x. Width and height are unchanged, so placement maths can treat every direction
 * as left to right.
 */
export function toLogicalRect(rect: Rect, direction: CanvasDirection): Rect {
    return { ...toLogicalPosition(rect, direction), width: rect.width, height: rect.height };
}
