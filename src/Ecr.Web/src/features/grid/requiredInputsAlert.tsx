import { type JSX } from 'react';
import { Alert, List } from '@mantine/core';
import type { RequiredInputCell } from '@/api/client';
import { t } from '@/shared/i18n';
import { dedupeRequiredInputs } from './requiredInputsDedupe';

export { dedupeRequiredInputs };

/**
 * The "unfilled required methodology columns" block (`ECR-CALC-0437`).
 *
 * ✎ 25.11, live passes (table 3.00 and document 100 LAND_UI): an expanded brown banner grew above the grid —
 * the heading "4 required column(s) missing", and under it 131–137 lines "Column «Land_TypeFuel» is required…"
 * (the same line 50 times, already filled cells did not disappear), column codes instead of names, in Ukrainian in
 * an English interface, without row numbers, and the grid shifted down exactly while typing. Now:
 *
 * - **one line per COLUMN** (`groupRequiredInputs`): methodologies are listed once, document rows — by number or
 *   name; the counter = the number of list lines;
 * - **from current data** (`liveRequiredInputs`): a cell that has already been filled (in the slice or by an unsaved edit), and
 *   a row that is no longer in the slice, drop out of the list at once, without waiting for the next server response;
 * - **column name** — the slice header (`ColumnDto.header`, in the interface language); text — catalog keys;
 * - **Warn — one button in the grid toolbar**, the list — a popup on demand: the grid does not
 *   move, nothing expands by itself. Why not "only after leaving the row": marks on cells
 *   arrive only after saving anyway, and hiding the hint while focus is in the row would mean not warning exactly when
 *   the person can still fill it in; a collapsed button is the quietest option that still warns before submission;
 * - **Block — an expanded banner**: saving is REJECTED, the person must see what is missing.
 */

/** Summary list line: one column. */
export interface RequiredInputGroup {
  readonly columnCode: string;
  readonly header: string;
  readonly methodologies: readonly string[];
  /** Document row labels (the row name or its number in the slice). */
  readonly rows: readonly string[];
}

/** Slice column — only what is needed for the name. */
export interface RequiredInputColumn {
  readonly code: string;
  readonly header: string;
}

/** Slice row — only what is needed for the label. */
export interface RequiredInputRow {
  readonly rowKey: string;
  readonly label: string | null;
}

/** Grid row model (values by column code, with unsaved edits). */
export type ShownRow = { readonly __rowKey: string } & Readonly<Record<string, unknown>>;

function isFilled(value: unknown): boolean {
  return value !== null && value !== undefined && !(typeof value === 'string' && value.trim() === '');
}

/**
 * Only requirements that are still in force: the row is in the slice, and the cell is empty in what the person sees.
 *
 * @param rows Grid row models; `null` — no data yet (the list is unchanged).
 */
export function liveRequiredInputs(
  cells: readonly RequiredInputCell[],
  rows: readonly ShownRow[] | null,
): RequiredInputCell[] {
  if (rows === null) return [...cells];

  const byKey = new Map(rows.map((row) => [row.__rowKey, row]));

  return cells.filter((cell) => {
    const row = byKey.get(cell.rowKey);
    return row !== undefined && !isFilled(row[cell.columnCode]);
  });
}

/**
 * Summarises requirements per column (order — the slice's column order, unknown ones — at the end by first appearance).
 */
export function groupRequiredInputs(
  cells: readonly RequiredInputCell[],
  columns: readonly RequiredInputColumn[],
  rows: readonly RequiredInputRow[] = [],
): readonly RequiredInputGroup[] {
  const rowIndex = new Map(rows.map((row, index) => [row.rowKey, index]));
  const rowLabel = (rowKey: string): string => {
    const index = rowIndex.get(rowKey);
    if (index === undefined) return rowKey;
    return rows[index]?.label ?? String(index + 1);
  };

  const byCode = new Map<string, { methodologies: string[]; rowKeys: string[]; first: number }>();
  cells.forEach((cell, index) => {
    const entry = byCode.get(cell.columnCode) ?? { methodologies: [], rowKeys: [], first: index };
    for (const code of cell.methodologies ?? []) {
      if (!entry.methodologies.includes(code)) entry.methodologies.push(code);
    }
    if (!entry.rowKeys.includes(cell.rowKey)) entry.rowKeys.push(cell.rowKey);
    byCode.set(cell.columnCode, entry);
  });

  const ordinal = new Map(columns.map((column, index) => [column.code, index]));
  const headerOf = new Map(columns.map((column) => [column.code, column.header]));

  return [...byCode.entries()]
    .sort(
      ([a, x], [b, y]) =>
        (ordinal.get(a) ?? columns.length + x.first) - (ordinal.get(b) ?? columns.length + y.first),
    )
    .map(([columnCode, entry]) => ({
      columnCode,
      header: headerOf.get(columnCode) ?? columnCode,
      methodologies: [...entry.methodologies].sort((a, b) => a.localeCompare(b)),
      rows: [...entry.rowKeys]
        .sort((a, b) => (rowIndex.get(a) ?? Number.MAX_SAFE_INTEGER) - (rowIndex.get(b) ?? Number.MAX_SAFE_INTEGER))
        .map(rowLabel),
    }));
}

/** Text of a list line in the interface language. */
export function requiredInputLine(group: RequiredInputGroup): string {
  const rows = group.rows.join(', ');

  return group.methodologies.length === 0
    ? t('grid.requiredInput.lineNoMethodology', { column: group.header, rows })
    : t('grid.requiredInput.line', { column: group.header, rows, methodologies: group.methodologies.join(', ') });
}

interface RequiredInputsProps {
  readonly cells: readonly RequiredInputCell[];
  readonly columns: readonly RequiredInputColumn[];
  readonly rows: readonly RequiredInputRow[];
}

function GroupList({ groups }: { readonly groups: readonly RequiredInputGroup[] }): JSX.Element {
  return (
    <List size="sm" data-required-inputs-list="">
      {groups.map((group) => (
        <List.Item key={group.columnCode}>{requiredInputLine(group)}</List.Item>
      ))}
    </List>
  );
}

/** Block: the write is rejected — an expanded banner above the grid. */
export function RequiredInputsBlockedAlert({ cells, columns, rows }: RequiredInputsProps): JSX.Element | null {
  const groups = groupRequiredInputs(dedupeRequiredInputs(cells), columns, rows);
  if (groups.length === 0) return null;

  return (
    <Alert
      color="statusError"
      title={t('grid.requiredInputBlockedTitle', { count: groups.length })}
      data-required-inputs="blocked"
    >
      <GroupList groups={groups} />
    </Alert>
  );
}

// ✎ DOCUX L2: the Warn button "N required column(s) not filled yet" was replaced by the `NeedsInputCounter` cell counter (‹ ›, F8).
