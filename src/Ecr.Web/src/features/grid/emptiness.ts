import type { TableSliceDto } from '@/api/types';

/**
 * Whether to consider a table slice empty (`ФВ-14.21`, `ФВ-14.22`).
 *
 * ⛔ The condition is DIFFERENT for two different tables, and that was the defect:
 * `DocumentGrid` counted emptiness with a single `columns.length === 0` for all table
 * kinds at once (directive №09 `W8` item 2, `S-13`). A fixed table with
 * no rows at all was thereby drawn as a regular grid - headers in place,
 * nowhere to type, and not a word about why. The row set of such a
 * table is defined by the TEMPLATE, so "no rows" is a data state, not an intermediate
 * work stage, and it must be shown in words.
 *
 * ⚠ For a dynamic table zero rows is NORMAL: it is exactly where the operator
 * starts, by pressing "Add row". Showing it an empty state would mean
 * hiding the one button that fills it - i.e. making the table
 * permanently empty through an emptiness message.
 *
 * ⚠ The question "does the operator add rows" is the DOMAIN's answer (`allowsDynamicRows`
 * comes from the server), not a client-composed `RowMode`: a second
 * definition of the same rule has already once diverged from itself
 * inside the server (`A7-41`).
 *
 * @param slice Loaded slice.
 * @param allowsDynamicRows Whether the operator adds rows.
 */
export function isSliceEmpty(slice: TableSliceDto, allowsDynamicRows: boolean): boolean {
  if (slice.columns.length === 0) {
    return true;
  }

  return !allowsDynamicRows && slice.rows.length === 0;
}

/**
 * Whether the slice emptiness is caused precisely by missing columns.
 *
 * ⚠ The TEXT of the empty state depends on this: "no columns" and "no
 * rows" are cured differently, and the same message for both would send
 * the administrator looking for the wrong thing.
 */
export function isMissingColumns(slice: TableSliceDto | undefined): boolean {
  return slice === undefined || slice.columns.length === 0;
}
