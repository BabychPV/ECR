import type { JSX } from 'react';
import { Modal, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { getCalcSubjectRejections, type CalcSubject, type CalcSubjectRejection } from './api';

interface RejectedRowsDialogProps {
  readonly subject: CalcSubject;
  /** The month whose rejected rows are shown; `null` — the dialog is closed. */
  readonly periodKey: number | null;
  readonly onClose: () => void;
}

/**
 * The reason of one rejected row in the interface language (✎ sync-months-outside-project, AC-2): the calculation rule that
 * rejected it and, when the row did not get a value of a source document of its month, that document (its name is data). Both:
 * the missing value may be optional and the rule about something else.
 */
export function rejectionReason(row: CalcSubjectRejection, periodKey: number): string {
  const rule =
    row.ruleCode === 'noMethodologyRule' ? t('flaring.rejected.noMethodologyRule') : t('flaring.rejected.rule', { rule: row.rule ?? '—' });
  if (row.missingSourceCode === null || row.missingSourceCode === undefined) return rule;

  const name = localized(row.missingSourceName);
  const source = t('flaring.rejected.sourceMissing', {
    source: name === '' ? row.missingSourceCode : name,
    period: formatPeriodKey(periodKey),
  });
  return `${source} ${rule}`;
}

/**
 * «Rejected rows» of a calculation month (✎ sync-months-outside-project, AC-2/AC-D): every row the methodology rejected
 * in the last run of the month, with its reason — not just a count.
 */
export function RejectedRowsDialog({ subject, periodKey, onClose }: RejectedRowsDialogProps): JSX.Element {
  const rejections = useQuery({
    queryKey: queryKeys.calcSubjects.rejections(subject.id, periodKey),
    queryFn: () => getCalcSubjectRejections(subject.id, periodKey ?? 0),
    enabled: periodKey !== null,
  });
  const period = periodKey ?? 0;
  const columns: readonly DataTableColumn<CalcSubjectRejection>[] = [
    {
      key: 'number',
      label: t('flaring.rejected.col.number'),
      num: true,
      sortValue: (r) => r.rowNumber,
      render: (r) => (r.rowNumber > 0 ? String(r.rowNumber) : '—'),
    },
    {
      key: 'row',
      label: t('flaring.rejected.col.row'),
      sortValue: (r) => r.rowKey,
      render: (r) => r.rowKey,
    },
    {
      key: 'reason',
      label: t('flaring.rejected.col.reason'),
      sortable: false,
      render: (r) => rejectionReason(r, period),
    },
  ];
  const data = rejections.data;

  return (
    <Modal
      opened={periodKey !== null}
      onClose={onClose}
      size="xl"
      title={t('flaring.rejectedTitle', { period: formatPeriodKey(period) })}
    >
      <Stack gap="xs">
        {data !== undefined && data.items.length < data.total && (
          <Text size="sm" c="dimmed" data-testid="flaring-rejected-truncated">
            {t('flaring.rejectedShown', { shown: data.items.length, total: data.total })}
          </Text>
        )}
        <DataTable<CalcSubjectRejection>
          columns={columns}
          rows={data?.items}
          rowKey={(r) => `${String(r.rowNumber)}:${r.rowKey}`}
          rowLabel={(r) => r.rowKey}
          defaultSort={{ key: 'number', direction: 'asc' }}
          isPending={rejections.isPending}
          error={rejections.error}
          onRetry={() => void rejections.refetch()}
          emptyTitle={t('flaring.rejected.none')}
          caption={t('flaring.rejectedTitle', { period: formatPeriodKey(period) })}
          captionHidden
        />
      </Stack>
    </Modal>
  );
}
