/*
 * ⚠ A separate module without React (`D-132`): `DocumentPage` needs only these functions, and a static import of the hook would pull the saves store
 * into the route chunk as well.
 */

/** /** A saved cell (subset of `SavedCell`): what is needed to name its MONTH. */
export interface SavedCellRef {
  readonly tableInstanceId: number;
  readonly columnCode: string;
  /** Save period (PATCH): in a "year" document — the screen anchor, not the column's month. */
  readonly periodKey: number;
}

/** /** A page table (subset of `DocumentTableDto`). */
export interface TableRef {
  readonly tableInstanceId: number;
  readonly tableDefId: number;
  readonly sheetDefId: number;
  readonly sheetCopyId?: number | null | undefined;
}

/** /** A sheet monthly column (subset of `MonthColumnStatusDto`). */
export interface MonthColumnRef {
  readonly tableDefId: number;
  readonly columnCode: string;
  readonly periodKey: number;
}

/**
 * ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-0): the MONTH of a saved cell of a "year" document — the period of its monthly column
 * (`monthColumns` of the sheet's `submission-target` response, already in the grid cache). PATCH goes to the screen ANCHOR period, and the validation
 * result the server writes per month, so a December edit is validated for December. `null` — the column is not monthly or the response is not
 * there yet (then the save period stays).
 */
export function ownerMonthOf(
  cell: Pick<SavedCellRef, 'tableInstanceId' | 'columnCode'>,
  tables: readonly TableRef[],
  monthColumnsOf: (sheetDefId: number, sheetCopyId: number | null) => readonly MonthColumnRef[] | undefined,
): number | null {
  const table = tables.find((candidate) => candidate.tableInstanceId === cell.tableInstanceId);
  if (table === undefined) return null;
  const months = monthColumnsOf(table.sheetDefId, table.sheetCopyId ?? null) ?? [];

  return months.find((month) => month.tableDefId === table.tableDefId && month.columnCode === cell.columnCode)?.periodKey ?? null;
}

/** /** Months of saved cells without repeats, ascending: the column's own month, otherwise the save period. */
export function monthsOfSaved(cells: readonly SavedCellRef[], monthOf: (cell: SavedCellRef) => number | null): number[] {
  return [...new Set(cells.map((cell) => monthOf(cell) ?? cell.periodKey))].sort((a, b) => a - b);
}

/**
 * ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-0): silent validation — OF THOSE months in which cells were saved.
 *
 * ⛔ Yearly view: the server writes the validation result per MONTH, while the page used to validate only the screen period (anchor),
 * so a fixed December finding stayed in December's saved result, and reading it showed it again.
 * Here — one request per month (≤ 12), sequentially: validation is heavy (budget 3 s p95), and parallel runs of one
 * document do not speed it up but only hit the 100/min limit.
 *
 * An error in one month does not stop the rest (they also need validating); the first error is thrown after all of them.
 */
export async function validateMonths(months: readonly number[], validateOne: (month: number) => Promise<void>): Promise<void> {
  const unique = [...new Set(months)].sort((a, b) => a - b);
  let failed = false;
  let failure: unknown = null;
  for (const month of unique) {
    try {
      await validateOne(month);
    } catch (error) {
      if (!failed) {
        failed = true;
        failure = error;
      }
    }
  }
  if (failed) throw failure as Error;
}
