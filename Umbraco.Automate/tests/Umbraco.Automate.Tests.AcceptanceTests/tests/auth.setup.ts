import { test as setup } from '@playwright/test';
import { STORAGE_STATE } from '../playwright.config';
import { ConstantHelper, UiHelpers } from '@umbraco-cms/acceptance-test-helpers';
import { umbracoConfig } from '../umbraco.config';

setup('authenticate', async ({ page }) => {
  const { login, password } = umbracoConfig.user;
  if (!login || !password) {
    throw new Error('UMBRACO_USER_LOGIN and UMBRACO_USER_PASSWORD are not set. Run "npm run config".');
  }

  const umbracoUi = new UiHelpers(page);

  await umbracoUi.goToBackOffice();

  // If an external auth provider is configured, the username/password form is behind a button.
  // Wait for whichever appears first, rather than giving the button a timeout of its own: the demo
  // site has no external provider, so that timeout would be spent on every run.
  const authProviderButton = page.getByRole('button', { name: 'Sign in with Umbraco', exact: true });
  const usernameField = page.locator('[name="username"]');
  await authProviderButton.or(usernameField).first().waitFor({ state: 'visible', timeout: 30000 });
  if (await authProviderButton.isVisible()) {
    await authProviderButton.click();
  }

  await usernameField.waitFor({ state: 'visible', timeout: 30000 });
  await umbracoUi.login.enterEmail(login);
  await umbracoUi.login.enterPassword(password);
  await umbracoUi.login.clickLoginButton();

  await page.getByTestId('section-links').waitFor({ state: 'visible', timeout: 30000 });
  await umbracoUi.login.goToSection(ConstantHelper.sections.settings);
  await umbracoUi.page.context().storageState({ path: STORAGE_STATE });
});
