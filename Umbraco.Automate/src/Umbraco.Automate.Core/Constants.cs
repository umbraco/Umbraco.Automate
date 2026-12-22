namespace Umbraco.Automate.Core;

/// <summary>
/// Constants for the Umbraco Automate package.
/// </summary>
public static class Constants
{
    /// <summary>
    /// The package name used for registration and identification.
    /// </summary>
    public const string PackageName = "Umbraco.Automate";

    /// <summary>
    /// The prefix applied to all database migration names.
    /// </summary>
    public const string DatabaseMigrationPrefix = "UmbracoAutomate_";

    /// <summary>
    /// Names of the HTTP clients registered by Umbraco.Automate. Shared by every outbound call
    /// the package makes — actions, notification channels and the Run Script action's
    /// <c>fetch</c> — so they all pick up the same SSRF-protected handler.
    /// </summary>
    public static class HttpClients
    {
        /// <summary>
        /// The default client. Follows redirects.
        /// </summary>
        public const string Default = "UmbracoAutomate";

        /// <summary>
        /// A non-redirecting variant, used when a caller must observe the redirect response
        /// itself (e.g. <c>fetch</c> with <c>redirect: "manual"</c>).
        /// </summary>
        public const string NoRedirect = "UmbracoAutomateNoRedirect";
    }

    /// <summary>
    /// Aliases of the property editor UIs Umbraco.Automate registers for settings fields, for use
    /// as the editor UI alias of a settings field. Provider packages can point their own
    /// fields at these to get the same editors.
    /// </summary>
    public static class EditorUiAliases
    {
        /// <summary>
        /// Editor for a field holding a media key: a media picker. Honours the
        /// <c>validationLimit</c> and <c>folderFilter</c> (<c>filesOnly</c>, <c>filesAndFolders</c>,
        /// <c>foldersOnly</c>) config. Must match the manifest alias in
        /// core/components/media-key-picker/manifests.ts.
        /// </summary>
        public const string MediaKeyPicker = "Umb.Automate.MediaKeyPicker";

        /// <summary>
        /// Editor for a field holding an element key: a Library element picker that stores one key.
        /// Honours the <c>folderOnly</c> config (boolean): true picks a folder, otherwise an element.
        /// Must match the manifest alias in core/components/element-key-picker/manifests.ts.
        /// </summary>
        public const string ElementKeyPicker = "Umb.Automate.ElementKeyPicker";

        /// <summary>
        /// Editor for a field holding document type keys: the CMS document type picker, but one that
        /// enforces a required field. Honours the <c>validationLimit</c>, <c>onlyPickElementTypes</c>
        /// and <c>onlyPickDocumentTypes</c> config; when both pick flags are set, element types win.
        /// Must match the manifest alias in
        /// core/components/document-type-picker/manifests.ts.
        /// </summary>
        public const string DocumentTypePicker = "Umb.Automate.DocumentTypePicker";

        /// <summary>
        /// Editor for a field holding media type keys: the CMS media type picker, but one that
        /// enforces a required field. Honours the <c>validationLimit</c> config.
        /// Must match the manifest alias in
        /// core/components/media-type-picker/manifests.ts.
        /// </summary>
        public const string MediaTypePicker = "Umb.Automate.MediaTypePicker";
    }

    /// <summary>
    /// Section constants for Umbraco.Automate.
    /// </summary>
    internal static class Sections
    {
        /// <summary>
        /// The section manifest alias. Must match the frontend manifest alias in section/constants.ts.
        /// </summary>
        public const string Automate = "Ua.Section.Automate";
    }
}
