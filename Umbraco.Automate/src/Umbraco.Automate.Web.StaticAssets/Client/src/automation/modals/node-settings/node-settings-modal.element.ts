import { css, html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UmbValidationContext, umbBindToValidation } from "@umbraco-cms/backoffice/validation";
import { UmbChangeEvent } from "@umbraco-cms/backoffice/event";
import type { UUIInputElement, UUIInputEvent, UUISelectElement, UUISelectEvent } from "@umbraco-cms/backoffice/external/uui";
import type { StepErrorBehaviorModel } from "../../../api/types.gen.js";
import type { UaNodeSettingsModalData, UaNodeSettingsModalValue } from "./types.js";
import type { SettingsChangeDetail } from "../../../core/components/settings-form/settings-form.element.js";
import type { BindingSource } from "../../../core/utils/binding-context.utils.js";
import { buildBindingSources } from "../../../core/utils/binding-context.utils.js";
import { UaCatalogueRepository } from "../../../catalogue/repository/catalogue.repository.js";
import { UaConnectionCollectionRepository } from "../../../connection/repository/collection/connection-collection.repository.js";
import type { UaConnectionItemModel } from "../../../connection/types.js";
import { WorkspacesService } from "../../../api/sdk.gen.js";
import type { UmbPropertyDatasetElement } from "@umbraco-cms/backoffice/property";
import { BINDING_TEXT_BOX_UI_ALIAS } from "../../../core/components/binding-text-box/manifests.js";
import { escapeUfmExpressions } from "../../../core/utils/ufm.utils.js";
import "../../../core/components/settings-form/settings-form.element.js";

const CONNECTION_BINDING_ALIAS = "connectionBinding";

@customElement("ua-node-settings-modal")
export class UaNodeSettingsModalElement extends UmbModalBaseElement<
    UaNodeSettingsModalData,
    UaNodeSettingsModalValue
> {
    @state()
    private _name = "";

    @state()
    private _alias = "";

    @state()
    private _errorBehavior: StepErrorBehaviorModel = "Retry";

    @state()
    private _retryInterval = "";

    @state()
    private _maxRetries = "";

    @state()
    private _settings: Record<string, unknown> = {};

    @state()
    private _bindingSources: BindingSource[] = [];

    /**
     * False until the binding sources are known. The settings form waits for them because it
     * picks each field's editor from them: a picker that is swapped for the bindable editor
     * after the author has opened it loses whatever they then pick.
     */
    @state()
    private _bindingSourcesLoaded = false;

    @state()
    private _connectionId: string | null = null;

    /** The connection binding as typed. Kept while the author toggles back to the picker, so switching doesn't lose it. */
    @state()
    private _connectionBinding = "";

    /** Whether the connection is picked from the dropdown or resolved from a binding at run time. */
    @state()
    private _connectionMode: "picker" | "binding" = "picker";

    @state()
    private _availableConnections: UaConnectionItemModel[] = [];

    // Provides UMB_VALIDATION_CONTEXT to the descendant settings form and its umb-property
    // fields (the context API crosses shadow-DOM boundaries), so their mandatory validators
    // register here and #onSubmit can gate submission on validate().
    #validationContext = new UmbValidationContext(this);

    #catalogueRepo = new UaCatalogueRepository(this);
    #connectionRepo = new UaConnectionCollectionRepository(this);

    override connectedCallback() {
        super.connectedCallback();
        this._name = this.data?.name ?? "";
        this._alias = this.data?.alias ?? "";
        this._errorBehavior = this.data?.errorBehavior ?? "Retry";
        this._retryInterval = this.data?.retryInterval ?? "";
        this._maxRetries = this.data?.maxRetries != null ? String(this.data.maxRetries) : "";
        this._settings = { ...this.data?.settings };
        this._connectionId = this.data?.connectionId ?? null;
        this._connectionBinding = this.data?.connectionBinding ?? "";
        // Open in the mode the step was saved in: a saved binding opens bound, anything else in the picker.
        this._connectionMode = this._connectionBinding ? "binding" : "picker";
        this.#loadBindingSources();
        this.#loadConnectionOptions();
    }

    async #loadBindingSources() {
        const ctx = this.data?.automationContext;
        if (!ctx || !this.data?.stepId) {
            this._bindingSourcesLoaded = true;
            return;
        }

        try {
            this._bindingSources = await buildBindingSources(
                this.data.stepId,
                ctx.trigger ?? null,
                ctx.steps,
                ctx.connections,
                this.#catalogueRepo,
            );
        } finally {
            this._bindingSourcesLoaded = true;
        }
    }

    /**
     * Populates the per-step connection picker with the workspace's allowed connections
     * that match the action's required connection type. The picker is only surfaced when
     * the user has a real choice to make — an action that doesn't need a connection, or a
     * workspace that has one or zero matching connections, auto-resolves at runtime.
     */
    async #loadConnectionOptions() {
        if (!this.data?.workspaceId || !this.data?.actionAlias) return;

        const { data: actions } = await this.#catalogueRepo.requestActions();
        const action = actions?.find((a) => a.alias === this.data!.actionAlias);
        const connectionTypeAlias = action?.connectionTypeAlias ?? null;
        if (!connectionTypeAlias) return;

        const { data: workspace } = await WorkspacesService.getWorkspacesById({
            path: { id: this.data.workspaceId },
        });
        const allowed = new Set(workspace?.allowedConnections ?? []);
        if (allowed.size === 0) return;

        const { data: collection } = await this.#connectionRepo.requestCollection({
            skip: 0,
            take: 1000,
        });
        const items = (collection?.items ?? []) as UaConnectionItemModel[];

        this._availableConnections = items.filter(
            (item) => item.type === connectionTypeAlias && allowed.has(item.unique),
        );
    }

    #onNameAliasChange(event: UmbChangeEvent) {
        const target = event.target as HTMLElement & {
            value?: string;
            alias: string;
            autoGenerateAlias?: boolean;
        };
        const nameChanged = (target.value ?? "") !== this._name;
        this._name = target.value ?? "";
        this._alias = target.alias;

        // The input regenerates the alias from the name on every keystroke, which would replace the
        // unique alias the workspace assigned and trip the duplicate check when two steps share a
        // name. Keep auto-generated aliases unique; a hand-typed alias is left as entered.
        if (nameChanged && target.autoGenerateAlias) {
            this._alias = this.#makeAliasUnique(this._alias);
            target.alias = this._alias;
        }
    }

    #makeAliasUnique(alias: string): string {
        if (!alias) return alias;

        const usedAliases = new Set(
            (this.data?.automationContext?.steps ?? [])
                .filter((s) => s.id !== this.data?.stepId)
                .map((s) => s.alias?.toLowerCase())
                .filter(Boolean),
        );
        if (!usedAliases.has(alias.toLowerCase())) return alias;

        let suffix = 2;
        while (usedAliases.has(`${alias}${suffix}`.toLowerCase())) suffix++;
        return `${alias}${suffix}`;
    }

    #onErrorBehaviorChange(event: UUISelectEvent) {
        this._errorBehavior = (event.target as UUISelectElement).value as StepErrorBehaviorModel;
    }

    #onRetryIntervalChange(event: UUIInputEvent) {
        this._retryInterval = (event.composedPath()[0] as UUIInputElement).value.toString();
    }

    #onMaxRetriesChange(event: UUIInputEvent) {
        this._maxRetries = (event.composedPath()[0] as UUIInputElement).value.toString();
    }

    #onSettingsChange(event: CustomEvent<SettingsChangeDetail>) {
        this._settings = event.detail.settings;
    }

    #onConnectionChange(event: UUISelectEvent) {
        const next = (event.target as UUISelectElement).value as string;
        this._connectionId = next === "" ? null : next;
    }

    #onConnectionModeChange(event: Event) {
        const checked = (event.target as HTMLElement & { checked: boolean }).checked;
        this._connectionMode = checked ? "binding" : "picker";
    }

    #onConnectionBindingChange(event: Event) {
        const dataset = event.target as UmbPropertyDatasetElement;
        const value = dataset.value.find((v) => v.alias === CONNECTION_BINDING_ALIAS)?.value;
        this._connectionBinding = typeof value === "string" ? value : "";
    }

    /**
     * Cross-references the alias against sibling steps in the automation — a check the alias
     * field's own validators can't express, since duplication isn't a property of this field's
     * value alone. Surfaced through the same validation-message channel as server errors — the
     * "server" type is required: UmbBindServerValidationToFormControl only renders that type
     * inline, filtering out "client" (reserved for the field's own local validators) — so it
     * renders under the field bound to "$.name" and blocks the shared validate() call.
     */
    #checkDuplicateAlias() {
        this.#validationContext.messages.removeMessagesByTypeAndPath("server", "$.name");

        const alias = this._alias.trim().toLowerCase();
        if (!alias) return;

        const isDuplicate = (this.data?.automationContext?.steps ?? []).some(
            (s) => s.id !== this.data?.stepId && s.alias?.toLowerCase() === alias,
        );
        if (isDuplicate) {
            this.#validationContext.messages.addMessage(
                "server",
                "$.name",
                this.localize.term("uaAutomation_stepAliasDuplicate"),
            );
        }
    }

    /**
     * Guards against maxRetries values that would otherwise be silently mangled: `Number(...)`
     * on invalid input (e.g. a stray "-") produces `NaN`, which serializes to `null` and quietly
     * changes the step's behaviour to "retry indefinitely" instead of respecting what was typed.
     * Blocks submission via the same "server"-type validation-message channel as the alias check.
     */
    #checkMaxRetries() {
        this.#validationContext.messages.removeMessagesByTypeAndPath("server", "$.maxRetries");

        const raw = this._maxRetries.trim();
        if (!raw) return;

        const parsed = Number.parseInt(raw, 10);
        if (!Number.isInteger(parsed) || parsed < 0 || String(parsed) !== raw) {
            this.#validationContext.messages.addMessage(
                "server",
                "$.maxRetries",
                this.localize.term("uaAutomation_stepMaxRetriesInvalid"),
            );
        }
    }

    async #onSubmit() {
        this.#checkDuplicateAlias();
        this.#checkMaxRetries();

        try {
            await this.#validationContext.validate();
        } catch {
            // Validation failed (e.g. a required field is empty) — keep the modal open
            // so the field-level errors stay visible.
            return;
        }
        // Only the active mode is saved: the server rejects a step with both a connection and a binding.
        const isBound = this._connectionMode === "binding";
        this.value = {
            name: this._name.trim(),
            alias: this._alias.trim() || null,
            settings: this._settings,
            connectionId: isBound ? null : this._connectionId,
            connectionBinding: isBound ? this._connectionBinding.trim() || null : null,
            errorBehavior: this._errorBehavior,
            retryInterval: this._retryInterval.trim() || null,
            maxRetries: this._maxRetries.trim() ? Number.parseInt(this._maxRetries, 10) : null,
        };
        this.modalContext?.submit();
    }

    #onCancel() {
        this.modalContext?.reject();
    }

    override render() {
        if (!this.data) return html``;

        // Only surface the connection picker when the workspace has a real choice to offer, or
        // when the step already binds its connection (so a saved binding is never hidden).
        const hasConnectionChoice = this._availableConnections.length >= 2 || !!this.data.connectionBinding;

        return html`
            <umb-body-layout .headline=${this.data.actionName}>
                <div id="content">
                    ${this.#renderDetailsBox()}
                    ${hasConnectionChoice ? this.#renderConnectionBox() : nothing}
                    ${hasConnectionChoice
                        ? html`<uui-box headline=${this.localize.term("uaLabels_settings")}>
                              ${this.#renderSettingsForm(true)}
                          </uui-box>`
                        : this.#renderSettingsForm(false)}
                </div>
                <div slot="actions">
                    <uui-button
                        label=${this.localize.term("uaGeneral_close")}
                        @click=${this.#onCancel}
                    ></uui-button>
                    <uui-button
                        look="primary"
                        color="positive"
                        label=${this.localize.term("uaGeneral_save")}
                        ?disabled=${!this._bindingSourcesLoaded}
                        @click=${this.#onSubmit}
                    ></uui-button>
                </div>
            </umb-body-layout>
        `;
    }

    // `noBox` avoids nesting uui-boxes when the settings form is already inside one;
    // ua-settings-form otherwise wraps each group in its own uui-box.
    #renderSettingsForm(noBox: boolean) {
        if (!this._bindingSourcesLoaded) return html`<uui-loader></uui-loader>`;

        return html`
            <ua-settings-form
                label-on-top
                ?no-box=${noBox}
                .fields=${this.data!.schema.fields}
                .values=${this._settings}
                .bindingSources=${this._bindingSources}
                .workspaceId=${this.data!.workspaceId}
                @ua:settings-change=${this.#onSettingsChange}
            ></ua-settings-form>
        `;
    }

    #renderDetailsBox() {
        // Compensate is hidden until compensation steps exist. A step that already has it saved
        // still shows it (as legacy) so the value is displayed truthfully and never silently changed.
        const errorBehaviorOptions = [
            ...(["Retry", "Suspend", "Terminate"] as const).map((value) => ({
                name: this.localize.term(`uaAutomation_stepErrorBehavior${value}`),
                value,
                selected: value === this._errorBehavior,
            })),
            ...(this._errorBehavior === "Compensate"
                ? [
                      {
                          name: this.localize.term("uaAutomation_stepErrorBehaviorCompensateLegacy"),
                          value: "Compensate",
                          selected: true,
                      },
                  ]
                : []),
        ];

        return html`
            <uui-box>
                <umb-property-layout label=${this.localize.term("uaLabels_name")} orientation="vertical" mandatory>
                    <umb-input-with-alias
                        slot="editor"
                        .value=${this._name}
                        .alias=${this._alias}
                        placeholder=${this.localize.term("uaPlaceholders_enterName")}
                        alias-pattern="^[a-zA-Z][a-zA-Z0-9]*$"
                        ?auto-generate-alias=${this.data?.isNew}
                        required
                        @change=${this.#onNameAliasChange}
                        ${umbBindToValidation(this, "$.name", this._name)}
                    ></umb-input-with-alias>
                </umb-property-layout>
                <umb-property-layout
                    label=${this.localize.term("uaLabels_errorBehavior")}
                    description=${this.localize.term("uaAutomation_stepErrorBehaviorDescription")}
                    orientation="vertical"
                >
                    <uui-select
                        label=${this.localize.term("uaLabels_errorBehavior")}
                        slot="editor"
                        .options=${errorBehaviorOptions}
                        @change=${this.#onErrorBehaviorChange}
                    ></uui-select>
                </umb-property-layout>
                ${this._errorBehavior === "Retry" ? this.#renderRetryFields() : nothing}
            </uui-box>
        `;
    }

    #renderRetryFields() {
        return html`
            <umb-property-layout
                label=${this.localize.term("uaLabels_retryInterval")}
                description=${this.localize.term("uaAutomation_stepRetryIntervalDescription")}
                orientation="vertical"
            >
                <uui-input
                    label=${this.localize.term("uaLabels_retryInterval")}
                    slot="editor"
                    .value=${this._retryInterval}
                    placeholder="00:00:30"
                    @input=${this.#onRetryIntervalChange}
                ></uui-input>
            </umb-property-layout>
            <umb-property-layout
                label=${this.localize.term("uaLabels_maxRetries")}
                description=${this.localize.term("uaAutomation_stepMaxRetriesDescription")}
                orientation="vertical"
            >
                <uui-input
                    label=${this.localize.term("uaLabels_maxRetries")}
                    slot="editor"
                    type="number"
                    min="0"
                    .value=${this._maxRetries}
                    @input=${this.#onMaxRetriesChange}
                    ${umbBindToValidation(this, "$.maxRetries", this._maxRetries)}
                ></uui-input>
            </umb-property-layout>
        `;
    }

    #renderConnectionBox() {
        return html`
            <uui-box headline=${this.localize.term("uaLabels_connection")}>
                ${this.#renderConnectionModeToggle()}
                ${this._connectionMode === "binding" ? this.#renderConnectionBinding() : this.#renderConnectionPicker()}
            </uui-box>
        `;
    }

    /**
     * Same switch as `ua-bindable-editor`: one fixed label with the toggle carrying yes/no. Unlike
     * that editor it is shown even when there are no binding sources: the connection box only
     * appears when there is a real choice to make, and an expression can still be typed by hand,
     * e.g. a webhook payload field or a manual trigger, neither of which has an output schema.
     */
    #renderConnectionModeToggle() {
        const label = this.localize.term("uaBindings_useBinding");
        return html`
            <umb-input-toggle
                id="connection-mode"
                .showLabels=${true}
                .labelOff=${label}
                .labelOn=${label}
                ?checked=${this._connectionMode === "binding"}
                @change=${this.#onConnectionModeChange}
            ></umb-input-toggle>
        `;
    }

    /**
     * Renders the binding as an `umb-property` with the binding text box editor, so the standard
     * "Insert binding" property action (which reads `bindingSources` from the property config) works.
     */
    #renderConnectionBinding() {
        return html`
            <umb-property-dataset
                .value=${[{ alias: CONNECTION_BINDING_ALIAS, value: this._connectionBinding }]}
                @change=${this.#onConnectionBindingChange}
            >
                <umb-property
                    label=${this.localize.term("uaAutomation_stepConnectionBindingLabel")}
                    description=${escapeUfmExpressions(this.localize.term("uaAutomation_stepConnectionBindingDescription"))}
                    alias=${CONNECTION_BINDING_ALIAS}
                    data-path=${`$.${CONNECTION_BINDING_ALIAS}`}
                    property-editor-ui-alias=${BINDING_TEXT_BOX_UI_ALIAS}
                    .appearance=${{ labelOnTop: true }}
                    .validation=${{
                        // Binding mode with an empty box would save as auto-resolve without saying so.
                        mandatory: true,
                        mandatoryMessage: this.localize.string("This field is required"),
                    }}
                    .config=${[
                        { alias: "bindingSources", value: this._bindingSources },
                        { alias: "placeholder", value: "${ loop.item.id }" },
                    ]}
                ></umb-property>
            </umb-property-dataset>
        `;
    }

    #renderConnectionPicker() {
        const options = [
            {
                name: this.localize.term("uaAutomation_stepConnectionAutoResolve"),
                value: "",
                selected: this._connectionId === null,
            },
            ...this._availableConnections.map((c) => ({
                name: c.name,
                value: c.unique,
                selected: c.unique === this._connectionId,
            })),
        ];

        return html`
            <p class="description">
                ${this.localize.term("uaAutomation_stepConnectionDescription")}
            </p>
            <uui-select
                label=${this.localize.term("uaLabels_connection")}
                .options=${options}
                @change=${this.#onConnectionChange}
            ></uui-select>
        `;
    }

    static override styles = [
        css`
            #content {
                display: flex;
                flex-direction: column;
                gap: var(--uui-size-layout-1);
            }
            .description {
                margin: 0 0 var(--uui-size-space-4) 0;
                color: var(--uui-color-text-alt);
            }
            uui-select {
                width: 100%;
            }
            #connection-mode {
                display: block;
                margin-bottom: var(--uui-size-space-4);
                font-size: var(--uui-type-small-size, 12px);
            }
            /* Match ua-settings-form so the Details rows sit on the same rhythm as the
               settings fields below. */
            umb-property-layout {
                --uui-size-layout-1: var(--uui-size-space-2);
            }
        `,
    ];
}

export default UaNodeSettingsModalElement;

declare global {
    interface HTMLElementTagNameMap {
        "ua-node-settings-modal": UaNodeSettingsModalElement;
    }
}
