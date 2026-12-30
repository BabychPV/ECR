import type { QueryClient } from '@tanstack/react-query';
import { isSliceKey, sliceAddressOf } from '@/api/queryKeys';
import { refreshSlices } from './sliceCache';

/**
 * All slices in the cache — by the hidden-grids rule (`C1-01`, PSS-19b): visible mounted ones are refetched, hidden and
 * unmounted ones only become stale (a hidden one catches up on show — `takeMissedInvalidation`).
 *
 * ⚠ Here, not in `sliceCache.ts`: that module is in the app's entry chunk (`app/queryClient.ts`), and every byte in it is
 * paid by EVERY route (`D-132`, review L10 M3). The composition — from the existing `refreshSlices` by periods.
 */
export async function invalidateAllSlices(client: QueryClient): Promise<void> {
  const byPeriod = new Map<number, Set<number>>();
  for (const query of client.getQueryCache().findAll({ predicate: (candidate) => isSliceKey(candidate.queryKey) })) {
    const address = sliceAddressOf(query.queryKey);
    if (address === null) continue;
    const ids = byPeriod.get(address.periodKey) ?? new Set<number>();
    ids.add(address.tableInstanceId);
    byPeriod.set(address.periodKey, ids);
  }

  await Promise.all([...byPeriod].map(([periodKey, ids]) => refreshSlices(client, periodKey, ids)));
}
