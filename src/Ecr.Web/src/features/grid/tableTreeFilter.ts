import type { DocumentTableDto } from '@/api/types';
import { formatNumber } from '@/shared/format';
import { tableNumber, type TableTreeItem } from './tableTreeModel';

// Only for the tree, which loads apart from the sheet: what the grid's own chunk imports is carried by each of its lazy pieces (185 KB).

/** Tree filter: text and "errors only" (mockup: `Filter tables` + the triangle button). */
export interface TableTreeFilter {
  readonly query: string;
  readonly errorsOnly: boolean;
}

/**
 * Selects tree rows by the filter.
 *
 * ⚠ Text is searched in the name (in the interface language), the code and the table number, case-
 * insensitively: a person remembers a table either by name or by the number from the paper form.
 */
export function filterTableTree(
  items: readonly TableTreeItem[],
  filter: TableTreeFilter,
  nameOf: (table: DocumentTableDto) => string,
  issueCounts?: ReadonlyMap<string, number>,
): TableTreeItem[] {
  const query = filter.query.trim().toLocaleLowerCase();
  const all = items.map((item) => item.table);

  return items.filter((item) => {
    // The tree mark is a validation error OR a calculation issue (issueCounts, AN-69): the ⚠ filter sees both.
    if (filter.errorsOnly && item.state !== 'error' && (issueCounts?.get(item.table.tableCode) ?? 0) <= 0) return false;
    if (query.length === 0) return true;

    const haystack = `${String(tableNumber(item.table, all))} ${item.table.tableCode} ${nameOf(item.table)}`;
    return haystack.toLocaleLowerCase().includes(query);
  });
}

/**
 * How many sheet tables are fully filled — by the same rule as `summarize` (`R-13`).
 *
 * ⚠ Only over TREE rows, i.e. the tables of the active sheet from the server response, not over all
 * sheets of the document. Errors/warnings are `null` if no sheet table has a number
 * (not checked or the role does not see counters): "unknown" is not "0".
 */
export function sheetProgress(items: readonly TableTreeItem[]): {
  readonly filled: number;
  readonly total: number;
  readonly errors: number | null;
  readonly warnings: number | null;
} {
  let filled = 0;
  let total = 0;
  let errors: number | null = null;
  let warnings: number | null = null;

  for (const item of items) {
    if (item.inputCells !== null && item.inputCells > 0) {
      total += 1;
      if (item.filledCells !== null && item.filledCells >= item.inputCells) filled += 1;
    }

    if (item.errors !== null) errors = (errors ?? 0) + item.errors;
    if (item.warnings !== null) warnings = (warnings ?? 0) + item.warnings;
  }

  return { filled, total, errors, warnings };
}

/** Counter number for display: `null` (unknown) — "—", never "0". */
export function countText(count: number | null): string {
  return count === null ? '—' : formatNumber(count);
}
