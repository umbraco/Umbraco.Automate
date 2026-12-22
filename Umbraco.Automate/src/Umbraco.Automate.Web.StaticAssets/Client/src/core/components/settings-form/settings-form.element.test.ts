import { expect, fixture, html, nextFrame, waitUntil } from "@open-wc/testing";
import { customElement, html as litHtml, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbChangeEvent } from "@umbraco-cms/backoffice/event";
import { umbExtensionsRegistry } from "@umbraco-cms/backoffice/extension-registry";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import "@umbraco-cms/backoffice/property";
import { UmbFormControlMixin, UmbValidationContext } from "@umbraco-cms/backoffice/validation";
import type { EditableModelFieldDescriptorModel } from "../../../api/types.gen.js";
import type { UaSettingsFormElement } from "./settings-form.element.js";
import "./settings-form.element.js";

const IGNORING_EDITOR_UI_ALIAS = "Ua.Test.IgnoresMandatory";
const ENFORCING_EDITOR_UI_ALIAS = "Ua.Test.EnforcesMandatory";

@customElement("ua-test-settings-form-host")
class TestHostElement extends UmbLitElement {
    override render() {
        return litHtml`<slot></slot>`;
    }
}

/** Ignores `mandatory`, like the CMS's Document Type picker. */
@customElement("ua-test-ignoring-editor")
class IgnoringEditorElement extends UmbLitElement {
    @property({ attribute: false })
    value?: unknown;
}

/** A form control that enforces `mandatory` itself, like the package's own pickers. */
@customElement("ua-test-enforcing-editor")
class EnforcingEditorElement extends UmbFormControlMixin<unknown, typeof UmbLitElement, undefined>(
    UmbLitElement,
    undefined,
) {
    @property({ type: Boolean })
    mandatory?: boolean;

    @property({ type: String })
    mandatoryMessage?: string;

    constructor() {
        super();
        this.addValidator(
            "valueMissing",
            () => this.mandatoryMessage ?? "missing",
            () => !!this.mandatory && !this.value,
        );
        // A rule of the editor's own, like a number editor's minimum.
        this.addValidator(
            "rangeUnderflow",
            () => "below minimum",
            () => typeof this.value === "number" && this.value > 0 && this.value < 5,
        );
    }
}

const editorManifests: UmbExtensionManifest[] = [
    {
        type: "propertyEditorUi",
        alias: IGNORING_EDITOR_UI_ALIAS,
        name: "Test editor that ignores mandatory",
        element: IgnoringEditorElement,
        meta: { label: "Ignoring", icon: "icon-document", group: "Test" },
    },
    {
        type: "propertyEditorUi",
        alias: ENFORCING_EDITOR_UI_ALIAS,
        name: "Test editor that enforces mandatory",
        element: EnforcingEditorElement,
        meta: { label: "Enforcing", icon: "icon-document", group: "Test" },
    },
];

function field(
    key: string,
    overrides: Partial<EditableModelFieldDescriptorModel> = {},
): EditableModelFieldDescriptorModel {
    return {
        key,
        label: key,
        editorUiAlias: IGNORING_EDITOR_UI_ALIAS,
        isRequired: true,
        sortOrder: 0,
        supportsBindings: false,
        isSensitive: false,
        valueKind: "String",
        ...overrides,
    } as EditableModelFieldDescriptorModel;
}

/** The editor the form renders for a field, or undefined while there is none. */
function editorFor(form: UaSettingsFormElement, key: string) {
    const umbProperty = form.shadowRoot?.querySelector(`umb-property[alias="${key}"]`);
    return umbProperty?.shadowRoot?.querySelector<HTMLElement & { value?: unknown }>(
        "ua-test-ignoring-editor, ua-test-enforcing-editor",
    );
}

/** Changes a field the way an editor does: set its own value, then fire `change`. */
function edit(form: UaSettingsFormElement, key: string, value: unknown) {
    const editor = editorFor(form, key)!;
    editor.value = value;
    editor.dispatchEvent(new UmbChangeEvent());
}

/** Adds a form to the host and waits for its editors. */
async function mountForm(
    host: TestHostElement,
    fields: EditableModelFieldDescriptorModel[],
    values: Record<string, unknown>,
    shownKeys = fields.map((f) => f.key),
) {
    const form = document.createElement("ua-settings-form");
    form.fields = fields;
    form.values = values;
    host.appendChild(form);

    await waitUntil(() => shownKeys.every((key) => editorFor(form, key)), "the editors did not render");

    return form;
}

/** Mounts the form under a real validation context and waits for its editors. */
async function renderForm(
    fields: EditableModelFieldDescriptorModel[],
    values: Record<string, unknown> = {},
    shownKeys?: string[],
) {
    const host = await fixture<TestHostElement>(html`<ua-test-settings-form-host></ua-test-settings-form-host>`);
    const context = new UmbValidationContext(host);
    const form = await mountForm(host, fields, values, shownKeys);

    /** What the save button does: true when validation lets the save through. */
    const passes = () =>
        context.validate().then(
            () => true,
            () => false,
        );
    const messages = () => context.messages.getMessages().map(({ type, path }) => ({ type, path }));

    return { host, form, passes, messages };
}

describe("ua-settings-form required fields", () => {
    before(() => umbExtensionsRegistry.registerMany(editorManifests));

    after(() => umbExtensionsRegistry.unregisterMany(editorManifests.map((m) => m.alias)));

    describe("with an empty required field on an editor that ignores mandatory", () => {
        for (const [name, value] of [
            ["undefined", undefined],
            ["null", null],
            ["an empty string", ""],
        ] as const) {
            it(`refuses ${name}`, async () => {
                const { passes } = await renderForm([field("target")], { target: value });

                expect(await passes()).to.equal(false);
            });

            it(`reports one client message at the field for ${name}`, async () => {
                const { passes, messages } = await renderForm([field("target")], { target: value });

                await passes();

                expect(messages()).to.deep.equal([{ type: "client", path: "$.target" }]);
            });
        }
    });

    describe("with an empty optional field", () => {
        it("allows the save", async () => {
            const { passes } = await renderForm([field("target", { isRequired: false })]);

            expect(await passes()).to.equal(true);
        });
    });

    describe("with an empty required field behind visibleWhen", () => {
        const fields = [
            field("mode", { isRequired: false }),
            field("target", { visibleWhen: { key: "mode", values: ["advanced"] }, sortOrder: 1 }),
        ];
        const renderHidden = () => renderForm(fields, { mode: "basic" }, ["mode"]);

        async function show(form: UaSettingsFormElement) {
            edit(form, "mode", "advanced");
            await waitUntil(() => editorFor(form, "target"), "the field was not shown");
        }

        async function hide(form: UaSettingsFormElement) {
            edit(form, "mode", "basic");
            await waitUntil(() => !editorFor(form, "target"), "the field was not hidden");
        }

        it("allows the save while hidden", async () => {
            const { passes } = await renderHidden();

            expect(await passes()).to.equal(true);
        });

        it("refuses the save once shown", async () => {
            const { form, passes } = await renderHidden();
            await passes();

            await show(form);

            expect(await passes()).to.equal(false);
        });

        it("allows the save once hidden again", async () => {
            const { form, passes } = await renderHidden();
            await show(form);
            await passes();

            await hide(form);

            expect(await passes()).to.equal(true);
        });

        it("removes its message once hidden again", async () => {
            const { form, passes, messages } = await renderHidden();
            await show(form);
            await passes();
            expect(messages()).to.have.length(1);

            await hide(form);

            expect(messages()).to.deep.equal([]);
        });
    });

    describe("with an empty required field on an editor that enforces mandatory", () => {
        it("reports the problem once", async () => {
            const { passes, messages } = await renderForm([
                field("target", { editorUiAlias: ENFORCING_EDITOR_UI_ALIAS }),
            ]);

            await passes();

            expect(messages()).to.deep.equal([{ type: "client", path: "$.target" }]);
        });
    });

    describe("with a required field holding a value that only looks empty", () => {
        for (const [name, value] of [
            ["an empty list", []],
            ["false", false],
            ["zero", 0],
        ] as const) {
            it(`allows ${name}`, async () => {
                const { passes } = await renderForm([field("target")], { target: value });

                expect(await passes()).to.equal(true);
            });
        }
    });

    describe("with a required field holding a binding", () => {
        it("allows the save", async () => {
            const { passes } = await renderForm([field("target")], { target: "${ trigger.contentKey }" });

            expect(await passes()).to.equal(true);
        });
    });

    describe("when a refused field is filled", () => {
        async function fillAfterRefusal() {
            const rendered = await renderForm([field("target")]);
            await rendered.passes();
            expect(rendered.messages()).to.have.length(1);

            edit(rendered.form, "target", "picked");

            return rendered;
        }

        it("clears the message", async () => {
            const { messages } = await fillAfterRefusal();

            await waitUntil(() => messages().length === 0, "the message stayed");
        });

        it("allows the save", async () => {
            const { form, passes } = await fillAfterRefusal();
            await form.updateComplete;

            expect(await passes()).to.equal(true);
        });
    });

    describe("when the save is refused", () => {
        it("lets an editor that is a form control focus itself", async () => {
            const { form, passes } = await renderForm([
                field("target", { editorUiAlias: ENFORCING_EDITOR_UI_ALIAS }),
            ]);
            const editor = editorFor(form, "target") as EnforcingEditorElement;
            let focused = false;
            editor.focusFirstInvalidElement = () => (focused = true);

            await passes();

            expect(focused).to.equal(true);
        });

        it("scrolls to a field whose editor is not a form control", async () => {
            const { form, passes } = await renderForm([field("target")]);
            const umbProperty = form.shadowRoot!.querySelector<HTMLElement>('umb-property[alias="target"]')!;
            let scrolledTo: unknown;
            umbProperty.scrollIntoView = (options) => (scrolledTo = options);

            await passes();
            await nextFrame();

            expect(scrolledTo).to.deep.equal({ block: "center" });
        });

        it("scrolls to a field whose editor is a form control with nothing to focus", async () => {
            const { form, passes } = await renderForm([
                field("target", { editorUiAlias: ENFORCING_EDITOR_UI_ALIAS }),
            ]);
            const umbProperty = form.shadowRoot!.querySelector<HTMLElement>('umb-property[alias="target"]')!;
            let scrolledTo: unknown;
            umbProperty.scrollIntoView = (options) => (scrolledTo = options);

            await passes();
            await nextFrame();

            expect(scrolledTo).to.deep.equal({ block: "center" });
        });

        it("does not scroll to a field whose editor takes focus after a render", async () => {
            const { form, passes } = await renderForm([
                field("target", { editorUiAlias: ENFORCING_EDITOR_UI_ALIAS }),
            ]);
            const umbProperty = form.shadowRoot!.querySelector<HTMLElement>('umb-property[alias="target"]')!;
            const editor = editorFor(form, "target") as EnforcingEditorElement;
            const input = editor.shadowRoot!.appendChild(document.createElement("input"));
            // uui-input waits for its own render before it focuses.
            editor.focusFirstInvalidElement = async () => {
                await editor.updateComplete;
                input.focus();
            };
            let scrolled = false;
            umbProperty.scrollIntoView = () => (scrolled = true);

            await passes();
            await nextFrame();

            expect(scrolled).to.equal(false);
        });
    });

    describe("with a required value the editor itself finds invalid", () => {
        for (const [name, value] of [
            ["a number below the editor's minimum", 1],
            ["a switched off toggle", false],
        ] as const) {
            it(`refuses and keeps the editor's message for ${name}`, async () => {
                const { passes, messages } = await renderForm(
                    [field("target", { editorUiAlias: ENFORCING_EDITOR_UI_ALIAS })],
                    { target: value },
                );

                await passes();

                expect(await passes()).to.equal(false);
                expect(messages()).to.deep.equal([{ type: "client", path: "$.target" }]);
            });
        }

        const fields = [
            field("mode", { isRequired: false }),
            field("target", {
                editorUiAlias: ENFORCING_EDITOR_UI_ALIAS,
                visibleWhen: { key: "mode", values: ["advanced"] },
                sortOrder: 1,
            }),
        ];

        for (const [name, validateFirst] of [
            ["after a refused save", true],
            ["before any save", false],
        ] as const) {
            it(`does not block the save once the field is hidden ${name}`, async () => {
                const { form, passes, messages } = await renderForm(fields, { mode: "advanced", target: 10 });
                edit(form, "target", 1);
                // What leaving a touched field does.
                (editorFor(form, "target") as EnforcingEditorElement).checkValidity();
                await waitUntil(() => messages().length === 1, "the editor reported nothing");
                if (validateFirst) await passes();
                expect(messages()).to.have.length(1);

                edit(form, "mode", "basic");
                await waitUntil(() => !editorFor(form, "target"), "the field was not hidden");

                expect(messages()).to.deep.equal([]);
                expect(await passes()).to.equal(true);
            });
        }
    });

    // A workspace tab switch takes the form away and builds a new one on return, under the same
    // validation context.
    describe("when the form is removed after a refused save", () => {
        async function removeAfterRefusal() {
            const rendered = await renderForm([field("target")]);
            await rendered.passes();
            rendered.form.remove();
            return rendered;
        }

        it("still refuses the save", async () => {
            const { passes } = await removeAfterRefusal();

            expect(await passes()).to.equal(false);
        });

        it("allows the save once the field is filled in a new form", async () => {
            const { host, passes, messages } = await removeAfterRefusal();
            const form = await mountForm(host, [field("target")], {});

            edit(form, "target", "picked");
            await form.updateComplete;

            expect(await passes()).to.equal(true);
            expect(messages()).to.deep.equal([]);
        });
    });
});
