import type { CalculationIssues } from '@/features/calculationIssues/api';

/**
 * ✎ fx-doc-workflow-ux AC-1 (A-05): скільки проблем розрахунку (чип «Calculated with issues») назвати в діалозі подання /
 * затвердження. Це ПОПЕРЕДЖЕННЯ, а не блок: блокують лише помилки формул (рішення людини 12.11, сервер) — діалог
 * лише каже кількість, підтвердження лишається за людиною.
 *
 * Лічильник той самий, що в чипі: проблеми правил (крім підсумку «RowInactive» — відсіяні фільтром активності рядки не є
 * проблемою), помилки формул (корені) і проблеми джерела. `month` — річна розкладка: лише місяць, що вирішується
 * (`monthNumber` рядка); `null` — відповідь одного періоду.
 */
export function issueWarningCount(data: CalculationIssues | null | undefined, month: number | null): number {
  // ⚠ null: тіло відповіді може бути порожнім (старіший сервер, заглушка) — проблем немає.
  if (data === undefined || data === null || !Array.isArray(data.items)) return 0;

  const inMonth = (row: { readonly monthNumber?: number | null }): boolean =>
    month === null || row.monthNumber === undefined || row.monthNumber === null || row.monthNumber === month;

  const rules = data.items.filter((item) => item.kind !== 'RowInactive' && inMonth(item)).length;
  const formulas = Array.isArray(data.formulaErrors)
    ? month === null
      ? (data.formulaErrorTotal ?? data.formulaErrors.length)
      : data.formulaErrors.filter((row) => inMonth(row as { monthNumber?: number | null })).length
    : 0;
  const sources = Array.isArray(data.sourceIssues) ? data.sourceIssues.length : 0;

  return rules + formulas + sources;
}
