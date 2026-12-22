import { customElement, html, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbChangeEvent } from "@umbraco-cms/backoffice/event";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import type { UmbInputMediaTypeElement } from "@umbraco-cms/backoffice/media-type";
import type { UmbNumberRangeValueType } from "@umbraco-cms/backoffice/models";
import type {
    UmbPropertyEditorConfigCollection,
    UmbPropertyEditorUiElement,
} from "@umbraco-cms/backoffice/property-editor";
import { UMB_VALIDATION_EMPTY_LOCALIZATION_KEY, UmbFormControlMixin } from "@umbraco-cms/backoffice/validation";

/**
 * Property editor UI that picks media types, like the CMS's own `MediaTypePicker`, but enforces
 * `mandatory`. The CMS editor ignores it (its minimum only fails once something is picked), so a
 * required field would save empty.
 *
 * Config: `validationLimit` ({ min, max }), the CMS's key.
 */
@customElement("ua-media-type-picker")
export class UaMediaTypePickerElement
    extends UmbFormControlMixin<string | undefined, typeof UmbLitElement, undefined>(UmbLitElement, undefined)
    implements UmbPropertyEditorUiElement
{
    @property({ type: Boolean })
    mandatory?: boolean;

    @property({ type: String })
    mandatoryMessage = UMB_VALIDATION_EMPTY_LOCALIZATION_KEY;

    // umb-input-media-type has no readonly property (CMS 17.6), so this only skips the required
    // check; it is not passed on to the input.
    @property({ type: Boolean, reflect: true })
    readonly = false;

    public set config(config: UmbPropertyEditorConfigCollection | undefined) {
        if (!config) return;

        const minMax = config.getValueByAlias<UmbNumberRangeValueType>("validationLimit");
        this._min = minMax?.min ?? 0;
        this._max = minMax?.max ?? Infinity;
    }

    @state()
    private _min = 0;

    @state()
    private _max = Infinity;

    constructor() {
        super();
        this.addValidator(
            "valueMissing",
            () => this.mandatoryMessage,
            () => !this.readonly && !!this.mandatory && !this.value,
        );
    }

    protected override firstUpdated() {
        this.addFormControlElement(this.shadowRoot!.querySelector("umb-input-media-type")!);
    }

    #onChange(event: CustomEvent & { target: UmbInputMediaTypeElement }) {
        this.value = event.target.value || undefined;
        this.dispatchEvent(new UmbChangeEvent());
    }

    override render() {
        return html`
            <umb-input-media-type
                .min=${this._min}
                .max=${this._max}
                .value=${this.value}
                @change=${this.#onChange}
            ></umb-input-media-type>
        `;
    }
}

export default UaMediaTypePickerElement;

declare global {
    interface HTMLElementTagNameMap {
        "ua-media-type-picker": UaMediaTypePickerElement;
    }
}
