import { expect } from "@open-wc/testing";
import type { UaStepOutcome } from "../../../../../catalogue/types.js";
import type { StepConnectionModel } from "../../../../../api/types.gen.js";
import { flowToConnections } from "./flow-to-model.js";
import {
    ANY_RESULT_HANDLE,
    DONE_HANDLE,
    TRIGGER_NODE_ID,
    computeReachableFromTrigger,
    getContinuationSourceHandle,
    modelToEdges,
} from "./model-to-flow.js";

const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";

function conn(source: string, target: string, extra: Partial<StepConnectionModel> = {}): StepConnectionModel {
    return {
        sourceStepId: source,
        targetStepId: target,
        sourceHandle: null,
        targetHandle: null,
        outcome: null,
        ...extra,
    };
}

describe("model-to-flow", () => {
    describe("modelToEdges and flowToConnections", () => {
        it("round-trips connections unchanged", () => {
            const connections = [
                conn(EMPTY_GUID, "a"),
                conn("a", "b", { sourceHandle: "true", outcome: "true" }),
                conn("b", "c"),
            ];

            expect(flowToConnections(modelToEdges(connections))).to.deep.equal(connections);
        });

        it('draws an unnamed line from an outcome-declaring step as "Any result", and saves it unnamed', () => {
            const connections = [conn("a", "b")];
            const edges = modelToEdges(connections, new Set(["a"]));

            expect(edges[0].sourceHandle).to.equal(ANY_RESULT_HANDLE);
            expect(flowToConnections(edges)).to.deep.equal(connections);
        });

        it("keeps a named line from an outcome-declaring step on its own handle", () => {
            const connections = [conn("a", "b", { sourceHandle: "sent", outcome: "sent" })];
            const edges = modelToEdges(connections, new Set(["a"]));

            expect(edges[0].sourceHandle).to.equal("sent");
            expect(flowToConnections(edges)).to.deep.equal(connections);
        });

        it("draws a line from the empty step id as leaving the trigger", () => {
            expect(modelToEdges([conn(EMPTY_GUID, "a")])[0].source).to.equal(TRIGGER_NODE_ID);
        });
    });

    describe("computeReachableFromTrigger", () => {
        it("leaves out steps with no path from the trigger", () => {
            const reachable = computeReachableFromTrigger([conn(EMPTY_GUID, "a"), conn("a", "b"), conn("x", "y")]);

            expect([...reachable].sort()).to.deep.equal(["a", "b"]);
        });

        it("terminates on a loop", () => {
            const reachable = computeReachableFromTrigger([conn(EMPTY_GUID, "a"), conn("a", "b"), conn("b", "a")]);

            expect([...reachable].sort()).to.deep.equal(["a", "b"]);
        });
    });

    describe("getContinuationSourceHandle", () => {
        it("continues a container through its done handle", () => {
            expect(getContinuationSourceHandle("umbracoAutomate.forEach")).to.equal(DONE_HANDLE);
        });

        it("continues a switch through its first case", () => {
            expect(
                getContinuationSourceHandle("umbracoAutomate.switch", { cases: [{ Name: "High" }, { Name: "Low" }] }),
            ).to.equal("High");
        });

        it("continues an action through its default outcome", () => {
            const outcomes: UaStepOutcome[] = [
                { key: "failed", label: "Failed", isDefault: false },
                { key: "sent", label: "Sent", isDefault: true },
            ];
            expect(getContinuationSourceHandle("my.action", undefined, outcomes)).to.equal("sent");
        });
    });
});
