import { useCallback, useEffect, useMemo, useState } from 'react';
import type { ColumnRegular } from '@revolist/revogrid';
import type { TableSliceDto } from '@/api/types';
import { usePermitHistory, type DocumentPermitHistory } from './permitHistoryRead';
import { requestCellSplit, type SplitTarget } from './splitRequest';

type MarksModule = typeof import('./gridPermitMarks');

/** Once loaded, the marks are there for every grid from its first render. */
let loaded: MarksModule | null = null;

export interface GridPermitMarks {
  /** The columns with the permit marks (`withPermitMarks`); without marks or before their chunk - the same columns. */
  readonly mark: (columns: ColumnRegular[], slice: TableSliceDto) => ColumnRegular[];
  /** Enter/F2/double-click/typing: `true` - the cell is a month shared by two permits, its split dialog is asked for instead of the editor. */
  readonly takesEdit: (detail: { readonly prop?: unknown; readonly model?: unknown }) => boolean;
}

/**
 * ✎ (j) permit changes mid-month: marks of the permit cell of a row with history and of the month cells shared by two permits.
 * Only a table with a permit column (`enabled`) reads the history and the lazy chunk with the marks.
 *
 * ⛔ The chunk brings only what is DRAWN (text and glyph inside cells of a fixed height). Whether a cell can be edited never waits for
 * it: a locked cell is locked by the slice's own `cellPermissions` (`decide`), and a shared month is recognised here from the history.
 */
export function useGridPermitMarks(
  table: Omit<SplitTarget, 'rowKey' | 'columnCode' | 'tableDefId'> & { readonly tableDefId: number | undefined },
  hasPermitColumn: boolean,
  rowKeyOf: (model: unknown) => string,
): GridPermitMarks {
  const { documentId, periodKey, tableInstanceId, tableDefId, sheetCopyId } = table;
  const enabled = hasPermitColumn && tableDefId !== undefined;
  const history = usePermitHistory(documentId, periodKey, enabled).data;
  const [module, setModule] = useState(loaded);
  const missing = enabled && module === null;
  // Also on a new history: a chunk that failed to load is asked for again.
  useEffect(() => {
    if (!missing) return undefined;
    let live = true;
    void import('./gridPermitMarks').then(
      (ready) => {
        loaded = ready;
        if (live) setModule(ready);
      },
      () => undefined,
    );

    return () => {
      live = false;
    };
  }, [missing, history]);

  const marks = useMemo(
    () => (module === null || tableDefId === undefined ? null : module.permitGridMarksOf(history, tableDefId, sheetCopyId)),
    [module, history, tableDefId, sheetCopyId],
  );
  const mark = useCallback(
    (columns: ColumnRegular[], slice: TableSliceDto) =>
      module === null || marks === null ? columns : module.withPermitMarks(columns, slice, marks, rowKeyOf),
    [module, marks, rowKeyOf],
  );
  const takesEdit = useCallback(
    (detail: { readonly prop?: unknown; readonly model?: unknown }): boolean => {
      if (tableDefId === undefined) return false;
      const rowKey = rowKeyOf(detail.model);
      const columnCode = typeof detail.prop === 'string' ? detail.prop : String(detail.prop ?? '');
      const own = { documentId, periodKey, tableInstanceId, tableDefId, sheetCopyId };
      const target =
        module !== null && marks !== null
          ? module.splitTargetOfEditStart(marks, detail, own, rowKeyOf)
          : isListedForSplit(history, tableDefId, sheetCopyId, rowKey, columnCode)
            ? { ...own, rowKey, columnCode }
            : null;
      if (target === null) return false;
      requestCellSplit(target);

      return true;
    },
    [module, marks, history, documentId, periodKey, tableInstanceId, tableDefId, sheetCopyId, rowKeyOf],
  );

  return useMemo(() => ({ mark, takesEdit }), [mark, takesEdit]);
}

/**
 * The cell is in a split month of the history: before the marks are loaded. Wider than the marks by calculated cells only
 * (`CreditedCellMark`), and those are read-only by their own permission - no editor is ever asked for them.
 */
function isListedForSplit(history: DocumentPermitHistory | undefined, tableDefId: number, sheetCopyId: number | null, rowKey: string, columnCode: string): boolean {
  return (history?.rows ?? []).some(
    (row) =>
      row.rowKey === rowKey &&
      row.tableDefId === tableDefId &&
      (row.sheetCopyId ?? null) === sheetCopyId &&
      row.splitMonths.some((month) => month.columnCodes.includes(columnCode) || month.cells.some((cell) => cell.columnCode === columnCode)),
  );
}
