import { useQuery } from '@tanstack/react-query';
import { listCollectionSchedules } from '@/features/integration/scheduleApi';

/** Prefix of the collection schedule list keys — to invalidate all connections together. */
const CollectionSchedulesKey = ['collection-schedules'] as const;

/**
 * Key of the schedule list of ONE connection.
 *
 * ⛔ The connection code is part of the key, not only a request parameter: with a shared
 * key two drawers would share one cache entry, and the schedules of one connection
 * would show under another until a re-read arrives.
 */
export function collectionSchedulesKey(dataSource: string) {
  return [...CollectionSchedulesKey, dataSource] as const;
}

/**
 * Collection schedules of one connection (the server filters `?dataSource=<code>`).
 *
 * ⛔ `refetchOnWindowFocus: false` is not cosmetic. The form holds the `rowVersion`
 * of the row that was SHOWN to the person and sends exactly it in `If-Match`. A silent
 * re-read on window focus would replace the shown row with a fresh one, the form
 * would remount with someone else's values — and the person would save over someone else's
 * edit without ever seeing it. The fresh version is taken deliberately: with the button
 * of the re-read after a conflict.
 */
export function useCollectionSchedules(dataSource: string) {
  return useQuery({
    queryKey: collectionSchedulesKey(dataSource),
    queryFn: () => listCollectionSchedules({ dataSource }),
    refetchOnWindowFocus: false,
  });
}
