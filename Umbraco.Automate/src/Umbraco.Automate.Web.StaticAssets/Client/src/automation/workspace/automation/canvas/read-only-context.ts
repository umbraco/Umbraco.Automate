import { createContext, useContext } from "react";

/**
 * Tells nodes and lines whether the canvas is read-only (the run view), so editing tools such as
 * a node's "+" and a line's toolbar are not drawn at all.
 */
export const CanvasReadOnlyContext = createContext<boolean>(false);

export function useCanvasReadOnly(): boolean {
    return useContext(CanvasReadOnlyContext);
}
