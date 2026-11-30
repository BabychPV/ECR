import type { JSX } from 'react';
import { Box, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { KeyValue, type KeyValueItem } from '@/shared/ui/KeyValue';

export type RowCalculationStatus = components['schemas']['RowCalculationStatusDto'];

/** Address of the inspected row. */
export interface RowCalculationRef {
  readonly documentId: number;
  readonly periodKey: number;
  readonly tableInstanceId: number;
  readonly rowKey: string;
}

/** `GET /documents/{id}/calculation-row-status` — what the current run stored for the row (R3 F2, AC-8). */
export function fetchRowCalculationStatus(row: RowCalculationRef): Promise<RowCalculationStatus> {
  const query = new URLSearchParams({
    periodKey: String(row.periodKey),
    tableInstanceId: String(row.tableInstanceId),
    rowKey: row.rowKey,
  });

  return apiFetch<RowCalculationStatus>(`/api/v1/documents/${String(row.documentId)}/calculation-row-status?${query.toString()}`);
}

/** Label of a server status (a fixed set — the server folds the stored reasons, the client only names them). */
function statusLabel(status: RowCalculationStatus): string {
  switch (status.status) {
    case 'Calculated':
      return t('inspector.rowCalc.Calculated');
    case 'NotCalculatedInactive':
      return t('inspector.rowCalc.NotCalculatedInactive');
    case 'NotCalculatedEmptyStatus':
      return t('inspector.rowCalc.NotCalculatedEmptyStatus');
    case 'Partly':
      return t('inspector.rowCalc.Partly');
    default:
      return status.statusLabel;
  }
}

/** Lines of the section; empty — no methodology looked at the row (no rule) or the period was not calculated. */
export function rowCalculationItems(status: RowCalculationStatus): KeyValueItem[] {
  if (status.status == null) return [];

  const notCounted = status.notCountedBy.map((m) =>
    t(m.reason === 'emptyStatus' ? 'inspector.rowCalc.reasonEmpty' : 'inspector.rowCalc.reasonInactive', { code: m.code }),
  );

  return [
    { label: t('inspector.rowCalc.status'), value: statusLabel(status) },
    { label: t('inspector.rowCalc.countedBy'), value: status.countedBy.length === 0 ? null : status.countedBy.map((m) => m.code).join(', ') },
    { label: t('inspector.rowCalc.notCountedBy'), value: notCounted.length === 0 ? null : notCounted.join(', ') },
  ];
}

/**
 * ✎ R3 row-active-condition F2 (AC-8, human 29.11 Q1): «counted by / not counted by» of the inspected row — information,
 * not an issue: a row excluded by some methodologies only is «Partly». The server reads what the run stored
 * (`calc.CalculationRowStatus`); the client computes nothing. Quiet on errors and when there is nothing to say.
 */
export function RowCalculationSection({ row }: { readonly row: RowCalculationRef }): JSX.Element | null {
  const query = useQuery({
    queryKey: ['rowCalculationStatus', row.documentId, row.periodKey, row.tableInstanceId, row.rowKey],
    queryFn: () => fetchRowCalculationStatus(row),
    staleTime: 30_000,
    retry: false,
  });

  if (query.data === undefined) return null;
  const items = rowCalculationItems(query.data);
  if (items.length === 0) return null;

  return (
    <Box mt="md" data-inspector-row-calc={query.data.status ?? ''}>
      <Title order={3} size="h5" mb="xs">
        {t('inspector.rowCalc.title')}
      </Title>
      <KeyValue items={items} />
    </Box>
  );
}
