import type { PendingEdit } from './useCellPatch';
import type { TableSliceDto } from '@/api/types';
import { sameColumnValue } from './cellValue';
import type { RestoreSlice } from './lostEdits';
import { putPendingEdits } from './pendingStore';
import { scheduleAutosave } from './autosave';

/**
 * Decision for each saved edit: restore or show a conflict
 * (`ФВ-3.6`, `ФВ-3.7`).
 *
 * ⛔ The edit travelled with `baseVersion` - the row version at the moment it was typed.
 * While the session was gone, someone else could have changed the same row. Applying
 * the edit silently would mean one of two things: either a `409` from the server two
 * seconds after the person pressed "Restore" (and then it is unclear what
 * for), or - if we substituted the fresh version - a SILENT overwrite of someone else's reported
 * number. Both are worse than "the row changed, the edit was skipped".
 *
 * ⚠ So the module is pure: no React, no `fetch`. Row versions are
 * PASSED to it - this is exactly what lets the conflict rule be tested without a server,
 * grid, or page.
 */

/** Why the edit was not applied. */
type RestoreConflictReason =
  /** The row version changed while the session was gone. */
  | 'version'
  /** The slice could not be read - versions unknown, and we will not guess. */
  | 'unavailable';

/** An edit that cannot be restored, and exactly why. */
export interface RestoreConflict {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly edit: PendingEdit;
  readonly reason: RestoreConflictReason;
  /** Row version NOW; `null` - the row is not in the slice (or the slice is unavailable). */
  readonly currentVersion: string | null;
}

/** An edit we put back into the unsaved store. */
interface RestoreApplied {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly edit: PendingEdit;
}

/** What will be done if "Apply" is pressed. */
interface RestorePlan {
  readonly applied: readonly RestoreApplied[];
  readonly conflicts: readonly RestoreConflict[];
}

/**
 * Row versions of the slice: `rowKey` → `rowVersion`; `null` - slice unavailable.
 *
 * ⛔ `null` and an empty map are DIFFERENT answers. An empty map means "the slice
 * was read, there are no rows in it", i.e. a row-creation edit
 * (`baseVersion: null`, `R-B2`) is legitimately applied. `null` means "we do not
 * know", and taking it for an empty slice would invent a fact about the data.
 */
export type SliceVersions = ReadonlyMap<string, string> | null;

/**
 * Drops the edits the server already holds (fx-e2e-grid-unload-leave).
 *
 * ⛔ An unconfirmed trace is written while the last requests are still in flight, and most of them arrive. Offering
 * to restore a value that is already saved would be a false alarm, and after "Restore" - a false conflict: the row
 * version was moved by the person's OWN save.
 *
 * ⚠ The slice could not be read (`null`) - all its edits stay: "we do not know" is not "it is saved".
 */
export function dropSavedEdits(
  slices: readonly RestoreSlice[],
  sliceOf: (tableInstanceId: number, periodKey: number) => TableSliceDto | null,
): RestoreSlice[] {
  return slices.flatMap((slice) => {
    const server = sliceOf(slice.tableInstanceId, slice.periodKey);
    if (server === null) return [slice];

    const types = new Map(server.columns.map((column) => [column.code, column.dataType]));
    const rows = new Map(server.rows.map((row) => [row.rowKey, row]));
    const edits = slice.edits.filter((edit) => {
      const row = rows.get(edit.rowKey);
      if (row === undefined) return true;

      const typed = edit.isEmpty ? null : edit.value;

      return !sameColumnValue(types.get(edit.columnCode), typed, row.cells[edit.columnCode] ?? null);
    });

    return edits.length === 0 ? [] : [{ ...slice, edits }];
  });
}

/**
 * Splits saved edits into "restore" and "conflict".
 *
 * ⚠ One symmetric rule: an edit is restored if and only if the
 * row version NOW equals the one the edit was typed with. The remaining cases
 * follow from it without separate branches:
 *   — the row is in place and unchanged (`'AAA=' === 'AAA='`) → restore;
 *   — the row was changed by someone else (`'BBB=' !== 'AAA='`) → conflict;
 *   — the edit created a row (`null`) and the row still does not exist → restore;
 *   — the edit created a row, and it already exists (someone added it) → conflict;
 *   — the row existed, and now it does not (`null !== 'AAA='`) → conflict.
 */
export function planRestore(
  slices: readonly RestoreSlice[],
  versionsOf: (tableInstanceId: number, periodKey: number) => SliceVersions,
): RestorePlan {
  const applied: RestoreApplied[] = [];
  const conflicts: RestoreConflict[] = [];

  for (const slice of slices) {
    const versions = versionsOf(slice.tableInstanceId, slice.periodKey);

    for (const edit of slice.edits) {
      const address = { tableInstanceId: slice.tableInstanceId, periodKey: slice.periodKey };

      if (versions === null) {
        conflicts.push({ ...address, edit, reason: 'unavailable', currentVersion: null });
        continue;
      }

      const currentVersion = versions.get(edit.rowKey) ?? null;

      if (currentVersion === edit.baseVersion) {
        applied.push({ ...address, edit });
        continue;
      }

      conflicts.push({ ...address, edit, reason: 'version', currentVersion });
    }
  }

  return { applied, conflicts };
}

/**
 * Puts the selected edits back into the unsaved store.
 *
 * ⚠ Exactly into `pendingStore`, not a direct `PATCH`: a restored edit is an
 * ordinary unsaved change, and the same autosave
 * (`scheduleAutosave`), the same exit guard (`unsavedSources`), the same
 * rejection display keep working with it. A separate sending path would have to be kept in sync with
 * the main one, and they would diverge silently.
 *
 * @returns How many edits were restored.
 */
export function applyRestorePlan(plan: RestorePlan): number {
  // ⚠ In a batch per slice, not one by one: one-by-one writing copies the whole slice on
  // every edit (quadratic) and notifies subscribers as many times.
  const bySlice = new Map<string, { tableInstanceId: number; periodKey: number; edits: PendingEdit[] }>();
  for (const item of plan.applied) {
    const key = `${String(item.tableInstanceId)}:${String(item.periodKey)}`;
    let group = bySlice.get(key);
    if (group === undefined) {
      group = { tableInstanceId: item.tableInstanceId, periodKey: item.periodKey, edits: [] };
      bySlice.set(key, group);
    }
    group.edits.push(item.edit);
  }

  for (const group of bySlice.values()) {
    putPendingEdits(group.tableInstanceId, group.periodKey, group.edits);
  }

  if (plan.applied.length > 0) scheduleAutosave();

  return plan.applied.length;
}
