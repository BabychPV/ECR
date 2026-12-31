import type { PendingEdit } from './useCellPatch';
import type { TableSliceDto } from '@/api/types';
import { sameColumnValue } from './cellValue';
import type { LostEdit, RestoreSlice } from './lostEdits';
import { cellKey, pendingSlice, putPendingEdits } from './pendingStore';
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
  /** The cell holds a value the person has not seen. */
  | 'version'
  /** The row is no longer in the slice. */
  | 'gone'
  /** The slice could not be read - versions unknown, and we will not guess. */
  | 'unavailable';

/** An edit that cannot be restored, and exactly why. */
export interface RestoreConflict {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly edit: LostEdit;
  readonly reason: RestoreConflictReason;
  /** Row version NOW; `null` - the row is not in the slice (or the slice is unavailable). */
  readonly currentVersion: string | null;
  /** Cell value NOW. */
  readonly currentValue?: unknown;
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

/** Fresh slice by address; `null` - it could not be read: "we do not know" is not "there are no rows". */
type SliceOf = (tableInstanceId: number, periodKey: number) => TableSliceDto | null;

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
  sliceOf: SliceOf,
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

    // ⛔ What did not fit into the trace is not known to be saved: it stays as a number until the person has seen it.
    return edits.length === 0 && slice.dropped === undefined ? [] : [{ ...slice, edits }];
  });
}

/**
 * Drops the edits of cells typed into anew since the page came back: the newest value wins, as when two traces meet (`lostEdits.ts`).
 * ⛔ The store replaces without looking: "Restore" would put the old value over the one the person has just typed.
 */
export function dropRetypedEdits(slices: readonly RestoreSlice[]): RestoreSlice[] {
  return slices.map((slice) => {
    const typed = pendingSlice(slice.tableInstanceId, slice.periodKey);

    return { ...slice, edits: slice.edits.filter((edit) => !typed.has(cellKey(edit))) };
  });
}

/**
 * Splits saved edits into "restore" and "conflict".
 *
 * An edit is restored when nobody changed what the person saw:
 *   — the row version is the one the edit was typed with (for a new row - the row still does not exist);
 *   — the version moved, but the CELL still holds the value the edit was based on (`before`), or the person's own
 *     value that was in flight (`sent`). ⛔ Without this an own save of the same row, whose answer the page did not
 *     wait for, looked like someone else's change. The same rule as `withKnownVersions` applies on sending.
 * Everything else is a conflict, and the person decides with both values on screen: taking the fresh version
 * silently would overwrite someone else's number.
 */
export function planRestore(slices: readonly RestoreSlice[], sliceOf: SliceOf): RestorePlan {
  const applied: RestoreApplied[] = [];
  const conflicts: RestoreConflict[] = [];

  for (const slice of slices) {
    const address = { tableInstanceId: slice.tableInstanceId, periodKey: slice.periodKey };
    const server = sliceOf(slice.tableInstanceId, slice.periodKey);
    const rows = new Map(server?.rows.map((row) => [row.rowKey, row]));
    const types = new Map(server?.columns.map((column) => [column.code, column.dataType]));

    for (const edit of slice.edits) {
      const row = rows.get(edit.rowKey);
      if (server === null) {
        conflicts.push({ ...address, edit, reason: 'unavailable', currentVersion: null });
      } else if ((row?.rowVersion ?? null) === edit.baseVersion) {
        applied.push({ ...address, edit });
      } else if (row === undefined) {
        conflicts.push({ ...address, edit, reason: 'gone', currentVersion: null });
      } else {
        const currentValue: unknown = row.cells[edit.columnCode] ?? null;
        const seen = [edit.before, edit.sent].some(
          (value) => value !== undefined && sameColumnValue(types.get(edit.columnCode), value, currentValue),
        );
        const conflict = { ...address, edit, reason: 'version' as const, currentVersion: row.rowVersion, currentValue };

        if (seen) applied.push(overCurrent(conflict));
        else conflicts.push(conflict);
      }
    }
  }

  return { applied, conflicts };
}

/** The edit on top of the value the cell holds NOW - by the rule above or by the person's "Keep mine". */
export function overCurrent({ tableInstanceId, periodKey, edit, currentVersion, currentValue }: RestoreConflict): RestoreApplied {
  return { tableInstanceId, periodKey, edit: { ...edit, baseVersion: currentVersion, before: currentValue } };
}

/** Edits by slice - what stays in the trace. */
export function slicesOf(conflicts: readonly RestoreConflict[]): (RestoreSlice & { readonly items: RestoreConflict[] })[] {
  const slices = new Map<string, { tableInstanceId: number; periodKey: number; edits: LostEdit[]; items: RestoreConflict[] }>();
  for (const item of conflicts) {
    const { tableInstanceId, periodKey } = item;
    const key = `${String(tableInstanceId)}:${String(periodKey)}`;
    const slice = slices.get(key) ?? { tableInstanceId, periodKey, edits: [], items: [] };
    slice.edits.push(item.edit);
    slice.items.push(item);
    slices.set(key, slice);
  }

  return [...slices.values()];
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
export function applyRestorePlan(plan: Pick<RestorePlan, 'applied'>): number {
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
    const edit: LostEdit = { ...item.edit };
    delete (edit as { sent?: unknown }).sent;
    group.edits.push(edit);
  }

  for (const group of bySlice.values()) {
    putPendingEdits(group.tableInstanceId, group.periodKey, group.edits);
  }

  if (plan.applied.length > 0) scheduleAutosave();

  return plan.applied.length;
}
