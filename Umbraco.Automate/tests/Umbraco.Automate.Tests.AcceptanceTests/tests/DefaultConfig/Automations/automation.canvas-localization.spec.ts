import { expect } from '@playwright/test';
import {
  test,
  ConstantHelper,
  automationConnection,
  automationStep,
  manualTrigger,
  uniqueName
} from '../../../lib/index';

/**
 * Story LTR-9 (docs/plans/left-to-right-canvas/STORIES.md): the canvas's new labels come from
 * the backoffice's translations.
 *
 * These specs are about the English text, so, like the outcome-exit specs, they assert on labels.
 * The labels live in `ConstantHelper.canvasLabels`; never spell them out here.
 *
 * Pending until the left-to-right canvas is built: PLAN tasks T7, T9 and T12 turn them from
 * `test.fixme` to `test`. The helpers come from PLAN task T1.
 */
const { actions, canvasLabels } = ConstantHelper;

test.describe('Feature: new labels are localized', () => {
  test.describe('Scenario: text, not keys', () => {
    let loopId: string;

    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      // No canvas state, so the old-layout notice shows too.
      const loop = automationStep(actions.forEach, 'repeater', { collection: '', runParallel: false }, { x: 250, y: 200 });
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas localization'), automateWorkspace.id, {
        trigger: manualTrigger(),
        steps: [loop],
        connections: [automationConnection('trigger', loop)]
      });
      loopId = umbracoAutomateApi.automations.stepByAlias(await umbracoAutomateApi.automations.getById(id), 'repeater').id;
      await umbracoUi.goToBackOffice();
      await umbracoAutomateUi.goToUrl(umbracoAutomateUi.automate.automationEditUrl(id));
      await umbracoAutomateUi.automate.waitForCanvas();
    });

    test('the Body and Done rows show their English text', async ({ umbracoAutomateUi }) => {
      expect(await umbracoAutomateUi.automate.exitRowLabels(loopId)).toEqual([canvasLabels.body, canvasLabels.done]);
    });

    test.fixme('the notice shows its English text', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.oldLayoutNotice()).toContainText(canvasLabels.oldLayoutNotice);
    });

    test.fixme("the Tidy up control's label is its English text", async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.tidyUpControl()).toHaveAttribute('title', canvasLabels.tidyUp);
    });
  });

  test.describe('Scenario: the Tidy up control is labelled', () => {
    test.beforeEach(async ({ automateWorkspace, umbracoUi, umbracoAutomateUi, umbracoAutomateApi }) => {
      const id = await umbracoAutomateApi.automations.create(uniqueName('Canvas localization label'), automateWorkspace.id, {
        trigger: manualTrigger()
      });
      await umbracoUi.goToBackOffice();
      await umbracoAutomateUi.goToUrl(umbracoAutomateUi.automate.automationEditUrl(id));
      await umbracoAutomateUi.automate.waitForCanvas();
    });

    test.fixme('its title is "Tidy up"', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.tidyUpControl()).toHaveAttribute('title', canvasLabels.tidyUp);
    });

    test.fixme('its aria-label is "Tidy up"', async ({ umbracoAutomateUi }) => {
      await expect(umbracoAutomateUi.automate.tidyUpControl()).toHaveAttribute('aria-label', canvasLabels.tidyUp);
    });
  });
});
