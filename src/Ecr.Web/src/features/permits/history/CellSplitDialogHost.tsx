import { useEffect, useState, type JSX } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { ensureRows, findLoadedRow, loadedSliceOf } from '@/features/grid/paging/pagedRows';
import { cellKey as pendingCellKey, pendingRejections } from '@/features/grid/pendingStore';
import { CellSplitDialog } from './CellSplitDialog';
import { rowDisplayName } from './rowName';
import { cellKey, permitGridMarksOf } from './splitModel';
import { closeCellSplit, type SplitTarget } from './splitRequest';
import { useRowsRevision } from './rowsRevision';
import { usePermitHistory } from './usePermitHistory';

/**
 * Feature (j): the split dialog for the requested cell, with what the grid already holds — the row's name, the month
 * column's unit and the row version (`baseVersion` of the save) come from the cached table slice; the parts and the
 * permits from the permit history.
 */
export function CellSplitDialogHost({ target }: { readonly target: SplitTarget }): JSX.Element {
  const queryClient = useQueryClient();
  const history = usePermitHistory(target.documentId, target.periodKey);
  // ✎ Paging (DESIGN §6 R2): the row from a loaded page, else read by key; the column from the frame.
  const at = { tableInstanceId: target.tableInstanceId, periodKey: target.periodKey };
  // Subscribed: after a conflict the save needs the NEW row version, which may arrive later than the history that has just redrawn
  // this window.
  useRowsRevision(queryClient, String(target.tableInstanceId), target.periodKey);
  const [readError, setReadError] = useState<unknown>(null);
  useEffect(() => {
    let live = true;
    if (findLoadedRow(queryClient, at, target.rowKey, true) !== undefined) return undefined;
    void ensureRows(queryClient, target.documentId, at, [target.rowKey]).catch((error: unknown) => {
      if (live) setReadError(error);
    });
    return () => {
      live = false;
    };
  }, [queryClient, target.documentId, target.tableInstanceId, target.periodKey, target.rowKey]);
  const slice = loadedSliceOf(queryClient, at);
  const row = slice?.rows.find((candidate) => candidate.rowKey === target.rowKey);
  const column = slice?.columns.find((candidate) => candidate.code === target.columnCode);
  const marks = permitGridMarksOf(history.data, target.tableDefId, target.sheetCopyId);
  const key = cellKey(target.rowKey, target.columnCode);
  const mark = marks.cells.get(key) ?? marks.calculated.get(key) ?? null;

  return (
    <CellSplitDialog
      key={cellKey(target.rowKey, target.columnCode)}
      target={target}
      mark={mark}
      historyPending={history.isPending}
      rowLabel={rowDisplayName(
        slice,
        target.rowKey,
        permitGridMarksOf(history.data, target.tableDefId, target.sheetCopyId).rows.get(target.rowKey)?.permits[0]?.permit,
      )}
      unit={column?.unitSymbol ?? null}
      baseVersion={row?.rowVersion ?? null}
      templateVersionId={slice?.templateVersionId}
      seen={row?.cells[target.columnCode] ?? null}
      refused={pendingRejections(target.tableInstanceId, target.periodKey).get(pendingCellKey(target))?.edit ?? null}
      fromHeader={permitGridMarksOf(history.data, target.tableDefId, target.sheetCopyId).rows.get(target.rowKey)?.permitSource === 'header'}
      readError={readError}
      onClose={closeCellSplit}
    />
  );
}
