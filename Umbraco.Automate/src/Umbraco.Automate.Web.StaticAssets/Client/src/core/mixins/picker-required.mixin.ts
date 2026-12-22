import { property } from "@umbraco-cms/backoffice/external/lit";
import type { HTMLElementConstructor } from "@umbraco-cms/backoffice/extension-api";
import type { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { UMB_VALIDATION_EMPTY_LOCALIZATION_KEY, UmbFormControlMixin } from "@umbraco-cms/backoffice/validation";

/**
 * Makes a picker a form control with a string value that enforces `mandatory` on the host,
 * for pickers whose input has no required check of its own. An empty value is invalid when
 * `mandatory` is set, unless the picker is `readonly`.
 */
export function UaPickerRequiredMixin<T extends HTMLElementConstructor<UmbLitElement>>(superClass: T) {
    class UaPickerRequiredElement extends UmbFormControlMixin<string | undefined, T, undefined>(superClass, undefined) {
        @property({ type: Boolean })
        mandatory?: boolean;

        @property({ type: String })
        mandatoryMessage = UMB_VALIDATION_EMPTY_LOCALIZATION_KEY;

        @property({ type: Boolean, reflect: true })
        readonly = false;

        constructor(...args: any[]) {
            super(...args);
            this.addValidator(
                "valueMissing",
                () => this.mandatoryMessage,
                () => !this.readonly && !!this.mandatory && !this.value,
            );
        }
    }

    return UaPickerRequiredElement;
}
