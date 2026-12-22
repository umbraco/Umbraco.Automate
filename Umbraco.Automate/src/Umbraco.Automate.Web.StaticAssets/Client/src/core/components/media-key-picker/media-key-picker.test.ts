import { expect, fixture, html } from "@open-wc/testing";
import type { UaMediaKeyPickerElement } from "./media-key-picker.element.js";
import "./media-key-picker.element.js";

async function renderPicker(options: { mandatory?: boolean; readonly?: boolean; value?: string } = {}) {
    return fixture<UaMediaKeyPickerElement>(
        html`<ua-media-key-picker
            .value=${options.value}
            ?mandatory=${options.mandatory ?? false}
            ?readonly=${options.readonly ?? false}
        ></ua-media-key-picker>`,
    );
}

describe("ua-media-key-picker", () => {
    describe("when mandatory and empty", () => {
        it("is invalid", async () => {
            const picker = await renderPicker({ mandatory: true });

            expect(picker.checkValidity()).to.equal(false);
        });
    });

    describe("when mandatory and a media item is picked", () => {
        it("is valid", async () => {
            const picker = await renderPicker({ mandatory: true, value: "7b3f7a3e-0c53-4d0e-b5f8-1d2a3c4b5e6f" });

            expect(picker.checkValidity()).to.equal(true);
        });
    });

    describe("when mandatory, empty and readonly", () => {
        it("is valid", async () => {
            const picker = await renderPicker({ mandatory: true, readonly: true });

            expect(picker.checkValidity()).to.equal(true);
        });
    });
});
