import type { TableSliceDto } from '@/api/types';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { formatDateTime } from '@/shared/format/datetime';

/**
 * ✎ D-461: "manual value instead of a formula" on the grid.
 *
 * ⚠ The client does NOT decide access (`permissions.ts` comment): what is allowed is told by the server — `slice.formulaOverride`
 * (`canOverride`, `overridableColumns`, `overridableCells`, `manualCells`) and `cellPermissions` (a refusal for another reason
 * stands there and is checked FIRST). Here we only read these facts and apply the request-shape rules:
 * <list>
 * — a new value in a formula cell that CURRENTLY allows manual — only with a reason (`overrideReason`);
 * — deletion in a manual cell — returning the formula (no reason needed);
 * — deletion in a formula cell with no manual value — nothing (the server does nothing too, while the grid would show emptiness);
 * — a manual cell whose formula NO LONGER allows manual — only returning the formula (the server rejects a new value with 403).
 * </list>
 */

export type FormulaManualCell = components['schemas']['FormulaManualCellDto'];
type FormulaOverrideSlice = components['schemas']['FormulaOverrideSliceDto'];

/** The reason limit is the same as on the server (`CellFormulaOverride.MaxReasonLength`). */
export const OverrideReasonMaxLength = 1000;

interface Index {
  readonly columns: ReadonlySet<string>;
  readonly cells: ReadonlySet<string>;
}

// ⚠ `CL-03`: grid callbacks ask for EVERY visible cell — the sets are built once per slice object.
const indexes = new WeakMap<FormulaOverrideSlice, Index>();

function indexOf(info: FormulaOverrideSlice): Index {
  let index = indexes.get(info);
  if (index === undefined) {
    index = { columns: new Set(info.overridableColumns), cells: new Set(info.overridableCells) };
    indexes.set(info, index);
  }

  return index;
}

function keyOf(rowKey: string, columnCode: string): string {
  return `${rowKey}:${columnCode}`;
}

/** The cell's manual value (reason, who, when) or `null`. Visible even without the right. */
export function manualCellOf(slice: Pick<TableSliceDto, 'formulaOverride'>, rowKey: string, columnCode: string): FormulaManualCell | null {
  return slice.formulaOverride?.manualCells[keyOf(rowKey, columnCode)] ?? null;
}

/** The cell's formula CURRENTLY allows a manual value (flag on) — regardless of the person's right. */
export function allowsManual(slice: Pick<TableSliceDto, 'formulaOverride'>, rowKey: string, columnCode: string): boolean {
  const info = slice.formulaOverride;
  if (info === null || info === undefined) return false;

  const index = indexOf(info);

  return index.columns.has(columnCode) || index.cells.has(keyOf(rowKey, columnCode));
}

/**
 * The person can write to this formula cell as a "manual value" (set or return the formula):
 * the right is there, and the formula allows it or the cell is already manual. Other refusal reasons (`cellPermissions`) — separately, earlier.
 */
export function overridesFormula(slice: Pick<TableSliceDto, 'formulaOverride'>, rowKey: string, columnCode: string): boolean {
  if (slice.formulaOverride?.canOverride !== true) return false;

  return allowsManual(slice, rowKey, columnCode) || manualCellOf(slice, rowKey, columnCode) !== null;
}

/** What to do with an edit of a formula cell. */
export type OverrideIntent =
  /** Not a formula cell with a manual value — an ordinary edit. */
  | 'none'
  /** New manual value: a reason is needed. */
  | 'reason'
  /** Return the formula (deletion in a manual cell). */
  | 'restore'
  /** Deletion in a cell that the formula computes anyway — nothing. */
  | 'noop'
  /** A manual cell whose formula no longer allows manual — only returning the formula. */
  | 'restoreOnly';

/** Whether the value means "erase" (empty). */
export function isEmptyValue(value: unknown): boolean {
  return value === null || value === undefined || (typeof value === 'string' && value.trim().length === 0);
}

/** Intent of a cell edit (`value` — the already coerced value, `null` — erase). */
export function overrideIntentOf(
  slice: Pick<TableSliceDto, 'formulaOverride'>,
  rowKey: string,
  columnCode: string,
  value: unknown,
): OverrideIntent {
  if (!overridesFormula(slice, rowKey, columnCode)) return 'none';

  const manual = manualCellOf(slice, rowKey, columnCode) !== null;
  if (isEmptyValue(value)) return manual ? 'restore' : 'noop';

  return allowsManual(slice, rowKey, columnCode) ? 'reason' : 'restoreOnly';
}

/**
 * The reason from the dialog field in the form that will go to the server — or `null` if the server rejects it
 * (`ValidReason`: trimmed, non-empty, ≤ 1000, no control characters except line break).
 */
export function normalizeOverrideReason(raw: string): string | null {
  const reason = raw.replace(/\r\n/g, '\n').trim();
  if (reason.length === 0 || reason.length > OverrideReasonMaxLength) return null;

  for (const char of reason) {
    const code = char.codePointAt(0) ?? 0;
    const control = code < 0x20 || (code >= 0x7f && code <= 0x9f);
    if (control && char !== '\n') return null;
  }

  return reason;
}

/** Manual cell hint: "Manual value · reason · who, when". */
export function manualCellHint(cell: FormulaManualCell): string {
  return t('grid.formulaOverride.hint', {
    reason: cell.reason,
    author: cell.setBy ?? t('grid.formulaOverride.unknownAuthor'),
    when: formatDateTime(cell.setAt),
  });
}

/** Edit batch (paste, drag), split by `overrideIntentOf`. */
export interface OverrideSplit<T> {
  /** What to send (ordinary edits, formula returns, new manual values). */
  readonly kept: T[];
  /** Cells of new manual values — ONE reason per batch is needed. */
  readonly reasonCells: T[];
  /** Dropped: deletion in a cell that the formula computes anyway (changes nothing). */
  readonly noop: T[];
  /** Dropped: a new value in a manual cell whose formula no longer allows manual. */
  readonly restoreOnly: T[];
}

/** Splits an edit batch by intent (`overrideIntentOf`); with no formulas in the table — everything goes to `kept`. */
export function splitOverrideEdits<T extends { rowKey: string; columnCode: string; value: unknown; isEmpty?: boolean }>(
  slice: Pick<TableSliceDto, 'formulaOverride'>,
  edits: readonly T[],
): OverrideSplit<T> {
  if (slice.formulaOverride?.canOverride !== true) return { kept: [...edits], reasonCells: [], noop: [], restoreOnly: [] };

  const kept: T[] = [];
  const reasonCells: T[] = [];
  const noop: T[] = [];
  const restoreOnly: T[] = [];

  for (const edit of edits) {
    const intent = overrideIntentOf(slice, edit.rowKey, edit.columnCode, edit.isEmpty === true ? null : edit.value);
    if (intent === 'noop') noop.push(edit);
    else if (intent === 'restoreOnly') restoreOnly.push(edit);
    else {
      kept.push(edit);
      if (intent === 'reason') reasonCells.push(edit);
    }
  }

  return { kept, reasonCells, noop, restoreOnly };
}

/**
 * Manual cells of the selection that the person can return to the formula (the "Return formula" button).
 * Range indexes are grid ones (`labelOffset` — the row-label column), as in `colourableCells`.
 */
export function restorableCellsIn(
  slice: Pick<TableSliceDto, 'formulaOverride' | 'rows' | 'columns'>,
  range: { fromRow: number; toRow: number; fromColumn: number; toColumn: number } | null,
  labelOffset: number,
): { rowKey: string; columnCode: string }[] {
  const info = slice.formulaOverride;
  if (range === null || info === null || info === undefined || !info.canOverride) return [];
  if (Object.keys(info.manualCells).length === 0) return [];

  const cells: { rowKey: string; columnCode: string }[] = [];
  const toRow = Math.min(slice.rows.length - 1, range.toRow);
  const fromColumn = Math.max(0, range.fromColumn - labelOffset);
  const toColumn = Math.min(slice.columns.length - 1, range.toColumn - labelOffset);

  for (let r = Math.max(0, range.fromRow); r <= toRow; r++) {
    const row = slice.rows[r];
    if (row === undefined) continue;

    for (let c = fromColumn; c <= toColumn; c++) {
      const column = slice.columns[c];
      if (column !== undefined && info.manualCells[keyOf(row.rowKey, column.code)] !== undefined) {
        cells.push({ rowKey: row.rowKey, columnCode: column.code });
      }
    }
  }

  return cells;
}

/** What `annotateOverrideHistory` needs beyond the slice (the store of edits and reasons). */
export interface OverrideHistoryLookups {
  /** Unsaved edit of the cell (what the person currently sees), or `undefined`. */
  readonly held: (cell: { rowKey: string; columnCode: string }) => { value: unknown; isEmpty: boolean } | undefined;
  /** The cell's current reason (`overrideReasons.ts`). */
  readonly reason: (cell: { rowKey: string; columnCode: string }) => string | undefined;
  /** The reason before the last mark (`previousOverrideReasonOf`). */
  readonly previousReason: (cell: { rowKey: string; columnCode: string }) => string | undefined;
}

/**
 * ✎ D-461: marks history steps with the "manual value / formula" state before and after (`CellEdit.manualBefore/After`) —
 * only for formula cells that the person can replace. Called at the moment a step is recorded: the reason of the new manual
 * value is ALREADY marked (the dialog sets it before capturing the edit), so for a cell with a new value "before" is the
 * reason BEFORE this mark.
 *
 * @param revert a "return to saved" step (the edit was dropped): the "after" state is the one in the slice.
 */
export function annotateOverrideHistory<T extends { rowKey: string; columnCode: string; after: unknown }>(
  slice: Pick<TableSliceDto, 'formulaOverride'>,
  edits: readonly T[],
  lookups: OverrideHistoryLookups,
  revert = false,
): (T & { manualBefore?: { readonly reason: string } | null; manualAfter?: { readonly reason: string } | null })[] {
  if (slice.formulaOverride?.canOverride !== true) return [...edits];

  return edits.map((edit) => {
    if (!overridesFormula(slice, edit.rowKey, edit.columnCode)) return edit;

    const saved = manualCellOf(slice, edit.rowKey, edit.columnCode);
    const savedState = saved === null ? null : { reason: saved.reason };
    const markedNow = !revert && !isEmptyValue(edit.after) && allowsManual(slice, edit.rowKey, edit.columnCode);

    const held = lookups.held(edit);
    const manualBefore =
      held === undefined
        ? savedState
        : held.isEmpty || isEmptyValue(held.value)
          ? null
          : { reason: (markedNow ? lookups.previousReason(edit) : lookups.reason(edit)) ?? saved?.reason ?? '' };

    const manualAfter = revert
      ? savedState
      : isEmptyValue(edit.after)
        ? null
        : { reason: lookups.reason(edit) ?? saved?.reason ?? '' };

    return { ...edit, manualBefore, manualAfter };
  });
}

/**
 * ✎ D-461: what to write when applying a history step (Undo/Redo): "after" state `null` — return the formula (value
 * `null`, no reason); `{ reason }` — a manual value with this reason; no state — the step's ordinary value.
 */
export function historyWriteOf(edit: {
  after: unknown;
  manualAfter?: { readonly reason: string } | null;
}): { value: unknown; reason: string | null } {
  if (edit.manualAfter === null) return { value: null, reason: null };
  if (edit.manualAfter === undefined) return { value: edit.after, reason: null };

  return { value: edit.after, reason: edit.manualAfter.reason };
}

/** ✎ D-461: manual cells of the slice in grid order (rows × columns) and the rows containing them. */
export interface ManualIndex {
  readonly rowKeys: ReadonlySet<string>;
  readonly cells: readonly { readonly rowKey: string; readonly columnCode: string }[];
}

const EmptyManualIndex: ManualIndex = { rowKeys: new Set(), cells: [] };

/**
 * Index of manual cells for the "Only rows with manual values" filter and the "previous/next" jump.
 *
 * ⚠ Computed from `formulaOverride.manualCells` (the server returns only visible columns) once per slice — the caller
 * memoizes by `formulaOverride`/`rows`/`columns`; slice rows are not scanned, except for one order map.
 */
export function manualIndexOf(
  slice: Pick<TableSliceDto, 'formulaOverride' | 'rows' | 'columns'> | undefined,
): ManualIndex {
  const manual = slice?.formulaOverride?.manualCells;
  if (slice === undefined || manual === undefined) return EmptyManualIndex;

  const keys = Object.keys(manual);
  if (keys.length === 0) return EmptyManualIndex;

  const rowOrder = new Map(slice.rows.map((row, index) => [row.rowKey, index]));
  const columnOrder = new Map(slice.columns.map((column, index) => [column.code, index]));
  const cells: { rowKey: string; columnCode: string; r: number; c: number }[] = [];

  for (const key of keys) {
    const separator = key.indexOf(':');
    if (separator < 0) continue;
    const rowKey = key.slice(0, separator);
    const columnCode = key.slice(separator + 1);
    const r = rowOrder.get(rowKey);
    const c = columnOrder.get(columnCode);
    if (r !== undefined && c !== undefined) cells.push({ rowKey, columnCode, r, c });
  }

  cells.sort((a, b) => a.r - b.r || a.c - b.c);

  return {
    rowKeys: new Set(cells.map((cell) => cell.rowKey)),
    cells: cells.map(({ rowKey, columnCode }) => ({ rowKey, columnCode })),
  };
}
