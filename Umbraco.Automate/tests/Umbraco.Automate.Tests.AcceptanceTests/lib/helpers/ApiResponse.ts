import { APIResponse } from '@playwright/test';

/**
 * Throws with the server's status and message when an API call did not succeed.
 *
 * Every helper that creates, reads or updates something checks its response with this. Otherwise
 * a failed setup call shows up later as an unrelated error, such as "Unexpected end of JSON input"
 * from the next read, and the spec fails a step after the real cause.
 *
 * `action` describes the call in a few words, for example `Creating workspace "Demo"`.
 */
export async function ensureOk(response: APIResponse, action: string): Promise<void> {
  if (!response.ok()) {
    throw new Error(`${action} failed (${response.status()}): ${await response.text()}`);
  }
}

/**
 * For deleting Automate's own items. A 404 means it is already gone. Anything else unsuccessful
 * throws, so the test that could not clean up fails instead of leaking into the next one.
 */
export async function ensureDeleted(response: APIResponse, action: string): Promise<void> {
  if (response.status() !== 404) {
    await ensureOk(response, action);
  }
}

/**
 * For deleting CMS items (content, media, types, users). A failed delete only warns: the CMS has
 * delete failures this suite cannot fix, and an unrelated spec should not fail because of them.
 *
 * `remove` is a CMS helper call, which returns a response, a status code or nothing, and throws on
 * a 5xx. A 404 is expected when an item is removed from both the tree and the recycle bin.
 */
export async function deleteCmsItem(
  item: string,
  remove: () => Promise<APIResponse | number | void | null>
): Promise<void> {
  let result: APIResponse | number | void | null;
  try {
    result = await remove();
  } catch (error) {
    console.warn(`Could not delete ${item}. ${error}`);
    return;
  }

  if (result === null || result === undefined) {
    return;
  }

  const status = typeof result === 'number' ? result : result.status();
  if (status === 404 || (status >= 200 && status < 300)) {
    return;
  }

  const body = typeof result === 'number' ? '' : await result.text();
  console.warn(`Could not delete ${item} (${status}). ${body}`.trim());
}
