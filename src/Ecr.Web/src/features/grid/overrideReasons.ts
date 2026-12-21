/**
 * ✎ D-461: the reasons for a "manual value instead of a formula" that the person entered in the dialog.
 *
 * ⛔ The same technique as `confirmedEdits.ts`: the request is assembled by several paths (the grid, the document for an unmounted
 * grid, the beacon on tab close) from the edit STORE, which has no reason. So the reason lives here, and the
 * `overrideReason` field is set by `buildRequest` itself — no path can forget it.
 *
 * ⚠ The reason is bound to the cell, not to the value: a retry of an edit of the same cell (rejected and corrected,
 * undo/redo) is the same decision of the person. Lives until the document is closed (`resetOverrideReasons` in `autosave.ts`).
 */

const reasons = new Map<string, Map<string, string>>();

// ⚠ The cell's previous reason (before the last mark): a history step made on top of a manual value that is NOT yet saved
// must know with which reason that value stood, so that Undo returns it exactly as it was (D-461).
const previous = new Map<string, Map<string, string | undefined>>();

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

/** The person named the reason for the manual value for these cells. */
export function markOverrideReason(
  tableInstanceId: number,
  periodKey: number,
  cells: Iterable<CellRef>,
  reason: string,
): void {
  const key = sliceKeyOf(tableInstanceId, periodKey);
  const map = reasons.get(key) ?? new Map<string, string>();
  const before = previous.get(key) ?? new Map<string, string | undefined>();

  for (const cell of cells) {
    const cellKey = cellKeyOf(cell);
    before.set(cellKey, map.get(cellKey));
    map.set(cellKey, reason);
  }

  if (map.size > 0) {
    reasons.set(key, map);
    previous.set(key, before);
  }
}

/** The cell's reason BEFORE the last `markOverrideReason` (or `undefined`). */
export function previousOverrideReasonOf(tableInstanceId: number, periodKey: number, cell: CellRef): string | undefined {
  return previous.get(sliceKeyOf(tableInstanceId, periodKey))?.get(cellKeyOf(cell));
}

/** The cell's reason or `undefined`. */
export function overrideReasonOf(tableInstanceId: number, periodKey: number, cell: CellRef): string | undefined {
  return reasons.get(sliceKeyOf(tableInstanceId, periodKey))?.get(cellKeyOf(cell));
}

/** The document is closed — the reasons no longer mean anything. */
export function resetOverrideReasons(): void {
  reasons.clear();
  previous.clear();
}
