import { memo, useDeferredValue, useMemo, type JSX } from 'react';
import { Group, Text } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { formatDecimal } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import type { TotalsEdit } from './gridTotals';
import { useSelectedRange } from './selectionStore';
import { selectionStats } from './selectionStats';
import { isDataRow } from './tableQueryBasics';

interface GridStatusBarProps {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly slice: TableSliceDto;
  /** Columns the grid received (with the label column, if there is one). */
  readonly columns: readonly { readonly prop?: string | number }[];
  /** Row models the grid received. */
  readonly rows: readonly Record<string, unknown>[];
  /** Unsaved edits of the slice, key - `rowKey:columnCode`. */
  readonly pending?: ReadonlyMap<string, TotalsEdit>;
  /** Sum of the query column over the SHOWN rows (only with an active filter): "Σ Name: 12 of 40 shown". */
  readonly shownSum?: { readonly header: string; readonly sum: string; readonly shown: number; readonly total: number } | null;
}

/**
 * The status bar under the grid (UI-23; mockup `screen-document.js`, `.statusbar` /
 * `selstats`): for a range of two or more numbers - "Average · Count · Sum",
 * otherwise - the table size.
 *
 * ⚠ The calculation is deferred (`useDeferredValue`): selection movement does not wait for
 * the sum of a large range, and the grid itself is not repainted - the selection
 * comes from the store (`selectionStore.ts`), not from `DocumentGrid` state.
 *
 * ⚠ No `aria-live`: a screen reader must not announce every cursor move (a risk from
 * `UI-ADOPTION-TASKS`, UI-23); the row is read on demand.
 */
function GridStatusBarView(props: GridStatusBarProps): JSX.Element {
  const range = useDeferredValue(useSelectedRange(props.tableInstanceId, props.periodKey));

  // ⛔ C1-05: the selection sum is a pass over all cells of the range (up to 500x60) with `BigInt` arithmetic, and here
  // it was computed on EVERY render of the parent (every cursor move, every edit) - even when neither the selection nor
  // the data changed. Now - only when the inputs change.
  const { slice, columns, rows, pending } = props;
  const stats = useMemo(
    () =>
      selectionStats({
        slice,
        columns,
        rows,
        range,
        ...(pending === undefined ? {} : { pending }),
      }),
    [slice, columns, rows, range, pending],
  );

  // Rows of data, as «N of M rows» of the filter counts them; group, balance and note rows are named separately.
  const dataRows = useMemo(() => slice.rows.filter(isDataRow).length, [slice]);
  const structureRows = slice.rows.length - dataRows;

  return (
    <Group
      gap="md"
      justify="flex-end"
      wrap="nowrap"
      px="xs"
      data-testid="grid-status-bar"
    >
      {props.shownSum !== null && props.shownSum !== undefined && (
        <Text size="xs" c="dimmed" data-testid="grid-status-shown-sum">
          {t('grid.query.shownSum', {
            column: props.shownSum.header,
            sum: formatDecimal(props.shownSum.sum) ?? props.shownSum.sum,
            shown: props.shownSum.shown,
            total: props.shownSum.total,
          })}
        </Text>
      )}
      {stats === null ? (
        <Text size="xs" c="dimmed" data-testid="grid-status-size">
          {t('grid.status.size', { rows: dataRows, columns: props.slice.columns.length })}
          {structureRows > 0 && ` · ${t('grid.query.structureRows', { count: structureRows })}`}
        </Text>
      ) : (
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
      )}
    </Group>
  );
}

/** The status bar; `memo` - a parent repaint with the same inputs does not touch it (C1-05). */
export const GridStatusBar = memo(GridStatusBarView);
