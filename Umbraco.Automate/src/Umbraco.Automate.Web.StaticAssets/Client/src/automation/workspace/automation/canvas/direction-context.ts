import { createContext, useContext } from "react";
import { Position } from "@xyflow/react";
import type { CanvasDirection } from "./types.js";

/**
 * Bridges the backoffice user's language direction (read by the Lit host element) into the
 * React canvas, so nodes and edges can pick the side a handle sits on.
 */
export const CanvasDirectionContext = createContext<CanvasDirection>("ltr");

export function useCanvasDirection(): CanvasDirection {
    return useContext(CanvasDirectionContext);
}

/** The side flow starts from: left in LTR, right in RTL. Inputs sit here. */
export function startSide(direction: CanvasDirection): Position {
    return direction === "rtl" ? Position.Right : Position.Left;
}

/** The side flow continues to: right in LTR, left in RTL. Outputs sit here. */
export function endSide(direction: CanvasDirection): Position {
    return direction === "rtl" ? Position.Left : Position.Right;
}
