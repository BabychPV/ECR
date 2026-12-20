/**
 * `AllowWithConfirmation` cells whose edit the person CONFIRMED (`ФВ-2.16`).
 *
 * ⛔ The server rejects a batch of the person's edits with such a cell without the flag
 * `confirmed` (`PatchCellsHandler.EnsureConfirmed`, `ECR-ACCS-0403`
 * `ConfirmationRequired`). Edits are sent by several paths — the grid (`save`),
 * the document on behalf of an unmounted grid (`saveOrphanSlice`), the last chance before
 * closing the tab (`sendPatchBeacon`), — and all build the request from the edit STORE,
 * which has nothing about confirmation. So the fact of confirmation
 * lies here, and the flag is set by `buildRequest` itself: none of the paths can
 * forget it.
 *
 * ⚠ The flag is NOT set "always": then the server check would catch
 * nothing — neither a client path that bypassed the dialog, nor an edit that started requiring
 * confirmation after it was made (the rule changed). Only what has passed the dialog
 * gets here.
 *
 * ⚠ The mark lives until the document closes (`resetConfirmed` in
 * `useDocumentPending`): a retry of the same edit (rejected and fixed,
 * undo/redo) is the same decision of the person about the same cell.
 */

/** Marked cells by slice `tableInstanceId:periodKey`. */
const confirmed = new Map<string, Set<string>>();

interface CellRef {
  rowKey: string;
  columnCode: string;
}

function sliceKeyOf(tableInstanceId: number, periodKey: number): string {
  return `${tableInstanceId}:${periodKey}`;
}

function cellKeyOf(cell: CellRef): string {
  return `${cell.rowKey}:${cell.columnCode}`;
}

/** The person confirmed the edit of these cells. */
export function markConfirmed(
  tableInstanceId: number,
  periodKey: number,
  cells: Iterable<CellRef>,
): void {
  const key = sliceKeyOf(tableInstanceId, periodKey);
  const set = confirmed.get(key) ?? new Set<string>();

  for (const cell of cells) set.add(cellKeyOf(cell));

  if (set.size > 0) confirmed.set(key, set);
}

/** Whether at least one edit is confirmed — then the batch goes with `confirmed`. */
export function hasConfirmed(
  tableInstanceId: number,
  periodKey: number,
  cells: Iterable<CellRef>,
): boolean {
  const set = confirmed.get(sliceKeyOf(tableInstanceId, periodKey));
  if (set === undefined) return false;

  for (const cell of cells) {
    if (set.has(cellKeyOf(cell))) return true;
  }

  return false;
}

/** The document is closed — confirmations no longer mean anything. */
export function resetConfirmed(): void {
  confirmed.clear();
}
