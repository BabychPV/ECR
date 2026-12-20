import { useState, type JSX } from 'react';
import { Button } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { PeriodCalendarDto, ProjectRecalculationRequest } from '@/api/types';
import { effectivePeriodState } from '@/features/projects/periodEffective';
import { MountedLazyConfirmModal } from '@/features/projects/lazyPeriodsDialogs';
import { documentCountText, isRecalcActive } from '@/features/recalc/recalcProgress';
import {
  projectRecalcKey,
  rememberRecalcTotal,
  useProjectRecalcProgress,
} from '@/features/recalc/useProjectRecalcProgress';
import { RecalcSkippedList, type RecalcRequestOutcome } from '@/features/workflow/RecalcSkippedList';
import { formatMonthName, formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import { FilterInline } from '@/shared/ui/FilterBar';
import { showApiError, showDone } from '@/shared/ui/notify';

type CalendarPeriod = PeriodCalendarDto['periods'][number];

/**
 * Open months as a compact string: a contiguous range — «September–November 2026», otherwise a comma-separated list.
 */
export function openMonthsText(periods: readonly CalendarPeriod[], kind: string): string {
  if (periods.length === 0) return '';

  const sorted = [...periods].sort((a, b) => a.periodKey - b.periodKey);
  const first = sorted[0] as CalendarPeriod;
  const last = sorted.at(-1) as CalendarPeriod;
  const contiguous =
    kind === 'Monthly' &&
    first.year === last.year &&
    sorted.every((period, index) => period.sequence === first.sequence + index);

  if (contiguous && sorted.length > 1) {
    return `${formatMonthName(first.sequence)}–${formatMonthName(last.sequence)} ${String(first.year)}`;
  }

  return sorted.map((period) => formatPeriodKey(period.periodKey, kind)).join(', ');
}

/**
 * Project recalculation scope for the confirmation dialog (scenario a1; P2 of the live pass 08.11): OPEN months
 * (by effective state — locked ones are excluded by the server from the annual recalculation), the number of documents, and what
 * is skipped. Instead of the old «Every document of every period…», which was untrue.
 */
export function recalcScopeText(
  calendar: PeriodCalendarDto | null | undefined,
  projectCode: string,
  documentCount: number | null,
  now: number = Date.now(),
): string {
  const documents = documentCount ?? '—';
  const counted = documentCountText(documentCount);

  // ⚠ The calendar has not arrived yet (or the response has no periods) — a scope without months, not a dialog crash.
  if (calendar === undefined || calendar === null || !Array.isArray(calendar.periods)) {
    return t('recalcProgress.confirmScopeUnknown', { project: projectCode, documents, documentCount: counted });
  }

  const open = calendar.periods.filter((period) => {
    const state = effectivePeriodState(period, now);
    return state === 'Open' || state === 'Grace';
  });

  return open.length === 0
    ? t('recalcProgress.confirmScopeNoOpen', { documents, documentCount: counted })
    : t('recalcProgress.confirmScope', { months: openMonthsText(open, calendar.periodKind), documents, documentCount: counted });
}

/**
 * Recalculation of the WHOLE project (Q-151/Q-162) — an action of the document list and the Periods page.
 *
 * ✎ UAT recalc-progress (08.11, a-P3): the toast «finished: figures up to date» one second after scheduling was removed.
 * After confirmation — only «queued»; progress, completion with counters and failed documents are
 * shown by `ProjectRecalcBanner`, which reads the state from the SERVER (survives navigating to another page). The button
 * is busy while this project's recalculation is running — also per the server.
 *
 * ⚠ `periodKey: null` — the full year (`RecalculationJob`, Q-162).
 */
export function ProjectRecalculateAction({
  project,
  label,
}: {
  /** `documentCount` — from the project list (`ProjectSummary.documentCount`); without it the dialog writes «—». */
  readonly project: { readonly id: number; readonly code: string; readonly documentCount?: number | undefined };
  /** ✎ UAT-p3: button label when it must name the scope («Recalculate project…» on Periods); default — «Recalculate». */
  readonly label?: string | undefined;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [confirming, setConfirming] = useState(false);

  // ✎ UAT-recalc-ux: the response carries skipped (approved) sheets; `jobId: null` — nothing to calculate.
  const [recalcRequest, setRecalcRequest] = useState<RecalcRequestOutcome | null>(null);

  const progress = useProjectRecalcProgress(project.id);
  const running = progress.items.some(isRecalcActive);

  // Calendar — the same key `['periods', id]` as everywhere: usually already in the cache.
  const calendar = useQuery({
    queryKey: ['periods', project.id],
    queryFn: () => apiFetch<PeriodCalendarDto>(`/api/v1/projects/${String(project.id)}/periods`),
    enabled: confirming,
  });

  const recalculate = useMutation({
    mutationFn: (id: number) =>
      apiFetch<RecalcRequestOutcome>(`/api/v1/projects/${id}/recalculate`, {
        method: 'POST',
        body: JSON.stringify({ periodKey: null } satisfies ProjectRecalculationRequest),
      }),
    onSuccess: (job) => {
      setRecalcRequest(job);
      if (job.jobId === null || job.jobId === undefined) return;

      // ⛔ a1: «Queued…», never «finished» — completion is announced by the banner when all documents are done.
      // ✎ a1 (08.11, P3): «Queued N documents» with a real N — the year lays out all project documents (= documentCount);
      // the banner takes the same N while the server has not laid out yet (`withExpectedTotal`). Without a number — text without N.
      const total = project.documentCount;
      if (total === undefined) {
        showDone(t('recalcProgress.queuedToast', { project: project.code }));
      } else {
        rememberRecalcTotal(job.jobId, total);
        showDone(t('recalcProgress.queuedDocumentsToast', { project: project.code, total, documentCount: documentCountText(total) }));
      }
      void queryClient.invalidateQueries({ queryKey: projectRecalcKey(project.id) });
      void queryClient.invalidateQueries({ queryKey: projectRecalcKey(null) });
    },
    onError: showApiError,
  });

  return (
    <>
      <FilterInline>
        <Button
          variant="default"
          loading={recalculate.isPending || running}
          onClick={() => setConfirming(true)}
          data-project-recalculate={project.id}
        >
          {running ? t('workflow.recalcRunning') : (label ?? t('workflow.recalculate'))}
        </Button>
      </FilterInline>

      {/* ✎ UAT-recalc-ux: skipped approved sheets — immediately when there is nothing to calculate, or when the recalculation has finished. */}
      {recalcRequest !== null && (recalcRequest.nothingToRecalculate === true || (recalcRequest.jobId !== null && !running)) && (
        <RecalcSkippedList outcome={recalcRequest} />
      )}

      <MountedLazyConfirmModal
        opened={confirming}
        title={t('periods.recalcTitle', { code: project.code })}
        text={`${recalcScopeText(calendar.data, project.code, project.documentCount ?? null)}. ${t('periods.recalcConfirm')}`}
        verb={t('workflow.recalculate')}
        danger={false}
        isPending={recalculate.isPending}
        onConfirm={() => {
          recalculate.mutate(project.id);
          setConfirming(false);
        }}
        onClose={() => setConfirming(false)}
      />
    </>
  );
}
