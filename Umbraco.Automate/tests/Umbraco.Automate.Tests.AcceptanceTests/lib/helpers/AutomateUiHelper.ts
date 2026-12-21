import { Locator, Page, expect } from '@playwright/test';
import { ConstantHelper } from './ConstantHelper';

/**
 * The Page Object Model for the Automate backoffice.
 *
 * Route every Automate UI interaction through this class. Do not inline raw locators or
 * `page.*` calls in a spec for anything this covers — when a flow is missing, add a method
 * here instead, so any hardening (force clicks, retry loops) stays in one place.
 *
 * **Navigate by URL, not by clicking the sidebar.** The sidebar's create buttons sit under the
 * resizable `umb-split-panel` divider, which intermittently intercepts pointer events, so a
 * normal click silently no-ops and a later wait hangs. The route patterns below mirror
 * `paths.ts` in the client and are stable.
 */
/** An outcome as the catalogue and outcomes endpoints return it (`label` may be a `#term`). */
export type StubbedOutcome = { key: string; label: string; isDefault: boolean };

/** A rectangle in unzoomed canvas (React Flow) units: the node's top-left corner and its size. */
export type FlowRect = { x: number; y: number; width: number; height: number };

/** Which edge of its node a handle sits on. */
export type HandleSide = 'left' | 'right' | 'top' | 'bottom';

export type CanvasCorner = 'top-left' | 'top-right' | 'bottom-left' | 'bottom-right';

/* A spot on a line: a fraction of its length, flow px from an end, or the middle of its riser. */
export type EdgeSpot = { fraction: number } | { fromStart: number } | { fromEnd: number } | { riser: true };

export class AutomateUiHelper {
  page: Page;

  constructor(page: Page) {
    this.page = page;
  }

  /* --- Routes -------------------------------------------------------------------------- */

  private sectionPath(): string {
    return `/umbraco/section/${ConstantHelper.section.pathname}`;
  }

  automationCreateUrl(parentEntityType: string, parentUnique: string): string {
    return `${this.sectionPath()}/workspace/ua:automation/create/${parentEntityType}/${parentUnique}`;
  }

  automationEditUrl(id: string): string {
    return `${this.sectionPath()}/workspace/ua:automation/edit/${id}`;
  }

  automationRunsUrl(id: string): string {
    return `${this.automationEditUrl(id)}/view/runs`;
  }

  automationNotificationsUrl(id: string): string {
    return `${this.automationEditUrl(id)}/view/notifications`;
  }

  /* A run's own workspace, from src/run/workspace/run/paths.ts. `view` is the workspace view's
   * pathname: `details` or `canvas`. */
  runWorkspaceUrl(runId: string, view: 'details' | 'canvas' = 'canvas'): string {
    return `${this.sectionPath()}/workspace/ua:run/edit/${runId}/view/${view}`;
  }

  /* The Approvals dashboard, from src/approval/dashboard/manifests.ts (pathname `approvals`). */
  approvalDashboardUrl(): string {
    return `${this.sectionPath()}/dashboard/approvals`;
  }

  connectionCreateUrl(connectionType: string): string {
    return `${this.sectionPath()}/workspace/ua:connection/create/${connectionType}`;
  }

  connectionEditUrl(id: string): string {
    return `${this.sectionPath()}/workspace/ua:connection/edit/${id}`;
  }

  sectionUrl(): string {
    return this.sectionPath();
  }

  connectionRootUrl(): string {
    return `${this.sectionPath()}/workspace/ua:connection-root/edit/null`;
  }

  workspaceCreateUrl(): string {
    return `${this.sectionPath()}/workspace/ua:workspace-mgmt/create`;
  }

  workspaceEditUrl(id: string): string {
    return `${this.sectionPath()}/workspace/ua:workspace-mgmt/edit/${id}`;
  }

  workspaceRootUrl(): string {
    return `${this.sectionPath()}/workspace/ua:workspace-mgmt-root/edit/null`;
  }

  /* --- Locators ------------------------------------------------------------------------ */

  get dashboard(): Locator {
    return this.page.locator(ConstantHelper.elements.dashboard);
  }

  get sectionSidebar(): Locator {
    return this.page.locator('umb-section-sidebar');
  }

  get workspaceEditor(): Locator {
    return this.page.locator('umb-workspace-editor');
  }

  /* The back arrow in the workspace (management) editor header. */
  get workspaceEditorBackButton(): Locator {
    return this.page.locator('ua-workspace-mgmt-workspace-editor #header > uui-button');
  }

  get nameInput(): Locator {
    return this.page.getByRole('textbox', { name: 'Name', exact: true });
  }

  /* The automation editor's name field itself (not its inner textbox). UUI reflects `pristine`
   * on it and clears it once validation has checked the field, which is when it shows invalid. */
  get automationNameField(): Locator {
    return this.page.locator('ua-automation-workspace-editor uui-input#name');
  }

  get aliasInput(): Locator {
    return this.page.getByRole('textbox', { name: 'Alias', exact: true });
  }

  get saveButton(): Locator {
    return this.page.getByRole('button', { name: 'Save', exact: true });
  }

  get saveAndPublishButton(): Locator {
    return this.page.getByRole('button', { name: 'Save and publish', exact: true });
  }

  get actionsButton(): Locator {
    return this.page.getByRole('button', { name: 'Actions', exact: true });
  }

  get collectionFilter(): Locator {
    return this.page.getByRole('textbox', { name: 'general_filter' });
  }

  /* --- Navigation ---------------------------------------------------------------------- */

  async goToUrl(url: string) {
    await this.page.goto(url);
    await this.page.waitForLoadState('domcontentloaded');
  }

  async waitForDashboard(timeout: number = 30000) {
    await this.dashboard.waitFor({ state: 'visible', timeout });
  }

  async isDashboardVisible() {
    return await this.dashboard.isVisible();
  }

  async waitForWorkspaceEditor(timeout: number = 30000) {
    await this.workspaceEditor.first().waitFor({ state: 'visible', timeout });
  }

  /* Opens an automation from the tree by name. */
  async openAutomationByName(name: string) {
    await this.sectionSidebar.getByLabel(name, { exact: true }).click({ force: true });
    await expect(this.workspaceEditor.first()).toBeVisible();
  }

  /* --- Workspace editor actions -------------------------------------------------------- */

  /* Lit inputs commit on input events; `fill` is reliable here, but the field must be cleared
   * first or the new value is appended to the scaffolded one. */
  async enterName(name: string) {
    await this.nameInput.waitFor({ state: 'visible' });
    await this.nameInput.fill('');
    await this.nameInput.fill(name);
  }

  /* The alias input is read-only until the padlock is released. */
  async enterAlias(alias: string) {
    await this.page.getByRole('button', { name: 'Unlock input' }).click({ force: true });
    await this.aliasInput.fill('');
    await this.aliasInput.fill(alias);
  }

  async clickSave() {
    await this.saveButton.click({ force: true });
  }

  async clickSaveAndPublish() {
    await this.saveAndPublishButton.click({ force: true });
  }

  /* Records every create (POST) of an automation from here on, so a spec can check that
   * client-side validation stopped a save before it reached the server. */
  trackAutomationCreates(): string[] {
    const urls: string[] = [];
    this.page.on('request', (request) => {
      if (request.method() === 'POST' && /\/management\/api\/v1\/automations$/.test(new URL(request.url()).pathname)) {
        urls.push(request.url());
      }
    });
    return urls;
  }

  /**
   * Opens the workspace's Actions menu and clicks the named entry.
   *
   * The entry must be scoped to the menu: an action like "Delete" also exists elsewhere on the
   * page (canvas nodes, membership rows), so an unscoped locator hits a strict-mode violation.
   * The CMS marks the menu with `data-mark="workspace:action-menu-button"`, which is what
   * `testIdAttribute` resolves to.
   */
  async clickAction(actionName: string) {
    await this.actionsButton.click({ force: true });
    await this.page
      .getByTestId('workspace:action-menu-button')
      .getByRole('button', { name: actionName, exact: true })
      .click({ force: true });
  }

  /**
   * Opens the workspace's Actions menu and clicks an entity action by its manifest alias.
   *
   * Prefer this over `clickAction` for Automate's own actions: the CMS marks each entry with
   * `data-mark="entity-action:<alias>"`, so the locator survives a label change or translation.
   */
  async clickEntityAction(alias: string) {
    await this.actionsButton.click({ force: true });
    await this.entityActionInMenu(alias).click({ force: true });
  }

  /* An entity action inside the open workspace Actions menu. Open the menu first. */
  entityActionInMenu(alias: string): Locator {
    return this.page.getByTestId('workspace:action-menu-button').getByTestId(`entity-action:${alias}`);
  }

  /* Opens the workspace Actions menu without choosing anything, to assert on what it offers. */
  async openActionsMenu() {
    await this.actionsButton.click({ force: true });
    // Delete is unconditional, so its presence means the menu has rendered. Entries gated by a
    // condition (Run now, Re-enable) resolve it asynchronously, so let those requests settle
    // before a spec asserts that one is absent.
    await expect(this.entityActionInMenu(ConstantHelper.extensions.deleteAutomationEntityAction)).toBeVisible();
    await this.page.waitForLoadState('networkidle');
  }

  /* A workspace footer action (Save, Test connection, …) by its manifest alias. */
  workspaceAction(alias: string): Locator {
    return this.page.getByTestId(`workspace-action:${alias}`);
  }

  async clickWorkspaceAction(alias: string) {
    await this.workspaceAction(alias).click({ force: true });
  }

  /* The Create button a collection view renders in its toolbar (#297). */
  get collectionCreateButton(): Locator {
    return this.page.locator('umb-collection').getByRole('button', { name: 'Create', exact: true });
  }

  /* --- Modals -------------------------------------------------------------------------- */

  /**
   * Clicks a control inside a sidebar modal.
   *
   * Modals slide in from the side. A forced click while one is still animating fails with
   * "Element is outside of the viewport" — `force` skips the actionability wait that would have
   * covered the animation — so wait for the control to be on screen first.
   */
  async clickInModal(control: Locator) {
    await expect(control).toBeInViewport();
    await control.click({ force: true });
  }

  get nodePickerModal(): Locator {
    return this.page.locator(ConstantHelper.elements.nodePickerModal);
  }

  get nodeSettingsModal(): Locator {
    return this.page.locator(ConstantHelper.elements.nodeSettingsModal);
  }

  /**
   * An entry in the action picker, by its exact name. It is a `uui-ref-node`, so assert on its
   * `disabled` and `detail` attributes (an unavailable action carries its reason in `detail`).
   */
  pickerItem(actionName: string): Locator {
    return this.nodePickerModal.locator(`uui-ref-node[name="${actionName}"]`);
  }

  /**
   * The group headlines in the action picker, in the order shown. A group's headline is a `uui-box`
   * property, not an attribute, so it is read in the page.
   */
  async pickerGroupHeadlines(): Promise<string[]> {
    return await this.nodePickerModal
      .locator('uui-box')
      .evaluateAll((boxes) => boxes.map((box) => (box as HTMLElement & { headline: string }).headline));
  }

  /** The names of the actions listed in the picker's `index`th group. */
  async pickerGroupItemNames(index: number): Promise<(string | null)[]> {
    return await this.nodePickerModal
      .locator('uui-box')
      .nth(index)
      .locator('uui-ref-node')
      .evaluateAll((nodes) => nodes.map((node) => node.getAttribute('name')));
  }

  /**
   * Narrows the action picker with its search box.
   *
   * Waits for the list first: the catalogue loads asynchronously, and a query typed while it is
   * still loading filters an empty list, so the picker shows "No items found" for good.
   */
  async searchPicker(query: string) {
    await this.nodePickerModal.locator('uui-ref-node').first().waitFor({ state: 'visible' });
    await this.nodePickerModal.getByRole('searchbox').fill(query);
  }

  /**
   * Chooses an action in the picker opened by any "Add action" button on the canvas.
   *
   * The list is taller than the modal, and a forced click on an entry below the fold fails with
   * "Element is outside of the viewport" — `force` skips the scroll that would have fixed it. So
   * filter by name first, which also rules out partial matches such as "Get Content" vs
   * "Get Content Property".
   */
  async chooseActionInPicker(actionName: string) {
    await this.searchPicker(actionName);
    await this.clickInModal(this.pickerItem(actionName).getByRole('button').first());
  }

  /**
   * Saves the step settings modal that opens straight after an action is picked.
   *
   * This is not optional: the canvas adds the step provisionally and **rolls it back** if the
   * settings modal is closed without saving. Pick an action whose required fields have defaults
   * (Delay, Run Script, Request Approval, If, While, Parallel) unless the spec fills them in.
   */
  async submitNodeSettings() {
    await this.waitForNodeSettingsForm();
    await this.clickInModal(this.nodeSettingsModal.getByRole('button', { name: 'Save', exact: true }));
    await this.nodeSettingsModal.waitFor({ state: 'detached' });
  }

  /* Opens a step's settings from its node. */
  async openStepSettings(stepId: string) {
    await this.canvasNode(stepId).getByRole('button', { name: 'Settings', exact: true }).click({ force: true });
    await this.nodeSettingsModal.waitFor({ state: 'visible' });
  }

  /**
   * Types into text fields of the open step settings modal, found by label, and saves the modal.
   * A saved step's inputs are named "Field for <label>" and a freshly added step's just "<label>",
   * so both are matched. Lit inputs commit on input events, so a field is cleared before the new value is filled, or the value is appended to what is there.
   */
  async changeStepSettingsAndSave(fields: Record<string, string>) {
    for (const [label, value] of Object.entries(fields)) {
      const field = this.nodeSettingsModal.getByRole('textbox', { name: new RegExp(`^(Field for )?${label}$`) });
      await field.waitFor({ state: 'visible' });
      await field.fill('');
      await field.fill(value);
    }
    await this.clickInModal(this.nodeSettingsModal.getByRole('button', { name: 'Save', exact: true }));
    await this.nodeSettingsModal.waitFor({ state: 'detached' });
  }

  async changeStepSettingAndSave(fieldLabel: string, value: string) {
    await this.changeStepSettingsAndSave({ [fieldLabel]: value });
  }

  get bindingPicker(): Locator {
    return this.page.locator(ConstantHelper.elements.bindingPickerModal).locator('ua-binding-picker');
  }

  /**
   * Opens the binding picker for a binding-enabled field in the step settings modal.
   *
   * The picker is a property action, so it hangs off the field's "View actions" menu
   * (`data-mark="open-property-actions"`) rather than being a button of its own. `fieldIndex`
   * picks among several binding fields; most actions have one.
   */
  async openBindingPicker(fieldIndex: number = 0) {
    // The "View actions" popover occasionally ignores the first click while the settings form is
    // still rendering its property actions, so retry the open until the entry shows.
    const insertBinding = this.page.getByRole('button', { name: 'Insert binding', exact: true }).first();
    await expect(async () => {
      await this.clickInModal(this.nodeSettingsModal.getByTestId('open-property-actions').nth(fieldIndex));
      await expect(insertBinding).toBeVisible({ timeout: 2000 });
    }).toPass({ timeout: 15000 });
    await insertBinding.click({ force: true });
    await this.bindingPicker.waitFor({ state: 'visible' });
    // The picker slides in, and clickInModal's in-viewport check passes mid-slide. A forced click
    // on a leaf that is still moving can land on the modal backdrop instead, which closes the
    // picker with no selection — the field keeps its old value (flaky on CI build 289743).
    await this.waitForStopMoving(this.bindingPicker);
  }

  /**
   * The step aliases the binding picker lists, top to bottom. Only real predecessor steps carry
   * the Step ID chip; the trigger, "Previous" and "Loop" pseudo-sources are skipped.
   */
  async bindingSourceStepAliases(): Promise<string[]> {
    return await this.bindingPicker.locator('uui-box').evaluateAll((boxes) =>
      boxes
        .filter((box) => box.querySelector('code[title="Step ID"]'))
        .map((box) => box.querySelector('code[title="Alias"]')?.textContent?.trim() ?? '')
    );
  }

  /* A leaf of one binding source, e.g. `bindingLeaf('alpha', 'value')`. Its `detail` holds the
   * type and, since #307, the property description. */
  bindingLeaf(stepAlias: string, path: string): Locator {
    return this.bindingPicker
      .locator('uui-box')
      .filter({ has: this.page.locator(`code[title="Alias"]`, { hasText: new RegExp(`^${stepAlias}$`) }) })
      .locator(`uui-ref-node[name="${path}"]`);
  }

  /* The `detail` text of every leaf in the open binding picker. */
  async bindingLeafDetails(): Promise<string[]> {
    return await this.bindingPicker
      .locator('uui-ref-node')
      .evaluateAll((nodes) => nodes.map((node) => node.getAttribute('detail') ?? ''));
  }

  /* Picks a leaf in the open binding picker, which inserts its expression and closes the picker. */
  async chooseBindingLeaf(stepAlias: string, path: string) {
    await this.clickInModal(this.bindingLeaf(stepAlias, path).getByRole('button').first());
    await this.bindingPicker.waitFor({ state: 'detached' });
  }

  /**
   * An email address field in the step settings modal (Send Email's To, Reply-To, CC and BCC),
   * by its settings key. Each address in it is a `uui-tag`.
   */
  emailAddressField(key: string): Locator {
    return this.nodeSettingsModal
      .locator(`umb-property[alias="${key}"]`)
      .locator(ConstantHelper.elements.emailAddressInput);
  }

  /* The tags of an email address field, one per address. */
  emailAddressTags(key: string): Locator {
    return this.emailAddressField(key).locator('uui-tag');
  }

  /* The input of an email address field, where the next address is typed. */
  emailAddressInput(key: string): Locator {
    return this.emailAddressField(key).locator('#input');
  }

  /**
   * Types into an email address field key by key, as a person would, so each comma, semicolon
   * or quote is handled as it is typed rather than in one go.
   */
  async typeEmailAddresses(key: string, text: string) {
    await this.clickInModal(this.emailAddressInput(key));
    await this.emailAddressInput(key).pressSequentially(text);
  }

  /**
   * Opens the binding picker of an email address field. Unlike a text field's, it is a button
   * beside the field rather than a property action, so `openBindingPicker` does not reach it.
   */
  async openEmailAddressBindingPicker(key: string) {
    await this.clickInModal(
      this.nodeSettingsModal.locator(`umb-property[alias="${key}"]`).locator('uui-button[slot="actions"]')
    );
    await this.bindingPicker.waitFor({ state: 'visible' });
    await this.waitForStopMoving(this.bindingPicker);
  }

  get runsTable(): Locator {
    return this.page.locator(ConstantHelper.elements.runsTable);
  }

  get runDetailModal(): Locator {
    return this.page.locator(ConstantHelper.elements.runDetailModal);
  }

  /* One box per step run in the open run detail modal. */
  get runDetailSteps(): Locator {
    return this.runDetailModal.locator('.step-header');
  }

  /* One ua-step-run-detail per step run, in execution order. The trigger row is a separate element. */
  runDetailStep(index: number): Locator {
    return this.runDetailModal.locator('ua-step-run-detail').nth(index);
  }

  /* Expands a step run, then opens one of its tabs. The labels are localised, so tabs are picked
   * by their fixed order in ua-step-run-detail: Details, Input, Output, Logs. Logs only renders
   * when the step wrote log entries, so asking for it on a silent step times out. */
  async openStepRunTab(index: number, tab: 'details' | 'input' | 'output' | 'logs') {
    const step = this.runDetailStep(index);
    await step.locator('.step-header').click();
    await step.locator('uui-tab').nth(['details', 'input', 'output', 'logs'].indexOf(tab)).click();
  }

  /* The expandable trigger row at the top of the run detail modal. It is a role=button div that
   * reports its state through `aria-expanded`. */
  get runDetailTriggerHeader(): Locator {
    return this.runDetailModal.locator('ua-run-trigger-detail div.header');
  }

  /* The trigger row's body, rendered only while the row is expanded. */
  get runDetailTriggerContent(): Locator {
    return this.runDetailModal.locator('ua-run-trigger-detail .content');
  }

  /* A footer button in the open run detail modal (Close, Suspend, Resume, Terminate, Replay).
   * Scoped to the modal's `actions` slot, because step runs render buttons of their own. Which
   * of them shows depends on the run's status, so assert presence and absence here. */
  runDetailAction(label: string): Locator {
    return this.runDetailModal.locator('[slot="actions"]').getByRole('button', { name: label, exact: true });
  }

  /* The run-level error in the open run detail modal's Run Info sidebar. */
  get runDetailError(): Locator {
    return this.runDetailModal.locator('.sidebar .error-output');
  }

  /* The duration shown in a step run's header. */
  runDetailStepDuration(index: number): Locator {
    return this.runDetailStep(index).locator('.step-duration');
  }

  /* The "Exit taken" row of a step run's Details tab. Open the Details tab first. */
  stepRunExitTaken(index: number): Locator {
    return this.runDetailStep(index).locator(`umb-property-layout[label="${ConstantHelper.outcomeLabels.exitTaken}"] [slot="editor"]`);
  }

  /* The open tab's content in a step run. */
  stepRunTabPanel(index: number): Locator {
    return this.runDetailStep(index).locator('.tab-panel');
  }

  /* The runs table links each run by the first eight characters of its id. The link is a
   * button (ua-run-link) because it opens the run modal rather than navigating. */
  runLink(runId: string): Locator {
    return this.runsTable.getByRole('button', { name: runId.slice(0, 8), exact: true });
  }

  async openRun(runId: string) {
    await this.runLink(runId).click({ force: true });
    await this.runDetailModal.waitFor({ state: 'visible' });
  }

  /**
   * The status tag in one run's row of the runs table.
   *
   * The row is found by the link inside it. That inner locator must start from the page, not
   * from `runLink()`: a `has` locator is resolved relative to each candidate row, and `runLink`
   * is rooted at ua-runs-table, which is never inside a row, so it would match nothing.
   */
  runStatusTag(runId: string): Locator {
    const link = this.page.getByRole('button', { name: runId.slice(0, 8), exact: true });
    return this.runsTable.locator('uui-table-row').filter({ has: link }).locator('uui-tag');
  }

  /* --- Dashboards ---------------------------------------------------------------------- */

  /**
   * A run in the Overview dashboard's recent activity, by automation name. The list spans every
   * automation on the site, so the name (unique per test) is what scopes it. The row is a
   * role=button, so it opens the run modal from the keyboard as well as on click.
   */
  recentActivityItem(automationName: string): Locator {
    return this.dashboard
      .locator('.activity-item')
      .filter({ has: this.page.locator('.activity-name', { hasText: automationName }) });
  }

  get approvalDashboard(): Locator {
    return this.page.locator(ConstantHelper.elements.approvalDashboard);
  }

  /**
   * One automation's row on the Approvals dashboard.
   *
   * The dashboard lists every pending approval on the site, and the demo site may hold other
   * automations' approvals, so never act on a row that is not scoped to the spec's own automation.
   */
  approvalRow(automationName: string): Locator {
    return this.approvalDashboard.locator('uui-table-row').filter({ hasText: automationName });
  }

  get approvalDecisionModal(): Locator {
    return this.page.locator(ConstantHelper.elements.approvalDecisionModal);
  }

  /* Opens the decision modal from one automation's row on the Approvals dashboard. */
  async openApprovalReview(automationName: string) {
    await this.approvalRow(automationName).getByRole('button', { name: 'Review', exact: true }).click({ force: true });
    await this.approvalDecisionModal.waitFor({ state: 'visible' });
  }

  /* The connection type picker opened when creating a connection. */
  get connectionTypePickerModal(): Locator {
    return this.page.locator(ConstantHelper.elements.connectionTypePickerModal);
  }

  async chooseConnectionType(typeName: string) {
    const modal = this.connectionTypePickerModal;
    await modal.waitFor({ state: 'visible' });
    await modal.getByRole('button', { name: new RegExp(typeName, 'i') }).first().click({ force: true });
  }

  /* The CMS confirm dialog destructive actions go through. Assert `toHaveCount(0)` on it to prove
   * an action did not ask. */
  get confirmModal(): Locator {
    return this.page.locator('umb-confirm-modal');
  }

  /* Confirms a destructive action in the CMS confirm dialog. */
  async confirmDialog(buttonName: string = 'Delete') {
    const dialog = this.confirmModal;
    await dialog.waitFor({ state: 'visible' });
    await dialog.getByRole('button', { name: buttonName, exact: true }).click({ force: true });
  }

  /* Backs out of the CMS confirm dialog, which should leave the item in place. Waits for the
   * dialog to close, so the caller's next assertion sees the settled state. */
  async cancelDialog() {
    const dialog = this.confirmModal;
    await dialog.waitFor({ state: 'visible' });
    await dialog.getByRole('button', { name: 'Cancel', exact: true }).click({ force: true });
    await dialog.waitFor({ state: 'detached' });
  }

  /* --- Step settings: bindable fields -------------------------------------------------- */

  /* --- Triggers ------------------------------------------------------------------------- */

  get triggerSettingsModal(): Locator {
    return this.page.locator(ConstantHelper.elements.triggerSettingsModal);
  }

  /* One field of the open trigger settings form, by its settings key (`elementTypes`). */
  triggerSettingsField(key: string): Locator {
    return this.triggerSettingsModal.locator(`umb-property[alias="${key}"]`);
  }

  /* The empty-canvas placeholder the trigger node shows until a trigger is chosen. */
  get triggerPlaceholder(): Locator {
    return this.triggerNode.locator('button.ua-node--placeholder');
  }

  /* Opens the trigger picker (`ua-node-picker-modal` in trigger mode) from the empty trigger node. */
  async openTriggerPicker() {
    await this.triggerPlaceholder.click({ force: true });
    await this.nodePickerModal.waitFor({ state: 'visible' });
  }

  async waitForTriggerSettingsForm() {
    await this.triggerSettingsModal.waitFor({ state: 'visible' });
    await this.triggerSettingsModal.locator('ua-settings-form').waitFor({ state: 'attached' });
  }

  /* Opens the settings of the trigger already on the canvas. */
  async openTriggerSettings() {
    await this.triggerNode.getByRole('button', { name: 'Settings', exact: true }).click({ force: true });
    await this.waitForTriggerSettingsForm();
  }

  /* Opens the document type picker of a trigger settings field. */
  async openTriggerDocumentTypePicker(key: string) {
    await this.clickInModal(this.triggerSettingsField(key).locator('uui-button#btn-add'));
    await this.documentPickerModal.waitFor({ state: 'visible' });
  }

  /* Saves the trigger settings modal. Closing it without saving rolls a freshly picked trigger back. */
  async submitTriggerSettings() {
    await this.waitForTriggerSettingsForm();
    await this.clickInModal(this.triggerSettingsModal.locator('[slot="actions"] uui-button[look="primary"]'));
    await this.triggerSettingsModal.waitFor({ state: 'detached' });
  }

  /* One field of the open step settings form, by its settings key (`contentKey`). */
  settingsField(key: string): Locator {
    return this.nodeSettingsModal.locator(`umb-property[alias="${key}"]`);
  }

  /* The wrapper (`ua-bindable-editor`) around a field's picker, present when the field can hold
   * a picked value or a binding. */
  bindableEditor(key: string): Locator {
    return this.settingsField(key).locator('ua-bindable-editor');
  }

  /* The "Use a binding expression" switch's checkbox, for asserting its state. Matches nothing
   * where the form shows no switch, so `toHaveCount(0)` proves its absence. */
  bindingSwitch(key: string): Locator {
    return this.bindableEditor(key).locator('umb-input-toggle input[role="switch"]');
  }

  /* The switch as a whole, which is what to click: the checkbox itself is visually hidden. */
  bindingSwitchHost(key: string): Locator {
    return this.bindableEditor(key).locator('umb-input-toggle');
  }

  async toggleBindingSwitch(key: string) {
    await this.clickInModal(this.bindingSwitchHost(key));
  }

  /* The Monaco editor of a code-editor field (Run Script's Script, Send Email's Body, …). */
  codeEditor(key: string): Locator {
    return this.settingsField(key).locator('.monaco-editor');
  }

  /**
   * Replaces a code-editor field's text by typing it, key by key, as a person would.
   *
   * `fill()` is no use here: Monaco has no `<input>` to fill, and typing is the point when a
   * spec checks that keys like Space reach the editor.
   */
  async typeInCodeEditor(key: string, text: string) {
    const editor = this.codeEditor(key);
    await editor.waitFor({ state: 'visible' });
    await this.waitForStopMoving(this.nodeSettingsModal);
    await this.clickInModal(editor.locator('.view-lines'));
    await expect(editor).toHaveClass(/\bfocused\b/);
    await this.page.keyboard.press('ControlOrMeta+A');
    await this.page.keyboard.type(text);
  }

  /* Presses one key (e.g. `Backspace`) in the code editor `typeInCodeEditor` left focused. */
  async pressInCodeEditor(keyName: string) {
    await this.page.keyboard.press(keyName);
  }

  /* The expression box a field shows in binding mode. */
  bindingExpressionInput(key: string): Locator {
    return this.bindableEditor(key).locator('ua-binding-text-box input');
  }

  async enterBindingExpression(key: string, text: string) {
    await this.bindingExpressionInput(key).fill(text);
  }

  /* The picker's empty state. Used as the "Choose" button, and as the way to tell the picker is empty. */
  pickerChooseButton(key: string): Locator {
    return this.settingsField(key).locator('uui-button#btn-add');
  }

  /* The card a document picker shows for the picked node. Its `name` is the node's name. */
  pickedDocumentCard(key: string): Locator {
    return this.settingsField(key).locator('umb-document-item-ref uui-ref-node');
  }

  /* The cards a media picker shows for the picked items. */
  pickedMediaCards(key: string): Locator {
    return this.settingsField(key).locator('umb-input-media uui-card-media');
  }

  /* Whether the field's own validation reports it as missing. Reads the control's validity
   * state, which is what drives the "required" message, rather than the message's wording. */
  async isFieldMissing(key: string): Promise<boolean> {
    return await this.bindableEditor(key).evaluate((el) => (el as HTMLElement & { validity: ValidityState }).validity.valueMissing);
  }

  /* The card a Library element picker shows for the picked element or folder. `ua-element-key-picker`
   * renders the pick as `umb-entity-item-ref` with the item's key as its id. It stays, in its error
   * state, when the key no longer resolves. */
  pickedElementRef(key: string, elementKey: string): Locator {
    return this.settingsField(key).locator(`umb-entity-item-ref[id="${elementKey}"]`);
  }

  /* The error row the element picker shows when the saved key no longer resolves. */
  elementNotFoundRef(key: string, elementKey: string): Locator {
    return this.pickedElementRef(key, elementKey).locator('uui-ref-node[style*="danger"]');
  }

  /* The Remove button on the element picker's card. */
  removeElementButton(key: string, elementKey: string): Locator {
    return this.pickedElementRef(key, elementKey).locator('uui-action-bar uui-button');
  }

  /* An item listed in the open tree picker modal, by its name. */
  treePickerItem(name: string): Locator {
    return this.documentPickerModal.locator(`uui-menu-item[label="${name}"]`);
  }

  /* Picks a Library element or folder in a field's element picker. Same tree picker modal as `pickDocument`. */
  async pickElement(key: string, elementName: string) {
    await this.pickDocument(key, elementName);
  }

  /* Whether a field that is not wrapped in `ua-bindable-editor` is marked invalid. The CMS sets
   * `invalid` on the field's `umb-property-layout` when validation fails. */
  fieldLayout(key: string): Locator {
    return this.settingsField(key).locator('umb-property-layout');
  }

  /* The open CMS picker a settings field launched. Documents use their own picker on Umbraco 19;
   * Library elements and folders, and document types, still use the tree picker. Both list nodes
   * as `uui-menu-item`s and confirm with the primary button, so one locator serves either. */
  get documentPickerModal(): Locator {
    return this.page.locator(`${ConstantHelper.elements.documentPickerModal}, ${ConstantHelper.elements.treePickerModal}`);
  }

  /**
   * Picks a content node in a field's document picker: opens it, selects the node by name and
   * confirms. Names are the unique ones the spec created, so this cannot hit a look-alike.
   */
  async pickDocument(key: string, nodeName: string) {
    await this.openDocumentPicker(key);
    await this.selectInDocumentPicker(nodeName);
    await this.confirmDocumentPicker();
  }

  /* The three steps of `pickDocument`, for a spec that has to act between selecting and confirming. */
  async openDocumentPicker(key: string) {
    await this.clickInModal(this.pickerChooseButton(key));
    await this.documentPickerModal.waitFor({ state: 'visible' });
  }

  async selectInDocumentPicker(nodeName: string) {
    await this.clickInModal(this.documentPickerModal.locator(`uui-menu-item[label="${nodeName}"]`));
  }

  async confirmDocumentPicker() {
    await this.clickInModal(this.documentPickerModal.locator('uui-button[look="primary"]'));
    await this.documentPickerModal.waitFor({ state: 'detached' });
  }

  get mediaPickerModal(): Locator {
    return this.page.locator(ConstantHelper.elements.mediaPickerModal);
  }

  /* A card in the open media picker, by the media item's key. Each carries `data-mark="media:<key>"`. */
  mediaPickerCard(mediaKey: string): Locator {
    return this.mediaPickerModal.getByTestId(`media:${mediaKey}`);
  }

  /* Opens a field's media picker and waits for its first level to render. */
  async openMediaPicker(key: string) {
    await this.clickInModal(this.pickerChooseButton(key));
    await this.mediaPickerModal.waitFor({ state: 'visible' });
    await this.mediaPickerModal.locator('uui-card-media').first().waitFor({ state: 'visible' });
  }

  /* Opens a folder card in the media picker, which lists its children in place. */
  async enterMediaPickerFolder(folderKey: string) {
    await this.clickInModal(this.mediaPickerCard(folderKey));
  }

  /* Selects an item in the media picker and confirms. */
  async pickMedia(mediaKey: string) {
    await this.clickInModal(this.mediaPickerCard(mediaKey));
    await this.clickInModal(this.mediaPickerModal.locator('uui-button[look="primary"]'));
    await this.mediaPickerModal.waitFor({ state: 'detached' });
  }

  /* Clicks Save in the step settings and returns straight away, so a spec can assert the modal
   * stayed open because a field failed validation. `submitNodeSettings` is the one that waits
   * for it to close. */
  async attemptSaveNodeSettings() {
    await this.waitForNodeSettingsForm();
    await this.clickInModal(this.nodeSettingsModal.locator('[slot="actions"] uui-button[look="primary"]'));
  }

  /* The step settings hold back their form, and keep Save disabled, until the binding sources
   * have loaded. Save is force-clicked, so it has to wait for the form or the click is lost. */
  async waitForNodeSettingsForm() {
    await this.nodeSettingsModal.waitFor({ state: 'visible' });
    await this.nodeSettingsModal.locator('ua-settings-form').waitFor({ state: 'attached' });
  }

  /* Closes the step settings without saving, as the modal's Close button does. */
  async closeNodeSettings() {
    await this.clickInModal(this.nodeSettingsModal.locator('[slot="actions"] uui-button:not([look="primary"])'));
    await this.nodeSettingsModal.waitFor({ state: 'detached' });
  }

  /* --- Request stubs ------------------------------------------------------------------- */

  /**
   * Answers every request matching `pattern` with a 500, and returns the matching unroute.
   *
   * Error states are provoked this way rather than by breaking real data, so nothing on the shared
   * site is touched. Call the returned function before any cleanup that goes through the page.
   */
  async failRequests(pattern: string): Promise<() => Promise<void>> {
    const handler = (route: import('@playwright/test').Route) =>
      // A ProblemDetails body, as the server sends: the backoffice only reads `title` from a body
      // that also has `type` and `status`, so a bare `{ title }` would surface as the status text.
      route.fulfill({
        status: 500,
        contentType: 'application/problem+json',
        body: JSON.stringify({ type: 'Error', title: 'Stubbed failure', status: 500 }),
      });
    await this.page.route(pattern, handler);
    return async () => await this.page.unroute(pattern, handler);
  }

  /**
   * Makes `actionAlias` an action with dynamic outcomes, and answers its outcomes endpoint from
   * `resolve`. No built-in action has dynamic outcomes yet, so the editor is exercised by rewriting
   * a real catalogue item and standing in for the endpoint.
   *
   * `resolve` receives the settings the editor posted and returns the outcomes to answer with, or
   * `null` to answer with a 500. It is called per request, so a spec can change its answer part
   * way through. Call before navigating to the automation.
   */
  async stubDynamicOutcomes(
    actionAlias: string,
    resolve: (settings: Record<string, unknown>) => StubbedOutcome[] | null
  ) {
    await this.page.route('**/umbraco/automate/management/api/v1/catalogue/actions**', async (route) => {
      const response = await route.fetch();
      const body = await response.json();
      const items: any[] = Array.isArray(body) ? body : body.items;
      const target = items.find((item) => item.alias === actionAlias);
      if (!target) {
        throw new Error(`Action "${actionAlias}" is not in the catalogue to make dynamic.`);
      }
      target.hasDynamicOutcomes = true;
      target.outcomes = [];
      await route.fulfill({ response, json: body });
    });

    await this.page.route(
      `**/umbraco/automate/management/api/v1/catalogue/step-types/${actionAlias}/outcomes`,
      async (route) => {
        const outcomes = resolve(route.request().postDataJSON()?.settings ?? {});
        if (outcomes === null) {
          await route.fulfill({
            status: 500,
            contentType: 'application/problem+json',
            body: JSON.stringify({ type: 'Error', title: 'Stubbed failure', status: 500 })
          });
          return;
        }
        await route.fulfill({ status: 200, json: outcomes });
      }
    );
  }

  /**
   * Holds every request matching `pattern` for `ms` before sending it on, and returns the matching
   * unroute. Used to open a window a fast local site never shows, e.g. a panel used while the data
   * it depends on is still loading.
   */
  async delayRequests(pattern: string, ms: number): Promise<() => Promise<void>> {
    const handler = async (route: import('@playwright/test').Route) => {
      await new Promise((resolve) => setTimeout(resolve, ms));
      // The page may have navigated away during the delay, which aborts the request.
      await route.continue().catch(() => {});
    };
    await this.page.route(pattern, handler);
    return async () => await this.page.unroute(pattern, handler);
  }

  /**
   * Makes one action field declare a different editor, by rewriting the catalogue answer the step
   * settings read. No installed action names an editor that is not registered, so this is the way
   * to reach the "editor package missing" case without breaking real data. Call before navigating.
   */
  async stubActionFieldEditor(actionAlias: string, fieldKey: string, editorUiAlias: string) {
    await this.page.route('**/umbraco/automate/management/api/v1/catalogue/actions**', async (route) => {
      const response = await route.fetch();
      const body = await response.json();
      const actions: any[] = Array.isArray(body) ? body : body.items ?? [];
      const field = actions
        .find((action) => action.alias === actionAlias)
        ?.settingsSchema?.fields?.find((f: any) => f.key === fieldKey);
      if (!field) {
        throw new Error(`Field "${fieldKey}" of "${actionAlias}" is not in the catalogue answer.`);
      }
      field.editorUiAlias = editorUiAlias;
      await route.fulfill({ response, json: body });
    });
  }

  /* --- Connections: OAuth ------------------------------------------------------------- */

  get oauthEditor(): Locator {
    return this.page.locator(ConstantHelper.elements.oauthEditor);
  }

  /* The warning the OAuth editor shows once the browser has blocked its sign-in popup. */
  get oauthPopupBlockedWarning(): Locator {
    return this.oauthEditor.locator('.popup-blocked-warning');
  }

  /* The "Authenticate with <provider>" button — the editor's primary button when disconnected. */
  async clickAuthenticate() {
    const button = this.oauthEditor.locator('.oauth-state > uui-button[look="primary"]');
    await expect(button).toBeEnabled();
    await button.click({ force: true });
  }

  async clickContinueInThisTab() {
    await this.oauthPopupBlockedWarning.locator('uui-button').click({ force: true });
  }

  /**
   * Makes the OAuth editor believe its provider is configured, by answering the status endpoint.
   *
   * The demo site has no Slack client id/secret, so the real answer is "not configured", which
   * disables Authenticate before any popup logic runs. Call before navigating to the connection.
   */
  async stubOAuthProviderConfigured() {
    await this.page.route('**/umbraco/automate/oauth/status/**', (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ isConfigured: true }) })
    );
  }

  /* Makes `window.open` return null for every page load — what a blocked popup looks like to the
   * page. Call before navigating. */
  async blockPopups() {
    await this.page.addInitScript(() => {
      window.open = () => null;
    });
  }

  /**
   * Intercepts the OAuth challenge navigation so it never reaches the real provider, and resolves
   * with the request once the page makes it. Answers with an empty page on the site's origin, so
   * the tab's sessionStorage stays readable afterwards.
   */
  interceptOAuthChallenge(): Promise<import('@playwright/test').Request> {
    const pattern = '**/umbraco/automate/oauth/challenge/**';
    const requested = this.page.waitForRequest(pattern);
    void this.page.route(pattern, (route) =>
      route.fulfill({ status: 200, contentType: 'text/html', body: '<!doctype html><title>challenge</title>' })
    );
    return requested;
  }

  /* The nonce the same-tab flow stored for a provider (see nonceStorageKey in the editor). */
  async storedOAuthNonce(provider: string): Promise<string | null> {
    return await this.page.evaluate(
      (key) => sessionStorage.getItem(key),
      `umb-automate-oauth-nonce:${provider.toLowerCase()}`
    );
  }

  /* --- Canvas -------------------------------------------------------------------------- */

  /**
   * A canvas node, located by its step id.
   *
   * xyflow tags nodes with `data-testid="rf__node-<id>"`, but `playwright.config.ts` sets
   * `testIdAttribute: 'data-mark'` for the CMS backoffice, so `getByTestId` will NOT find
   * these. Match the attribute directly.
   */
  canvasNode(stepId: string): Locator {
    return this.page.locator(`[data-testid="rf__node-${stepId}"]`);
  }

  /* Selects a node with a single click on its type label, away from its Settings/Delete buttons
   * (which stop the click, so they never select it). */
  async selectCanvasNode(stepId: string) {
    await this.canvasNode(stepId).locator('.ua-node__type').click({ force: true });
    await expect(this.canvasNode(stepId)).toHaveClass(/\bselected\b/);
  }

  get triggerNode(): Locator {
    return this.page.locator('[data-testid="rf__node-__trigger__"]');
  }

  /* The id xyflow gives the trigger node. Pass it to `addActionFromNode` to add from the trigger. */
  static readonly triggerNodeId = '__trigger__';
  private static readonly exitRowSelector = '.ua-node__switch-case';
  private static readonly exitLabelSelector = '.ua-node__switch-case-label';

  /* Waits until the canvas has rendered the saved graph, not just the React Flow shell. */
  async waitForCanvas(timeout: number = 30000) {
    await this.triggerNode.waitFor({ state: 'visible', timeout });
  }

  get automationCanvas(): Locator {
    return this.page.locator(ConstantHelper.elements.automationCanvas);
  }

  /* Removes the canvas element from the page and puts it back in the same place, as moving it would. */
  async reattachCanvas() {
    await this.automationCanvas.evaluate((canvas) => {
      const parent = canvas.parentNode!;
      const next = canvas.nextSibling;
      canvas.remove();
      parent.insertBefore(canvas, next);
    });
  }

  /* The "Add action" button on a node, optionally for one branch ("Add action — rejected"). */
  addActionButton(stepId: string, branch?: string): Locator {
    const label = branch ? `Add action — ${branch}` : 'Add action';
    return this.canvasNode(stepId).getByRole('button', { name: label, exact: true });
  }

  /* Presses a node's "+". It ignores the pointer until its node is hovered, as for a person. */
  async clickAddAction(stepId: string, branch?: string) {
    await this.canvasNode(stepId).hover();
    await this.addActionButton(stepId, branch).click();
  }

  /**
   * Adds an action from a node's own "Add action" button and chooses it in the picker. `branch`
   * targets a branching node's outcome, e.g. "approved" or "body", which renders as
   * "Add action — approved". Follow with `submitNodeSettings()`, or the step is rolled back.
   */
  async addActionFromNode(stepId: string, actionName: string, branch?: string) {
    await this.clickAddAction(stepId, branch);
    await this.chooseActionInPicker(actionName);
  }

  /**
   * A connection handle on a node. xyflow renders handles as `.react-flow__handle` with the
   * handle id in `data-handleid` (`true`, `false`, `approved`, `body`, …). Unnamed handles — a
   * plain action's single output, and every node's input — carry no id, so omit `handleId`.
   */
  canvasHandle(stepId: string, type: 'source' | 'target', handleId?: string): Locator {
    const byId = handleId ? `[data-handleid="${handleId}"]` : '';
    return this.canvasNode(stepId).locator(`.react-flow__handle.${type}${byId}`);
  }

  /**
   * Draws a connection between two existing steps by dragging from a source handle to the
   * target's input handle.
   *
   * This is the one canvas gesture with no button equivalent: every "+" creates a **new** step,
   * so wiring a branch into a step that is already on the canvas (a merge) needs a real drag.
   * The mouse is moved in steps because xyflow only starts a connection after pointer movement.
   */
  async connectHandles(sourceStepId: string, sourceHandleId: string | undefined, targetStepId: string) {
    const source = await this.canvasHandle(sourceStepId, 'source', sourceHandleId).boundingBox();
    const target = await this.canvasHandle(targetStepId, 'target').boundingBox();
    if (!source || !target) {
      throw new Error(`Could not locate handles to connect ${sourceStepId} → ${targetStepId}.`);
    }

    await this.page.mouse.move(source.x + source.width / 2, source.y + source.height / 2);
    await this.page.mouse.down();
    await this.page.mouse.move(target.x + target.width / 2, target.y + target.height / 2, { steps: 15 });
    await this.page.mouse.up();
  }

  /* An edge, by the accessible name xyflow gives it ("Edge from <source> to <target>"). */
  canvasEdge(sourceStepId: string, targetStepId: string): Locator {
    return this.page.getByRole('group', { name: `Edge from ${sourceStepId} to ${targetStepId}`, exact: true });
  }

  /* --- Canvas: outcome exits ------------------------------------------------------------ */

  /* The right-edge exit rows of an action that declares outcomes, in render order. */
  outcomeExits(stepId: string): Locator {
    return this.canvasNode(stepId).locator(AutomateUiHelper.exitRowSelector);
  }

  /* One exit row, found by the handle it carries (the outcome key, or `ConstantHelper.outcomes.anyResult`). */
  outcomeExit(stepId: string, handleId: string): Locator {
    return this.outcomeExits(stepId).filter({ has: this.page.locator(`[data-handleid="${handleId}"]`) });
  }

  /* The toast the backoffice raises for a failed request (`color="danger"`). */
  get errorNotification(): Locator {
    return this.page.locator('uui-toast-notification[color="danger"]');
  }

  /* The both-paths warning on a node, shown while an Any result line and a named line both leave it. */
  outcomeWarning(stepId: string): Locator {
    return this.canvasNode(stepId).locator('.ua-node__warning');
  }

  /**
   * Removes a line by selecting it and pressing Delete, as the canvas's `deleteKeyCode` allows.
   * Edges carry their own toolbar too, but it renders outside the edge, so with several lines on
   * the canvas there is no way to tell whose Delete button is whose.
   */
  async deleteEdge(sourceStepId: string, targetStepId: string) {
    const edge = this.canvasEdge(sourceStepId, targetStepId);
    await this.selectEdge(sourceStepId, targetStepId);
    await this.page.keyboard.press('Delete');
    await expect(edge).toHaveCount(0);
  }

  /**
   * Selects a line by clicking on it. The click lands on a point along the line, not on the edge's
   * bounding box (its centre is usually empty space), and tries a few points until xyflow reports
   * the edge selected, as another line or a node can cover any one point.
   */
  async selectEdge(sourceStepId: string, targetStepId: string) {
    const edge = this.canvasEdge(sourceStepId, targetStepId);
    for (const fraction of [0.25, 0.75, 0.4, 0.6]) {
      const point = await this.pointOnEdge(sourceStepId, targetStepId, fraction);
      await this.page.mouse.click(point.x, point.y);
      try {
        await expect(edge).toHaveClass(/selected/, { timeout: 500 });
        return;
      } catch {
        // Something else was under that point; try the next one.
      }
    }
    throw new Error(`Could not select the line from ${sourceStepId} to ${targetStepId}.`);
  }

  /* A point on a line, in page coordinates, `fraction` of the way along it. */
  private async pointOnEdge(sourceStepId: string, targetStepId: string, fraction: number) {
    return await this.pointOnEdgeAt(sourceStepId, targetStepId, { fraction });
  }

  /**
   * A point on a line, in page coordinates: a fraction of the way along it, a distance in flow px
   * from either end, or the middle of its longest vertical run (the riser of a stepped line).
   */
  async pointOnEdgeAt(sourceStepId: string, targetStepId: string, where: EdgeSpot) {
    return await this.canvasEdge(sourceStepId, targetStepId)
      .locator('path.react-flow__edge-interaction')
      .evaluate((path: SVGPathElement, spot: EdgeSpot) => {
        const total = path.getTotalLength();
        let at = total / 2;
        if ('fraction' in spot) at = total * spot.fraction;
        else if ('fromStart' in spot) at = spot.fromStart;
        else if ('fromEnd' in spot) at = total - spot.fromEnd;
        else {
          let runStart = 0;
          let best = { length: 0, mid: total / 2 };
          for (let length = 1; length <= total + 1; length++) {
            const here = path.getPointAtLength(Math.min(length, total));
            const was = path.getPointAtLength(length - 1);
            if (Math.abs(here.x - was.x) > 0.5 || length > total) {
              if (length - 1 - runStart > best.length) best = { length: length - 1 - runStart, mid: (length - 1 + runStart) / 2 };
              runStart = length;
            }
          }
          at = best.mid;
        }
        const onPath = path.getPointAtLength(at);
        const matrix = path.getScreenCTM()!;
        return {
          x: matrix.a * onPath.x + matrix.c * onPath.y + matrix.e,
          y: matrix.b * onPath.x + matrix.d * onPath.y + matrix.f
        };
      }, where);
  }

  /* Resolves once the toolbar's position has been the same for about 300 ms of animation frames. */
  private async waitForToolbarToSettle(toolbar: Locator) {
    await toolbar.evaluate(
      (element) =>
        new Promise<void>((resolve) => {
          let last = '';
          let same = 0;
          const tick = () => {
            const r = element.getBoundingClientRect();
            const key = `${r.x},${r.y}`;
            same = key === last ? same + 1 : 0;
            last = key;
            if (same >= 18) resolve();
            else requestAnimationFrame(tick);
          };
          tick();
        })
    );
  }

  /**
   * Hovers a spot on a line and reports where its toolbar opened: whether the toolbar's box holds
   * the pointer (or the line's hit band around it), and which steps, handles or "+" buttons it overlaps.
   */
  async hoverEdgeAndMeasureToolbar(sourceStepId: string, targetStepId: string, where: EdgeSpot) {
    const point = await this.pointOnEdgeAt(sourceStepId, targetStepId, where);
    await this.page.mouse.move(point.x, point.y);
    const toolbar = this.page.locator('.ua-edge__actions--visible');
    await expect(toolbar).toHaveCount(1);
    // Wait until the toolbar has stopped moving, so the box is where it will stay.
    await this.waitForToolbarToSettle(toolbar);
    const box = (await toolbar.boundingBox())!;
    // The line's hit band is 20 flow px wide, so 10 flow px either side of the pointer.
    const band =
      10 *
      (await this.canvasEdge(sourceStepId, targetStepId)
        .locator('path.react-flow__edge-interaction')
        .evaluate((path: SVGPathElement) => path.getScreenCTM()!.a));
    const overlaps = await this.page
      .locator('.react-flow__node, .react-flow__handle, .ua-node__add-action')
      .evaluateAll(
        (elements, b) =>
          elements
            .map((element) => ({ name: element.className.toString().split(' ')[0], r: element.getBoundingClientRect() }))
            .filter(({ r }) => r.width > 0 && r.left < b.x + b.width && b.x < r.right && r.top < b.y + b.height && b.y < r.bottom)
            .map(({ name }) => name),
        box
      );
    return {
      // Within the line's half hit band of the pointer: a click anywhere on the line must reach it.
      pointerInsideToolbar:
        point.x > box.x - band && point.x < box.x + box.width + band && point.y > box.y - band && point.y < box.y + box.height + band,
      overlaps
    };
  }

  /**
   * Hovers a spot on a line and clicks it once, with no retry, so a toolbar opening under the
   * pointer (and taking the click) shows up as the line not being selected.
   */
  async clickEdgeOnce(sourceStepId: string, targetStepId: string, where: EdgeSpot) {
    const point = await this.pointOnEdgeAt(sourceStepId, targetStepId, where);
    await this.page.mouse.move(point.x, point.y);
    const toolbar = this.page.locator('.ua-edge__actions--visible');
    await expect(toolbar).toHaveCount(1);
    await this.waitForToolbarToSettle(toolbar);
    await this.page.mouse.click(point.x, point.y);
  }

  /**
   * Presses "Insert action" on one line's toolbar, which opens the action picker to insert a step
   * onto that line. Follow with `chooseActionInPicker()` and the step's settings.
   */
  async clickEdgeInsert(sourceStepId: string, targetStepId: string, fraction: number = 0.5) {
    await this.clickEdgeToolbarButton(sourceStepId, targetStepId, 'Insert action', fraction);
  }

  /**
   * Presses one button ("Insert action", "Add filter", "Delete connection") on a line's toolbar.
   *
   * A line's toolbar renders outside the line, with nothing tying the two together, so hovering the
   * line (at `fraction` of the way along it, the midpoint by default) shows its toolbar and the
   * visible one is the one pressed.
   */
  async clickEdgeToolbarButton(sourceStepId: string, targetStepId: string, name: string, fraction: number = 0.5) {
    const point = await this.pointOnEdge(sourceStepId, targetStepId, fraction);
    // A real pointer click: Playwright fails it if a handle or another element covers the button.
    await this.page.mouse.move(point.x, point.y);
    // The toolbar is opacity 0 (and inert) until the line is hovered; Playwright counts opacity 0 as
    // visible, so wait for the one that is actually shown.
    const toolbar = this.page.locator('.ua-edge__actions--visible');
    await expect(toolbar).toHaveCount(1);
    await toolbar.getByRole('button', { name, exact: true }).click();
  }

  /* Moves the pointer onto a line, `fraction` of the way along it, as a hover that would show its toolbar. */
  async hoverEdge(sourceStepId: string, targetStepId: string, fraction: number = 0.5) {
    const point = await this.pointOnEdge(sourceStepId, targetStepId, fraction);
    await this.page.mouse.move(point.x, point.y);
  }

  /* The source handles of a node: its exits, whichever side they are on. */
  canvasSourceHandles(stepId: string): Locator {
    return this.canvasNode(stepId).locator('.react-flow__handle.source');
  }

  get edgeFilterModal(): Locator {
    return this.page.locator(ConstantHelper.elements.edgeFilterModal);
  }

  /**
   * Opens the filter modal of the one edge that already has a filter.
   *
   * Only a filtered edge renders its filter button in the active state, which is what picks it
   * out; an automation with several filtered edges needs a locator scoped to `canvasEdge()`.
   */
  async openActiveEdgeFilter() {
    await this.page.locator('.ua-edge__actions .ua-action-bar__btn--active').click({ force: true });
    await this.edgeFilterModal.waitFor({ state: 'visible' });
    // The first click into this modal is usually a small icon button (Remove group), and
    // `clickInModal`'s in-viewport check passes while the modal is still sliding, so a forced
    // click lands where the button was a frame ago and is silently lost. Wait for it to stop.
    await this.waitForStopMoving(this.edgeFilterModal);
  }

  /* Waits until an element's position has been the same for two reads in a row — the end of a
   * slide-in animation, which no attribute or event on the modal reports. */
  async waitForStopMoving(locator: Locator) {
    let previous = '';
    await expect
      .poll(
        async () => {
          const box = JSON.stringify(await locator.boundingBox());
          const settled = box === previous && box !== 'null';
          previous = box;
          return settled;
        },
        { intervals: [100] }
      )
      .toBe(true);
  }

  /* --- Canvas: left-to-right layout ----------------------------------------------------- *
   *
   * Handles, exit rows, geometry, gestures, Tidy up and the old-layout notice.
   *
   * Geometry is in unzoomed canvas units read from React Flow's node transforms, so a result does
   * not change with the zoom or the pan. In a right-to-left canvas a node's transform is still its
   * top-left corner; saved positions are in a mirrored "logical" space, so only left-to-right
   * specs compare these with saved positions.
   *
   * Locators for things the canvas renders (chosen here so the components render to them):
   *   - an exit row is `.ua-node__switch-case`, its label `.ua-node__switch-case-label`, and the
   *     row holds the exit's source handle;
   *   - the Tidy up button carries `data-action="tidy-up"`, in `.react-flow__controls` (the
   *     canvas control) or in the notice (the notice's button);
   *   - the old-layout notice carries `data-notice="old-layout"`.
   */

  /* Every node's id and top-left corner and size in canvas units, trigger included. */
  private async readFlowNodes(): Promise<({ id: string } & FlowRect)[]> {
    return await this.automationCanvas.locator('.react-flow').evaluate((flow) =>
      Array.from(flow.querySelectorAll<HTMLElement>('.react-flow__node')).map((node) => {
        const matrix = new DOMMatrixReadOnly(getComputedStyle(node).transform);
        return { id: node.dataset.id ?? '', x: matrix.m41, y: matrix.m42, width: node.offsetWidth, height: node.offsetHeight };
      })
    );
  }

  /* Every node, trigger included; throws when no step node is there, so a geometry check cannot pass on an empty canvas. */
  private async readNodesOfSteps(): Promise<({ id: string } & FlowRect)[]> {
    const nodes = await this.readFlowNodes();
    if (!nodes.some((n) => n.id !== AutomateUiHelper.triggerNodeId)) throw new Error('The canvas has no step nodes to measure.');
    return nodes;
  }

  /* One node's rectangle in canvas units. */
  private async flowRectOf(nodeId: string): Promise<FlowRect> {
    const node = (await this.readFlowNodes()).find((n) => n.id === nodeId);
    if (!node) throw new Error(`No canvas node with id ${nodeId}.`);
    const { x, y, width, height } = node;
    return { x, y, width, height };
  }

  /* A step's rectangle: its top-left corner and size, in unzoomed canvas units. */
  async nodeFlowRect(stepId: string): Promise<FlowRect> {
    return await this.flowRectOf(stepId);
  }

  async triggerFlowRect(): Promise<FlowRect> {
    return await this.flowRectOf(AutomateUiHelper.triggerNodeId);
  }

  /* Every step's top-left corner in canvas units, by step id. The trigger is left out: its position
   * is not part of what a save keeps. */
  async nodeFlowPositions(): Promise<Record<string, { x: number; y: number }>> {
    const nodes = await this.readNodesOfSteps();
    return Object.fromEntries(
      nodes.filter((n) => n.id !== AutomateUiHelper.triggerNodeId).map((n) => [n.id, { x: n.x, y: n.y }])
    );
  }

  /* The ids of every pair of nodes whose rectangles overlap, as `"<id>|<id>"`; empty when none do. */
  async overlappingNodes(): Promise<string[]> {
    const nodes = await this.readNodesOfSteps();
    const pairs: string[] = [];
    for (let i = 0; i < nodes.length; i++) {
      for (let j = i + 1; j < nodes.length; j++) {
        const a = nodes[i];
        const b = nodes[j];
        const apart = a.x + a.width <= b.x || b.x + b.width <= a.x || a.y + a.height <= b.y || b.y + b.height <= a.y;
        if (!apart) pairs.push(`${a.id}|${b.id}`);
      }
    }
    return pairs;
  }

  /* The pairs of nodes in the same column (the same left edge, in canvas units) with less than `px`
   * between the lower edge of the upper one and the top of the lower one, as `"<id>|<id>"`. An
   * overlap counts. For left-to-right canvases: a right-to-left node's left edge depends on its width. */
  async sameColumnPairsCloserThan(px: number): Promise<string[]> {
    const nodes = await this.readNodesOfSteps();
    const pairs: string[] = [];
    for (let i = 0; i < nodes.length; i++) {
      for (let j = i + 1; j < nodes.length; j++) {
        if (Math.abs(nodes[i].x - nodes[j].x) > 1) continue;
        const [upper, lower] = nodes[i].y <= nodes[j].y ? [nodes[i], nodes[j]] : [nodes[j], nodes[i]];
        if (lower.y - (upper.y + upper.height) < px) pairs.push(`${upper.id}|${lower.id}`);
      }
    }
    return pairs;
  }

  /* The ids of the nodes whose box intersects the MiniMap's box; empty when none do. */
  async nodesUnderMiniMap(): Promise<string[]> {
    await this.readNodesOfSteps();
    return await this.automationCanvas.locator('.react-flow').evaluate((flow) => {
      const map = flow.querySelector('.react-flow__minimap')?.getBoundingClientRect();
      if (!map) throw new Error('Could not locate the MiniMap on the canvas.');
      return Array.from(flow.querySelectorAll<HTMLElement>('.react-flow__node'))
        .filter((node) => {
          const box = node.getBoundingClientRect();
          return box.left < map.right && box.right > map.left && box.top < map.bottom && box.bottom > map.top;
        })
        .map((node) => node.dataset.id ?? '');
    });
  }

  /* The ids of the nodes not fully inside the visible canvas (the `.react-flow` pane), to 1 px. */
  async nodesOutsideView(): Promise<string[]> {
    await this.readNodesOfSteps();
    return await this.automationCanvas.locator('.react-flow').evaluate((flow) => {
      const view = flow.getBoundingClientRect();
      const slack = 1;
      return Array.from(flow.querySelectorAll<HTMLElement>('.react-flow__node'))
        .filter((node) => {
          const box = node.getBoundingClientRect();
          return (
            box.left < view.left - slack ||
            box.top < view.top - slack ||
            box.right > view.right + slack ||
            box.bottom > view.bottom + slack
          );
        })
        .map((node) => node.dataset.id ?? '');
    });
  }

  /* The canvas's current zoom. */
  async canvasZoom(): Promise<number> {
    return await this.automationCanvas
      .locator('.react-flow__viewport')
      .evaluate((viewport) => new DOMMatrixReadOnly(getComputedStyle(viewport).transform).a);
  }

  /* Waits until the viewport has stopped moving, as after a fit view's animation. */
  private async waitForViewportSettled() {
    const viewport = this.automationCanvas.locator('.react-flow__viewport');
    let previous = '';
    let identicalReads = 0;
    await expect
      .poll(
        async () => {
          const transform = await viewport.evaluate((el) => getComputedStyle(el).transform);
          identicalReads = transform === previous ? identicalReads + 1 : 1;
          previous = transform;
          return identicalReads >= 3;
        },
        { intervals: [100], timeout: 10_000 }
      )
      .toBe(true);
  }

  /* --- Canvas: handles and exit rows ---------------------------------------------------- */

  /**
   * The edge of its node each handle is on: the edge nearest the centre of the handle's box.
   * `type` picks input (`target`) or exit (`source`) handles, `handleId` one named handle;
   * the result is in DOM order unless `byRow` sorts it top to bottom.
   */
  private async sidesOfHandles(nodeSelector: Locator, type: 'source' | 'target' | 'any', handleId?: string, byRow = false): Promise<HandleSide[]> {
    return await nodeSelector.evaluateAll(
      (nodes, args) => {
        const found: { side: 'left' | 'right' | 'top' | 'bottom'; y: number }[] = [];
        for (const node of nodes) {
          const nodeBox = node.getBoundingClientRect();
          const selector = `.react-flow__handle${args.type === 'any' ? '' : `.${args.type}`}${
            args.handleId ? `[data-handleid="${args.handleId}"]` : ''
          }`;
          for (const handle of Array.from(node.querySelectorAll(selector))) {
            const box = handle.getBoundingClientRect();
            if (box.width === 0 || box.height === 0) throw new Error('A handle has a zero-size box, so its side cannot be told.');
            const cx = box.left + box.width / 2;
            const cy = box.top + box.height / 2;
            const distances: [number, 'left' | 'right' | 'top' | 'bottom'][] = [
              [Math.abs(cx - nodeBox.left), 'left'],
              [Math.abs(cx - nodeBox.right), 'right'],
              [Math.abs(cy - nodeBox.top), 'top'],
              [Math.abs(cy - nodeBox.bottom), 'bottom']
            ];
            distances.sort((a, b) => a[0] - b[0]);
            found.push({ side: distances[0][1], y: cy });
          }
        }
        if (args.byRow) found.sort((a, b) => a.y - b.y);
        return found.map((f) => f.side);
      },
      { type, handleId, byRow }
    );
  }

  /**
   * Which edge of the step a handle sits on: `left`, `right`, `top` or `bottom`, from the handle's
   * box against the node's. Omit `handleId` for a plain step's single output and every input; for a
   * step with several exits, name one (see `handleSides`).
   */
  async handleSide(stepId: string, type: 'source' | 'target', handleId?: string): Promise<HandleSide> {
    const sides = await this.sidesOfHandles(this.canvasNode(stepId), type, handleId);
    if (sides.length === 0) throw new Error(`Step ${stepId} has no ${type} handle${handleId ? ` "${handleId}"` : ''}.`);
    return sides[0];
  }

  /* The side of every `type` handle on the step, top to bottom (in row order). */
  async handleSides(stepId: string, type: 'source' | 'target'): Promise<HandleSide[]> {
    return await this.sidesOfHandles(this.canvasNode(stepId), type, undefined, true);
  }

  /* The side the trigger's output handle is on. */
  async triggerHandleSide(): Promise<HandleSide> {
    return await this.handleSide(AutomateUiHelper.triggerNodeId, 'source');
  }

  /* The side of every handle on every node on the canvas. */
  async allHandleSides(): Promise<HandleSide[]> {
    return await this.sidesOfHandles(this.automationCanvas.locator('.react-flow__node'), 'any');
  }

  /* The labels of a step's exit rows, top to bottom. */
  async exitRowLabels(stepId: string): Promise<string[]> {
    const labels = await this.canvasNode(stepId)
      .locator(AutomateUiHelper.exitRowSelector)
      .evaluateAll(
        (rows, labelSelector) =>
          rows
            .map((row) => ({ y: row.getBoundingClientRect().top, text: row.querySelector(labelSelector)?.textContent ?? '' }))
            .sort((a, b) => a.y - b.y)
            .map((row) => row.text.trim()),
        AutomateUiHelper.exitLabelSelector
      );
    return labels;
  }

  /**
   * The vertical centre, in canvas units, of the exit row the handle `handleId` belongs to. Falls
   * back to the handle's own centre for an exit that is not a row.
   */
  async exitRowFlowY(stepId: string, handleId: string): Promise<number> {
    const rect = await this.flowRectOf(stepId);
    const zoom = await this.canvasZoom();
    const offset = await this.canvasNode(stepId).evaluate(
      (node, args) => {
        const handle = node.querySelector(`.react-flow__handle.source[data-handleid="${args.id}"]`);
        if (!handle) return null;
        const target = handle.closest(args.rowSelector) ?? handle;
        const box = target.getBoundingClientRect();
        return box.top + box.height / 2 - node.getBoundingClientRect().top;
      },
      { id: handleId, rowSelector: AutomateUiHelper.exitRowSelector }
    );
    if (offset === null) throw new Error(`Step ${stepId} has no exit "${handleId}".`);
    return rect.y + offset / zoom;
  }

  /**
   * The label of the exit row a line leaves from: the row whose handle is nearest the line's
   * start. Read from the geometry, because the line carries no record of its handle.
   */
  async edgeSourceRowLabel(sourceStepId: string, targetStepId: string): Promise<string> {
    const start = await this.pointOnEdge(sourceStepId, targetStepId, 0);
    const label = await this.canvasNode(sourceStepId).evaluate((node, args) => {
      const point = args.point;
      let best: { distance: number; text: string } | null = null;
      for (const handle of Array.from(node.querySelectorAll('.react-flow__handle.source'))) {
        const box = handle.getBoundingClientRect();
        const distance = Math.hypot(box.left + box.width / 2 - point.x, box.top + box.height / 2 - point.y);
        const row = handle.closest(args.rowSelector);
        const text = row?.querySelector(args.labelSelector)?.textContent?.trim() ?? '';
        if (best === null || distance < best.distance) best = { distance, text };
      }
      return best?.text ?? null;
    }, { point: start, rowSelector: AutomateUiHelper.exitRowSelector, labelSelector: AutomateUiHelper.exitLabelSelector });
    if (label === null) throw new Error(`Step ${sourceStepId} has no exit handles.`);
    return label;
  }

  /* --- Canvas: gestures ----------------------------------------------------------------- */

  /* Drags a step by (dx, dy) screen pixels, from its title, moving in steps as xyflow needs. */
  async dragNode(stepId: string, by: { dx: number; dy: number }) {
    const grip = await this.canvasNode(stepId).locator('.ua-node__type').boundingBox();
    if (!grip) throw new Error(`Could not locate step ${stepId} to drag it.`);
    const x = grip.x + grip.width / 2;
    const y = grip.y + grip.height / 2;
    await this.page.mouse.move(x, y);
    await this.page.mouse.down();
    await this.page.mouse.move(x + by.dx, y + by.dy, { steps: 15 });
    await this.page.mouse.up();
  }

  /**
   * Drags a line from a step's exit (`handleId`, or its single output when undefined) onto empty
   * canvas, which opens the action picker for a new step there. `point` is in screen pixels from the
   * canvas's top-left corner; the drop point comes back in canvas units, which is where the new
   * step's top-left corner should land.
   */
  async dropNewStepOnPane(stepId: string, handleId: string | undefined, point: { x: number; y: number }): Promise<{ x: number; y: number }> {
    const handle = await this.canvasHandle(stepId, 'source', handleId).first().boundingBox();
    const pane = await this.automationCanvas.locator('.react-flow').boundingBox();
    if (!handle || !pane) throw new Error(`Could not locate the exit of ${stepId} to drag from.`);

    const target = { x: pane.x + point.x, y: pane.y + point.y };
    const onPane = await this.page.evaluate(({ x, y }) => {
      // document.elementFromPoint stops at the first shadow host, so walk into each shadow root.
      let el: Element | null = document.elementFromPoint(x, y);
      while (el?.shadowRoot) {
        const inner: Element | null = el.shadowRoot.elementFromPoint(x, y);
        if (!inner || inner === el) break;
        el = inner;
      }
      return !!el?.closest('.react-flow__pane');
    }, target);
    if (!onPane) throw new Error(`The drop point (${point.x}, ${point.y}) is not on empty canvas: it is over a node, the MiniMap or the Controls.`);
    await this.page.mouse.move(handle.x + handle.width / 2, handle.y + handle.height / 2);
    await this.page.mouse.down();
    await this.page.mouse.move(target.x, target.y, { steps: 15 });
    await this.page.mouse.up();

    const viewport = await this.automationCanvas
      .locator('.react-flow__viewport')
      .evaluate((el) => {
        const matrix = new DOMMatrixReadOnly(getComputedStyle(el).transform);
        return { x: matrix.e, y: matrix.f, zoom: matrix.a };
      });
    return { x: (point.x - viewport.x) / viewport.zoom, y: (point.y - viewport.y) / viewport.zoom };
  }

  /**
   * Presses Tab, from the trigger node, until the locator has focus; throws if it never does.
   * Proves a control can be reached by keyboard without focusing it directly.
   */
  async tabTo(locator: Locator, maxPresses: number = 100) {
    await this.triggerNode.focus();
    for (let i = 0; i < maxPresses; i++) {
      if (await locator.evaluate((el) => el.matches(':focus'))) return;
      await this.page.keyboard.press('Tab');
    }
    if (await locator.evaluate((el) => el.matches(':focus'))) return;
    throw new Error(`Tab did not reach the control within ${maxPresses} presses.`);
  }

  /* --- Canvas: chrome, direction ---------------------------------------------------------- */

  /* Which corner of the canvas an overlay (`.react-flow__controls`, `.react-flow__minimap`) sits in. */
  private async cornerOf(selector: string): Promise<CanvasCorner> {
    const flow = this.automationCanvas.locator('.react-flow');
    const pane = await flow.boundingBox();
    const box = await flow.locator(selector).boundingBox();
    if (!pane || !box) throw new Error(`Could not locate ${selector} on the canvas.`);
    const vertical = box.y + box.height / 2 < pane.y + pane.height / 2 ? 'top' : 'bottom';
    const horizontal = box.x + box.width / 2 < pane.x + pane.width / 2 ? 'left' : 'right';
    return `${vertical}-${horizontal}`;
  }

  async canvasControlsCorner(): Promise<CanvasCorner> {
    return await this.cornerOf('.react-flow__controls');
  }

  async miniMapCorner(): Promise<CanvasCorner> {
    return await this.cornerOf('.react-flow__minimap');
  }

  /**
   * Sets `dir` on `ua-automation-canvas` and re-attaches it so it reads the direction again.
   * No released CMS sets a right-to-left language yet, and the canvas reads its direction from the
   * element's own `dir` first, so this is the path a user's language takes.
   */
  async setCanvasDirection(direction: 'rtl' | 'ltr') {
    await this.automationCanvas.evaluate((canvas, dir) => canvas.setAttribute('dir', dir), direction);
    await this.reattachCanvas();
    await this.waitForCanvas();
    await this.waitForViewportSettled();
  }

  /* --- Canvas: Tidy up and the old-layout notice ---------------------------------------- */

  /* The Tidy up button in the canvas controls. Absent on a read-only canvas. */
  tidyUpControl(): Locator {
    return this.automationCanvas.locator('.react-flow__controls [data-action="tidy-up"]');
  }

  /* Tidies the automation from the canvas control, and waits for the view to finish fitting. */
  async tidyUp() {
    await this.tidyUpControl().click({ force: true });
    await this.waitForViewportSettled();
  }

  /* The notice an old-layout automation shows. */
  oldLayoutNotice(): Locator {
    return this.page.locator('[data-notice="old-layout"]');
  }

  oldLayoutTidyUpButton(): Locator {
    return this.oldLayoutNotice().locator('[data-action="tidy-up"]');
  }

  /* Tidies the automation from the notice's button, and waits for the view to finish fitting. */
  async clickOldLayoutTidyUp() {
    await this.oldLayoutTidyUpButton().click({ force: true });
    await this.waitForViewportSettled();
  }

  /* --- Workspace: unsaved changes -------------------------------------------------------- */

  private get discardChangesButton(): Locator {
    return this.page.locator('[data-mark="action:discard-changes"]');
  }

  /**
   * Whether the workspace holds unsaved changes. Asks the way the CMS router does before it leaves
   * a route: a cancelable `willchangestate` event for a URL outside the workspace. The workspace
   * cancels it, and opens its discard prompt, only when it has unpersisted changes. The prompt is
   * dismissed with Stay, so nothing is lost or navigated.
   */
  async hasUnsavedChanges(): Promise<boolean> {
    const cancelled = await this.page.evaluate((url) => {
      const proceed = window.dispatchEvent(
        new CustomEvent('willchangestate', { cancelable: true, detail: { url, eventName: 'pushstate' } })
      );
      return !proceed;
    }, this.sectionUrl());
    if (!cancelled) return false;
    await this.page.locator('[data-mark="action:stay"]').click({ force: true });
    await expect(this.discardChangesButton).toHaveCount(0);
    return true;
  }

  /**
   * Leaves the automation for the section's root through the router, discarding unsaved changes:
   * confirms the CMS's discard prompt when it appears. A full page load would be accepted by the
   * fixture's `beforeunload` handler instead, but would not go through the prompt the editor sees.
   */
  async leaveAndDiscard() {
    const target = this.sectionUrl();
    await this.page.evaluate((url) => history.pushState({}, '', url), target);
    await expect
      .poll(async () => {
        if (await this.discardChangesButton.isVisible()) {
          await this.discardChangesButton.click({ force: true });
          return 'confirmed';
        }
        return new URL(this.page.url()).pathname.replace(/\/+$/, '') === target ? 'left' : 'waiting';
      })
      .not.toBe('waiting');
    await expect.poll(() => new URL(this.page.url()).pathname.replace(/\/+$/, '')).toBe(target);
  }
}
