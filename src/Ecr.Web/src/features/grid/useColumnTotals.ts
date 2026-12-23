import { useEffect, useMemo, useRef, useState } from 'react';
import type { TableSliceDto } from '@/api/types';
import { baseTotalsSteps, columnTotals, type ColumnTotal, type TotalsOverlay } from './gridTotals';
import { runSlice, runSliced } from './slicedWork';

const NoTotals: ReadonlyMap<string, ColumnTotal> = new Map();

/**
 * Totals of the table. The sums of the saved values are worked out in slices of the main thread: 6,430 × 60 took about 240 ms in
 * one go. A table that fits into the first slice has its totals at once; until a longer one is ready the previous totals of the
 * same table stay, or there are none. An unfinished sum is never shown.
 */
export function useColumnTotals(
  slice: TableSliceDto | undefined,
  { pending, overrides }: TotalsOverlay,
): ReadonlyMap<string, ColumnTotal> {
  // A mark, not the table itself: the state would otherwise hold the rows of a table that was re-read long ago.
  const [summed, setSummed] = useState<object | null>(null);
  const work = useMemo(() => {
    if (slice === undefined) return null;
    const steps = baseTotalsSteps(slice);

    return runSlice(steps) === null ? { steps, mark: {} } : null;
  }, [slice]);
  const ready = work === null || summed === work.mark;

  useEffect(() => (work === null ? undefined : runSliced(work.steps, () => setSummed(work.mark))), [work]);

  const shown = useRef<{ readonly columns: TableSliceDto['columns']; readonly totals: ReadonlyMap<string, ColumnTotal> } | null>(null);
  const totals = useMemo(() => {
    if (slice === undefined) return NoTotals;
    if (ready) return columnTotals(slice, { ...(pending && { pending }), ...(overrides && { overrides }) });

    return shown.current?.columns === slice.columns ? shown.current.totals : NoTotals;
  }, [slice, ready, pending, overrides]);
  if (slice !== undefined && ready) shown.current = { columns: slice.columns, totals };

  return totals;
}
