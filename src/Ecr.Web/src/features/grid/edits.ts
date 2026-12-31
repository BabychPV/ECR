import type { RowDto, TableSliceDto } from '@/api/types';
import { isTextColumnType, sameColumnValue } from './cellValue';
import { parseNumber } from './numberReading';
import { decide } from './permissions';
import { columnIndexOf, rowIndexOf } from './rowIndex';
import { decimalTextOf } from './rounding';
import { effectiveDefault } from './rowDefaults';
import type { CellEdit } from './undo';
import type { PendingEdit } from './useCellPatch';

/**
 * Capturing an edit made in the grid.
 *
 * ⚠ Deliberately extracted from the component. This is where it is decided whether the
 * entered value reaches the save — and this is where the defect lived in which the grid
 * showed the entered value and **did not save it**: the table looked filled in
 * until it was reopened. Verifying this on a mounted web component
 * is expensive; on a pure function it is one call.
 */

/** What the grid returns after a cell edit. */
export interface EditSignal {
  /** Column code; in RevoGrid this is `prop`. */
  columnCode: string;
  /** Row key from the model. */
  rowKey: string;
  /** Entered value before type coercion. */
  raw: string;
  /**
   * AN-39/L8-15: the person entered NOTHING (a click past the editor with the default shown).
   * Only then a value equal to the empty cell's `defaultValue` is not written; explicit input -
   * is written even if equal to the default (`0` with default `0`).
   */
  untouched?: boolean;
}

/** Captured edit together with the history step. */
export interface CapturedEdit {
  pending: PendingEdit;
  step: CellEdit;
  columnHeader: string;
}

/**
 * Brings the edit to a saveable form or rejects it.
 *
 * ⛔ Returns <c>null</c> if the cell cannot be edited. The permission
 * is checked here ONCE MORE, even though the editor of a forbidden cell is not
 * opened: fill-handle and programmatic edits take a different path, and
 * through them a value the server would reject could get into the grid.
 */
export function captureEdit(
  slice: TableSliceDto,
  signal: EditSignal,

  // ⚠ `CL-03`: a map instead of two linear lookups (row and column). Both
  // calls are memoized by the slice arrays themselves (`rowIndex.ts`), so a
  // caller that passes nothing does not pay for building.
  rows: ReadonlyMap<string, RowDto> = rowIndexOf(slice),
): CapturedEdit | null {
  if (signal.columnCode.length === 0 || signal.rowKey.length === 0) return null;

  const column = columnIndexOf(slice).get(signal.columnCode);
  if (column === undefined) return null;

  if (!decide(slice, signal.rowKey, column).editable) return null;

  const row = rows.get(signal.rowKey);
  if (row === undefined) return null;

  const after = coerce(signal.raw, column.dataType);
  const before = row.cells[signal.columnCode] ?? null;

  // ⛔ An edit that CHANGES NOTHING is not an edit — and after `decimal` moved
  // to a string this stopped being a trifle. The server returns the value at the column
  // scale (`"5.0000000000"`), the operator sees `5` and types `5`; RevoGrid
  // reports `afteredit` on every exit from the editor, regardless of whether the
  // text changed. Without this check the cell would get a mark
  // of an unsaved edit merely from being entered, and the counter "cells
  // changed: N" would show work that never happened.
  //
  // ⛔ The VALUE is compared (`sameCellValue`), not the text: `'5'` and
  // `'5.0000000000'` are the same `decimal`, while a text comparison would call them
  // different and leave the cell dirty forever.
  //
  // ⛔ `G1-06`: equality is by column type (`sameColumnValue`): in a text column
  // `0012` and `12` are different codes, not the same number.
  if (sameColumnValue(column.dataType, after, before)) return null;

  // AN-39/L8-15 (Q10=A / D-283): the empty cell's `defaultValue` is only DISPLAYED. A click past
  // the editor without input returns exactly it in `afteredit` - this is not input. Explicit input
  // (`untouched` not set) is written even if equal to the default.
  // ✎ B175: the displayed default is the row's, if there is one (`effectiveDefault`), otherwise the column's.
  if (signal.untouched === true && echoesDefault(column.dataType, effectiveDefault(row, column), before, after)) {
    return null;
  }

  return {
    pending: {
      rowKey: signal.rowKey,
      columnCode: signal.columnCode,
      value: after,
      isEmpty: false,
      baseVersion: row.rowVersion,
      shownVersion: slice.templateVersionId,
      before,
      ...(isTextColumnType(column.dataType) ? { text: true } : {}),
    },
    step: { rowKey: signal.rowKey, columnCode: signal.columnCode, before, after },
    columnHeader: column.header,
  };
}

/** Saved as "empty", and the entered value equals the displayed default (row's or column's - it is only displayed). */
function echoesDefault(dataType: string, shownDefault: unknown, before: unknown, after: unknown): boolean {
  if (before !== null || shownDefault === null || shownDefault === undefined) return false;

  const fallback = coerce(String(shownDefault), dataType);

  return sameColumnValue(dataType, after, fallback);
}

/**
 * Whether the input RETURNS the cell to its saved value (`V-01`).
 *
 * ⛔ `captureEdit` ignores such input — correctly, when there is no unsaved edit.
 * But when there is one (including a rejected one, `abc`), "typing the old number back" is
 * the fix itself, and without this check it did nothing: the rejected edit
 * stayed in the store with its marker and "Retry save" forever.
 */
export function revertsToSaved(
  slice: TableSliceDto,
  signal: EditSignal,
  rows: ReadonlyMap<string, RowDto> = rowIndexOf(slice),
): boolean {
  if (signal.columnCode.length === 0 || signal.rowKey.length === 0) return false;

  const column = columnIndexOf(slice).get(signal.columnCode);
  if (column === undefined || !decide(slice, signal.rowKey, column).editable) return false;

  const row = rows.get(signal.rowKey);
  if (row === undefined) return false;

  const after = coerce(signal.raw, column.dataType);
  const before = row.cells[signal.columnCode] ?? null;

  return sameColumnValue(column.dataType, after, before);
}

/**
 * Return to the saved value while a DIFFERENT value of the same cell
 * is in flight to the server (`G1-02`).
 *
 * ⛔ `captureEdit` compares the input with the CACHE, and until the response the cache still holds
 * the saved value: "10 → 20 (sent) → 10" looked like "no change", `V-01`
 * removed the edit from the store, and the response put 20 in the cache — the server kept
 * the value the person had just explicitly corrected. Here such input becomes a regular
 * edit on top of the one in flight: `before` is the in-flight value (it will be in the
 * cache when the edit goes out; `splitByInFlight` defers it until the response), the version is
 * the current one, which `withKnownVersions` substitutes anyway.
 *
 * @returns `null` if nothing is in flight, the input does NOT return the saved value or
 * equals what is in flight — then the regular `V-01` rule applies.
 */
export function captureOverInFlight(
  slice: TableSliceDto,
  signal: EditSignal,
  flying: PendingEdit | undefined,
  rows: ReadonlyMap<string, RowDto> = rowIndexOf(slice),
): CapturedEdit | null {
  if (flying === undefined || signal.untouched === true) return null;
  if (!revertsToSaved(slice, signal, rows)) return null;

  const column = columnIndexOf(slice).get(signal.columnCode);
  const row = rows.get(signal.rowKey);
  if (column === undefined || row === undefined) return null;

  const after = coerce(signal.raw, column.dataType);
  const inFlight = flying.isEmpty ? null : flying.value;
  if (sameColumnValue(column.dataType, after, inFlight)) return null;

  return {
    pending: {
      rowKey: signal.rowKey,
      columnCode: signal.columnCode,
      value: after,
      isEmpty: false,
      baseVersion: row.rowVersion,
      shownVersion: slice.templateVersionId,
      before: inFlight,
      ...(isTextColumnType(column.dataType) ? { text: true } : {}),
    },
    step: { rowKey: signal.rowKey, columnCode: signal.columnCode, before: inFlight, after },
    columnHeader: column.header,
  };
}

/**
 * History step with "was" = what the person SAW (`X2-01`).
 *
 * ⛔ `captureEdit` takes `before` from the slice CACHE, but above the cache there may be
 * an unsaved (or not yet server-confirmed) edit of the same cell:
 * "10 → 20 → 25" before the response produced the step `{10→25}`. Undo then wrote 10, which
 * was never on screen, and the next Undo (`{10→20}`) saw 10 instead of 20 and falsely
 * said "changed after the step" (`grid.undoChangedSince`). The same rule that
 * `G1-05` already applied to paste: unsaved on top of the cache.
 *
 * Returns `null` if the step changes nothing on screen (the same
 * unsaved value was entered again) — such a step would only eat history depth.
 */
export function asShownStep(
  slice: TableSliceDto,
  step: CellEdit,
  held: PendingEdit | undefined,
): CellEdit | null {
  if (held === undefined) return step;

  const before = held.isEmpty ? null : held.value;
  const dataType = columnIndexOf(slice).get(step.columnCode)?.dataType;
  if (sameColumnValue(dataType, before, step.after)) return null;

  return { ...step, before };
}

/**
 * History step for returning a cell to its saved value (`V-01`, `X2-01`).
 *
 * ⛔ Until then `V-01` only removed the unsaved edit and wrote NO step: "10 → 20 → 10"
 * left `{10→20}` in history, and Ctrl+Z saw 10 on screen instead of the expected 20
 * — a false "changed after the step". Now the return is a regular step
 * `{shown → saved}`, and Undo restores what the person saw before it.
 */
export function revertStep(
  slice: TableSliceDto,
  signal: EditSignal,
  held: PendingEdit | undefined,
): CellEdit | null {
  if (held === undefined) return null;

  const after = valueOf(slice, signal.rowKey, signal.columnCode);

  return asShownStep(slice, { rowKey: signal.rowKey, columnCode: signal.columnCode, before: after, after }, held);
}
// `withKnownVersions` lives in `knownVersions.ts`: the document page autosave needs only it, not
// the grid edits module with buffer, rounding and permissions (`D-132`). Re-export — for the grid and tests.
export { withKnownVersions } from './knownVersions';

/**
 * Current cell value; `null` — never filled in.
 *
 * ⛔ `CL-03`, the most expensive of the three places: the undo snapshot for paste calls this
 * function for EACH of the 30,000 buffer cells, and each call was
 * `slice.rows.find(...)` over 500 rows — up to 15 million comparisons in a synchronous
 * `onPaste`, i.e. a tab that does not respond until the paste finishes.
 */
export function valueOf(
  slice: TableSliceDto,
  rowKey: string,
  columnCode: string,
  rows: ReadonlyMap<string, RowDto> = rowIndexOf(slice),
): unknown {
  return rows.get(rowKey)?.cells[columnCode] ?? null;
}

/**
 * Brings text to the column type.
 *
 * ⚠ A number read as text would fail server validation only after
 * sending — i.e. the user would see an error where they did not cause it.
 *
 * ⛔ An unrecognized number stays **text** rather than becoming zero: the server
 * replies `ECR-CELL-0422` with the column name, and that is more honest than a silent
 * zero that reads as a measurement in a report.
 */
export function coerce(raw: string, dataType: string | undefined): unknown {
  /*
   * ⛔ `Decimal` is passed as a STRING, `Int` as a number, and they are split exactly because
   * since `e470777a` they are different wire contracts: `decimal` is serialized
   * as a string both ways, `int` stays a JSON number.
   *
   * ⛔ Why a string rather than `parseNumber(raw)`, which stood here. Measured in this
   * repository: `String(Number('1234.1234567890123456'))` gives
   * `'1234.1234567890124'` — three of twenty digits vanish BEFORE sending and
   * vanish silently. `PatchCell.value` is typed `unknown`, so the string goes as
   * is, and the send boundary stops being a point of precision loss.
   *
   * ⚠ `parseNumber` remains a GATE, not a converter: its grammar
   * (comma as decimal separator, digit-group spaces, rejection of
   * `Infinity`) is already mirrored by `roundToScale`, and they must not diverge —
   * a value one considers a number and the other does not would go to the server
   * unrounded and get `ECR-CELL-0422` on the main input path.
   *
   * ⚠ Input is expanded by `decimalTextOf` (`rounding.ts`), not `normalizeDecimal`
   * (`shared/format/decimal.ts`): the latter describes the WIRE and deliberately knows no comma,
   * no digit-group spaces and no exponent, while the Excel clipboard has them daily.
   * The canon in both is the same — that is an assertion in a test, not an agreement.
   */
  // ✎ D-461: a manual value instead of a formula in a `Formula` column — a number, like a formula result.
  if (dataType === 'Decimal' || dataType === 'Formula' || dataType === 'Calculated') {
    if (parseNumber(raw) === null) return raw.trim().length === 0 ? null : raw;

    return decimalTextOf(raw) ?? raw;
  }

  if (dataType === 'Int') {
    return parseNumber(raw) ?? (raw.trim().length === 0 ? null : raw);
  }

  if (dataType === 'Bool') {
    const normalized = raw.trim().toLowerCase();

    // ⚠ Empty does not become `false`: "not filled in" and "no" are different states.
    if (normalized.length === 0) return null;

    if (BoolTrue.has(normalized)) return true;
    if (BoolFalse.has(normalized)) return false;

    // ⛔ `V-07`: this used to be `normalized === 'true' || …`, i.e. ANY
    // unrecognized text became `false`: `maybe` silently overwrote `True`
    // (`aud.CellChange` id 75). Now the same rule as for the number above:
    // unrecognized goes as TEXT, the server replies `ECR-CELL-0422` with the column
    // name, and the cell stays marked with the reason (`V-01`).
    return raw;
  }

  // ⛔ registry-lookup directive, PR A4: a `Lookup` cell holds
  // `ValueRegistryEntryId` (`CellValueReader.Read`, backend) — a NUMBER, not the display
  // text. `LookupCellEditor` always sends here either an empty string (selection cleared)
  // or the string form of the `entry.Id` chosen from the list — the same
  // path as `Int`/`Decimal` above: an unrecognized value stays
  // text, and the server replies `ECR-CELL-0422` rather than a silent zero.
  // ⛔ `R-02`: an empty date field means "not filled in", not an empty string. The date
  // field returns `''` when the date was cleared or never chosen; the server
  // rejected such a string (`422`), and leaving the editor without a choice became an "edit".
  if (dataType === 'Date') {
    return raw.trim().length === 0 ? null : raw;
  }

  // ⛔ `R-01`: `Unit` holds `ValueUnitId` — the same numeric identifier
  // as `Lookup`; the unit editor sends the identifier string.
  if (dataType === 'Lookup' || dataType === 'Unit') {
    const trimmed = raw.trim();
    if (trimmed.length === 0) return null;

    const parsed = Number(trimmed);
    return Number.isFinite(parsed) ? parsed : raw;
  }

  return raw;
}

/**
 * Boolean value labels treated as a "yes"/"no" answer (`V-07`).
 *
 * ⚠ A closed list, not "everything that is not yes is no": the product languages (en/uk/ru/kk),
 * `1`/`0` from Excel and `true`/`false`, which Ctrl+C of this same grid yields (`cellText`).
 * Anything else is not an answer but an input error, and the person resolves it.
 */
const BoolTrue: ReadonlySet<string> = new Set(['true', '1', 'yes', 'y', 'так', 'да', 'иә']);
const BoolFalse: ReadonlySet<string> = new Set(['false', '0', 'no', 'n', 'ні', 'нет', 'жоқ']);
