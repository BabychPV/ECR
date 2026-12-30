import { useEffect, useRef } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { useOwnActiveJobs } from '@/features/jobs/useMyTasks';
import { jitteredUp, stepOf, streakOf } from '@/shared/polling/pollBackoff';
import { useDocumentListSummary } from './listSummary';

/**
 * The same number again: after half a minute, then more and more rarely (a hidden tab asks nothing). It can stay for ever: an approved month
 * whose input changed is not recalculated by itself, and the summary is the most expensive question of the list.
 */
const StaleCountPollSteps: readonly number[] = [30_000, 60_000, 120_000, 300_000, 600_000];

/**
 * How many documents need a recalculation, by the summary of the list (`undefined` - not known yet).
 *
 * F389: nobody tells the list that a recalculation is finished when another person or the system has started it, so while something waits
 * (`staleOnPage` - rows of the page that say so) the summary is asked again; with nothing to wait for there is no poll. When a job of the
 * person ends, it is asked at once and the steps begin again: the server may answer from its memory first. The rows are
 * read again only when the number has changed or the rows say more than it does.
 */
export function useStaleCount(periodKey: number | null, year: number | null, projectId: number | null, staleOnPage: number): number | undefined {
  const client = useQueryClient();
  const ownJobs = useOwnActiveJobs();
  const running = useRef(ownJobs);
  const ended = useRef(0);
  const summary = useDocumentListSummary(
    periodKey,
    {
      refetchInterval: (query) => {
        const { state } = query;
        const waiting = Math.max(state.data?.staleResultsCount ?? 0, staleOnPage);

        return waiting === 0 ? false : jitteredUp(stepOf(StaleCountPollSteps, streakOf(query, state.dataUpdatedAt, `${String(waiting)}/${String(ended.current)}`)), state.dataUpdatedAt);
      },
    },
    projectId,
    year,
  );
  const count = summary.data?.staleResultsCount;
  const scope = [periodKey, year, projectId].join();
  const last = useRef<{ scope: string; count: number } | null>(null);
  const rows = useRef(staleOnPage);
  useEffect(() => {
    rows.current = staleOnPage;
  });

  useEffect(() => {
    const before = running.current;
    running.current = ownJobs;
    if (ownJobs >= before) return;
    ended.current += 1;
    void client.invalidateQueries({ queryKey: ['documents', 'summary'] });
  }, [client, ownJobs]);

  useEffect(() => {
    if (count === undefined) return;
    const before = last.current;
    last.current = { scope, count };
    if (before?.scope !== scope || (before.count === count && count >= rows.current)) return;
    void client.invalidateQueries({ predicate: ({ queryKey }) => queryKey[0] === 'documents' && queryKey[3] === 'pages' });
  }, [client, scope, count, summary.dataUpdatedAt]);

  return count;
}
