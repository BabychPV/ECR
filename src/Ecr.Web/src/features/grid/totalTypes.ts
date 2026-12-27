/**
 * Column types that are summed.
 *
 * ⚠ These are the same four types as `isNumericColumn` (`cellValue.ts`): what
 * is summed is drawn as a number. Before `U-05` this list was
 * WIDER by exactly `Int` — and this divergence gave a totals row
 * in which the sum of an integer column was presented differently from the neighbouring one.
 *
 * ⛔ Narrower than "everything that is a number" by exactly `Lookup`: its cell holds
 * a `ValueRegistryEntryId` (`edits.coerce`) — a number whose sum means
 * nothing, yet looks like a measurement.
 */
const TotalableColumnTypes: ReadonlySet<string> = new Set([
  'Decimal',
  'Int',
  'Formula',
  'Calculated',
]);

/** Whether a column of this data type can have a total. */
export const hasTotal = (dataType: string): boolean => TotalableColumnTypes.has(dataType);
