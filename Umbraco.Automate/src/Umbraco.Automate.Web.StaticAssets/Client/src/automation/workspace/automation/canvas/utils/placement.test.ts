import { expect } from "@open-wc/testing";
import { NEW_NODE_GAP, findFreePosition, overlaps } from "./placement.js";

describe("placement", () => {
    describe("overlaps", () => {
        it("is true when two rects share area", () => {
            expect(overlaps({ x: 0, y: 0, width: 10, height: 10 }, { x: 5, y: 5, width: 10, height: 10 })).to.be.true;
        });

        it("is false when rects only touch at an edge", () => {
            expect(overlaps({ x: 0, y: 0, width: 10, height: 10 }, { x: 10, y: 0, width: 10, height: 10 })).to.be.false;
        });
    });

    describe("findFreePosition", () => {
        const size = { width: 240, height: 100 };

        it("keeps the candidate when nothing is in the way", () => {
            expect(findFreePosition({ x: 0, y: 200 }, size, { x: 280, y: 0 }, [])).to.deep.equal({ x: 0, y: 200 });
        });

        it("steps past an obstacle that is only inside the half-gap, not under the node", () => {
            const candidate = { x: 0, y: 200 };
            // Starts 10 right of the node's edge: clear of the node, but inside the half-gap padding.
            const obstacle = { x: size.width + 10, y: 200, width: 240, height: 100 };
            const result = findFreePosition(candidate, size, { x: 280, y: 0 }, [obstacle]);

            expect(result).to.deep.equal({ x: 560, y: 200 });
            const padded = {
                x: result.x - NEW_NODE_GAP / 2,
                y: result.y - NEW_NODE_GAP / 2,
                width: size.width + NEW_NODE_GAP,
                height: size.height + NEW_NODE_GAP,
            };
            expect(overlaps(padded, obstacle)).to.be.false;
        });

        it("gives up after a bounded number of steps on a crowded canvas", () => {
            const wall = Array.from({ length: 100 }, (_, i) => ({ x: i * 280, y: 200, width: 240, height: 100 }));
            const result = findFreePosition({ x: 0, y: 200 }, size, { x: 280, y: 0 }, wall);

            expect(result.x).to.equal(50 * 280);
        });
    });
});
