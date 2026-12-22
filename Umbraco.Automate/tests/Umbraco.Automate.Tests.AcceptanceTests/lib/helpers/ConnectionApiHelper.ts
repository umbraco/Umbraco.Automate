import { ApiHelpers } from '@umbraco-cms/acceptance-test-helpers';
import { ensureDeleted, ensureOk } from './ApiResponse';
import { ConstantHelper } from './ConstantHelper';
import { toAlias } from './TestData';

/**
 * Connections — named, reusable credential sets for external services.
 *
 * Which connection **types** exist depends on which provider packages are installed. The demo
 * site ships Umbraco.Automate.Slack, so `slack` is the only type available, and it is normally
 * unconfigured (no client id/secret in appsettings), which leaves "Authenticate with Slack"
 * disabled. A connection record can still be created, renamed and deleted without credentials —
 * that is what the specs cover.
 */
export class ConnectionApiHelper {
  api: ApiHelpers;
  basePath: string = ConstantHelper.api.basePath;

  constructor(api: ApiHelpers) {
    this.api = api;
  }

  async getAll() {
    const requestUrl = this.api.baseUrl + this.basePath + 'connections';
    const response = await this.api.get(requestUrl);
    await ensureOk(response, 'Listing connections');
    const body = await response.json();
    return body.items ?? [];
  }

  async getByName(name: string) {
    const items = await this.getAll();
    return items.find((item: any) => item.name === name) ?? null;
  }

  async existsByName(name: string) {
    return (await this.getByName(name)) !== null;
  }

  async getFullByName(name: string) {
    const item = await this.getByName(name);
    if (item === null) {
      return null;
    }

    const requestUrl = this.api.baseUrl + this.basePath + 'connections/' + item.id;
    const response = await this.api.get(requestUrl);
    await ensureOk(response, `Getting connection "${name}"`);
    return await response.json();
  }

  /** Creates a connection record and returns its id. Settings may be empty: an unauthenticated
   * connection saves fine, it just cannot be used or pass a test. */
  async create(name: string, type: string, settings: Record<string, unknown> = {}): Promise<string> {
    const requestUrl = this.api.baseUrl + this.basePath + 'connections';
    const response = await this.api.post(requestUrl, { alias: toAlias(name), name, type, settings });
    await ensureOk(response, `Creating connection "${name}"`);

    const location = response.headers()['location'];
    if (location) {
      return location.replace(/\/+$/, '').split('/').pop()!;
    }

    return (await response.text()).trim().replace(/^"|"$/g, '');
  }

  async getById(id: string) {
    const requestUrl = this.api.baseUrl + this.basePath + 'connections/' + id;
    const response = await this.api.get(requestUrl);
    await ensureOk(response, `Getting connection ${id}`);
    return await response.json();
  }

  async deleteById(id: string) {
    const requestUrl = this.api.baseUrl + this.basePath + 'connections/' + id;
    await ensureDeleted(await this.api.delete(requestUrl), `Deleting connection ${id}`);
  }

  async ensureNameNotExists(name: string) {
    const item = await this.getByName(name);
    if (item !== null) {
      await this.deleteById(item.id);
    }
  }
}
