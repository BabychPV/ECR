import { Suspense, useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, Stack, Text, Title, Tooltip } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { compositionProblem } from '@/features/documents/compositions/compositionIssues';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { saveBlob } from '@/shared/download/saveBlob';
import { formatDateTime, formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { showApiError, showDone } from '@/shared/ui/notify';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { CalcSubjectRows } from './CalcSubjectRows';
import { useJobTracker } from './jobTracker';
import {
  approveCalcSubjectPeriod,
  fetchCalcSubjectExport,
  getCalcSubjectResults,
  listCalcSubjectPeriods,
  previousMonthKey,
  runCalcSubjectPeriod,
  type CalcSubject,
  type CalcSubjectPeriod,
} from './api';
import { dialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/* Return-to-work dialog is loaded via `import()` (route budget `D-132`): it is needed only after a click. */
const ReopenPeriodDialog = lazyPart(async () => ({ default: (await import('./ReopenPeriodDialog')).ReopenPeriodDialog }), dialogNotLoaded((part: { readonly periodKey: unknown }) => part.periodKey !== null));
/* ✎ sync-months-outside-project: the rejected-rows dialog — likewise only after a click. */
const RejectedRowsDialog = lazyPart(async () => ({ default: (await import('./RejectedRowsDialog')).RejectedRowsDialog }), dialogNotLoaded((part: { readonly periodKey: unknown }) => part.periodKey !== null));

interface CalcSubjectPanelProps {
  readonly subject: CalcSubject;
  readonly canRun: boolean;
  readonly canApprove: boolean;
  /** ✎ project-window (§7.6): the `Calculation.ReopenSubjectPeriod` right — «Return to work» on an approved month. */
  readonly canReopen?: boolean;
  /** Address of «Report sets» (the `features` layer knows nothing about routes — the page supplies it). */
  readonly reportDatasetsPath: string;
}

/** Period state in the interface language — keys as literals (the catalog guard sees each one). */
function statusText(status: string): string {
  return status === 'Approved' ? t('flaring.status.approved') : t('flaring.status.open');
}

/**
 * Why the numbers of a month are missing or out of date (✎ sync-months-outside-project, AC-D); `null` — they are not. A month
 * outside every linked project never advises a recalculation: the server refuses it. A failed run names rejected rows
 * only when there are some, else the known cause, else a neutral text — it may fail before a single row is read.
 */
function monthProblem(period: CalcSubjectPeriod): { readonly badge: string; readonly text: string } | null {
  const params = { period: formatPeriodKey(period.periodKey) };
  const attempt = period.lastAttempt;
  if (period.outsideProjects && (period.outdatedReason === 'OutsideProjects' || period.lastRunId === null)) {
    return period.lastRunId === null
      ? { badge: t('flaring.noResult'), text: t('flaring.outsideNoResultHint', params) }
      : { badge: t('flaring.outdated'), text: t('flaring.outsideOutdatedHint', params) };
  }
  if (period.outdatedReason === 'ChangeNotCalculated') return { badge: t('flaring.outdated'), text: t('flaring.changeNotCalculatedHint', params) };
  if (attempt?.failed !== true) return null;
  // Approved after the failure (possible only before the approval began to refuse it): recalculation is refused, so do not advise it.
  if (period.status === 'Approved') return { badge: t('flaring.lastRunFailed'), text: t('flaring.lastRunFailedApprovedHint', params) };

  const year = Math.trunc(period.periodKey / 100);
  const result = period.lastRunId === null ? t('flaring.noResultHint', params) : t('flaring.lastRunFailedHint', params);
  const reason =
    attempt.cause === 'windowClosed'
      ? t('flaring.failed.windowClosed')
      : attempt.rowsRejected > 0
        ? t('flaring.failed.rowsRejected', { count: attempt.rowsRejected })
        : attempt.cause === 'sourceProjectMissing'
          ? t('flaring.failed.sourceProjectMissing', { year })
          : attempt.cause === 'sourceProjectArchived'
            ? t('flaring.failed.sourceProjectArchived', { year })
            : t('flaring.failed.unknown');
  return { badge: period.lastRunId === null ? t('flaring.noResult') : t('flaring.lastRunFailed'), text: `${result} ${reason}` };
}

function MonthProblemBadge({ period }: { readonly period: CalcSubjectPeriod }): JSX.Element | null {
  const problem = monthProblem(period);
  if (problem === null) return null;
  return (
    <Tooltip label={problem.text} multiline w={280}>
      <Badge
        size="sm"
        variant="light"
        color="statusError"
        style={{ width: 'max-content', flexShrink: 0 }}
        data-testid={`flaring-last-failed-${String(period.periodKey)}`}
      >
        {problem.badge}
      </Badge>
    </Tooltip>
  );
}

/** How many compositions the hint names; the others are counted. */
const NamedCompositions = 5;

/** The shown numbers were calculated with gas compositions that do not add up to 100 %: which ones and what to do. */
function WrongCompositionBadge({ period }: { readonly period: CalcSubjectPeriod }): JSX.Element | null {
  const found = period.compositions ?? [];
  if (found.length === 0) return null;
  const named = found.filter((issue) => issue.caseEntryId !== null).slice(0, NamedCompositions);
  const others = found.reduce((sum, issue) => sum + issue.count, 0) - named.length;
  const hint = [
    ...named.map((issue) => compositionProblem(issue)),
    ...(others > 0 ? [t('inspector.issues.composition.more', { count: others })] : []),
    t(found.some((issue) => issue.caseName != null) ? 'flaring.wrongComposition.correct' : 'flaring.wrongComposition.ask'),
  ].join('\n');
  return (
    <Tooltip label={hint} multiline w={320} style={{ whiteSpace: 'pre-line' }}>
      <Badge
        size="sm"
        variant="light"
        color="statusWarning"
        style={{ width: 'max-content', flexShrink: 0 }}
        data-testid={`flaring-wrong-composition-${String(period.periodKey)}`}
      >
        {t('flaring.wrongComposition.badge')}
      </Badge>
    </Tooltip>
  );
}

/** Why outdated numbers can not be approved — the same reason the server refuses with; `null` — not outdated. */
function outdatedApproveReason(period: CalcSubjectPeriod): string | null {
  if (period.outdatedReason === 'OutsideProjects' || (period.outsideProjects && period.compositionChanged === true)) {
    return t('flaring.outsideApprove');
  }
  if (period.outdatedReason === 'ChangeNotCalculated') return t('flaring.changeNotCalculatedApprove');
  return period.outdatedReason === 'LastRunFailed' ? t('flaring.lastRunFailedApprove') : null;
}

/**
 * Calculation-subject drawer (✎ integ-flert-ui): periods (state, rows, when calculated/approved, «composition changed»),
 * «Calculate period», «Recalculate», «Approve», results of the selected period and the Excel export.
 *
 * ⛔ An approved period is immutable (B69): the «Recalculate» and «Approve» buttons on it are disabled with an explanation; the server would
 * refuse with 409 anyway. An open period with a changed composition recalculates itself (composition-stamp pass) — the mark only says that
 * the numbers are about to be refreshed.
 */
export function CalcSubjectPanel({
  subject,
  canRun,
  canApprove,
  canReopen = false,
  reportDatasetsPath,
}: CalcSubjectPanelProps): JSX.Element {
  const queryClient = useQueryClient();
  const [newPeriod, setNewPeriod] = useState<number | null>(() => previousMonthKey());
  const [selected, setSelected] = useState<number | null>(null);
  const [approving, setApproving] = useState<number | null>(null);
  // The dialog is mounted on first open and stays (reopening — without chunk flicker).
  const [reopenAsked, setReopenAsked] = useState(false);
  const [reopening, setReopening] = useState<number | null>(null);
  const [rejectedAsked, setRejectedAsked] = useState(false);
  const [rejectedOf, setRejectedOf] = useState<number | null>(null);

  const periods = useQuery({
    queryKey: queryKeys.calcSubjects.periods(subject.id),
    queryFn: () => listCalcSubjectPeriods(subject.id),
  });
  const shownPeriod = selected ?? periods.data?.[0]?.periodKey ?? null;
  const shown = periods.data?.find((p) => p.periodKey === shownPeriod);
  const results = useQuery({
    queryKey: queryKeys.calcSubjects.results(subject.id, shownPeriod),
    queryFn: () => getCalcSubjectResults(subject.id, shownPeriod ?? 0),
    enabled: shown?.lastRunId !== null && shown?.lastRunId !== undefined,
  });

  const tracker = useJobTracker();
  const run = useMutation({
    mutationFn: (periodKey: number) => runCalcSubjectPeriod(subject.id, periodKey),
    onSuccess: (job, periodKey) => {
      setSelected(periodKey);
      tracker.track(`run:${String(subject.id)}:${String(periodKey)}`, job.jobId, {
        subjectId: subject.id,
        queuedText: t('flaring.runQueued', {
          period: formatPeriodKey(periodKey),
        }),
        doneText: t('flaring.runDone'),
        failedText: t('flaring.runFailed'),
      });
    },
    onError: showApiError,
  });
  // «Running» comes from the job state on the server (`jobTracker.tsx`): survives tab switching and drawer closing.
  const running = tracker.isRunning(`run:${String(subject.id)}:`);

  const approve = useMutation({
    mutationFn: (periodKey: number) => approveCalcSubjectPeriod(subject.id, periodKey),
    onSuccess: async (period) => {
      setApproving(null);
      await queryClient.invalidateQueries({
        queryKey: queryKeys.calcSubjects.subject(subject.id),
      });
      showDone(t('flaring.approved', { period: formatPeriodKey(period.periodKey) }));
    },
    onError: showApiError,
  });

  const exportFile = useMutation({
    mutationFn: (periodKey: number) => fetchCalcSubjectExport(periodKey, subject.id),
    onSuccess: (file, periodKey) => saveBlob(file.blob, file.fileName ?? `flaring-${String(periodKey)}-${subject.code}.xlsx`),
    onError: showApiError,
  });

  const runLoading = usePendingLoading(run.isPending);
  const exportLoading = usePendingLoading(exportFile.isPending);
  const busy = run.isPending || running;
  const runDisabledReason = !canRun ? t('flaring.noRunRight') : busy ? t('flaring.running') : null;

  const periodColumns: readonly DataTableColumn<CalcSubjectPeriod>[] = [
    {
      key: 'period',
      label: t('flaring.col.period'),
      sortValue: (p) => p.periodKey,
      render: (p) => formatPeriodKey(p.periodKey),
    },
    {
      key: 'status',
      label: t('flaring.col.status'),
      sortValue: (p) => p.status,
      render: (p) => (
        <Group gap="xs" wrap="wrap">
          {/* ✎ project-window (stage 4): an approved row has three buttons («Return to work» next to them) — the state column used to shrink,
              and Mantine cut the badge label to «APP…». Width follows content, no shrinking (like `PermitStateBadge`). */}
          <Badge
            size="sm"
            variant="light"
            color={p.status === 'Approved' ? 'statusSuccess' : 'gray'}
            style={{ width: 'max-content', flexShrink: 0 }}
            data-testid={`flaring-status-${String(p.periodKey)}`}
          >
            {statusText(p.status)}
          </Badge>
          {/* ✎ sync-months-outside-project (AC-D): a month whose last run failed is never shown as a plain result —
              without any result it is «No result», with an earlier one the earlier numbers are marked. */}
          <MonthProblemBadge period={p} />
          <WrongCompositionBadge period={p} />
          {p.compositionChanged === true && (
            <Tooltip
              label={
                p.status === 'Approved'
                  ? t('flaring.compositionChangedApprovedHint')
                  : p.outsideProjects
                    ? t('flaring.outsideOutdatedHint', { period: formatPeriodKey(p.periodKey) })
                    : t('flaring.compositionChangedOpenHint')
              }
              multiline
              w={260}
            >
              <Badge size="sm" variant="light" color="statusWarning" data-testid="flaring-composition-changed">
                {p.status === 'Approved' ? t('flaring.compositionChangedApproved') : t('flaring.compositionChangedOpen')}
              </Badge>
            </Tooltip>
          )}
        </Group>
      ),
    },
    {
      key: 'sourceRows',
      label: t('flaring.col.sourceRows'),
      num: true,
      sortValue: (p) => p.sourceRows,
      render: (p) => String(p.sourceRows),
    },
    {
      key: 'resultRows',
      label: t('flaring.col.results'),
      num: true,
      sortValue: (p) => p.resultRows,
      render: (p) =>
        p.lastAttempt !== null && p.lastAttempt !== undefined && p.lastAttempt.rowsRejected > 0 ? (
          <Group gap="xs" wrap="nowrap" justify="flex-end" onClick={(event) => event.stopPropagation()}>
            <span>{String(p.resultRows)}</span>
            <Button
              size="xs"
              variant="subtle"
              color="statusWarning"
              data-testid={`flaring-rejected-${String(p.periodKey)}`}
              onClick={() => {
                setRejectedAsked(true);
                setRejectedOf(p.periodKey);
              }}
            >
              {t('flaring.rejectedRows', { count: p.lastAttempt.rowsRejected })}
            </Button>
          </Group>
        ) : (
          String(p.resultRows)
        ),
    },
    {
      key: 'calculatedAt',
      label: t('flaring.col.calculatedAt'),
      sortValue: (p) => p.calculatedAt ?? '',
      render: (p) => (p.calculatedAt === null ? '—' : formatDateTime(p.calculatedAt)),
    },
    {
      key: 'approvedAt',
      label: t('flaring.col.approvedAt'),
      sortValue: (p) => p.approvedAt ?? '',
      render: (p) => (p.approvedAt === null ? '—' : formatDateTime(p.approvedAt)),
    },
    {
      key: 'actions',
      label: t('flaring.col.actions'),
      sortable: false,
      render: (p) => {
        const approved = p.status === 'Approved';
        const recalcReason = approved ? t('flaring.approvedLocked') : p.outsideProjects ? t('flaring.outsideRecalculate') : runDisabledReason;
        // ✎ review #1100 no. 3: an open period with a changed composition is queued for recalculation — approving it now would
        // freeze stale numbers (the server would refuse with 409 anyway).
        const approveReason = !canApprove
          ? t('flaring.noApproveRight')
          : approved
            ? t('flaring.approvedLocked')
            : p.lastRunId === null
              ? t('flaring.notCalculated')
              : (outdatedApproveReason(p) ?? (p.compositionChanged === true ? t('flaring.compositionStaleApprove') : null));
        return (
          <Group gap="xs" wrap="nowrap" onClick={(event) => event.stopPropagation()}>
            <Tooltip label={recalcReason ?? ''} disabled={recalcReason === null} multiline w={240}>
              <Button
                size="xs"
                variant="default"
                disabled={recalcReason !== null}
                data-testid={`flaring-recalc-${String(p.periodKey)}`}
                onClick={() => run.mutate(p.periodKey)}
              >
                {t('flaring.recalculate')}
              </Button>
            </Tooltip>
            <Tooltip label={approveReason ?? ''} disabled={approveReason === null} multiline w={240}>
              <Button
                size="xs"
                variant="default"
                disabled={approveReason !== null}
                data-testid={`flaring-approve-${String(p.periodKey)}`}
                onClick={() => {
                  approve.reset();
                  setApproving(p.periodKey);
                }}
              >
                {t('flaring.approve')}
              </Button>
            </Tooltip>
            {/* ✎ project-window (§7.6): return an approved month to work — only with the right; the window conditions are known to the server. */}
            {approved && canReopen && (
              <Button
                size="xs"
                variant="default"
                data-testid={`flaring-reopen-${String(p.periodKey)}`}
                onClick={() => {
                  setReopenAsked(true);
                  setReopening(p.periodKey);
                }}
              >
                {t('flaring.reopen')}
              </Button>
            )}
          </Group>
        );
      },
    },
  ];

  const shownProblem = shown === undefined ? null : monthProblem(shown);

  return (
    <Stack gap="lg">
      <Stack gap="xs">
        <Title order={3} size="h5">
          {t('flaring.calculatePeriod')}
        </Title>
        <Group gap="sm" align="flex-end" wrap="wrap">
          <PeriodPicker value={newPeriod} onChange={setNewPeriod} label={t('flaring.col.period')} id="flaring-new-period" />
          <Tooltip label={runDisabledReason ?? ''} disabled={runDisabledReason === null} multiline w={240}>
            <Button
              disabled={runDisabledReason !== null || newPeriod === null}
              loading={runLoading}
              data-testid="flaring-run"
              onClick={() => {
                if (newPeriod !== null && !run.isPending) run.mutate(newPeriod);
              }}
            >
              {t('flaring.calculate')}
            </Button>
          </Tooltip>
        </Group>
        <Text size="sm" c="dimmed">
          {t('flaring.calculateHint')}
        </Text>
      </Stack>

      <Stack gap="xs">
        <Title order={3} size="h5">
          {t('flaring.periods')}
        </Title>
        <DataTable<CalcSubjectPeriod>
          columns={periodColumns}
          rows={periods.data}
          rowKey={(p) => String(p.periodKey)}
          rowLabel={(p) => formatPeriodKey(p.periodKey)}
          defaultSort={{ key: 'period', direction: 'desc' }}
          isPending={periods.isPending}
          error={periods.error}
          onRetry={() => void periods.refetch()}
          emptyTitle={t('flaring.noPeriods')}
          emptyHint={t('flaring.noPeriodsHint')}
          onRowClick={(p) => setSelected(p.periodKey)}
          selectedKey={shownPeriod === null ? undefined : String(shownPeriod)}
          caption={t('flaring.periods')}
          captionHidden
        />
      </Stack>

      {shown !== undefined && (
        <Stack gap="xs">
          <Group justify="space-between" wrap="nowrap">
            <Title order={3} size="h5">
              {t('flaring.resultsOf', {
                period: formatPeriodKey(shown.periodKey),
              })}
            </Title>
            <Button
              variant="default"
              size="xs"
              loading={exportLoading}
              disabled={shown.lastRunId === null}
              data-testid="flaring-export-subject"
              onClick={() => {
                if (!exportFile.isPending) exportFile.mutate(shown.periodKey);
              }}
            >
              {t('flaring.export')}
            </Button>
          </Group>
          {shownProblem !== null && (
            <Alert color={shown.lastRunId === null ? 'statusError' : 'statusWarning'} data-testid="flaring-last-failed-note">
              {shownProblem.text}
            </Alert>
          )}
          {results.data?.truncated === true && (
            <Text size="sm" c="dimmed" data-testid="flaring-results-truncated">
              {t('flaring.resultsTruncated', {
                count: results.data.items.length,
              })}
            </Text>
          )}
          <CalcSubjectRows
            reportDatasetsHref={`${reportDatasetsPath}?calcSubject=${encodeURIComponent(subject.code)}`}
            results={shown.lastRunId === null ? { items: [], truncated: false } : results.data}
            isPending={shown.lastRunId !== null && results.isPending}
            error={results.error}
            onRetry={() => void results.refetch()}
            caption={t('flaring.resultsOf', {
              period: formatPeriodKey(shown.periodKey),
            })}
          />
        </Stack>
      )}

      <ConfirmModal
        opened={approving !== null}
        title={t('flaring.approveTitle', {
          period: approving === null ? '' : formatPeriodKey(approving),
          name: subject.name,
        })}
        verb={t('flaring.approve')}
        isPending={approve.isPending}
        onConfirm={() => {
          if (approving !== null && !approve.isPending) approve.mutate(approving);
        }}
        onClose={() => setApproving(null)}
      >
        <Text size="sm">{t('flaring.approveText')}</Text>
      </ConfirmModal>

      {rejectedAsked && (
        <Suspense fallback={null}>
          <RejectedRowsDialog subject={subject} periodKey={rejectedOf} onClose={() => setRejectedOf(null)} />
        </Suspense>
      )}

      {reopenAsked && (
        <Suspense fallback={null}>
          <ReopenPeriodDialog subject={subject} periodKey={reopening} onClose={() => setReopening(null)} />
        </Suspense>
      )}
    </Stack>
  );
}
