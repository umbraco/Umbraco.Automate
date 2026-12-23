import { css, html, customElement, nothing, property, repeat, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { UmbTextStyles } from "@umbraco-cms/backoffice/style";
import { UMB_VALIDATION_EMPTY_LOCALIZATION_KEY } from "@umbraco-cms/backoffice/validation";
import { UaRequiredFieldValidator } from "./required-field.validator.js";
import type { UmbPropertyValueData, UmbPropertyDatasetElement } from "@umbraco-cms/backoffice/property";
import type { EditableModelFieldDescriptorModel } from "../../../api/types.gen.js";
import type { BindingSource } from "../../utils/binding-context.utils.js";
import { escapeUfmExpressions } from "../../utils/ufm.utils.js";
import { BINDING_TEXT_BOX_UI_ALIAS } from "../binding-text-box/manifests.js";
import { BINDING_TEXT_AREA_UI_ALIAS } from "../binding-text-area/manifests.js";
import { BINDING_CODE_EDITOR_UI_ALIAS } from "../binding-code-editor/manifests.js";
import { SENSITIVE_FIELD_UI_ALIAS } from "../sensitive-field/manifests.js";
import { CONDITION_BUILDER_UI_ALIAS } from "../condition-builder/manifests.js";
import { SWITCH_CASE_BUILDER_UI_ALIAS } from "../switch-case-builder/manifests.js";
import { KEY_VALUE_EDITOR_UI_ALIAS } from "../key-value-editor/manifests.js";
import { EMAIL_ADDRESS_INPUT_UI_ALIAS } from "../email-address-input/manifests.js";
import { BINDABLE_EDITOR_CONFIG_ALIASES, BINDABLE_EDITOR_UI_ALIAS } from "../bindable-editor/manifests.js";
import { isBindingExpression } from "../bindable-editor/bindable-value.utils.js";

const TEXT_BOX_UI_ALIAS = "Umb.PropertyEditorUi.TextBox";

/**
 * Editors that take `bindingSources` from their config and offer bindings inside their own UI
 * (per condition row, per header value), so a bindable field using one renders it as-is rather
 * than through the bindable editor's picker/binding switch.
 */
const BINDING_AWARE_EDITOR_UI_ALIASES = new Set<string>([
    BINDING_TEXT_BOX_UI_ALIAS,
    BINDING_TEXT_AREA_UI_ALIAS,
    BINDING_CODE_EDITOR_UI_ALIAS,
    CONDITION_BUILDER_UI_ALIAS,
    SWITCH_CASE_BUILDER_UI_ALIAS,
    KEY_VALUE_EDITOR_UI_ALIAS,
    EMAIL_ADDRESS_INPUT_UI_ALIAS,
]);

export interface SettingsChangeDetail {
    settings: Record<string, unknown>;
}

interface GroupedFields {
    group: string;
    fields: EditableModelFieldDescriptorModel[];
}

@customElement("ua-settings-form")
export class UaSettingsFormElement extends UmbLitElement {
    @property({ type: Array })
    fields: EditableModelFieldDescriptorModel[] = [];

    @property({ type: Object })
    values: Record<string, unknown> = {};

    @property({ type: Boolean, attribute: "no-box" })
    noBox = false;

    @property({ type: Array })
    bindingSources: BindingSource[] = [];

    /**
     * Id of the workspace that owns the automation being edited. Injected into every
     * field's editor config so workspace-scoped pickers (e.g. the automation picker)
     * can narrow their listing.
     */
    @property({ attribute: "workspace-id" })
    workspaceId?: string;

    @state()
    private _propertyValues: UmbPropertyValueData[] = [];

    /**
     * The values as currently edited, keyed by field. Drives which `visibleWhen` fields are
     * shown, so a change re-renders the form without re-populating from `values`.
     */
    @state()
    private _currentValues: Record<string, unknown> = {};

    /**
     * Tracks whether the initial population has been done for the current fields.
     * Prevents re-populating on every values change which would reset cursor position.
     */
    #isInitialized = false;

    /**
     * Tracks the last settings we emitted via the change event.
     * Used to distinguish echo updates from external changes.
     */
    #lastEmittedSettings: Record<string, unknown> | null = null;

    /**
     * One validator per visible required field, keyed by field. The `mandatory` flag on
     * `umb-property` only reaches editors that implement it, and the CMS's own Document Type,
     * Media Type and Media Entity pickers don't, so without these an empty required pick passes
     * the dialog's validation. For editors that do honour `mandatory` the validator reports the
     * same state. Empty means undefined, null or "" (an emptied picker emits undefined; "" is
     * the stored default); an empty list is valid, as it is on the server.
     */
    #requiredValidators = new Map<string, UaRequiredFieldValidator>();
    /** The values as they were when the form last loaded them; never updated by user edits. */
    #loadedValues: Record<string, unknown> = {};

    /**
     * Keys of the fields routed to the bindable editor. Routing is decided once per load, not
     * per render: once a field is in here it stays wrapped however its value changes (switching
     * the binding off, emptying the expression box, deleting a `}` mid-edit), and `visibleWhen`
     * hiding and showing it keeps the decision. Cleared only by `#populatePropertyValues`, i.e.
     * when the form is given new fields or externally changed values (the panel reopened).
     */
    #bindableEditorFields = new Set<string>();

    override shouldUpdate(changedProperties: Map<string, unknown>): boolean {
        if (this.#isInitialized && changedProperties.size === 1 && changedProperties.has("values")) {
            if (this.#isEchoUpdate(this.values)) {
                return false;
            }
            this.#isInitialized = false;
        }
        return true;
    }

    #isEchoUpdate(incoming: Record<string, unknown> | undefined): boolean {
        if (!this.#lastEmittedSettings || !incoming) {
            return false;
        }

        const lastKeys = Object.keys(this.#lastEmittedSettings);
        const incomingKeys = Object.keys(incoming);

        if (lastKeys.length !== incomingKeys.length) {
            return false;
        }

        return lastKeys.every((key) => this.#lastEmittedSettings![key] === incoming[key]);
    }

    // Populated before render rather than after, so the first render already knows the values
    // that decide which fields are visible. Populating in `updated` rendered every
    // `visibleWhen` field hidden first and then showed it, churning the property elements.
    override willUpdate(changedProperties: Map<string, unknown>) {
        if (changedProperties.has("fields")) {
            this.#isInitialized = false;
            this.#lastEmittedSettings = null;
        }

        if (!this.#isInitialized && this.fields.length > 0) {
            this.#populatePropertyValues();
            this.#isInitialized = true;
        }

        this.#syncRequiredValidators();
    }

    #syncRequiredValidators() {
        // Hidden fields are not rendered, so (like the editors' own mandatory validation) they
        // are not required while hidden. Destroying a validator also clears its message.
        const required = new Set(this.fields.filter((f) => f.isRequired && this.#isVisible(f)).map((f) => f.key));

        for (const [key, validator] of this.#requiredValidators) {
            if (required.has(key)) continue;
            validator.destroy();
            this.#requiredValidators.delete(key);
        }

        for (const key of required) {
            let validator = this.#requiredValidators.get(key);
            if (!validator) {
                validator = new UaRequiredFieldValidator(this, `$.${key}`, () => this.#focusField(key));
                this.#requiredValidators.set(key, validator);
            }
            validator.value = this._currentValues[key];
        }
    }

    /** Does for a required field what umb-property's own validator does for a form control. */
    #focusField(key: string) {
        const property = this.renderRoot.querySelector<HTMLElement>(`umb-property[alias="${CSS.escape(key)}"]`);
        if (!property) return;

        const editor = property.shadowRoot?.querySelector("#editor")?.lastElementChild as
            | (Element & { focusFirstInvalidElement?: () => void })
            | null
            | undefined;
        editor?.focusFirstInvalidElement?.();

        // An editor can have the method and nothing in it to focus: the pickers and the code editor.
        // Others focus after a render, so look a frame later.
        requestAnimationFrame(() => {
            if (!property.matches(":focus-within")) {
                property.scrollIntoView({ block: "center" });
            }
        });
    }

    #populatePropertyValues() {
        this._propertyValues = this.fields.map((field) => ({
            alias: field.key,
            value: this.values?.[field.key] ?? field.defaultValue,
        }));
        this._currentValues = Object.fromEntries(this._propertyValues.map((v) => [v.alias, v.value]));

        // A new set of fields/values is a fresh load: forget which fields were routed to the
        // bindable editor and what they held, so routing is decided again against this load.
        this.#loadedValues = this._currentValues;
        this.#bindableEditorFields.clear();
    }

    /**
     * A field with `visibleWhen` only applies while its controlling field holds one of the
     * listed values. Hidden fields are not rendered, so their mandatory validation does not
     * run either; their values stay in the dataset so switching back restores them.
     */
    #isVisible(field: EditableModelFieldDescriptorModel): boolean {
        const condition = field.visibleWhen;
        if (!condition) return true;

        // Dropdown editors store their selection as an array, even for a single choice.
        const raw = this._currentValues[condition.key];
        const current = Array.isArray(raw) ? raw[0] : raw;
        if (current === undefined || current === null) return false;

        const text = String(current).toLowerCase();
        return condition.values.some((v) => v.toLowerCase() === text);
    }

    #onChange(e: Event) {
        const dataset = e.target as UmbPropertyDatasetElement;
        const settings = dataset.value.reduce(
            (acc, curr) => ({ ...acc, [curr.alias]: curr.value }),
            {} as Record<string, unknown>,
        );

        this.#lastEmittedSettings = settings;

        // Keep the bound dataset value in step with the edit before re-rendering for visibility:
        // Lit re-assigns object property bindings on every render, so a stale `_propertyValues`
        // would push the initial values back into the dataset and undo the edit (e.g. a
        // key/value "Add" row vanishing straight after it was added).
        this._propertyValues = dataset.value;
        this._currentValues = settings;

        this.dispatchEvent(
            new CustomEvent<SettingsChangeDetail>("ua:settings-change", {
                detail: { settings },
                bubbles: true,
                composed: true,
            }),
        );
    }

    #groupFields(fields: EditableModelFieldDescriptorModel[]): GroupedFields[] {
        const sorted = [...fields].sort((a, b) => a.sortOrder - b.sortOrder);
        const groups = new Map<string, EditableModelFieldDescriptorModel[]>();

        for (const field of sorted) {
            const group = field.group || "";
            if (!groups.has(group)) {
                groups.set(group, []);
            }
            groups.get(group)!.push(field);
        }

        return Array.from(groups.entries()).map(([group, fields]) => ({ group, fields }));
    }

    #toPropertyConfig(config: unknown): Array<{ alias: string; value: unknown }> {
        if (!config) return [];
        if (typeof config === "string") {
            try {
                return this.#toPropertyConfig(JSON.parse(config));
            } catch {
                return [];
            }
        }
        if (Array.isArray(config)) return config as Array<{ alias: string; value: unknown }>;
        if (typeof config !== "object") return [];
        return Object.entries(config).map(([alias, value]) => ({ alias, value }));
    }

    #resolveEditorAlias(field: EditableModelFieldDescriptorModel): string {
        // When bindings are available and the field supports them, swap the default
        // TextBox for our binding-aware variant that shows the picker button inline.
        if (field.supportsBindings && this.bindingSources.length > 0) {
            const alias = field.editorUiAlias ?? TEXT_BOX_UI_ALIAS;
            if (alias === TEXT_BOX_UI_ALIAS) {
                return BINDING_TEXT_BOX_UI_ALIAS;
            }
            if (alias === "Umb.PropertyEditorUi.TextArea") {
                return BINDING_TEXT_AREA_UI_ALIAS;
            }
            if (alias === "Umb.PropertyEditorUi.CodeEditor") {
                return BINDING_CODE_EDITOR_UI_ALIAS;
            }
            // A sensitive field the schema builder routed to the masked editor still has to
            // render the binding picker, so it takes the same swap. Bindings are pointers the
            // author has to read and choose, like configuration references, so the value shows
            // in clear here. Only reachable when binding sources are actually in scope; the
            // same field falls back to the masked editor everywhere else. Set an explicit
            // EditorUiAlias on the field to pin one editor across both cases.
            if (alias === SENSITIVE_FIELD_UI_ALIAS) {
                return BINDING_TEXT_BOX_UI_ALIAS;
            }
        }
        if (this.#usesBindableEditor(field)) {
            return BINDABLE_EDITOR_UI_ALIAS;
        }
        return field.editorUiAlias ?? TEXT_BOX_UI_ALIAS;
    }

    /**
     * Any other editor on a bindable `string` field (a Forms form picker, a document picker, a
     * dropdown) is wrapped by the bindable editor, which switches between that editor and a
     * binding text box. Taken when binding sources are in scope, or, with none in scope, when the
     * value the form loaded is already a binding, so a saved `${ }` is shown as the expression it
     * is rather than handed to a picker that can't display it. Binding sources may arrive after
     * the values, so a field not yet wrapped is re-evaluated until it is; once wrapped it stays
     * wrapped (see `#bindableEditorFields`). Scalar and collection fields keep their own editor.
     */
    #usesBindableEditor(field: EditableModelFieldDescriptorModel): boolean {
        if (this.#bindableEditorFields.has(field.key)) return true;
        if (!this.#isBindableEditorCandidate(field)) return false;

        if (this.bindingSources.length === 0 && !isBindingExpression(this.#loadedValues[field.key])) return false;

        this.#bindableEditorFields.add(field.key);
        return true;
    }

    #isBindableEditorCandidate(field: EditableModelFieldDescriptorModel): boolean {
        if (!field.supportsBindings || field.valueKind !== "String" || !field.editorUiAlias) return false;

        const alias = field.editorUiAlias;
        if (alias === TEXT_BOX_UI_ALIAS || alias === SENSITIVE_FIELD_UI_ALIAS) return false;
        if (BINDING_AWARE_EDITOR_UI_ALIASES.has(alias)) return false;
        if (alias === "Umb.PropertyEditorUi.TextArea" || alias === "Umb.PropertyEditorUi.CodeEditor") return false;

        return true;
    }

    #buildFieldConfig(field: EditableModelFieldDescriptorModel): Array<{ alias: string; value: unknown }> {
        const config = field.editorConfig ? this.#toPropertyConfig(field.editorConfig) : [];

        // Inject binding sources into the property editor config so the
        // binding text box can render its picker button.
        if (field.supportsBindings && this.bindingSources.length > 0) {
            config.push({ alias: "bindingSources", value: this.bindingSources });
        }

        if (this.#usesBindableEditor(field)) {
            config.push({ alias: BINDABLE_EDITOR_CONFIG_ALIASES.editorUiAlias, value: field.editorUiAlias });
            // Routing already required bindings in scope or a loaded binding, which is exactly
            // when the switch is wanted, and it is never withdrawn once the field is wrapped.
            config.push({ alias: BINDABLE_EDITOR_CONFIG_ALIASES.bindingSwitchAvailable, value: true });
        }

        if (this.workspaceId) {
            config.push({ alias: "workspaceId", value: this.workspaceId });
        }

        return config;
    }

    @property({ type: Boolean, attribute: "label-on-top" })
    labelOnTop = false;

    #renderField(field: EditableModelFieldDescriptorModel) {
        // data-path lets the field's validators report client-side messages (e.g. mandatory)
        // to the hosting modal's UmbValidationContext so they render inline. This is a
        // client-only path — settings have no server-model validation, so it intentionally
        // does not match the CMS `$.values[...]` shape that server ModelState messages bind to.
        return html`
            <umb-property
                label=${this.localize.string(field.label)}
                description=${escapeUfmExpressions(this.localize.string(field.description ?? ""))}
                alias=${field.key}
                data-path=${`$.${field.key}`}
                property-editor-ui-alias=${this.#resolveEditorAlias(field)}
                .appearance=${{ labelOnTop: this.labelOnTop }}
                .config=${this.#buildFieldConfig(field)}
                .validation=${{
                mandatory: field.isRequired,
                mandatoryMessage: field.isRequired
                    ? UMB_VALIDATION_EMPTY_LOCALIZATION_KEY
                    : undefined,
            }}
            >
            </umb-property>
        `;
    }

    // Keyed by field, so showing or hiding a `visibleWhen` field never hands one field's
    // umb-property (and its live editor) to another. Positional reuse pushed a hidden field's
    // value into the next field's editor, e.g. Content Type's string into the Headers editor.
    #renderFields(fields: EditableModelFieldDescriptorModel[]) {
        return repeat(
            fields,
            (f) => f.key,
            (f) => this.#renderField(f),
        );
    }

    override render() {
        if (!this.fields.length) {
            return html`<div class="empty">
                <umb-localize key="uaSettings_noSettings">This item has no configurable settings.</umb-localize>
            </div>`;
        }

        const grouped = this.#groupFields(this.fields.filter((f) => this.#isVisible(f)));

        return html`
            <umb-property-dataset .value=${this._propertyValues} @change=${this.#onChange}>
                ${grouped.map((g) =>
                    this.noBox
                        ? html`${g.group ? html`<span class="group-headline">${this.localize.string(g.group)}</span>` : nothing}
                              ${this.#renderFields(g.fields)}`
                        : this.localize.string(g.group)
                          ? html`
                                <uui-box class="uui-text">
                                    <span slot="headline">${this.localize.string(g.group)}</span>
                                    ${this.#renderFields(g.fields)}
                                </uui-box>
                            `
                          : html`<uui-box class="uui-text">
                                ${this.#renderFields(g.fields)}
                            </uui-box>`,
                )}
            </umb-property-dataset>
        `;
    }

    static override styles = [
        UmbTextStyles,
        css`
            :host {
                display: flex;
                flex-direction: column;
                gap: var(--uui-size-layout-1);
            }

            uui-box + uui-box {
                margin-top: var(--uui-size-layout-2);
            }

            umb-property {
                --uui-size-layout-1: var(--uui-size-space-2);
            }

            umb-property-layout [slot="description"] {
                display: block;
            }

            uui-input,
            uui-textarea,
            uui-select {
                width: 100%;
            }

            uui-input:focus-within {
                z-index: 1;
            }

            .empty {
                color: var(--uui-color-text-alt);
                font-style: italic;
            }
        `,
    ];
}

export default UaSettingsFormElement;

declare global {
    interface HTMLElementTagNameMap {
        "ua-settings-form": UaSettingsFormElement;
    }
}
