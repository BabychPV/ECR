import { useEffect } from 'react';
import { skipToken, useQuery, useQueryClient } from '@tanstack/react-query';

/** Fallback delay: the slice may not exist (empty sheet, refusal) — the second queue of reads is released after 8 s. */
export const FIRST_SLICE_FALLBACK_MS = 8000;

/**
 * ✎ speed-first-open: `true` as soon as the grid put `true` into the cache `['first-slice', documentId, periodKey]`
 * (`DocumentGrid`, the first slice arrived) or the fallback timer fired. The key is only read from the cache
 * (`skipToken`) — not an "in-flight request"; a new document/period = a new key = `false`.
 * `documentId = null` — not a document page (the menu badge is on every page): there is nothing to wait for.
 */
export function useAfterFirstSlice(documentId: number | null, periodKey: number): boolean {
  const queryClient = useQueryClient();
  const done = useQuery<boolean>({ queryKey: ['first-slice', documentId, periodKey], queryFn: skipToken }).data ?? false;
  useEffect(() => {
    if (documentId === null) return undefined;
    const timer = setTimeout(
      () => queryClient.setQueryData<boolean>(['first-slice', documentId, periodKey], true),
      FIRST_SLICE_FALLBACK_MS,
    );
    return () => clearTimeout(timer);
  }, [queryClient, documentId, periodKey]);
  return documentId === null || done;
}
