import { useEffect, useState } from 'react';
import type { QueryClient } from '@tanstack/react-query';
import { sliceAddressOf, slicePartOf } from '@/api/queryKeys';

/**
 * Re-renders the caller when loaded rows of these tables change: the grid's own read, a read by key, a save. The rows live in several
 * cache entries (frame, pages), so there is no one query to observe.
 *
 * @param idsKey table instance ids joined with a comma (a stable value for the effect).
 * @returns a number that grows with each change.
 */
export function useRowsRevision(queryClient: QueryClient, idsKey: string, periodKey: number): number {
  const [revision, setRevision] = useState(0);
  useEffect(() => {
    const watched = new Set(idsKey === '' ? [] : idsKey.split(',').map(Number));
    return queryClient.getQueryCache().subscribe((event) => {
      if (event.type !== 'updated' && event.type !== 'added' && event.type !== 'removed') return;
      const address = sliceAddressOf(event.query.queryKey);
      if (address === null || address.periodKey !== periodKey || !watched.has(address.tableInstanceId)) return;
      if (slicePartOf(event.query.queryKey) !== 'page' && slicePartOf(event.query.queryKey) !== 'frame') return;
      setRevision((before) => before + 1);
    });
  }, [queryClient, idsKey, periodKey]);

  return revision;
}
