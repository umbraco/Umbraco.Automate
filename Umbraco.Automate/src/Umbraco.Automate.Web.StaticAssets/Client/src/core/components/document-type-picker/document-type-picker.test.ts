import { expect, fixture, html } from "@open-wc/testing";
import type { UmbInputDocumentTypeElement } from "@umbraco-cms/backoffice/document-type";
import { UmbPropertyEditorConfigCollection } from "@umbraco-cms/backoffice/property-editor";
import "@umbraco-cms/backoffice/document-type";
import type { UaDocumentTypePickerElement } from "./document-type-picker.element.js";
import "./document-type-picker.element.js";

/** Renders the picker with the given config, the way the settings form hands it over. */
async function renderPicker(config: Array<{ alias: string; value: unknown }>, mandatory = false) {
    const picker = await fixture<UaDocumentTypePickerElement>(
        html`<ua-document-type-picker
            .config=${new UmbPropertyEditorConfigCollection(config)}
            ?mandatory=${mandatory}
        ></ua-document-type-picker>`,
    );
    const input = picker.shadowRoot!.querySelector<UmbInputDocumentTypeElement>("umb-input-document-type")!;
    return { picker, input };
}

describe("ua-document-type-picker", () => {
    describe("with onlyPickDocumentTypes", () => {
        it("limits the CMS input to document types", async () => {
            const { input } = await renderPicker([{ alias: "onlyPickDocumentTypes", value: true }]);

            expect(input.documentTypesOnly).to.equal(true);
        });
    });

    // The CMS input throws when it opens its picker with both flags set.
    describe("with onlyPickElementTypes and onlyPickDocumentTypes both set", () => {
        it("limits the CMS input to element types", async () => {
            const { input } = await renderPicker([
                { alias: "onlyPickElementTypes", value: true },
                { alias: "onlyPickDocumentTypes", value: true },
            ]);

            expect(input.elementTypesOnly).to.equal(true);
        });

        it("does not limit the CMS input to document types", async () => {
            const { input } = await renderPicker([
                { alias: "onlyPickElementTypes", value: true },
                { alias: "onlyPickDocumentTypes", value: true },
            ]);

            expect(input.documentTypesOnly).to.equal(false);
        });
    });

    // No validationLimit, so only the required check can make an empty picker invalid.
    describe("when mandatory and empty", () => {
        it("is invalid", async () => {
            const { picker } = await renderPicker([{ alias: "onlyPickDocumentTypes", value: true }], true);

            expect(picker.checkValidity()).to.equal(false);
        });
    });
});
