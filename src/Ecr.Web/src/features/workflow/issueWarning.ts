import type { CalculationIssues } from '@/features/calculationIssues/api';

/**
 * ✎ fx-doc-workflow-ux AC-1 (A-05): how many calculation problems (the "Calculated with issues" chip) to name in the submit /
 * approve dialog. This is a WARNING, not a block: only formula errors block (human decision 12.11, server) — the dialog
 * only states the count, the confirmation stays with the person.
 *
 * The counter is the same as in the chip: rule problems (except the "RowInactive" total — rows filtered out by the activity filter are not a
 * problem), formula errors (roots), source problems and wrong gas compositions. `month` — yearly layout: only the month being resolved
 * (the row's `monthNumber`); `null` — a single-period response.
 */
export function issueWarningCount(data: CalculationIssues | null | undefined, month: number | null): number {
  // ⚠ null: the response body may be empty (older server, stub) — no problems.
  if (data === undefined || data === null || !Array.isArray(data.items)) return 0;

  const inMonth = (row: { readonly monthNumber?: number | null }): boolean =>
    month === null || row.monthNumber === undefined || row.monthNumber === null || row.monthNumber === month;

  const rules = data.items.filter((item) => item.kind !== 'RowInactive' && inMonth(item)).length;
  const formulas = Array.isArray(data.formulaErrors)
    ? month === null
      ? (data.formulaErrorTotal ?? data.formulaErrors.length)
      : data.formulaErrors.filter((row) => inMonth(row as { monthNumber?: number | null })).length
    : 0;
  // D-616: what has changed since an approval is shown in Issues and not counted, nor is it here.
  const sources = Array.isArray(data.sourceIssues) ? data.sourceIssues.filter((issue) => issue.kind !== 'SourceChangedAfterApproval').length : 0;
  const compositions = Array.isArray(data.compositions)
    ? data.compositions.filter((issue) => month === null || issue.periodKey % 100 === month).length
    : 0;

  return rules + formulas + sources + compositions;
}
