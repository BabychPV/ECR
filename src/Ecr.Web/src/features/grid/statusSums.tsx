import { useMemo, type JSX, type ReactNode } from 'react';
import { Text } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { formatDecimal } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { isTotalableColumn, totalOfColumn, type ColumnTotal } from './gridTotals';
import { selectionStats } from './selectionStats';
import type { QueryResult, TableQuery } from './tableQuery';

/* Lazy: the sums of the status bar - only with a filter or a selected range. */

export interface ShownSumSource {
  readonly view: TableSliceDto;
  readonly query: TableQuery;
  readonly result: QueryResult;
  /** A long table: the server's sums (of the loaded rows would be a wrong number, not a partial one); `null` - they are summed here. */
  readonly totals: ReadonlyMap<string, ColumnTotal> | null;
  readonly overlay: Parameters<typeof totalOfColumn>[2];
}

/** «Σ Name: 12 of 40 shown» under the grid: the first column of the filter or sort that can be summed. */
export function ShownSum({ view, query, result, totals, overlay }: ShownSumSource): JSX.Element | null {
  const shown = useMemo(() => {
    const code = [...query.filters, ...query.sort]
      .map((item) => item.col)
      .find((col) => view.columns.some((column) => column.code === col && isTotalableColumn(column)));
    const column = view.columns.find((item) => item.code === code);
    if (column === undefined) return null;
    const total = totals === null ? totalOfColumn(view, column, overlay) : totals.get(column.code);
    if (totals !== null && total === undefined) return null;

    return { header: column.header, sum: total?.sum ?? '0' };
  }, [view, query, totals, overlay]);
  if (shown === null) return null;

  return (
    <Text size="xs" c="dimmed" data-testid="grid-status-shown-sum">
      {t('grid.query.shownSum', { column: shown.header, sum: formatDecimal(shown.sum) ?? shown.sum, shown: result.matched, total: result.total })}
    </Text>
  );
}

/** «Average · Count · Sum» of a selected range; `children` - what the bar shows when there is nothing to sum. */
export function SelectionSums({ source, children }: { readonly source: Parameters<typeof selectionStats>[0]; readonly children: ReactNode }): ReactNode {
  // ⛔ C1-05: a pass over all cells of the range (up to 500x60) with `BigInt` arithmetic: only when the inputs change (`source` is memoised).
  const stats = useMemo(() => selectionStats(source), [source]);
  if (stats === null) return children;

  return (
    <>
      <Text size="xs" c="dimmed" data-testid="grid-status-average">
        {t('grid.status.average')} <b>{formatDecimal(stats.average) ?? stats.average}</b>
      </Text>
      <Text size="xs" c="dimmed" data-testid="grid-status-count">
        {t('grid.status.count')} <b>{stats.count}</b>
      </Text>
      <Text size="xs" c="dimmed" data-testid="grid-status-sum">
        {t('grid.status.sum')} <b>{formatDecimal(stats.sum) ?? stats.sum}</b>
      </Text>
    </>
  );
}
