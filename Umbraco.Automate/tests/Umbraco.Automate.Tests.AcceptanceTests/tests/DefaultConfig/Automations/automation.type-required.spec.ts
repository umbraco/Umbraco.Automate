// Issue #576: Create Content's Content Type and Create Media's Media Type enforce "required"
import { expect } from '@playwright/test';
import {
  test,
  ApiHelpers,
  ConstantHelper,
  UiHelpers,
  automationConnection,
  automationStep,
  contentSavedTrigger,
  uniqueName
} from '../../../lib/index';

/**
 * Both fields used CMS pickers that ignore `mandatory`, so an empty field saved and the step only
 * failed on a run. They now use Automate's own pickers, which report the field as missing.
 *
 * Fields are located by their settings key, and the CMS picker's items by the types' unique
 * names. Per this suite's CLAUDE.md, nothing asserts on a localised label.
 */

const STEP_ALIAS = 'target';
const { contentType: contentTypeKey, mediaType: mediaTypeKey } = ConstantHelper.typeSettings;

// Each test builds a service-account workspace and an automation before it opens a settings panel,
// which on a loaded machine comes close to the 30s local default.
test.describe.configure({ timeout: 60000 });

/** Seeds an automation of one step wired to the trigger, and returns the ids to open it with. */
async function seedStep(api: ApiHelpers, workspaceId: string, actionAlias: string, settings: Record<string, unknown>) {
  const step = automationStep(actionAlias, STEP_ALIAS, settings);
  const id = await api.automations.create(uniqueName('Type Required'), workspaceId, {
    trigger: contentSavedTrigger(),
    steps: [step],
    connections: [automationConnection('trigger', step)]
  });
  const seeded = await api.automations.getById(id);
  return { id, stepId: api.automations.stepByAlias(seeded, STEP_ALIAS).id };
}

async function openStep(ui: UiHelpers, { id, stepId }: { id: string; stepId: string }) {
  await ui.goToUrl(ui.automate.automationEditUrl(id));
  await ui.automate.waitForCanvas();
  await ui.automate.openStepSettings(stepId);
}

test.describe('Create Content', () => {
  // Document types a test created through the CMS helpers, removed after each test.
  const createdTypeNames: string[] = [];

  test.afterEach(async ({ umbracoApi }) => {
    for (const name of createdTypeNames.splice(0)) {
      await umbracoApi.documentType.ensureNameNotExists(name);
    }
  });

  test('reports Content Type as required when saved empty', async ({
    automateServiceAccountWorkspace,
    umbracoAutomateUi,
    umbracoAutomateApi
  }) => {
    // Arrange: Create Content with Name set and Content Type empty.
    const seeded = await seedStep(umbracoAutomateApi, automateServiceAccountWorkspace.id, ConstantHelper.actions.createContent, {
      name: uniqueName('Never saved')
    });
    await openStep(umbracoAutomateUi, seeded);

    // Act
    await umbracoAutomateUi.automate.attemptSaveNodeSettings();

    // Assert: the field is marked invalid ("This field is required"), and the modal stays open.
    await expect(umbracoAutomateUi.automate.fieldLayout(contentTypeKey)).toHaveAttribute('invalid', '');
    await expect(umbracoAutomateUi.automate.nodeSettingsModal).toBeVisible();
  });

  test('offers document types and no element types in the Content Type picker', async ({
    automateServiceAccountWorkspace,
    umbracoAutomateUi,
    umbracoAutomateApi,
    umbracoApi
  }) => {
    // Arrange: an element type and a page type. 17.x has no Library, so no `library` fixture:
    // create them through the CMS test helpers. afterEach removes them.
    const dataType = await umbracoApi.dataType.getByName('Textstring');
    const elementType = { name: uniqueName('Schema snippet') };
    const pageType = { name: uniqueName('Not an element type') };
    createdTypeNames.push(elementType.name, pageType.name);
    await umbracoApi.documentType.createDefaultElementType(elementType.name, 'Content', 'Textstring', dataType.id);
    await umbracoApi.documentType.createDefaultDocumentType(pageType.name);
    const seeded = await seedStep(umbracoAutomateApi, automateServiceAccountWorkspace.id, ConstantHelper.actions.createContent, {});
    await openStep(umbracoAutomateUi, seeded);

    // Act: click Choose on Content Type.
    await umbracoAutomateUi.automate.openDocumentPicker(contentTypeKey);

    // Assert: the page type can be picked. The CMS picker still lists the element type, but greyed
    // out and not selectable.
    const pageTypeItem = umbracoAutomateUi.automate.treePickerItem(pageType.name);
    await expect(pageTypeItem).toBeVisible();
    await expect(pageTypeItem).not.toHaveAttribute('disabled');
    await expect(umbracoAutomateUi.automate.treePickerItem(elementType.name)).toHaveAttribute('disabled');
  });
});

test.describe('Create Media', () => {
  test('reports Media Type as required when saved empty', async ({
    automateServiceAccountWorkspace,
    umbracoAutomateUi,
    umbracoAutomateApi
  }) => {
    // Arrange: Create Media with Name set and Media Type empty.
    const seeded = await seedStep(umbracoAutomateApi, automateServiceAccountWorkspace.id, ConstantHelper.actions.createMedia, {
      name: uniqueName('Never saved')
    });
    await openStep(umbracoAutomateUi, seeded);

    // Act
    await umbracoAutomateUi.automate.attemptSaveNodeSettings();

    // Assert: the field is marked invalid ("This field is required"), and the modal stays open.
    await expect(umbracoAutomateUi.automate.fieldLayout(mediaTypeKey)).toHaveAttribute('invalid', '');
    await expect(umbracoAutomateUi.automate.nodeSettingsModal).toBeVisible();
  });
});
