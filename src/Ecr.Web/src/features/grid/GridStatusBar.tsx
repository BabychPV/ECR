import { memo, Suspense, useDeferredValue, useMemo, type JSX } from 'react';
import { Group, Text } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import type { ColumnTotal, TotalsEdit } from './gridTotals';
import { isPlaceholderRow } from './paging/pagedSource';
import { useSelectedRange } from './selectionStore';
import type { ShownSumSource } from './statusSums';
import { isDataRow } from './tableQueryBasics';
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

const ShownSum = lazyPart(async () => ({ default: (await import('./statusSums')).ShownSum }), InlineNotLoaded);
const SelectionSums = lazyPart(async () => ({ default: (await import('./statusSums')).SelectionSums }), InlineNotLoaded);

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
  readonly shownSum?: ShownSumSource | null;
  /** A long table: the numbers of its bottom row (a selection of whole columns shows them); absent - every row is here. */
  readonly totals?: ReadonlyMap<string, ColumnTotal> | null;
  readonly totalsNote?: string | null;
  /** The name of a unit, for a selection with numbers of several. */
  readonly unitName: (unitId: number) => string;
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

  const { slice, columns, rows, pending } = props;
  // One cell is no range: the table size stays, and nothing is loaded.
  const source = useMemo(
    () =>
      range === null || (range.fromRow === range.toRow && range.fromColumn === range.toColumn)
        ? null
        : { slice, columns, rows, range, ...(pending === undefined ? {} : { pending }) },
    [slice, columns, rows, range, pending],
  );

  // Rows of data, as «N of M rows» of the filter counts them; group, balance and note rows are named separately.
  // While some rows are not loaded their kind is not known: all rows are counted, or the number would change with the scrolling.
  const dataRows = useMemo(() => (slice.rows.some(isPlaceholderRow) ? slice.rows : slice.rows.filter(isDataRow)).length, [slice]);
  const structureRows = slice.rows.length - dataRows;

  const size = (
    <Text size="xs" c="dimmed" data-testid="grid-status-size">
      {t('grid.status.size', { rows: dataRows, columns: props.slice.columns.length })}
      {structureRows > 0 && ` · ${t('grid.query.structureRows', { count: structureRows })}`}
    </Text>
  );

  return (
    <Group
      gap="md"
      justify="flex-end"
      wrap="nowrap"
      px="xs"
      data-testid="grid-status-bar"
    >
      {props.shownSum !== null && props.shownSum !== undefined && (
        <Suspense fallback={null}>
          <ShownSum {...props.shownSum} />
        </Suspense>
      )}
      {source === null ? (
        size
      ) : (
        <Suspense fallback={size}>
          <SelectionSums source={source} totals={props.totals ?? null} totalsNote={props.totalsNote ?? null} unitName={props.unitName}>{size}</SelectionSums>
        </Suspense>
      )}
    </Group>
  );
}

/** The status bar; `memo` - a parent repaint with the same inputs does not touch it (C1-05). */
export const GridStatusBar = memo(GridStatusBarView);
