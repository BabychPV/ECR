import { useMemo, type JSX, type ReactNode } from 'react';
import { Text } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { formatDecimal } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { showsTotal, totalOfColumn, type ColumnTotal } from './gridTotals';
import { hasRowsNotLoaded, isWholeColumns, lacksOwnSum, selectionStats, wholeColumnStats } from './selectionStats';
import type { QueryResult, TableQuery } from './tableQuery';

/* Lazy: the sums of the status bar - only with a filter or a selected range. */

export interface ShownSumSource {
  readonly view: TableSliceDto;
  readonly query: TableQuery;
  readonly result: QueryResult;
  /** A long table: the server's sums (of the loaded rows would be a wrong number, not a partial one); `null` - they are summed here. */
  readonly totals: ReadonlyMap<string, ColumnTotal> | null;
  readonly overlay: Parameters<typeof totalOfColumn>[2];
  readonly unitName: (unitId: number) => string;
}

const numberText = (value: string): string => formatDecimal(value) ?? value;

/** «12.5 kg · 5 t»: the numbers of each unit with its name; a unit that is not known has none. */
const unitsText = (units: readonly { readonly unitId: number | null; readonly value: string }[], unitName: (unitId: number) => string): string =>
  units.map(({ unitId, value }) => (unitId === null ? numberText(value) : `${numberText(value)} ${unitName(unitId)}`)).join(' · ');

/** «Σ Name: 12 of 40 shown» under the grid: the first column of the filter or sort that can be summed. */
export function ShownSum({ view, query, result, totals, overlay, unitName }: ShownSumSource): JSX.Element | null {
  const shown = useMemo(() => {
    const code = [...query.filters, ...query.sort]
      .map((item) => item.col)
      .find((col) => view.columns.some((column) => column.code === col && showsTotal(column)));
    const column = view.columns.find((item) => item.code === code);
    if (column === undefined) return null;
    const total = totals === null ? totalOfColumn(view, column, overlay) : totals.get(column.code);
    if (totals !== null && total === undefined) return null;

    const sum = total?.units === undefined
      ? numberText(total?.sum ?? '0')
      : unitsText(total.units.map((unit) => ({ unitId: unit.unitId, value: unit.sum })), unitName);

    return { header: column.header, sum };
  }, [view, query, totals, overlay, unitName]);
  if (shown === null) return null;

  return (
    <Text size="xs" c="dimmed" data-testid="grid-status-shown-sum">
      {t('grid.query.shownSum', { column: shown.header, sum: shown.sum, shown: result.matched, total: result.total })}
    </Text>
  );
}

interface SelectionSumsProps {
  readonly source: Parameters<typeof selectionStats>[0];
  /** A long table: the numbers of its bottom row; `null` - every row is here. */
  readonly totals: ReadonlyMap<string, ColumnTotal> | null;
  /** Why the numbers of the bottom row are not there now (loading, unavailable). */
  readonly totalsNote: string | null;
  readonly unitName: (unitId: number) => string;
  readonly children: ReactNode;
}

/** «Average · Count · Sum» of a selected range, numbers of different units each on their own (E06); `children` - what the bar shows when there is nothing to sum. */
export function SelectionSums({ source, totals, totalsNote, unitName, children }: SelectionSumsProps): ReactNode {
  // ⛔ C1-05: a pass over all cells of the range (up to 500x60) with `BigInt` arithmetic: only when the inputs change (`source` is memoised).
  // Whole columns of a long table: the server's numbers, for every row and not for the ones scrolled to.
  const whole = totals !== null && isWholeColumns(source) && !lacksOwnSum(source, totals) ? totals : null;
  const stats = useMemo(() => (whole === null ? selectionStats(source) : wholeColumnStats(source, whole)), [source, whole]);
  const note = whole !== null ? totalsNote : hasRowsNotLoaded(source) ? t('grid.status.loadedOnly') : null;
  if (stats === null || (whole !== null && note !== null)) {
    return note === null ? children : (
      <>
        <Text size="xs" c="dimmed" data-testid="grid-status-partial">{note}</Text>
        {children}
      </>
    );
  }

  const text = (of: 'sum' | 'average'): string =>
    stats.units === undefined ? numberText(stats[of]) : unitsText(stats.units.map((unit) => ({ unitId: unit.unitId, value: unit[of] })), unitName);

  return (
    <>
      {note !== null && <Text size="xs" c="dimmed" data-testid="grid-status-partial">{note}</Text>}
      <Text size="xs" c="dimmed" data-testid="grid-status-average">
        {t('grid.status.average')} <b>{text('average')}</b>
      </Text>
      <Text size="xs" c="dimmed" data-testid="grid-status-count">
        {t('grid.status.count')} <b>{stats.count}</b>
      </Text>
      <Text size="xs" c="dimmed" data-testid="grid-status-sum">
        {t('grid.status.sum')} <b>{text('sum')}</b>
      </Text>
    </>
  );
}
