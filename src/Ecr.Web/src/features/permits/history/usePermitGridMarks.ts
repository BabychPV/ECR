import { useEffect, useMemo, useState } from 'react';
import type { ColumnRegular } from '@revolist/revogrid';
import type { TableSliceDto } from '@/api/types';
import type { PendingEdit } from '@/features/grid/cellPatchRequest';
import type { DocumentPermitHistory } from './api';
import type { SplitTarget } from './splitRequest';

/**
 * Permit history marks of the grid, loaded on demand (grid chunk budget, 185 KB gzip).
 *
 * The code starts loading when the grid of a table with a permit column mounts, i.e. together with the history request it
 * depends on, so the marks do not appear later than before. A table without a permit column never loads it.
 */
type Marks = typeof import('./gridPermitMarks') & typeof import('./splitModel');

let loaded: Marks | null = null;
let loading: Promise<Marks> | null = null;

function loadMarks(): Promise<Marks> {
  return (loading ??= Promise.all([import('./gridPermitMarks'), import('./splitModel')]).then(([grid, model]) => (loaded = { ...grid, ...model })));
}

export interface GridPermitMarks {
  readonly mark: (columns: readonly ColumnRegular[], slice: TableSliceDto, rowKeyOf: (model: unknown) => string) => ColumnRegular[];
  /** The split to open instead of the cell editor; `null` — the normal editor opens. */
  readonly splitTarget: (
    detail: { readonly prop?: unknown; readonly model?: unknown },
    table: Omit<SplitTarget, 'rowKey' | 'columnCode'>,
    rowKeyOf: (model: unknown) => string,
  ) => SplitTarget | null;
  /** The edit with the divided values the table shows in its cell: clearing the cell removes them (`expectedParts`). */
  readonly withSeenParts: (edit: PendingEdit) => PendingEdit;
}

/**
 * `marks: null` — nothing to mark in this table (or the history has not arrived). `tableDefId === undefined` — no permit column.
 * `ready: false` — the code of the marks is still loading: nobody can say yet which cells are shared.
 */
export function usePermitGridMarks(
  history: DocumentPermitHistory | undefined,
  tableDefId: number | undefined,
  sheetCopyId: number | null,
): { readonly marks: GridPermitMarks | null; readonly ready: boolean } {
  const [marks, setMarks] = useState(loaded);
  const needed = tableDefId !== undefined;
  useEffect(() => {
    if (needed && marks === null) void loadMarks().then(setMarks);
  }, [needed, marks]);

  const found = useMemo<GridPermitMarks | null>(() => {
    if (tableDefId === undefined) return null;
    // ⛔ The marks are drawn when their code comes; a month shared by two permits is known from the history alone, so it is
    // never opened in the plain editor (`DocumentGrid.permitMarksLazy.test.tsx`).
    if (marks === null) {
      return {
        mark: (columns) => [...columns],
        splitTarget: (detail, table, rowKeyOf) => sharedMonthOf(history, sheetCopyId, detail, table, rowKeyOf),
        // Nothing is drawn yet, so nothing was seen: the server refuses to clear divided values and names them.
        withSeenParts: (edit) => edit,
      };
    }
    const cells = marks.permitGridMarksOf(history, tableDefId, sheetCopyId);
    if (cells.rows.size === 0) return null;

    return {
      mark: (columns, slice, rowKeyOf) => marks.withPermitMarks(columns, slice, cells, rowKeyOf),
      splitTarget: (detail, table, rowKeyOf) => marks.splitTargetOfEditStart(cells, detail, table, rowKeyOf),
      withSeenParts: (edit) => {
        const cell = cells.cells.get(marks.cellKey(edit.rowKey, edit.columnCode))?.cell;

        return cell == null ? edit : { ...edit, beforeParts: cell.parts.map(marks.wireDecimal) };
      },
    };
  }, [marks, history, tableDefId, sheetCopyId]);

  return { marks: found, ready: marks !== null };
}

/**
 * The split of the cell read from the history alone. Wider than the marks by calculated month cells only (`CreditedCellMark`): those are
 * read-only by their own permission, no editor is ever asked for them.
 */
function sharedMonthOf(
  history: DocumentPermitHistory | undefined,
  sheetCopyId: number | null,
  detail: { readonly prop?: unknown; readonly model?: unknown },
  table: Omit<SplitTarget, 'rowKey' | 'columnCode'>,
  rowKeyOf: (model: unknown) => string,
): SplitTarget | null {
  const rowKey = rowKeyOf(detail.model);
  const columnCode = typeof detail.prop === 'string' ? detail.prop : String(detail.prop ?? '');
  const shared = (history?.rows ?? []).some(
    (row) =>
      row.rowKey === rowKey &&
      row.tableDefId === table.tableDefId &&
      (row.sheetCopyId ?? null) === sheetCopyId &&
      row.splitMonths.some((month) => month.columnCodes.includes(columnCode) || month.cells.some((cell) => cell.columnCode === columnCode)),
  );

  return shared ? { ...table, rowKey, columnCode } : null;
}
