import type { DocumentTableDto } from '@/api/types';
import type { TableStatus } from '@/features/documents/api';
import { parseChatKey } from '@/features/tableChat/chatKey';
import { formatNumber } from '@/shared/format';

/**
 * Sheet table tree model (`UI-22`): the state of each table, the filter, the address key.
 *
 * ⚠ Pure functions without React: the tree (`TableNavigator`) and the workspace (`SheetWorkspace`)
 * only draw what is computed here, and the state rules are checked without the DOM.
 */

/**
 * Table state in the tree — exactly the dots from the mockup (`docs/design/hybrid/index.html`,
 * `.dot.empty|partial|filled|error`), plus `none`.
 *
 * ⚠ `none` — there is nothing for a person to fill in this table (`inputCells === 0`: everything is formula,
 * closed by the period rule, or dynamic with no rows). This is rule `R-13` from `summarize`:
 * such a table is neither "filled" nor "empty".
 *
 * ⛔ `unknown` — there is no status yet (the request is in flight or failed). A grey "empty" here would lie
 * just like a green state of an unchecked document (`A7-28`).
 */
export type TableFillState = 'unknown' | 'none' | 'empty' | 'partial' | 'filled' | 'error';

/** Tree row: a sheet table with its state. */
export interface TableTreeItem {
  readonly table: DocumentTableDto;
  readonly state: TableFillState;
  /** Validation errors; `null` — the document was not checked. */
  readonly errors: number | null;
  /** Validation warnings; `null` — the document was not checked. */
  readonly warnings: number | null;
  readonly filledCells: number | null;
  readonly inputCells: number | null;
}

/**
 * Combines sheet tables with statuses (`GET …/tables/status`).
 *
 * ⚠ The status is addressed by the table DESCRIPTOR (`tableDefId`), not by the instance — the same as
 * findings (`SheetTables`, jump to a cell). Order — `tableOrdinal`, as in the template:
 * there are no groups in `DocumentTableDto`, so the tree is flat (D15-06, card UI-22).
 */
export function buildTableTree(
  tables: readonly DocumentTableDto[],
  statuses: readonly TableStatus[] | undefined,
): TableTreeItem[] {
  // ⛔ The key is the sheet AND the table descriptor. A status of another sheet (including one hidden from this role)
  // does not get into the tree even if it arrived in the response: the tree knows only the tables that the
  // server returned in `GET …/tables` for the active sheet (the "hidden sheet" requirement, P1).
  const byDef = new Map<string, TableStatus>();
  for (const status of statuses ?? []) byDef.set(statusKey(status.sheetCode, status.tableDefId), status);

  return [...tables]
    .sort((a, b) => a.tableOrdinal - b.tableOrdinal)
    .map((table) => {
      const status = statuses === undefined ? undefined : byDef.get(statusKey(table.sheetCode, table.tableDefId));

      return {
        table,
        state: fillStateOf(status),
        errors: status?.errorCount ?? null,
        warnings: status?.warningCount ?? null,
        filledCells: status?.filledCells ?? null,
        inputCells: status?.inputCells ?? null,
      };
    });
}

function statusKey(sheetCode: string, tableDefId: number): string {
  return `${sheetCode}\u0000${String(tableDefId)}`;
}

/** State of one table by its status. */
export function fillStateOf(status: TableStatus | undefined): TableFillState {
  if (status === undefined) return 'unknown';

  // ⚠ An error weighs more than fullness: a filled table with an error is not ready.
  if (status.errorCount !== null && status.errorCount > 0) return 'error';
  if (status.inputCells <= 0) return 'none';
  if (status.filledCells <= 0) return 'empty';
  if (status.filledCells >= status.inputCells) return 'filled';

  return 'partial';
}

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

/**
 * Table key in the address (`?table=`).
 *
 * ⚠ The table code, not `tableInstanceId`: an instance is its own per period (`R-A6`), and
 * a link "same document, same table, another month" with an instance
 * identifier would lead nowhere. If the code is not unique on the sheet (several instances
 * of one descriptor), — `#<tableInstanceId>`, so the second instance is not unreachable.
 */
export function tableUrlKey(table: DocumentTableDto, tables: readonly DocumentTableDto[]): string {
  const sameCode = tables.filter((other) => other.tableCode === table.tableCode).length;

  return sameCode > 1 ? `#${String(table.tableInstanceId)}` : table.tableCode;
}

/**
 * ✎ integ-sheet-open-table AC-2: what to choose the table from when the address does not name it.
 */
export interface TableChoiceHints {
  /** The last table the person viewed on this sheet (address key, `tableUrlKey`); `null` — none. */
  readonly remembered?: string | null;
  /** Calculation issues the person sees, by table code (`countByTable`). */
  readonly issueCounts?: ReadonlyMap<string, number>;
  /** Table fullness and errors (`GET …/tables/status`); none — not yet known. */
  readonly statuses?: readonly TableStatus[] | undefined;
}

/** Table by address key (`?table=`, "Go to", links from TC02 chat); no such one on the sheet — `undefined`. */
export function findByKey(key: string | null | undefined, ordered: readonly DocumentTableDto[]): DocumentTableDto | undefined {
  if (key === null || key === undefined || key.length === 0) return undefined;
  // TC02: `CODE#sheetCopyId` names the table of that COPY of the sheet (a mention link); a bare code - any sheet.
  const parsed = parseChatKey(key);

  return key.startsWith('#')
    ? ordered.find((table) => String(table.tableInstanceId) === key.slice(1))
    : ordered.find(
        (table) =>
          table.tableCode === parsed.tableCode && (parsed.sheetCode === null || table.sheetCode === parsed.sheetCode)
          && (parsed.sheetCopyId === null || (table.sheetCopyId ?? null) === parsed.sheetCopyId),
      );
}

/**
 * Sheet table for display.
 *
 * ✎ integ-sheet-open-table (person 29.11, doc 96 Dust: the sheet opened on empty 6.01, while rows with issues were in 6.12,
 * visible only via Issues → Go to): without an address the first in template order was taken. Now the order (AC-2):
 * explicit address > last viewed table of this sheet > first with issues (calculation or validation) > first with data >
 * first in template order. A stale address or memory (no such table on the sheet) — the next step.
 */
export function resolveTable(
  key: string | null,
  tables: readonly DocumentTableDto[],
  hints: TableChoiceHints = {},
): DocumentTableDto | undefined {
  const ordered = [...tables].sort((a, b) => a.tableOrdinal - b.tableOrdinal);

  const explicit = findByKey(key, ordered) ?? findByKey(hints.remembered, ordered);
  if (explicit !== undefined) return explicit;

  const byDef = new Map<string, TableStatus>();
  for (const status of hints.statuses ?? []) byDef.set(statusKey(status.sheetCode, status.tableDefId), status);
  const statusOf = (table: DocumentTableDto): TableStatus | undefined => byDef.get(statusKey(table.sheetCode, table.tableDefId));

  const withProblems = ordered.find(
    (table) => (hints.issueCounts?.get(table.tableCode) ?? 0) > 0 || (statusOf(table)?.errorCount ?? 0) > 0,
  );
  if (withProblems !== undefined) return withProblems;

  return ordered.find((table) => (statusOf(table)?.filledCells ?? 0) > 0) ?? ordered[0];
}

/** Memory key for "last viewed sheet table": document, sheet and sheet copy. */
export function lastTableStorageKey(documentId: number, table: Pick<DocumentTableDto, 'sheetCode' | 'sheetCopyId'>): string {
  return `ecr.sheet.lastTable:${String(documentId)}:${table.sheetCode}:${String(table.sheetCopyId ?? '')}`;
}

/**
 * Table number for a person: 1, 2, 3… in the template order on the sheet.
 *
 * ⚠ Not `tableOrdinal`: the server numbers order from zero (`TableDefHandlers`, a new table —
 * `Max + 1` from 0) and allows gaps after reordering, so the raw order gave "0 Facility
 * details". The mockup (`screen-document.js`, `tb.no`) counts from one; there are no groups in `DocumentTableDto`
 * (D15-06), so the number is flat, without "1.1".
 *
 * ⛔ The position is among ALL sheet tables, not those filtered by the tree: otherwise the table number
 * would change with the search.
 */
export function tableNumber(table: DocumentTableDto, tables: readonly DocumentTableDto[]): number {
  const ordered = [...tables].sort((a, b) => a.tableOrdinal - b.tableOrdinal);
  const index = ordered.findIndex((candidate) => candidate.tableInstanceId === table.tableInstanceId);

  return index < 0 ? ordered.length + 1 : index + 1;
}
