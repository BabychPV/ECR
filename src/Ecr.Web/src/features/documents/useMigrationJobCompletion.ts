import { useEffect, useRef } from 'react';
import { useQueryClient, type UseQueryResult } from '@tanstack/react-query';
import type { JobStatus } from '@/api/types';
import { isSliceKey } from '@/api/queryKeys';
import { invalidateAllSlices } from '@/features/grid/allSlices';
import { useJobStatus } from '@/features/jobs/useJobStatus';
import { t } from '@/shared/i18n';
import { showDone, showWarning } from '@/shared/ui/notify';

/**
 * Completion of the background template version migration (D-2 RC15B): polls the task, and when it finishes -
 * invalidates caches and shows the summary.
 *
 * ⛔ Lives at the PAGE level (`useVersionMigrationAction`), not the dialog: the dialog can be closed while the migration
 * runs ("can be closed, the task stays in My tasks"). If the invalidation and the toast were in the dialog, after its
 * closing the grids would stay on the old project structure, and the person would not see the summary.
 *
 * ⚠ The structure of ALL project documents changed (sheets, tables, columns) - a narrow invalidation would risk
 * leaving a stale grid, so the whole query cache is reset; slices - by the hidden-grids rule (`C1-01`,
 * PSS-19b). Task state - the same `['job', id]` query the dialog reads: no extra requests.
 *
 * @param jobId Migration task; `null` - no migration.
 * @param dialogOpen The dialog is open: it already shows the refusal reason itself, no toast needed.
 * @param onSucceeded The migration finished successfully (caches already reset): close the dialog, forget the task.
 * @param typedAtRisk F183: the report named typed numbers the next load may replace. The result says so again, and it stays until it is closed.
 */
export function useMigrationJobCompletion(
  jobId: string | null,
  dialogOpen: boolean,
  onSucceeded: () => void,
  typedAtRisk = false,
): UseQueryResult<JobStatus> {
  const queryClient = useQueryClient();
  const job = useJobStatus(jobId);
  const state = job.data?.state ?? null;
  const message = job.data?.message ?? null;
  const error = job.data?.error ?? null;

  // The latest current pair "dialog open / callback" without re-running the effect on every render.
  const latest = useRef({ dialogOpen, onSucceeded, typedAtRisk });
  latest.current = { dialogOpen, onSucceeded, typedAtRisk };
  const handled = useRef<string | null>(null);

  useEffect(() => {
    if (jobId === null || handled.current === jobId) return;

    if (state === 'Succeeded') {
      handled.current = jobId;
      // ⛔ PSS-19b: slices — separately, targeted (`invalidateAllSlices`): visible ones are refetched, hidden sheet grids
      // only become stale and catch up on show. Before that there was `invalidateQueries()` without a filter here — and
      // every hidden grid (up to 91 of the heaviest `GET`) was refetched at once. The rest of the cache — as before, entirely:
      // what exactly in it depends on the template structure, a narrow list would only guess.
      void Promise.all([
        queryClient.invalidateQueries({ predicate: (query) => !isSliceKey(query.queryKey) }),
        invalidateAllSlices(queryClient),
      ]).then(() => {
        const result = message ?? t('documents.migrateVersionTitle');
        if (latest.current.typedAtRisk) showWarning(result, `migration-${jobId}`);
        else showDone(result);
        latest.current.onSucceeded();
      });
    } else if (state === 'Failed' || state === 'Cancelled') {
      handled.current = jobId;
      if (!latest.current.dialogOpen) {
        showWarning(t('documents.migrateJobFailed', { reason: error ?? '' }));
      }
    }
  }, [jobId, state, message, error, queryClient]);

  return job;
}
