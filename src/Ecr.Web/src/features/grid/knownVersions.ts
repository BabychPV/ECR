import type { TableSliceDto } from '@/api/types';
import { sameColumnValue } from './cellValue';
import { columnIndexOf, rowIndexOf } from './rowIndex';
import type { PendingEdit } from './useCellPatch';

/*
 * ⚠ A separate module, not in `edits.ts` (`D-132`): `autosave.ts` (a static import of the document page)
 * needs only this function, while `edits.ts` pulls in the clipboard, rounding and cell permissions —
 * grid code that lives in its lazy chunk.
 */

/**
 * Edits with the LATEST known row version — at the moment of sending, not of input
 * (`B-09`).
 *
 * ⛔ Until now `baseVersion` was remembered at input (`captureEdit`) and went
 * like that forever. An edit that the server rejected (`422`) or that waited for a retry
 * stayed with the OLD version, although the next successful patch of the same row
 * had already raised it in the cache (`applyPatchLocally`). The retry went with the old version and
 * got `409` on its own changes — and so on every retry, forever.
 *
 * ⚠ "Latest known" is the version of the row the person SEES: the slice cache carries
 * only what the server gave this screen (a slice or the response to its own
 * patch). Someone else's edit that the screen has not seen does not raise the version in the cache, so
 * the conflict with it is still caught — optimistic locking is not weakened.
 *
 * @param overrides Versions the person chose EXPLICITLY ("Keep mine" in the conflict
 * dialog, `conflicts[].currentVersion`): they are stronger than the cache — it is the cache that
 * has gone stale at that moment.
 */
export function withKnownVersions(
  edits: readonly PendingEdit[],
  slice: TableSliceDto | undefined,
  overrides?: ReadonlyMap<string, string>,
): PendingEdit[] {
  const rows = slice === undefined ? undefined : rowIndexOf(slice);

  // ⛔ AN-39 / L8-20: rows where the cell value in the cache is already NOT what the person
  // saw at input (`before`) - someone else changed it, and the screen
  // learned about it by re-requesting the slice (Recall/Reopen, focus, L8-02). The new
  // version from the cache here would mean a silent overwrite of someone else's value: a held
  // (rejected) edit waits long, and the retry would go with the version under which
  // the other's value already lies. Such a row stays with ITS OWN version - the server
  // will answer 409, and the person decides in the conflict dialog. By row, not by
  // cell: the version in the request is one per row (`buildRequest`).
  const foreign = new Set<string>();
  if (rows !== undefined) {
    for (const edit of edits) {
      if (edit.before === undefined) continue;

      const row = rows.get(edit.rowKey);
      if (row !== undefined && !sameSavedValue(slice, edit.columnCode, row.cells[edit.columnCode] ?? null, edit.before)) {
        foreign.add(edit.rowKey);
      }
    }
  }

  return edits.map((edit) => {
    const override = overrides?.get(edit.rowKey);
    const known =
      override ?? (foreign.has(edit.rowKey) ? undefined : rows?.get(edit.rowKey)?.rowVersion);

    // ⚠ The row is not in the cache (the slice is not loaded yet, or it is new) — the version
    // stays the one the edit was made with: there is nothing to invent another from.
    return known === undefined || known === edit.baseVersion ? edit : { ...edit, baseVersion: known };
  });
}

/**
 * Whether the cache has the same value the person saw (`before`) - by column type.
 *
 * ⛔ Review AN-39b P3-1: a date in the cache comes in two forms - the client's (`2026-09-15`, after
 * local application of a patch) and the server's (`2026-09-15T00:00:00`, after a slice re-request).
 * `sameCellValue` would call them different, and L8-20 would take the person's own saved value for someone else's -
 * `409` on own changes. The same rule as in `captureEdit`.
 */
function sameSavedValue(slice: TableSliceDto | undefined, columnCode: string, cached: unknown, before: unknown): boolean {
  const dataType = slice === undefined ? undefined : columnIndexOf(slice).get(columnCode)?.dataType;

  return sameColumnValue(dataType, cached, before);
}
