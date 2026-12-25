import type { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';

/**
 * What follows a change the server has already ACCEPTED: the cache, lists, marks and counts.
 *
 * ⛔ F58: these steps stood in the same `try` as the request, so an error in any of them was shown as "The server rejected this
 * change" for a value that lies on the server; "Retry save" then met the person's own version (409). Only the request decides
 * whether a change is saved. A step that fails stops none of the others, is written to the console with its error, and the
 * table is read again: what the step did not bring comes from the server.
 */
export function afterSaved(
  queryClient: QueryClient,
  at: { readonly tableInstanceId: number; readonly periodKey: number },
  steps: readonly (() => void)[],
): void {
  let failed = false;
  for (const step of steps) {
    try {
      step();
    } catch (error) {
      failed = true;
      console.error('The change is saved, but a step after it failed; the table is read again.', error);
    }
  }

  if (failed) void queryClient.invalidateQueries({ queryKey: queryKeys.slices.one(at.tableInstanceId, at.periodKey) });
}
