/**
 * Runs every clean-up step in order, even when one fails, then throws one error that lists all the
 * failures. Stopping at the first one leaves the rest behind for later specs to trip over.
 */
export async function runAllSteps(...steps: Array<() => Promise<unknown>>): Promise<void> {
  const failures: string[] = [];
  for (const step of steps) {
    try {
      await step();
    } catch (error) {
      failures.push(error instanceof Error ? error.message : String(error));
    }
  }

  if (failures.length > 0) {
    throw new Error(`${failures.length} clean-up step(s) failed:\n- ${failures.join('\n- ')}`);
  }
}
