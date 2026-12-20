import { useCallback, useState } from 'react';
import { useDebouncedValue } from '@mantine/hooks';

/**
 * Pause after the last keystroke, after which a text/numeric filter
 * is applied to the query.
 */
export const FilterDebounceMs = 300;

/**
 * Filter value, deferred until a pause in typing.
 *
 * ⛔ The field and the address update immediately — only what goes into the
 * `queryKey` is deferred. Without this, typing `R12345` into the change journal "Row key" produced six
 * requests `GET /api/v1/audit/cells?…&rowKey=R`, `R1`, … — each against a
 * partitioned table (live stand, 2026-09-24).
 *
 * ⚠ For PRIMITIVES only (`string | number | null`): `useDebouncedValue`
 * compares values with `!==`, and a new object on every render
 * would restart the timer endlessly.
 *
 * ⚠ The first value (from the address on page open) is applied immediately,
 * without a pause: there is nothing to wait for — the user has not typed anything yet.
 */
export function useDebouncedFilter<T extends string | number | boolean | null>(value: T): T {
  const [debounced] = useDebouncedValue(value, FilterDebounceMs);

  return debounced;
}

/**
 * Page cursor ("More") bound to the APPLIED filter.
 *
 * ⛔ A cursor marks a position in a specific result set, so when the filter changes it
 * must disappear — but together with the DEFERRED value, not the raw one. Resetting
 * from the field's `onChange` (raw value) produced, after paging, an extra request
 * "old filter, first page" before the pause had elapsed.
 *
 * So the cursor is not reset by hand at all: it is valid only while
 * `filterKey` is the same one it was obtained for. If the key changed, the cursor is
 * `null`, in the same render as the new filter.
 *
 * @param filterKey a string that uniquely describes the applied filter (without the cursor).
 */
export function useFilterCursor(
  filterKey: string,
): readonly [string | null, (cursor: string | null) => void] {
  const [state, setState] = useState<{ readonly cursor: string | null; readonly forKey: string }>({
    cursor: null,
    forKey: filterKey,
  });

  const setCursor = useCallback(
    (cursor: string | null) => setState({ cursor, forKey: filterKey }),
    [filterKey],
  );

  return [state.forKey === filterKey ? state.cursor : null, setCursor];
}
