import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssue } from '@/features/calculationIssues/api';
import { waitingCellKey, waitingTableKey } from '@/features/grid/waitingMarks';
import { formatMonthName } from '@/shared/format/period';
import { t } from '@/shared/i18n';
import { heldMonthsOf, YearResultMissingKind } from '../unmatchedRowsModel';

/**
 * Cells without a number of the year, each with the reason in words: the first month of the year was approved before the row was added.
 * The same words as in the list, which names only the first of the rows.
 */
export function emptyYearCellsOf(
  issues: readonly CalculationIssue[],
  tables: readonly DocumentTableDto[],
): ReadonlyMap<string, ReadonlyMap<string, string>> {
  const cells = new Map<string, Map<string, string>>();
  for (const issue of issues) {
    const column = issue.columns?.[0]?.code;
    if (issue.kind !== YearResultMissingKind || column === undefined) continue;
    const copy = issue.sheetCopyId ?? null;
    const table = tables.find((one) => one.tableCode === issue.tableCode && (one.sheetCopyId ?? null) === copy);
    if (table === undefined) continue;
    const why = t('inspector.issues.calc.yearMissing.why', { months: heldMonthsOf(issue.errorCode).map(formatMonthName).join(', ') });
    const key = waitingTableKey(table.sheetCode, table.tableCode, copy);
    const reasons = cells.get(key) ?? new Map<string, string>();
    for (const row of issue.rowKeys ?? [issue.rowKey]) reasons.set(waitingCellKey(row, column), why);
    cells.set(key, reasons);
  }

  return cells;
}
