export const MEDIA_TYPE_PICKER_UI_ALIAS = "Umb.Automate.MediaTypePicker";

const mediaTypePicker: UmbExtensionManifest = {
    type: "propertyEditorUi",
    alias: MEDIA_TYPE_PICKER_UI_ALIAS,
    name: "Automate Media Type Picker",
    element: () => import("./media-type-picker.element.js"),
    meta: {
        label: "Media Type Picker",
        icon: "icon-picture",
        group: "Automate",
    },
};

export const mediaTypePickerManifests: UmbExtensionManifest[] = [mediaTypePicker];
