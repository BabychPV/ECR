import { useInfiniteQuery, type InfiniteData, type UseInfiniteQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

// ⚠ Apart from `api.ts`: that module is part of the grid chunk, which is at its size limit, and the grid doesn't need this list.
const PageSize = 50;

/** What changed in a submitted sheet since the submission, and the token of what the person has read. */
export type ChangesSinceSubmissionPage = components['schemas']['ChangesSinceSubmissionPage'];

/** The key of the list; the refusal «numbers have changed since you opened this» asks for it again. */
export function changesSinceSubmissionKey(documentId: number, sheetDefId: number, periodKey: number, sheetCopyId: number | null) {
  return ['document', documentId, periodKey, 'changes-since-submission', sheetDefId, sheetCopyId] as const;
}

/**
 * The list the person who approves reads before the decision.
 *
 * ⚠ Never from the cache: the token vouches for the numbers on the screen now, so every opening of the dialog reads again.
 * ⚠ Not repeated by itself: the pauses between the repetitions follow the server and reach a minute, and all that time the person would
 * see nothing but that it is being read. The dialog says the refusal at once and offers to read again.
 */
export function useChangesSinceSubmission(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  sheetCopyId: number | null,
  enabled: boolean,
): UseInfiniteQueryResult<InfiniteData<ChangesSinceSubmissionPage, string | null>> {
  return useInfiniteQuery({
    queryKey: changesSinceSubmissionKey(documentId, sheetDefId, periodKey, sheetCopyId),
    queryFn: ({ pageParam }: { pageParam: string | null }) =>
      apiFetch<ChangesSinceSubmissionPage>(
        `/api/v1/documents/${String(documentId)}/sheets/${String(sheetDefId)}/changes-since-submission`
          + `?periodKey=${String(periodKey)}&limit=${String(PageSize)}`
          + (sheetCopyId === null ? '' : `&sheetCopyId=${String(sheetCopyId)}`)
          + (pageParam === null ? '' : `&cursor=${encodeURIComponent(pageParam)}`),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor ?? null,
    enabled,
    retry: false,
    staleTime: 0,
    gcTime: 0,
    refetchOnMount: 'always',
    refetchOnWindowFocus: false,
  });
}
