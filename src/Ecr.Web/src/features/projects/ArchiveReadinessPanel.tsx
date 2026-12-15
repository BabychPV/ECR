import { useState, type JSX } from 'react';
import { Alert, Button, Group, Modal, Radio, Stack, Text, Textarea, Title } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { showApiError, showDone } from '@/shared/ui/notify';
import { statusKey } from '@/shared/ui/StatusBadge';
import {
  archiveReadinessKey,
  createSheetWaiver,
  fetchArchiveReadiness,
  revokeSheetWaiver,
  waiverRequest,
  type ArchivePendingSheet,
  type ArchiveReadinessView,
  type SheetPeriodWaiverView,
  type WaiverScope,
} from './archiveReadinessApi';

/** Найбільша довжина причини — та сама, що на сервері (`SheetPeriodWaiver.MaxReasonLength`). */
export const MaxWaiverReasonLength = 400;

/**
 * Підпис перешкоди.
 *
 * ⚠ Ключі — ЛІТЕРАЛАМИ, а не шаблоном: сторож каталогу бачить лише літерал.
 */
export function blockerText(
  blocker: string,
  view: Pick<ArchiveReadinessView, 'notSubmittedTotal' | 'submittedNotApprovedTotal'>,
): string {
  switch (blocker) {
    case 'WindowOpen':
      return t('projects.archiveReadiness.blocker.WindowOpen');
    case 'OpenPeriods':
      return t('projects.archiveReadiness.blocker.OpenPeriods');
    case 'DocumentReopens':
      return t('projects.archiveReadiness.blocker.DocumentReopens');
    case 'NotSubmitted':
      return t('projects.archiveReadiness.blocker.NotSubmitted', { count: view.notSubmittedTotal });
    case 'SubmittedNotApproved':
      return t('projects.archiveReadiness.blocker.SubmittedNotApproved', { count: view.submittedNotApprovedTotal });
    case 'Recalculations':
      return t('projects.archiveReadiness.blocker.Recalculations');
    case 'StreamSyncs':
      return t('projects.archiveReadiness.blocker.StreamSyncs');
    default:
      return blocker;
  }
}

/** Код аркуша з номером копії («F1 #2»). */
function sheetLabel(sheet: Pick<ArchivePendingSheet, 'sheetCode' | 'copyOrdinal'>): string {
  return sheet.copyOrdinal > 1 ? `${sheet.sheetCode} #${String(sheet.copyOrdinal)}` : sheet.sheetCode;
}

/** Стан аркуша тим самим словом, що й бейдж (`status.sheet.*`); не подано без рядка стану — чернетка. */
function sheetStatus(status: string): string {
  if (status === 'Submitted') return t(statusKey('sheet', 'Submitted'));
  if (status === 'Rejected') return t(statusKey('sheet', 'Rejected'));
  return t(statusKey('sheet', 'Draft'));
}

function period(periodKey: number | null | undefined): string {
  return periodKey == null ? t('projects.archiveReadiness.wholeYear') : formatPeriodKey(periodKey) || String(periodKey);
}

/** Ключ рядка «аркуш×період». */
function pendingKey(row: ArchivePendingSheet): string {
  return `${String(row.documentSheetId)}:${String(row.periodKey)}`;
}

/**
 * ✎ project-window (план 12.12, етап 7, §10.1–10.2): готовність року до архіву на вкладці Lifecycle — що заважає
 * позначці, не подані й подані-непогоджені аркуші, дія «не подається» з причиною і перелік знятих (зі скасуванням).
 *
 * ⛔ Право й видимість вирішує сервер: без керування проєктом чи без видимості всіх документів запит повертає 403, і
 * панель не показується. Знятий аркуш не блокує архів і в кампанії лічиться окремо, а не як прострочений.
 */
export function ArchiveReadinessPanel({ projectId }: { readonly projectId: number }): JSX.Element | null {
  const queryClient = useQueryClient();
  const readiness = useQuery({
    queryKey: archiveReadinessKey(projectId),
    queryFn: () => fetchArchiveReadiness(projectId),
    retry: false,
  });
  const [waiving, setWaiving] = useState<ArchivePendingSheet | null>(null);
  const [scope, setScope] = useState<WaiverScope>('sheetMonth');
  const [reason, setReason] = useState('');

  const refresh = async (): Promise<void> => {
    await queryClient.invalidateQueries({ queryKey: archiveReadinessKey(projectId) });
    // Зведення кампанії й лічильники «не подано» календаря теж змінились.
    await queryClient.invalidateQueries({ queryKey: ['periods', projectId] });
    await queryClient.invalidateQueries({ queryKey: ['campaign'] });
  };

  const waive = useMutation({
    mutationFn: (request: ReturnType<typeof waiverRequest>) => createSheetWaiver(projectId, request),
    onSuccess: async () => {
      await refresh();
      setWaiving(null);
      setReason('');
      showDone(t('projects.archiveReadiness.waived'));
    },
    onError: showApiError,
  });
  const revoke = useMutation({
    mutationFn: (waiverId: number) => revokeSheetWaiver(projectId, waiverId),
    onSuccess: async () => {
      await refresh();
      showDone(t('projects.archiveReadiness.revoked'));
    },
    onError: showApiError,
  });
  const waivingBusy = usePendingLoading(waive.isPending);
  const revokeBusy = usePendingLoading(revoke.isPending);

  if (readiness.isPending) {
    return (
      <Text size="sm" c="dimmed" mt="md" data-archive-readiness="loading">
        {t('projects.archiveReadiness.loading')}
      </Text>
    );
  }

  // 403/404: панель не для цього користувача — нічого не показуємо (дії життєвого циклу пояснюють самі).
  if (readiness.data === undefined) return null;

  const view = readiness.data;
  const canWaive = view.canWaive;

  const pendingColumns = (withAction: boolean): readonly DataTableColumn<ArchivePendingSheet>[] => [
    { key: 'document', label: t('projects.archiveReadiness.column.document'), mono: true, render: (row) => row.documentName },
    {
      key: 'sheet',
      label: t('projects.archiveReadiness.column.sheet'),
      render: (row) => `${sheetLabel(row)} · ${localized(row.sheetName)}`,
    },
    { key: 'period', label: t('projects.archiveReadiness.column.period'), render: (row) => period(row.periodKey) },
    { key: 'status', label: t('projects.archiveReadiness.column.status'), render: (row) => sheetStatus(row.status) },
    ...(withAction && canWaive
      ? [
          {
            key: 'action',
            label: '',
            sortable: false,
            render: (row: ArchivePendingSheet) => (
              <Button
                size="xs"
                variant="default"
                onClick={() => {
                  setScope('sheetMonth');
                  setReason('');
                  setWaiving(row);
                }}
                data-waive-sheet={pendingKey(row)}
              >
                {t('projects.archiveReadiness.waive')}
              </Button>
            ),
          } satisfies DataTableColumn<ArchivePendingSheet>,
        ]
      : []),
  ];

  const waiverColumns: readonly DataTableColumn<SheetPeriodWaiverView>[] = [
    { key: 'document', label: t('projects.archiveReadiness.column.document'), mono: true, render: (row) => row.documentName },
    {
      key: 'sheet',
      label: t('projects.archiveReadiness.column.sheet'),
      render: (row) => row.sheetCode ?? t('projects.archiveReadiness.wholeDocument'),
    },
    { key: 'period', label: t('projects.archiveReadiness.column.period'), render: (row) => period(row.periodKey) },
    { key: 'reason', label: t('projects.archiveReadiness.column.reason'), render: (row) => row.reason },
    { key: 'by', label: t('projects.archiveReadiness.column.by'), render: (row) => row.createdByName ?? '—' },
    ...(canWaive
      ? [
          {
            key: 'revoke',
            label: '',
            sortable: false,
            render: (row: SheetPeriodWaiverView) => (
              <Button
                size="xs"
                variant="subtle"
                loading={revokeBusy && revoke.variables === row.id}
                onClick={() => revoke.mutate(row.id)}
                data-revoke-waiver={String(row.id)}
              >
                {t('projects.archiveReadiness.revoke')}
              </Button>
            ),
          } satisfies DataTableColumn<SheetPeriodWaiverView>,
        ]
      : []),
  ];

  const scopes: readonly { readonly value: WaiverScope; readonly label: string }[] =
    waiving === null
      ? []
      : [
          {
            value: 'sheetMonth',
            label: t('projects.archiveReadiness.scope.sheetMonth', {
              sheet: sheetLabel(waiving),
              period: period(waiving.periodKey),
            }),
          },
          { value: 'sheetYear', label: t('projects.archiveReadiness.scope.sheetYear', { sheet: sheetLabel(waiving) }) },
          {
            value: 'documentMonth',
            label: t('projects.archiveReadiness.scope.documentMonth', { period: period(waiving.periodKey) }),
          },
          { value: 'documentYear', label: t('projects.archiveReadiness.scope.documentYear') },
        ];

  return (
    <Stack gap="sm" mt="lg" data-archive-readiness={view.ready ? 'ready' : 'blocked'}>
      <Title order={4}>{t('projects.archiveReadiness.title')}</Title>
      {view.ready ? (
        <Alert color="statusSuccess" variant="light" data-archive-ready="">
          {t('projects.archiveReadiness.ready')}
        </Alert>
      ) : (
        <Stack gap="xs">
          {view.blockers.map((blocker) => (
            <Text key={blocker} size="sm" fw={500} c="statusWarning" data-archive-blocker={blocker}>
              {blockerText(blocker, view)}
            </Text>
          ))}
        </Stack>
      )}
      <Text size="xs" c="dimmed" data-archive-automark={view.autoMarkEnabled ? 'on' : 'off'}>
        {view.autoMarkEnabled ? t('projects.archiveReadiness.autoMarkOn') : t('projects.archiveReadiness.autoMarkOff')}
      </Text>

      {view.submittedNotApproved.length > 0 && (
        <Stack gap="xs" data-archive-submitted="">
          <Title order={5}>{t('projects.archiveReadiness.submitted')}</Title>
          <DataTable<ArchivePendingSheet>
            columns={pendingColumns(false)}
            rows={view.submittedNotApproved}
            rowKey={pendingKey}
          />
          {view.submittedNotApprovedTotal > view.submittedNotApproved.length && (
            <Text size="xs" c="dimmed">
              {t('projects.archiveReadiness.more', {
                count: view.submittedNotApprovedTotal - view.submittedNotApproved.length,
              })}
            </Text>
          )}
        </Stack>
      )}

      {view.notSubmitted.length > 0 && (
        <Stack gap="xs" data-archive-not-submitted="">
          <Title order={5}>{t('projects.archiveReadiness.notSubmitted')}</Title>
          <DataTable<ArchivePendingSheet> columns={pendingColumns(true)} rows={view.notSubmitted} rowKey={pendingKey} />
          {view.notSubmittedTotal > view.notSubmitted.length && (
            <Text size="xs" c="dimmed">
              {t('projects.archiveReadiness.more', { count: view.notSubmittedTotal - view.notSubmitted.length })}
            </Text>
          )}
        </Stack>
      )}

      {view.waivers.length > 0 && (
        <Stack gap="xs" data-archive-waivers="">
          <Title order={5}>{t('projects.archiveReadiness.waivers')}</Title>
          <DataTable<SheetPeriodWaiverView> columns={waiverColumns} rows={view.waivers} rowKey={(row) => String(row.id)} />
        </Stack>
      )}

      <Modal
        opened={waiving !== null}
        onClose={() => setWaiving(null)}
        title={waiving === null ? '' : t('projects.archiveReadiness.waiveTitle', { document: waiving.documentName })}
      >
        <Stack gap="sm">
          <Text size="sm" c="dimmed">
            {t('projects.archiveReadiness.waiveHint')}
          </Text>
          <Radio.Group
            label={t('projects.archiveReadiness.scope')}
            value={scope}
            onChange={(value) => setScope(value as WaiverScope)}
          >
            <Stack gap="xs" mt="xs">
              {scopes.map((option) => (
                <Radio key={option.value} value={option.value} label={option.label} data-waiver-scope={option.value} />
              ))}
            </Stack>
          </Radio.Group>
          <Textarea
            label={t('projects.archiveReadiness.reason')}
            value={reason}
            onChange={(event) => setReason(event.currentTarget.value)}
            maxLength={MaxWaiverReasonLength}
            autosize
            minRows={2}
            required
            data-autofocus
          />
        </Stack>
        <Group justify="flex-end" mt="md">
          <Button variant="default" onClick={() => setWaiving(null)}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={reason.trim().length === 0}
            loading={waivingBusy}
            onClick={() => {
              if (waiving !== null) waive.mutate(waiverRequest(waiving, scope, reason));
            }}
          >
            {t('projects.archiveReadiness.waiveConfirm')}
          </Button>
        </Group>
      </Modal>
    </Stack>
  );
}
