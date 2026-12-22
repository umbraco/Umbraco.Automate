import { ApiHelpers } from '@umbraco-cms/acceptance-test-helpers';
import { deleteCmsItem, ensureOk } from './ApiResponse';
import { uniqueSuffix } from './TestData';

const sharedName = 'Acceptance Test Service Account';
const sharedEmail = 'automate-service-shared@example.com';

/** Looked up once per worker. */
let sharedKey: string | undefined;

/**
 * Service accounts — the execution identity an automation runs as.
 *
 * A service account is a **CMS user of kind Api**, not an Automate entity, so it is created
 * through the CMS user API. This helper is a thin wrapper over `umbracoApi.user` that pins the
 * kind and resolves the user group, because getting either wrong produces a workspace that
 * looks fine until an automation tries to run.
 *
 * The user group decides what the automation is allowed to do. Tests use Administrators so
 * permissions are never the reason a spec fails.
 */
export class ServiceAccountApiHelper {
  api: ApiHelpers;

  constructor(api: ApiHelpers) {
    this.api = api;
  }

  /** Resolves a user group id by name. Throws rather than returning null, because every caller
   * needs the id and a missing group is a broken environment, not a test condition. */
  async getUserGroupId(userGroupName: string = 'Administrators'): Promise<string> {
    const userGroup = await this.api.userGroup.getByName(userGroupName);
    if (userGroup === null) {
      throw new Error(`User group "${userGroupName}" was not found.`);
    }

    return userGroup.id;
  }

  /**
   * The key of the one service account, in Administrators, that specs share. Created by the first
   * run on a site and reused by every later one.
   *
   * It is never deleted, on purpose: the CMS cannot delete a user that the content log or a
   * content version refers to (it fails with a foreign key error), so the account of any
   * automation that saved or published something could not be removed.
   */
  async getShared(): Promise<string> {
    sharedKey ??= (await this.findByEmail(sharedEmail)) ?? (await this.createShared());
    return sharedKey;
  }

  /**
   * Creates a service account and returns its key, which is what
   * `CreateWorkspaceRequestModel.serviceAccountKey` expects.
   */
  async create(name: string, userGroupName: string = 'Administrators'): Promise<string> {
    const userGroupId = await this.getUserGroupId(userGroupName);

    // Email must be unique across users, and it is never delivered to — kind Api users cannot
    // log in to the backoffice.
    const email = `automate-service-${uniqueSuffix()}@example.com`;

    return await this.api.user.createDefaultUser(name, email, [userGroupId], 'Api');
  }

  /**
   * Deletes the service account, or disables it when the CMS refuses the delete. A user the audit
   * log refers to cannot be deleted (FK_umbracoLog_umbracoUser_id), and an account that saved or
   * published anything during a run has audit entries, so the CMS answers 500. The DELETE is
   * therefore sent directly: the helpers' own `delete` fails the test on any 5xx.
   */
  async deleteById(id: string) {
    await deleteCmsItem(`service account ${id}`, async () => {
      const response = await this.api.page.request.delete(`${this.api.baseUrl}/umbraco/management/api/v1/user/${id}`, {
        ignoreHTTPSErrors: true
      });
      return response.status() >= 500 ? await this.api.user.disable([id]) : response;
    });
  }

  /* By email, not name: a site can hold older accounts with the shared account's name. The CMS
   * helper only finds by name, and its `getAll` reads 100 users. */
  private async findByEmail(email: string): Promise<string | null> {
    const response = await this.api.get(`${this.api.baseUrl}/umbraco/management/api/v1/user?skip=0&take=10000`);
    await ensureOk(response, 'Listing users');
    const users = (await response.json()).items;
    return users.find((user: any) => user.email === email)?.id ?? null;
  }

  private async createShared(): Promise<string> {
    const userGroupId = await this.getUserGroupId('Administrators');
    try {
      return await this.api.user.createDefaultUser(sharedName, sharedEmail, [userGroupId], 'Api');
    } catch (error) {
      // The CMS helper throws on any refusal, including "already exists".
      const existing = await this.findByEmail(sharedEmail);
      if (existing === null) {
        throw new Error(`Creating the shared service account failed: ${error}`);
      }
      return existing;
    }
  }
}
