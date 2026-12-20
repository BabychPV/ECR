import type { TableSliceDto } from '@/api/types';
import { captureEdit, revertsToSaved, type CapturedEdit, type EditSignal } from './edits';
import { rowIndexOf } from './rowIndex';

/**
 * The range form of `afteredit` - dragging with the fill handle.
 *
 * ⛔ RevoGrid sends `afteredit` in TWO forms. The single one (`onCellEdit`) carries
 * `{ prop, model, val, … }`. The range one (`onRangeEdit`, `revo-grid.entry.js`)
 * carries `{ data, models, type }`: `data` is `{ [row index]: { [prop]: value } }`
 * (`ColumnService.getRangeData`, the value is the raw value of the
 * source row's model), `models` is `{ [row index]: row model }`
 * (`collectModelsOfRange`), and there is NEITHER `prop` nor `val`. The handler knew only the
 * first - the dragged values were drawn in the grid and reached neither the store nor
 * PATCH.
 */
export interface RangeEditDetail {
  data: Record<string, Record<string, unknown> | undefined>;
  models: Record<string, unknown>;
}

export function isRangeEdit(detail: unknown): detail is RangeEditDetail {
  if (typeof detail !== 'object' || detail === null) return false;

  const candidate = detail as { prop?: unknown; data?: unknown; models?: unknown };

  return (
    candidate.prop === undefined &&
    typeof candidate.data === 'object' &&
    candidate.data !== null &&
    typeof candidate.models === 'object' &&
    candidate.models !== null
  );
}

/** The range parsing result: what to save and what returned to the saved value. */
interface CapturedRange {
  captured: CapturedEdit[];
  /** Cells whose new value equals the saved one (`V-01`, edit cancellation). */
  reverted: EditSignal[];
}

/**
 * Breaks the range into per-cell edits with the same `captureEdit` as manual
 * input: type coercion, permission (`decide`), read-only and "nothing changed"
 * - one set of rules for all edit sources.
 *
 * ⚠ The value is the raw model value (for `Int` - a number, for `Decimal` - a string),
 * so it goes through `String(...)`, like `val` of the single form; `null` becomes `''` and
 * `coerce` returns it to `null`.
 */
export function captureRange(
  slice: TableSliceDto,
  detail: RangeEditDetail,
  rowKeyOf: (model: unknown) => string,
): CapturedRange {
  const rows = rowIndexOf(slice);
  const captured: CapturedEdit[] = [];
  const reverted: EditSignal[] = [];

  for (const [index, cells] of Object.entries(detail.data)) {
    if (cells === undefined) continue;

    const rowKey = rowKeyOf(detail.models[index]);

    for (const [columnCode, value] of Object.entries(cells)) {
      const signal: EditSignal = { rowKey, columnCode, raw: value == null ? '' : String(value) };
      const edit = captureEdit(slice, signal, rows);

      if (edit !== null) captured.push(edit);
      else if (revertsToSaved(slice, signal, rows)) reverted.push(signal);
    }
  }

  return { captured, reverted };
}
