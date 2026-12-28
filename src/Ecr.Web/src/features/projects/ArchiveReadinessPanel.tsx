import { useState, type JSX } from 'react';
import { Alert, Button, Group, Modal, NativeSelect, Radio, Stack, Text, Textarea, Title } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { periodNameOf } from '@/features/documents/documentPeriod';
import { t } from '@/shared/i18n';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { showApiError, showDone } from '@/shared/ui/notify';
import { statusKey } from '@/shared/ui/StatusBadge';
import { sheetCodeLabel, sheetDisplayName } from './sheetDisplay';
import { ReturnedByDocument, type WaiveTarget } from './ReturnedByDocument';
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

/** Maximum reason length — the same as on the server (`SheetPeriodWaiver.MaxReasonLength`). */
export const MaxWaiverReasonLength = 400;

/**
 * Obstacle label.
 *
 * ⚠ Keys are LITERALS, not a template: the catalog guard sees only a literal.
 */
export function blockerText(
  blocker: string,
  view: Pick<ArchiveReadinessView, 'returnedTotal' | 'submittedNotApprovedTotal'>,
): string {
  switch (blocker) {
    case 'WindowOpen':
      return t('projects.archiveReadiness.blocker.WindowOpen');
    case 'OpenPeriods':
      return t('projects.archiveReadiness.blocker.OpenPeriods');
    case 'DocumentReopens':
      return t('projects.archiveReadiness.blocker.DocumentReopens');
    case 'Returned':
      return t('projects.archiveReadiness.blocker.Returned', { count: view.returnedTotal });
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

/** Sheet state in the same word as the badge (`status.sheet.*`); `Draft` — returned to draft. */
function sheetStatus(status: string): string {
  if (status === 'Submitted') return t(statusKey('sheet', 'Submitted'));
  if (status === 'Rejected') return t(statusKey('sheet', 'Rejected'));
  return t(statusKey('sheet', 'Draft'));
}

function periodOf(periodKey: number | null | undefined, kind: string | undefined): string {
  return periodKey == null ? t('projects.archiveReadiness.wholeYear') : periodNameOf(periodKey, kind);
}

/** Key of a "sheet×period" row. */
function pendingKey(row: ArchivePendingSheet): string {
  return `${String(row.documentSheetId)}:${String(row.periodKey)}`;
}

/**
 * ✎ project-window (plan 12.12, stage 7, §10.1–10.2): year readiness for archive on the Lifecycle tab — what blocks
 * the mark, sheets returned for rework and submitted-unapproved, the "not submitted" action with a reason and the list of waived ones (with undo).
 *
 * ⛔ The right and visibility are decided by the server: without managing the project or without visibility of all documents the request returns 403, and
 * the panel is not shown. A waived sheet does not block the archive and is counted separately in the campaign, not as overdue.
 */
export function ArchiveReadinessPanel({ projectId, periodKind }: {
  readonly projectId: number;
  /** `PeriodKind` of the project; without it the periods are named as months. */
  readonly periodKind?: string | undefined;
}): JSX.Element | null {
  const period = (periodKey: number | null | undefined): string => periodOf(periodKey, periodKind);
  const queryClient = useQueryClient();
  const readiness = useQuery({
    queryKey: archiveReadinessKey(projectId),
    queryFn: () => fetchArchiveReadiness(projectId),
    retry: false,
  });
  const [waiving, setWaiving] = useState<ArchivePendingSheet | null>(null);
  /** Months to choose from (sheet; document; rejected): there is more than one — the dialog picks a month by scope. */
  const [waivingTarget, setWaivingTarget] = useState<WaiveTarget | null>(null);
  const [scope, setScope] = useState<WaiverScope>('sheetMonth');
  const [reason, setReason] = useState('');

  const refresh = async (): Promise<void> => {
    await queryClient.invalidateQueries({ queryKey: archiveReadinessKey(projectId) });
    // The campaign summary and the calendar's "not submitted" counters changed too.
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

  // 403/404: the panel is not for this user — show nothing (the lifecycle actions explain themselves).
  if (readiness.data === undefined) return null;

  const view = readiness.data;
  const canWaive = view.canWaive;
  // Sheets that hold the year and that this person doesn't see: counted, never named.
  const notNamed = view.returnedNotNamed + view.submittedNotNamed;
  const moreSubmitted = view.submittedNotApprovedTotal - view.submittedNotNamed - view.submittedNotApproved.length;

  // Submitted but not approved — a flat list (no actions here: only a returned one can be waived).
  const pendingColumns: readonly DataTableColumn<ArchivePendingSheet>[] = [
    { key: 'document', label: t('projects.archiveReadiness.column.document'), mono: true, render: (row) => row.documentName },
    {
      key: 'sheet',
      label: t('projects.archiveReadiness.column.sheet'),
      render: (row) => <span title={sheetCodeLabel(row)}>{sheetDisplayName(row)}</span>,
    },
    { key: 'period', label: t('projects.archiveReadiness.column.period'), render: (row) => period(row.periodKey) },
    { key: 'status', label: t('projects.archiveReadiness.column.status'), render: (row) => sheetStatus(row.status) },
  ];

  const waiverColumns: readonly DataTableColumn<SheetPeriodWaiverView>[] = [
    { key: 'document', label: t('projects.archiveReadiness.column.document'), mono: true, render: (row) => row.documentName },
    {
      key: 'sheet',
      label: t('projects.archiveReadiness.column.sheet'),
      render: (row) =>
        row.sheetCode === null || row.sheetCode === undefined ? (
          t('projects.archiveReadiness.wholeDocument')
        ) : (
          <span title={sheetCodeLabel({ sheetCode: row.sheetCode, copyOrdinal: row.copyOrdinal })}>
            {sheetDisplayName({ sheetCode: row.sheetCode, sheetName: row.sheetName, copyOrdinal: row.copyOrdinal })}
          </span>
        ),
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

  /** Months to choose by scope: sheet×month — the sheet's months, document×month — all returned months of the document. */
  const monthsFor = (value: WaiverScope): readonly number[] =>
    waivingTarget === null ? [] : value === 'sheetMonth' ? waivingTarget.sheetMonths : value === 'documentMonth' ? waivingTarget.documentMonths : [];
  /** The chosen month; sheet state — rejected or draft of exactly this month. */
  const pickMonth = (periodKey: number): void => {
    if (waiving === null) return;
    const rejected = waivingTarget?.rejectedMonths.includes(periodKey) === true;
    setWaiving({ ...waiving, periodKey, status: rejected ? 'Rejected' : 'Draft' });
  };

  const scopes: readonly { readonly value: WaiverScope; readonly label: string }[] =
    waiving === null
      ? []
      : [
          {
            value: 'sheetMonth',
            label: t('projects.archiveReadiness.scope.sheetMonth', {
              sheet: sheetDisplayName(waiving),
              period: period(waiving.periodKey),
            }),
          },
          { value: 'sheetYear', label: t('projects.archiveReadiness.scope.sheetYear', { sheet: sheetDisplayName(waiving) }) },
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
      {notNamed > 0 && (
        <Text size="sm" data-archive-not-named={String(notNamed)}>
          {t('projects.archiveReadiness.notNamed', { count: notNamed })}
        </Text>
      )}
      <Text size="xs" c="dimmed" data-archive-automark={view.autoMarkEnabled ? 'on' : 'off'}>
        {view.autoMarkEnabled ? t('projects.archiveReadiness.autoMarkOn') : t('projects.archiveReadiness.autoMarkOff')}
      </Text>

      {view.submittedNotApproved.length > 0 && (
        <Stack gap="xs" data-archive-submitted="">
          <Title order={5}>{t('projects.archiveReadiness.submitted')}</Title>
          <DataTable<ArchivePendingSheet>
            columns={pendingColumns}
            rows={view.submittedNotApproved}
            rowKey={pendingKey}
          />
          {moreSubmitted > 0 && (
            <Text size="xs" c="dimmed">
              {t('projects.archiveReadiness.more', { count: moreSubmitted })}
            </Text>
          )}
        </Stack>
      )}

      {view.returnedDocuments.length > 0 && (
        <ReturnedByDocument
          documents={view.returnedDocuments}
          canWaive={canWaive}
          projectId={projectId}
          periodKind={periodKind}
          onWaive={(target) => {
            setScope('sheetMonth');
            setReason('');
            setWaivingTarget(target);
            setWaiving(target.sheet);
          }}
        />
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
            onChange={(value) => {
              const next = value as WaiverScope;
              setScope(next);
              // A document's month may be outside the sheet's months and vice versa — we keep the chosen one in the scope list.
              const months = monthsFor(next);
              if (waiving !== null && months.length > 0 && !months.includes(waiving.periodKey)) pickMonth(months[0] ?? waiving.periodKey);
            }}
          >
            <Stack gap="xs" mt="xs">
              {scopes.map((option) => (
                <Radio key={option.value} value={option.value} label={option.label} data-waiver-scope={option.value} />
              ))}
            </Stack>
          </Radio.Group>
          {waiving !== null && monthsFor(scope).length > 1 && (
            <NativeSelect
              label={t('projects.archiveReadiness.month')}
              value={String(waiving.periodKey)}
              data={monthsFor(scope).map((key) => ({ value: String(key), label: period(key) }))}
              onChange={(event) => pickMonth(Number(event.currentTarget.value))}
              data-waiver-month=""
            />
          )}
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
