import { expect, fixture, html } from "@open-wc/testing";
import { customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { UMB_VALIDATION_EMPTY_LOCALIZATION_KEY } from "@umbraco-cms/backoffice/validation";
import { UaPickerRequiredMixin } from "./picker-required.mixin.js";

@customElement("ua-picker-required-test")
class UaPickerRequiredTestElement extends UaPickerRequiredMixin(UmbLitElement) {}

async function renderPicker(
    options: { mandatory?: boolean; readonly?: boolean; value?: string; message?: string } = {},
) {
    const picker = await fixture<UaPickerRequiredTestElement>(
        html`<ua-picker-required-test
            .value=${options.value}
            ?mandatory=${options.mandatory ?? false}
            ?readonly=${options.readonly ?? false}
        ></ua-picker-required-test>`,
    );
    if (options.message) {
        picker.mandatoryMessage = options.message;
    }
    return picker;
}

describe("UaPickerRequiredMixin", () => {
    describe("when mandatory and the value is undefined", () => {
        it("is invalid", async () => {
            const picker = await renderPicker({ mandatory: true });

            expect(picker.checkValidity()).to.equal(false);
        });
    });

    describe("when mandatory and the value is an empty string", () => {
        it("is invalid", async () => {
            const picker = await renderPicker({ mandatory: true, value: "" });

            expect(picker.checkValidity()).to.equal(false);
        });
    });

    describe("when mandatory, empty and checked", () => {
        it("flags the value as missing", async () => {
            const picker = await renderPicker({ mandatory: true });
            picker.checkValidity();

            expect(picker.validity.valueMissing).to.equal(true);
        });
    });

    describe("when mandatory and filled", () => {
        it("is valid", async () => {
            const picker = await renderPicker({ mandatory: true, value: "a-key" });

            expect(picker.checkValidity()).to.equal(true);
        });
    });

    describe("when mandatory, empty and readonly", () => {
        it("is valid", async () => {
            const picker = await renderPicker({ mandatory: true, readonly: true });

            expect(picker.checkValidity()).to.equal(true);
        });
    });

    describe("when not mandatory and empty", () => {
        it("is valid", async () => {
            const picker = await renderPicker();

            expect(picker.checkValidity()).to.equal(true);
        });
    });

    describe("when invalid with a custom message", () => {
        it("shows the custom message", async () => {
            const picker = await renderPicker({ mandatory: true, message: "Pick something" });
            picker.checkValidity();

            expect(picker.validationMessage).to.equal("Pick something");
        });
    });

    describe("when invalid without a custom message", () => {
        it("shows the default message", async () => {
            const picker = await renderPicker({ mandatory: true });
            picker.checkValidity();

            expect(picker.validationMessage).to.equal(UMB_VALIDATION_EMPTY_LOCALIZATION_KEY);
        });
    });

    describe("when readonly is set as a property", () => {
        it("reflects it to the attribute", async () => {
            const picker = await renderPicker();
            picker.readonly = true;
            await picker.updateComplete;

            expect(picker.hasAttribute("readonly")).to.equal(true);
        });
    });

    describe("when mandatory, filled and then cleared", () => {
        it("is invalid again", async () => {
            const picker = await renderPicker({ mandatory: true, value: "a-key" });
            picker.checkValidity();
            picker.value = undefined;
            await picker.updateComplete;

            expect(picker.checkValidity()).to.equal(false);
        });
    });
});
