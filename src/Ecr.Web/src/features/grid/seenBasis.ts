import type { ColumnDto, TableSliceDto } from '@/api/types';
import type { PendingEdit } from './cellPatchRequest';
import { sameColumnValue } from './cellValue';
import type { CapturedEdit } from './edits';
import { manualCellOf } from './formulaOverride';
import { columnIndexOf, rowIndexOf } from './rowIndex';

/*
 * ⛔ #1473: an edit replaces the value the person SAW, and the screen is not always the cache. A background re-read (recalculation,
 * somebody's save, a page read again) reaches the cache at once, but not the cell under an open editor (`useHeldWhileEditing`) nor
 * one that shows an unsaved value. Taking the re-read value as «seen» would overwrite somebody else's number without a word: both
 * the value (`expected`) and the row version would be the fresh ones.
 */

/** A cell at the moment its editor opened. */
export interface SeenCell {
  readonly rowKey: string;
  readonly columnCode: string;
  /** Saved value and row version of that moment. */
  readonly value: unknown;
  readonly version: string | null;
  /** What stood on the screen: the unsaved value over the saved one. When it is saved meanwhile, that is no foreign change. */
  readonly shown: unknown;
  /** F381: version of the titles of that moment. The columns are read anew under an open editor, and the number belongs to the former ones. */
  readonly templateVersionId: number | null | undefined;
  /** The column of that moment: it may be gone when the editor closes, and the person is told by its name. */
  readonly column: ColumnDto | undefined;
}

const valueOfEdit = (edit: PendingEdit): unknown => (edit.isEmpty ? null : edit.value);

/** `undefined` - the row is not loaded. */
export function seenCellOf(slice: TableSliceDto, rowKey: string, columnCode: string, held: PendingEdit | undefined): SeenCell | undefined {
  const row = rowIndexOf(slice).get(rowKey);
  if (row === undefined) return undefined;
  const value: unknown = row.cells[columnCode] ?? null;

  return { rowKey, columnCode, value, version: row.rowVersion, shown: held === undefined ? value : valueOfEdit(held), templateVersionId: slice.templateVersionId, column: columnIndexOf(slice).get(columnCode) };
}

/**
 * An edit over an UNSAVED value of the same cell keeps what that one was based on: the re-read value was never on the screen.
 * An edit over a value in flight is already based on it (`captureOverInFlight`).
 */
export function overUnsaved(slice: TableSliceDto, edit: PendingEdit, held: PendingEdit | undefined, flying: PendingEdit | undefined): PendingEdit {
  if (edit.before === undefined || held?.before === undefined) return edit;
  const type = columnIndexOf(slice).get(edit.columnCode)?.dataType;
  if (sameColumnValue(type, edit.before, held.before)) return edit;
  if (flying !== undefined && sameColumnValue(type, edit.before, valueOfEdit(flying))) return edit;

  return { ...edit, before: held.before, baseVersion: held.baseVersion };
}

/** The captured edit on what the person saw when the editor opened; `null` - he left it as it was. */
export function onSeen(slice: TableSliceDto, typed: CapturedEdit, seen: SeenCell | undefined): CapturedEdit | null {
  if (seen === undefined || seen.rowKey !== typed.pending.rowKey || seen.columnCode !== typed.pending.columnCode) return typed;
  const pending = { ...typed.pending, shownVersion: seen.templateVersionId };
  const captured = { ...typed, pending };
  const column = columnIndexOf(slice).get(pending.columnCode);
  const same = (value: unknown): boolean => sameColumnValue(column?.dataType, pending.before, value);
  if (same(seen.value) || same(seen.shown)) return captured;
  // A number computed by the system moved by itself: a manual value replaces the formula, not that number (the server's rule too).
  if ((column?.dataType === 'Formula' || column?.dataType === 'Calculated') && manualCellOf(slice, pending.rowKey, pending.columnCode) === null) return captured;
  if (sameColumnValue(column?.dataType, pending.value, seen.shown)) return null;

  return { ...captured, pending: { ...pending, before: seen.value, baseVersion: seen.version }, step: { ...captured.step, before: seen.shown } };
}
