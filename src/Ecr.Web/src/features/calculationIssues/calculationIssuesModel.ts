import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssue, CalculationIssues } from './api';
import { isLockedMissingInput } from './lockedMonths';
import { isPersonFacingIssue } from './personFacing';

/**
 * Issues that concern the tables of the active sheet.
 *
 * The request returns the issues of all tables of the document for the copy (or for the originals), while the screen shows one sheet,
 * so the excess is cut off: by the sheet copy (`sheetCopyId` matches) and by the table code among the sheet's tables.
 * The order is as in the server response.
 */
export function issuesOfSheet(
  data: CalculationIssues | undefined,
  tables: readonly DocumentTableDto[],
  sheetCopyId: number | null,
  /** ✎ integ-required-inputs-submit-gap AC-3: months locked by the workflow (`lockedMonths.ts`) — their "Missing input" gives no badge. */
  lockedMonths: ReadonlySet<string> = new Set(),
  periodKey: number | null = null,
): readonly CalculationIssue[] {
  // `items` is required in the contract; the check stays because a response without it must not bring down the page.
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
 * The row reason group — the same split as `groupUnmatchedRows` (`unmatchedRowsModel.ts`): in the Issues list each group
 * of a table is one item ("N rows").
 */
function causeGroupOf(kind: string): string {
  switch (kind) {
    case 'StepError':
      return 'steps';
    case 'MissingInputs':
      return 'inputs';
    case 'InputsByMonth':
      return 'inputsByMonth';
    case 'CategoryRuleRejected':
      return 'rejected';
    case 'YearResultHeld':
      return 'year';
    case 'YearResultMissing':
      return 'yearMissing';
    case 'YearResultOutdated':
      return 'yearOutdated';
    default:
      return 'unmatched';
  }
}

/**
 * How many Issues items each table gives (by code); a table without issues is absent from the map.
 *
 * ✎ integ-issues-freshness AC-2: only issues the person sees (`isPersonFacingIssue` — the same rule as in Issues):
 * a row dropped by the activity filter gives no badge — otherwise "1" next to a table beside "Nothing to fix".
 * ✎ Coordinator decision 29.11 (Q2): the badge number = the number of Issues ITEMS of this table (a reason group is one item), not
 * raw rows: the person must not see "1" next to a table beside "3" in the list.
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
