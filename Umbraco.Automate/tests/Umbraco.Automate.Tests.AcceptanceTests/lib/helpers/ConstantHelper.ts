export class ConstantHelper {
  /* Backoffice section tab label. Matched case-insensitively by getByRole, so this is the
   * localised label from lang/en.ts (#uaSections_automate), not the section alias. */
  public static readonly sections = {
    automate: 'Automation'
  };

  /* Section alias and pathname, from src/section/constants.ts in the client. */
  public static readonly section = {
    alias: 'Ua.Section.Automate',
    pathname: 'automation'
  };

  public static readonly api = {
    basePath: '/umbraco/automate/management/api/v1/'
  };

  /* A workspace with this service account key is accepted by the server and is what the client
   * itself scaffolds a new workspace with, but it does not resolve to a user — so automations
   * in that workspace have no execution identity and cannot run. */
  public static readonly emptyGuid = '00000000-0000-0000-0000-000000000000';

  /* Automate's own custom elements. These are the stable selectors: Automate components do
   * not carry the CMS `data-mark` attribute, so getByTestId does not reach them. */
  public static readonly elements = {
    dashboard: 'ua-automate-dashboard',
    automationTree: 'umb-tree',
    nodePickerModal: 'ua-node-picker-modal',
    nodeSettingsModal: 'ua-node-settings-modal',
    triggerSettingsModal: 'ua-trigger-settings-modal',
    bindingPickerModal: 'ua-binding-picker-modal',
    emailAddressInput: 'ua-input-email-address',
    runsTable: 'ua-runs-table',
    runDetailModal: 'ua-run-detail-modal',
    approvalDashboard: 'ua-approval-dashboard',
    approvalDecisionModal: 'ua-approval-decision-modal',
    edgeFilterModal: 'ua-edge-filter-modal',
    automationCanvas: 'ua-automation-canvas',
    connectionTypePickerModal: 'ua-connection-type-picker-modal',
    oauthEditor: 'umb-automate-property-editor-ui-oauth',
    /* CMS pickers the settings form opens (not Automate's own). */
    treePickerModal: 'umb-tree-picker-modal',
    /* Umbraco 19 opens documents in their own picker (Browse and Search tabs), not the tree picker. */
    documentPickerModal: 'umb-document-picker-modal',
    mediaPickerModal: 'umb-media-picker-modal'
  };

  /* Trigger and step type aliases, as the catalogue API reports them. */
  public static readonly triggers = {
    manual: 'umbracoAutomate.manual',
    contentSaved: 'umbracoAutomate.contentSaved',
    elementSaved: 'umbracoAutomate.elementSaved',
    elementPublished: 'umbracoAutomate.elementPublished',
    elementUnpublished: 'umbracoAutomate.elementUnpublished',
    elementBatchSaved: 'umbracoAutomate.elementBatchSaved'
  };

  /* Settings keys of the Library element triggers: the camelCase of ElementSavedTriggerSettings'
   * properties. */
  public static readonly elementTriggerSettings = {
    elementTypes: 'elementTypes',
    onAutomationOriginatedEvent: 'onAutomationOriginatedEvent'
  };

  public static readonly actions = {
    createContent: 'umbracoAutomate.createContent',
    createMedia: 'umbracoAutomate.createMedia',
    delay: 'umbracoAutomate.delay',
    findContent: 'umbracoAutomate.findContent',
    getContent: 'umbracoAutomate.getContent',
    getContentProperty: 'umbracoAutomate.getContentProperty',
    getElement: 'umbracoAutomate.getElement',
    getElementProperty: 'umbracoAutomate.getElementProperty',
    createElement: 'umbracoAutomate.createElement',
    updateElementProperty: 'umbracoAutomate.updateElementProperty',
    publishElement: 'umbracoAutomate.publishElement',
    unpublishElement: 'umbracoAutomate.unpublishElement',
    getMedia: 'umbracoAutomate.getMedia',
    getMediaProperty: 'umbracoAutomate.getMediaProperty',
    updateContentProperty: 'umbracoAutomate.updateContentProperty',
    updateMediaProperty: 'umbracoAutomate.updateMediaProperty',
    httpRequest: 'umbracoAutomate.httpRequest',
    logMessage: 'umbracoAutomate.logMessage',
    moveContent: 'umbracoAutomate.moveContent',
    moveMedia: 'umbracoAutomate.moveMedia',
    publishContent: 'umbracoAutomate.publishContent',
    requestApproval: 'umbracoAutomate.requestApproval',
    runScript: 'umbracoAutomate.runScript',
    sendEmail: 'umbracoAutomate.sendEmail',
    setVariable: 'umbracoAutomate.setVariable',
    startAutomation: 'umbracoAutomate.startAutomation',
    forEach: 'umbracoAutomate.forEach',
    slackSendMessage: 'slack.sendMessage',
    if: 'umbracoAutomate.if',
    switch: 'umbracoAutomate.switch',
    while: 'umbracoAutomate.while',
    parallel: 'umbracoAutomate.parallel'
  };

  /* The outcome keys Get Content declares, and the handle id the canvas gives an unnamed
   * ("Any result") line. Mirror ANY_RESULT_HANDLE in model-to-flow.ts in the client. */
  public static readonly outcomes = {
    success: 'success',
    notFound: 'notFound',
    parentNotFound: 'parentNotFound',
    propertyNotFound: 'propertyNotFound',
    elementTypeNotFound: 'elementTypeNotFound',
    anyResult: '__any__'
  };

  /* English exit labels, from lang/en.ts (uaOutcomes, uaOutcomeExits). The outcome-exit specs are
   * about these labels, so they are the one place besides the section tab where the suite asserts
   * on translated text. `withDefault` adds the "(default)" mark the canvas appends to the default
   * exit, so specs never spell that suffix out. */
  public static readonly outcomeLabels = {
    found: 'Found',
    notFound: 'Not found',
    propertyNotFound: 'Property not found',
    updated: 'Updated',
    created: 'Created',
    folderNotFound: 'Folder not found',
    elementTypeNotFound: 'Element type not found',
    anyResult: 'Any result',
    missing: 'Missing outcome',
    exitTaken: 'Exit taken',
    withDefault: (label: string): string => `${label} (default)`
  };

  /* English text of the left-to-right canvas's labels, from lang/en.ts (uaCanvas_*, and the exit
   * rows' labels). The canvas-localization spec is about this text, so specs take it from here and
   * never spell it out. `oldLayoutNotice` is the notice's sentence, without its Tidy up button. */
  public static readonly canvasLabels = {
    ifTrue: 'True',
    ifFalse: 'False',
    approved: 'Approved',
    rejected: 'Rejected',
    body: 'Body',
    done: 'Done',
    tidyUp: 'Tidy up',
    oldLayoutNotice: 'This automation is laid out top to bottom.'
  };

  /* English exit tooltips, from an outcome's description (lang/en.ts, uaOutcomes). */
  public static readonly outcomeDescriptions = {
    propertyFound: 'The item and the property were both found.'
  };

  /* The publish error for a line from an outcome its step no longer declares (S5 AC5). */
  public static staleOutcomeError(stepName: string, outcome: string): string {
    return `Step '${stepName}' has a connection from outcome '${outcome}', which the step no longer has. Reconnect or remove it.`;
  }

  /* Source handle ids on branching and container nodes. Mirror model-to-flow.ts in the client. */
  public static readonly handles = {
    ifTrue: 'true',
    ifFalse: 'false',
    approved: 'approved',
    rejected: 'rejected',
    body: 'body',
    done: 'done'
  };

  /* Settings keys of the Library element actions: the camelCase of each settings class's
   * properties (GetElementSettings, CreateElementSettings, ...). */
  public static readonly elementSettings = {
    element: 'elementKey',
    folder: 'folderKey',
    elementType: 'elementType'
  };

  /* Settings keys of the Content Type and Media Type fields: the camelCase of
   * CreateContentSettings.ContentType and CreateMediaSettings.MediaType. */
  public static readonly typeSettings = {
    contentType: 'contentType',
    mediaType: 'mediaType'
  };

  /* The step picker's group headlines. The action attributes set them in code (`Group = "Library"`),
   * so they are not translations. Groups sort by name, which puts Library between Content and Media. */
  public static readonly pickerGroups = { content: 'Content', library: 'Library', media: 'Media' };

  /* The publish error for an action whose section the service account lacks (AutomationService). */
  public static readonly requiresSectionAccess = /requires section access/;

  /* Extension aliases. The CMS renders workspace and entity actions with
   * `data-mark="workspace-action:<alias>"` / `"entity-action:<alias>"`, which getByTestId reaches —
   * a stable handle on Automate's own actions that does not depend on their localised label. */
  public static readonly extensions = {
    runNowEntityAction: 'UmbracoAutomate.EntityAction.Automation.RunNow',
    deleteAutomationEntityAction: 'UmbracoAutomate.EntityAction.Automation.Delete',
    testConnectionWorkspaceAction: 'UmbracoAutomate.WorkspaceAction.Connection.Test'
  };

  /* Entity types, from src/automation/entity.ts and src/workspace-management/entity.ts. */
  public static readonly entityTypes = {
    automation: 'ua:automation',
    automationRoot: 'ua:automation-root',
    automationGroup: 'ua:automation-group',
    /* The parent to create an automation under when it belongs to a workspace. Passing
     * `automationRoot` instead leaves the new automation's workspaceId as the empty Guid. */
    workspace: 'ua:workspace',
    workspaceRoot: 'ua:workspace-root',
    workspaceMgmt: 'ua:workspace-mgmt',
    workspaceMgmtRoot: 'ua:workspace-mgmt-root'
  };
}
