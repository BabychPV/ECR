/*
 * ⚠ Окремим модулем без React (`D-132`): `DocumentPage` потребує лише цих функцій, а статичний імпорт хука тягнув би в чанк
 * маршруту й сховище збережень.
 */

/** Збережена комірка (підмножина `SavedCell`): що потрібно, щоб назвати її МІСЯЦЬ. */
export interface SavedCellRef {
  readonly tableInstanceId: number;
  readonly columnCode: string;
  /** Період збереження (PATCH): у документі «рік» — якір екрана, а не місяць колонки. */
  readonly periodKey: number;
}

/** Таблиця сторінки (підмножина `DocumentTableDto`). */
export interface TableRef {
  readonly tableInstanceId: number;
  readonly tableDefId: number;
  readonly sheetDefId: number;
  readonly sheetCopyId?: number | null | undefined;
}

/** Місячна колонка аркуша (підмножина `MonthColumnStatusDto`). */
export interface MonthColumnRef {
  readonly tableDefId: number;
  readonly columnCode: string;
  readonly periodKey: number;
}

/**
 * ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-0): МІСЯЦЬ збереженої комірки документа «рік» — період її місячної колонки
 * (`monthColumns` відповіді `submission-target` аркуша, вже в кеші сітки). PATCH іде в період ЯКОРЯ екрана, а результат
 * перевірки сервер пише по місяцях, тож правка грудня перевіряється груднем. `null` — колонка не місячна або відповіді ще
 * немає (тоді лишається період збереження).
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

/** Місяці збережених комірок без повторів, за зростанням: власний місяць колонки, інакше період збереження. */
export function monthsOfSaved(cells: readonly SavedCellRef[], monthOf: (cell: SavedCellRef) => number | null): number[] {
  return [...new Set(cells.map((cell) => monthOf(cell) ?? cell.periodKey))].sort((a, b) => a - b);
}

/**
 * ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-0): тиха перевірка — ТИХ місяців, у яких збережено комірки.
 *
 * ⛔ Річний вигляд: сервер пише результат перевірки по МІСЯЦЯХ, а сторінка раніше перевіряла лише період екрана (якір),
 * тож виправлена знахідка грудня лишалась у збереженому результаті грудня, і її читання знову показувало.
 * Тут — по одному запиту на місяць (≤ 12), послідовно: перевірка важка (бюджет 3 с p95), а паралельні прогони одного
 * документа не пришвидшують, а лише впираються в ліміт 100/хв.
 *
 * Помилка одного місяця не зупиняє решту (їх теж треба перевірити); перша помилка кидається після всіх.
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
