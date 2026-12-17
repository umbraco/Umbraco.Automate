let resolveCoreClientReady: (() => void) | undefined;

/**
 * Resolves once the generated API client has been configured with the backoffice auth context
 * (see `app.ts`). Until then the client points at its default base URL, so anything that calls the
 * API on load, such as a condition, must await this first.
 *
 * Lives in its own module so `app.ts` (the entry point) and lazily loaded code can share one
 * instance without importing each other.
 */
export const coreClientReady = new Promise<void>((resolve) => {
    resolveCoreClientReady = resolve;
});

/** Marks the client as configured. Called once by the entry point after `configureClient`. */
export function markCoreClientReady(): void {
    resolveCoreClientReady?.();
    resolveCoreClientReady = undefined;
}
