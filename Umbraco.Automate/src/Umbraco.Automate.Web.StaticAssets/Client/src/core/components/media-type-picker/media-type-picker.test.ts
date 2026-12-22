import { expect, fixture, html } from "@open-wc/testing";
import type { UmbInputMediaTypeElement } from "@umbraco-cms/backoffice/media-type";
import { UmbPropertyEditorConfigCollection } from "@umbraco-cms/backoffice/property-editor";
import "@umbraco-cms/backoffice/media-type";
import type { UaMediaTypePickerElement } from "./media-type-picker.element.js";
import "./media-type-picker.element.js";

/** Renders the picker with the given config, the way the settings form hands it over. */
async function renderPicker(
    config: Array<{ alias: string; value: unknown }>,
    options: { mandatory?: boolean; readonly?: boolean; value?: string } = {},
) {
    const picker = await fixture<UaMediaTypePickerElement>(
        html`<ua-media-type-picker
            .config=${new UmbPropertyEditorConfigCollection(config)}
            .value=${options.value}
            ?mandatory=${options.mandatory ?? false}
            ?readonly=${options.readonly ?? false}
        ></ua-media-type-picker>`,
    );
    const input = picker.shadowRoot!.querySelector<UmbInputMediaTypeElement>("umb-input-media-type")!;
    return { picker, input };
}

describe("ua-media-type-picker", () => {
    describe("with a validationLimit", () => {
        it("passes the minimum to the CMS input", async () => {
            const { input } = await renderPicker([{ alias: "validationLimit", value: { min: 1, max: 3 } }]);

            expect(input.min).to.equal(1);
        });

        it("passes the maximum to the CMS input", async () => {
            const { input } = await renderPicker([{ alias: "validationLimit", value: { min: 1, max: 3 } }]);

            expect(input.max).to.equal(3);
        });
    });

    // No validationLimit, so only the required check can make an empty picker invalid.
    describe("when mandatory and empty", () => {
        it("is invalid", async () => {
            const { picker } = await renderPicker([], { mandatory: true });

            expect(picker.checkValidity()).to.equal(false);
        });
    });

    describe("when mandatory and a media type is picked", () => {
        it("is valid", async () => {
            const { picker } = await renderPicker([], {
                mandatory: true,
                value: "7b3f7a3e-0c53-4d0e-b5f8-1d2a3c4b5e6f",
            });

            expect(picker.checkValidity()).to.equal(true);
        });
    });

    describe("when mandatory, empty and readonly", () => {
        it("is valid", async () => {
            const { picker } = await renderPicker([], { mandatory: true, readonly: true });

            expect(picker.checkValidity()).to.equal(true);
        });

        it("passes readonly to the CMS input", async () => {
            const { input } = await renderPicker([], { mandatory: true, readonly: true });

            expect(input.readonly).to.equal(true);
        });
    });
});
