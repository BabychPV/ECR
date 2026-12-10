import { useEffect, useRef, useState, type JSX } from 'react';
import { Badge, Button, Group, Stack, Text, Title, Tooltip } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { JobStatus } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { saveBlob } from '@/features/piData/saveBlob';
import { jobRefetchInterval, outcomeOf } from '@/features/workflow/jobFollow';
import { formatDateTime, formatDecimal, formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { notificationCloseButtonProps, showApiError, showDone } from '@/shared/ui/notify';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { errorCodeText } from '@/shared/ui/problemText';
import {
  approveCalcSubjectPeriod,
  fetchCalcSubjectExport,
  getCalcSubjectResults,
  listCalcSubjectPeriods,
  previousMonthKey,
  runCalcSubjectPeriod,
  type CalcSubject,
  type CalcSubjectPeriod,
  type CalcSubjectResult,
} from './api';

interface CalcSubjectPanelProps {
  readonly subject: CalcSubject;
  readonly canRun: boolean;
  readonly canApprove: boolean;
}

/** Стан періоду мовою інтерфейсу — ключі літералами (сторож каталогу бачить кожен). */
function statusText(status: string): string {
  return status === 'Approved' ? t('flaring.status.approved') : t('flaring.status.open');
}

/**
 * Шторка розрахунку-суб'єкта (✎ integ-flert-ui): періоди (стан, рядки, коли пораховано/погоджено, «склад змінено»),
 * «Порахувати період», «Перерахувати», «Погодити», результати вибраного періоду і вивантаження в Excel.
 *
 * ⛔ Погоджений період незмінний (B69): кнопки «Перерахувати» й «Погодити» на ньому вимкнені з поясненням; сервер однаково
 * відмовить 409. Відкритий період зі зміненим складом перераховується сам (прохід штампів складу) — позначка лише каже, що
 * числа зараз оновляться.
 */
export function CalcSubjectPanel({ subject, canRun, canApprove }: CalcSubjectPanelProps): JSX.Element {
  const queryClient = useQueryClient();
  const [newPeriod, setNewPeriod] = useState<number | null>(() => previousMonthKey());
  const [selected, setSelected] = useState<number | null>(null);
  const [approving, setApproving] = useState<number | null>(null);
  const [jobId, setJobId] = useState<string | null>(null);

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

  const run = useMutation({
    mutationFn: (periodKey: number) => runCalcSubjectPeriod(subject.id, periodKey),
    onSuccess: (job, periodKey) => {
      setJobId(job.jobId);
      setSelected(periodKey);
      notifications.show({ id: `flaring-run-${job.jobId}`, message: t('flaring.runQueued', { period: formatPeriodKey(periodKey) }), loading: true });
    },
    onError: showApiError,
  });

  const job = useQuery({
    queryKey: ['job', jobId],
    queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(jobId ?? '')}`),
    enabled: jobId !== null,
    refetchInterval: (query) => jobRefetchInterval(query),
    retry: false,
  });
  const outcome = jobId === null ? null : outcomeOf(job.data?.state, job.isError);

  // Підсумок — один раз на задачу: перечитати періоди й результати, сказати людині, чим закінчилось.
  const reported = useRef<string | null>(null);
  useEffect(() => {
    if (jobId === null || outcome === null || outcome === 'running' || reported.current === jobId) return;
    reported.current = jobId;
    notifications.hide(`flaring-run-${jobId}`);
    void queryClient.invalidateQueries({ queryKey: queryKeys.calcSubjects.subject(subject.id) });
    if (outcome === 'succeeded') {
      showDone(t('flaring.runDone'));
    } else {
      notifications.show({
        color: 'statusError',
        message: errorCodeText(job.data?.errorCode, t('flaring.runFailed')),
        closeButtonProps: notificationCloseButtonProps,
      });
    }
  }, [jobId, outcome, job.data?.errorCode, queryClient, subject.id]);

  const approve = useMutation({
    mutationFn: (periodKey: number) => approveCalcSubjectPeriod(subject.id, periodKey),
    onSuccess: async (period) => {
      setApproving(null);
      await queryClient.invalidateQueries({ queryKey: queryKeys.calcSubjects.subject(subject.id) });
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
  const busy = run.isPending || outcome === 'running';
  const runDisabledReason = !canRun ? t('flaring.noRunRight') : busy ? t('flaring.running') : null;

  const periodColumns: readonly DataTableColumn<CalcSubjectPeriod>[] = [
    { key: 'period', label: t('flaring.col.period'), sortValue: (p) => p.periodKey, render: (p) => formatPeriodKey(p.periodKey) },
    {
      key: 'status',
      label: t('flaring.col.status'),
      sortValue: (p) => p.status,
      render: (p) => (
        <Group gap="xs" wrap="wrap">
          <Badge size="sm" variant="light" color={p.status === 'Approved' ? 'statusSuccess' : 'gray'}>
            {statusText(p.status)}
          </Badge>
          {p.compositionChanged === true && (
            <Tooltip
              label={p.status === 'Approved' ? t('flaring.compositionChangedApprovedHint') : t('flaring.compositionChangedOpenHint')}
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
    { key: 'sourceRows', label: t('flaring.col.sourceRows'), num: true, sortValue: (p) => p.sourceRows, render: (p) => String(p.sourceRows) },
    { key: 'resultRows', label: t('flaring.col.results'), num: true, sortValue: (p) => p.resultRows, render: (p) => String(p.resultRows) },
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
        const recalcReason = approved ? t('flaring.approvedLocked') : runDisabledReason;
        // ✎ огляд #1100 №3: відкритий період зі зміненим складом стоїть у черзі на перерахунок — погодити його зараз означало б
        // заморозити старі числа (сервер однаково відмовить 409).
        const approveReason = !canApprove
          ? t('flaring.noApproveRight')
          : approved
            ? t('flaring.approvedLocked')
            : p.compositionChanged === true
              ? t('flaring.compositionStaleApprove')
              : null;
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
          </Group>
        );
      },
    },
  ];

  const resultColumns: readonly DataTableColumn<CalcSubjectResult>[] = [
    { key: 'row', label: t('flaring.col.row'), mono: true, sortValue: (r) => r.sourceRowKey ?? '', render: (r) => r.sourceRowKey ?? '—' },
    { key: 'output', label: t('flaring.col.output'), mono: true, sortValue: (r) => r.outputCode, render: (r) => r.outputCode },
    { key: 'value', label: t('flaring.col.value'), num: true, sortValue: (r) => Number(r.value), render: (r) => formatDecimal(r.value) ?? '—' },
    { key: 'unit', label: t('flaring.col.unit'), sortValue: (r) => r.unitCode ?? '', render: (r) => r.unitCode ?? '' },
  ];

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
              {t('flaring.resultsOf', { period: formatPeriodKey(shown.periodKey) })}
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
          {results.data?.truncated === true && (
            <Text size="sm" c="dimmed" data-testid="flaring-results-truncated">
              {t('flaring.resultsTruncated', { count: results.data.items.length })}
            </Text>
          )}
          <DataTable<CalcSubjectResult>
            columns={resultColumns}
            rows={shown.lastRunId === null ? [] : results.data?.items}
            rowKey={(r) => `${r.sourceRowKey ?? ''}|${r.outputCode}`}
            defaultSort={{ key: 'row', direction: 'asc' }}
            isPending={shown.lastRunId !== null && results.isPending}
            error={results.error}
            onRetry={() => void results.refetch()}
            emptyTitle={t('flaring.noResults')}
            height={420}
            caption={t('flaring.resultsOf', { period: formatPeriodKey(shown.periodKey) })}
            captionHidden
          />
        </Stack>
      )}

      <ConfirmModal
        opened={approving !== null}
        title={t('flaring.approveTitle', { period: approving === null ? '' : formatPeriodKey(approving), name: subject.name })}
        verb={t('flaring.approve')}
        isPending={approve.isPending}
        onConfirm={() => {
          if (approving !== null && !approve.isPending) approve.mutate(approving);
        }}
        onClose={() => setApproving(null)}
      >
        <Text size="sm">{t('flaring.approveText')}</Text>
      </ConfirmModal>
    </Stack>
  );
}
