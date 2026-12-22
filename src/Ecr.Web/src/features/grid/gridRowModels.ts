import type { TableSliceDto } from '@/api/types';
import { editorValueOf } from './cellValue';
import { effectiveDefault } from './rowDefaults';
import { isPlaceholderRow } from './paging/pagedRows';

/** Row in the grid model: values by column codes plus a service key. */
export type GridRow = Record<string, unknown> & { __rowKey: string };

type SliceRow = TableSliceDto['rows'][number];

/**
 * Name of the model property under which the row LABEL lives.
 *
 * ⛔ The double underscore is the same convention as in `__rowKey`: a service
 * field must not collide with a table column code. A column code is
 * Latin letters, digits and underscores (`EcrCode`), so a collision is formally
 * possible; the prefix makes it practically impossible and at the same time reads as
 * "this is not data".
 *
 * ⚠ This column is NOT part of `slice.columns`, so clipboard paste
 * (`planPaste` receives exactly `slice.columns.map(c => c.code)`), saving
 * (`PATCH` sends column codes) and cell states do not see it at all. This is not
 * an accident but the reason the label is a separate column rather than a
 * pseudo-column in the slice itself.
 */
export const RowLabelProp = '__rowLabel';

/**
 * Row label as the operator sees it.
 *
 * ⚠ The fallback is `rowKey`, and this is not invented: the template version
 * page does the same (`TemplateVersionPage`, `row.label ?? row.rowKey`). An empty
 * label in a fixed-row form is worse than a technical key: the key
 * at least gives the eye something to catch on and something to name in a support letter.
 */
export function rowLabelOf(row: SliceRow): string {
  return row.label ?? row.rowKey;
}

/**
 * Model of ONE grid row; empty cells are taken from the column's `defaultValue` (FR-3.8).
 *
 * @param overrides Values on top of the slice (confirmed, unsaved, rejected - the grid's `shownOverrides`) - for
 * this row only, by column code.
 */
function rowModel(row: SliceRow, columns: TableSliceDto['columns'], overrides: ReadonlyMap<string, unknown> | undefined): GridRow {
  const model: GridRow = { __rowKey: row.rowKey };

  // Paging: a row not loaded yet shows nothing - not even the column defaults (they belong to a real row).
  if (isPlaceholderRow(row)) {
    model[RowLabelProp] = '';
    for (const column of columns) model[column.code] = '';
    return model;
  }

  // ⚠ The label is ALWAYS put into the model, while a column for it appears only
  // where there is something to show (`hasRowLabels`). A conditional field would make the row
  // shape inconsistent, and `RevoGrid` reads values by property name -
  // a missing field and an empty label would look the same.
  model[RowLabelProp] = rowLabelOf(row);

  for (const column of columns) {
    // ⛔ `U-24`: the row model is what RevoGrid puts into the EDITOR field
    // (double click, F2, start of typing). So the decimal here is already without
    // the storage's trailing zeros (`editorValueOf`, `cellValue.ts`).
    model[column.code] = editorValueOf(
      overrides?.has(column.code)
        ? overrides.get(column.code)
        : (row.cells[column.code] ?? effectiveDefault(row, column) ?? ''),
      column,
    );
  }

  return model;
}

/** Overrides laid out by row: `rowKey` → (`columnCode` → value). */
function overridesByRow(slice: TableSliceDto, overrides: ReadonlyMap<string, unknown> | undefined): Map<string, Map<string, unknown>> {
  const byRow = new Map<string, Map<string, unknown>>();
  if (overrides === undefined || overrides.size === 0) return byRow;

  // ⚠ The override key is `cellKey(rowKey, columnCode)` = `rowKey:columnCode`. A column code is `EcrCode` (Latin,
  // digits, underscore), it never contains a colon, so the LAST colon splits the key unambiguously, even if
  // the row key contains a colon. An override of a column not in the slice does not concern the model - as before.
  const codes = new Set(slice.columns.map((column) => column.code));
  for (const [key, value] of overrides) {
    const at = key.lastIndexOf(':');
    if (at < 0) continue;
    const code = key.slice(at + 1);
    if (!codes.has(code)) continue;
    const rowKey = key.slice(0, at);
    const own = byRow.get(rowKey) ?? new Map<string, unknown>();
    own.set(code, value);
    byRow.set(rowKey, own);
  }

  return byRow;
}

/** Grid rows without a cache - the reference for checks and the first pass (PSS-18). */
export function gridRows(slice: TableSliceDto, overrides?: ReadonlyMap<string, unknown>): GridRow[] {
  const byRow = overridesByRow(slice, overrides);

  return slice.rows.map((row) => rowModel(row, slice.columns, byRow.get(row.rowKey)));
}

interface CachedRow {
  readonly columns: TableSliceDto['columns'];
  readonly overrides: ReadonlyMap<string, unknown> | undefined;
  readonly model: GridRow;
  /** Values the model WAS built with, in `columns` order (to check whether RevoGrid wrote its own into it). */
  readonly built: readonly unknown[];
}

/** Whether the model still holds exactly the values it was built with (RevoGrid writes input straight into the model object). */
function modelIntact(hit: CachedRow): boolean {
  const { model, columns, built } = hit;
  // A plain loop: this runs for every cell of the table on every filter and edit (6,430 × 60).
  for (let i = 0; i < columns.length; i += 1) if (model[columns[i]!.code] !== built[i]) return false;

  return true;
}

function sameOverrides(a: ReadonlyMap<string, unknown> | undefined, b: ReadonlyMap<string, unknown> | undefined): boolean {
  if (a === b) return true;
  if ((a?.size ?? 0) !== (b?.size ?? 0)) return false;
  if (a === undefined || b === undefined) return true;
  for (const [code, value] of a) {
    if (!b.has(code) || !Object.is(b.get(code), value)) return false;
  }
  return true;
}

/**
 * Grid rows with a PER-ROW model cache (PSS-18).
 *
 * ⛔ Until now `gridRows` rebuilt ALL table cells on every change of unsaved edits (the grid's `shownOverrides`
 * changes on every keystroke): 500×60 = 30,000 `editorValueOf` calls and 500 new objects per edit
 * (measured: ~21 ms per edit without throttling → ~0.4 ms). Now a row model is rebuilt only when the slice row itself
 * changed (object - `applyPatchToSlice` keeps untouched rows the same), the column set, or the overrides of THIS
 * row.
 *
 * ⛔ RevoGrid writes input straight into the row model object (`source[i][prop] = val`). So the cache holds ONLY the model
 * built for the row's CURRENT overrides (compared on every call): accepted input changes the
 * row's overrides (an edit in the store) - the model is rebuilt; a return to the saved value (Undo, "Discard") changes
 * the overrides again - and again a new model, not the one RevoGrid once wrote input into. Input that did not
 * change the overrides (the same value) leaves the same value in the model - as before, when memory was rebuilt only on a change of
 * `data`/`shownOverrides`.
 *
 * ⛔ But input that did NOT change the overrides but did change the text in the model (`5,0` instead of `5`) or that was not accepted
 * (the cell was locked between opening the editor and confirming) would leave an unsaved value in the row. So
 * a cache hit additionally checks that the model still holds the values it was built with (`built`, ~30k `===`
 * for 500×60) - otherwise the row is rebuilt.
 *
 * ⚠ The cache lives in a closure (one per grid, `useRef` in `DocumentGrid`) and holds rows weakly (`WeakMap`): a slice that left
 * the query cache also frees its models.
 */
export function createGridRowsCache(): (slice: TableSliceDto, overrides?: ReadonlyMap<string, unknown>) => GridRow[] {
  // ⛔ One map for all calls: a row hidden by a filter keeps its model, and clearing the filter does not build 6,430 × 60 cells again.
  // Whether a kept model may be used is still decided below for every row (columns, overrides, untouched by RevoGrid).
  const cache = new WeakMap<SliceRow, CachedRow>();

  return (slice, overrides) => {
    const byRow = overridesByRow(slice, overrides);

    return slice.rows.map((row) => {
      const own = byRow.get(row.rowKey);
      const hit = cache.get(row);
      if (hit !== undefined && hit.columns === slice.columns && sameOverrides(hit.overrides, own) && modelIntact(hit)) return hit.model;

      const model = rowModel(row, slice.columns, own);
      cache.set(row, { columns: slice.columns, overrides: own, model, built: slice.columns.map((column) => model[column.code]) });

      return model;
    });
  };
}