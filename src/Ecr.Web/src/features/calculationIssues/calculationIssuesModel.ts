import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssue, CalculationIssues } from './api';
import { isLockedMissingInput } from './lockedMonths';
import { isPersonFacingIssue } from './personFacing';

/**
 * Проблеми, що стосуються таблиць активного аркуша.
 *
 * Запит повертає проблеми всіх таблиць документа для копії (або для оригіналів), а екран показує один аркуш,
 * тому зайве відсікається: за копією аркуша (`sheetCopyId` збігається) і за кодом таблиці серед таблиць аркуша.
 * Порядок - як у відповіді сервера.
 */
export function issuesOfSheet(
  data: CalculationIssues | undefined,
  tables: readonly DocumentTableDto[],
  sheetCopyId: number | null,
  /** ✎ integ-required-inputs-submit-gap AC-3: заблоковані робочим процесом місяці (`lockedMonths.ts`) — їхній «Missing input» бейджа не дає. */
  lockedMonths: ReadonlySet<string> = new Set(),
  periodKey: number | null = null,
): readonly CalculationIssue[] {
  // `items` обов'язковий у контракті; перевірка лишається, бо відповідь без нього не має валити сторінку.
  const items: readonly CalculationIssue[] | undefined = data?.items;
  if (!Array.isArray(items)) return [];

  const codes = new Set(tables.map((table) => table.tableCode));
  const defOf = new Map(tables.map((table) => [table.tableCode, table.tableDefId]));

  return items.filter(
    (issue) =>
      (issue.sheetCopyId ?? null) === sheetCopyId &&
      codes.has(issue.tableCode) &&
      !isLockedMissingInput(issue, defOf.get(issue.tableCode), periodKey, lockedMonths),
  );
}

/**
 * Група причини рядка — той самий поділ, що `groupUnmatchedRows` (`unmatchedRowsModel.ts`): у переліку Issues кожна група
 * таблиці — один пункт («N rows»).
 */
function causeGroupOf(kind: string): string {
  switch (kind) {
    case 'StepError':
      return 'steps';
    case 'MissingInputs':
      return 'inputs';
    case 'CategoryRuleRejected':
      return 'rejected';
    default:
      return 'unmatched';
  }
}

/**
 * Скільки пунктів Issues дає кожна таблиця (за кодом); таблиці без проблем у мапі немає.
 *
 * ✎ integ-issues-freshness AC-2: лише проблеми, які бачить людина (`isPersonFacingIssue` — те саме правило, що в Issues):
 * рядок, відсіяний фільтром активності, бейджа не дає — інакше «1» біля таблиці поруч із «Nothing to fix».
 * ✎ Рішення координатора 29.11 (Q2): число бейджа = число ПУНКТІВ Issues цієї таблиці (група причини — один пункт), а не
 * сирих рядків: людина не бачить «1» біля таблиці поруч із «3» у переліку.
 */
export function countByTable(issues: readonly CalculationIssue[]): ReadonlyMap<string, number> {
  const groups = new Map<string, Set<string>>();
  for (const issue of issues) {
    if (!isPersonFacingIssue(issue)) continue;
    const known = groups.get(issue.tableCode) ?? new Set<string>();
    known.add(causeGroupOf(issue.kind));
    groups.set(issue.tableCode, known);
  }

  return new Map([...groups].map(([code, kinds]) => [code, kinds.size]));
}
