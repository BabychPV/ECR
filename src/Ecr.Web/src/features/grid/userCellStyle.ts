import type { CellFormatDto, CellStyleChange, CellStyleDto, TableSliceDto } from '@/api/types';
import { cellAppearanceOf } from './cellAppearance';
import { luminance } from '@/shared/theme/contrast';
import { isHexColour } from '@/shared/theme/cellPalette';
import { withCellFormat } from './conditionalAppearance';
import { cellKey } from './permissions';
import type { GridSelection } from './selection';

/**
 * User cell colour "as in Excel" (L4): fill, text colour and weight
 * that a person applies to the selection from the grid toolbar.
 *
 * Contract (CELL-STYLE L3a, `schema.d.ts`): `TableSliceDto.cellStyles` — key
 * `"{rowKey}:{columnCode}"`, value — `CellFormatDto`; write —
 * `PATCH /documents/{id}/tables/{tid}/cell-styles` with `PatchCellStylesRequest`.
 *
 * Layers: column < row < user < CONDITIONAL FORMAT < state (Audit decision
 * 12.10, as in Excel: a rule overrides a manual fill). Everything else goes by the same
 * path as the author style and CF (`cellAppearanceOf`): contrast for both themes,
 * fill only where `cellEditors.css` allows it.
 */
export type UserCellFormat = Pick<CellFormatDto, 'backgroundHex' | 'foregroundHex' | 'isBold'>;

/** One cell of the write: `undefined`/`null` — do not touch; `""` — clear; `#rrggbb` — set. */
export type CellStylePatch = Pick<CellStyleChange, 'rowKey' | 'columnCode' | 'backgroundHex' | 'foregroundHex' | 'isBold'>;

/** Colour application scope: selection or extension to row/column/table. */
export type StyleScope = 'selection' | 'row' | 'column' | 'table';

export const StyleScopes: readonly StyleScope[] = ['selection', 'row', 'column', 'table'];

/**
 * Rectangle (grid indices) for the scope. `selection` — as is; `row` — selected rows
 * at full width; `column` — selected columns at full height; `table` — everything (no selection needed).
 * `null` — the scope is empty (no selection for row/column).
 */
export function scopeRange(
  slice: Pick<TableSliceDto, 'rows' | 'columns'>,
  range: GridSelection['range'] | null,
  labelOffset: number,
  scope: StyleScope,
): GridSelection['range'] | null {
  const lastRow = slice.rows.length - 1;
  const firstColumn = labelOffset;
  const lastColumn = labelOffset + slice.columns.length - 1;

  if (scope === 'table') return { fromRow: 0, toRow: lastRow, fromColumn: firstColumn, toColumn: lastColumn };
  if (range === null) return null;
  if (scope === 'row') return { ...range, fromColumn: firstColumn, toColumn: lastColumn };
  if (scope === 'column') return { ...range, fromRow: 0, toRow: lastRow };

  return range;
}

/** Request scope without colours (rows × columns) for `PatchCellStylesRequest.scope`; `selection` — `null` (`items` are sent). */
export interface StyleArea {
  readonly rowKeys?: string[];
  readonly columnCodes?: string[];
  readonly allRows?: boolean;
  readonly allColumns?: boolean;
}

/**
 * Scope for ONE `scope` request (the server expands it itself, computes permissions and gives a partial refusal).
 * `row` — selected rows × all columns; `column` — all rows × selected columns; `table` — everything.
 */
export function areaOf(
  slice: Pick<TableSliceDto, 'rows' | 'columns'>,
  range: GridSelection['range'] | null,
  labelOffset: number,
  scope: StyleScope,
): StyleArea | null {
  if (scope === 'selection') return null;
  if (scope === 'table') return { allRows: true, allColumns: true };
  if (range === null) return null;

  const rowKeys = slice.rows.slice(Math.max(0, range.fromRow), range.toRow + 1).map((r) => r.rowKey);
  const columnCodes = slice.columns.slice(Math.max(0, range.fromColumn - labelOffset), range.toColumn - labelOffset + 1).map((c) => c.code);

  return scope === 'row' ? { rowKeys, allColumns: true } : { columnCodes, allRows: true };
}

/**
 * "Row" layer: the template row style (`RowDto.style`) on top of the column style. Row colour/alignment
 * overrides the column, weight/italic/wrap — are added.
 */
export function withRowStyle(column: CellStyleDto | null | undefined, row: CellStyleDto | null | undefined): CellStyleDto | null {
  if (row === null || row === undefined) return column ?? null;
  if (column === null || column === undefined) return row;

  return {
    ...column,
    isBold: column.isBold || row.isBold,
    isItalic: column.isItalic || row.isItalic,
    wrapText: column.wrapText || row.wrapText,
    foregroundArgb: row.foregroundArgb ?? column.foregroundArgb,
    backgroundArgb: row.backgroundArgb ?? column.backgroundArgb,
    horizontalAlign: row.horizontalAlign ?? column.horizontalAlign,
    verticalAlign: row.verticalAlign ?? column.verticalAlign,
  };
}

/** WCAG relative luminance above which the header fill is considered "light" (Audit decision: #C6D9F1 L≈0.68 — yes, #FFC000 L≈0.58 — no). */
export const LightHeaderLuminance = 0.6;

/** Light header fill: in Dark it maps to the `--ecr-sunken` token (mockup D15-01). */
export function isLightHeaderFill(fill: string): boolean {
  return isHexColour(fill) && luminance(fill) >= LightHeaderLuminance;
}

/** Header cell properties from `TableSliceDto.headerStyle` (class + variables, as for cells). */
export function headerStyleProps(style: CellStyleDto | null | undefined): { class: string; style: Record<string, string> } | null {
  const appearance = cellAppearanceOf(style);

  if (appearance === undefined) return null;

  const vars: Record<string, string> = {};
  for (const [name, value] of Object.entries(appearance)) {
    if (name.startsWith('--') && typeof value === 'string') vars[name] = value;
  }
  if (appearance.fontWeight === 'bold') vars['--ecr-header-weight'] = 'bold';
  if (appearance.fontStyle === 'italic') vars['--ecr-header-style'] = 'italic';

  const fill = vars['--ecr-cell-fill'];
  // ⚠ Header only: user cell fills (`cellStyles`) are not touched in Dark.
  const light = typeof fill === 'string' && isLightHeaderFill(fill);

  return { class: light ? 'ecr-header-styled ecr-header-fill-light' : 'ecr-header-styled', style: vars };
}

export function userStyleOf(slice: Pick<TableSliceDto, 'cellStyles'>, key: string): UserCellFormat | null {
  const found = slice.cellStyles?.[key];

  if (found === undefined) return null;

  return found.backgroundHex === null && found.foregroundHex === null && !found.isBold ? null : found;
}

/** Style with the user formatting applied (colour, weight — from the server). */
export function withUserStyle(
  style: Parameters<typeof withCellFormat>[0],
  format: UserCellFormat,
): ReturnType<typeof withCellFormat> {
  return withCellFormat(style, {
    backgroundHex: format.backgroundHex,
    foregroundHex: format.foregroundHex,
    isBold: format.isBold,
  });
}

/**
 * Refusal reasons that do NOT affect colour (only for an old server without `styleAccess`): a computed
 * cell and a "read-only" column are not edited, but are painted (as in Excel).
 */
const StyleNeutralReasons: ReadonlySet<string> = new Set(['None', 'CalculatedCell', 'ColumnReadOnly']);

interface DeniedSets {
  readonly rows: ReadonlySet<string>;
  readonly columns: ReadonlySet<string>;
}

/** Denial lists as a `Set` (O(1) per cell); cache keyed by the `styleAccess` object — it is new with each slice. */
const deniedSetsCache = new WeakMap<object, DeniedSets>();

function deniedSetsOf(access: NonNullable<TableSliceDto['styleAccess']>): DeniedSets {
  let sets = deniedSetsCache.get(access);

  if (sets === undefined) {
    sets = { rows: new Set(access.styleDeniedRowKeys), columns: new Set(access.styleDeniedColumnCodes) };
    deniedSetsCache.set(access, sets);
  }

  return sets;
}

/** Whether a cell can be painted: by the server's `styleAccess` (single source of truth), otherwise by neutral reasons. */
export function canColourCell(slice: TableSliceDto, rowKey: string, columnCode: string): boolean {
  const access = slice.styleAccess;

  if (access === null || access === undefined) {
    const permission = slice.cellPermissions[cellKey(rowKey, columnCode)];

    return permission === undefined || StyleNeutralReasons.has(permission);
  }

  const denied = deniedSetsOf(access);

  return (
    access.canStyle &&
    !denied.rows.has(rowKey) &&
    !denied.columns.has(columnCode) &&
    access.styleDeniedCells[cellKey(rowKey, columnCode)] === undefined
  );
}

/** Optimistic cache update — only up to this many cells; more — wait for the response and re-read the slice. */
export const OptimisticMaxCells = 5000;

/** Server ceiling on cells in one `scope` (`tooManyCells`). */
export const CellStyleScopeMaxCells = 50_000;

/** Splits the scope into requests of ≤ 50,000 cells: above the ceiling — explicit `rowKeys` in batches. */
export function areaChunks(slice: Pick<TableSliceDto, 'rows' | 'columns'>, area: StyleArea): StyleArea[] {
  const columns = area.columnCodes?.length ?? (area.allColumns === true ? slice.columns.length : 0);
  const rowKeys = area.rowKeys ?? (area.allRows === true ? slice.rows.map((r) => r.rowKey) : []);

  if (columns === 0 || rowKeys.length * columns <= CellStyleScopeMaxCells) return [area];

  const perChunk = Math.max(1, Math.floor(CellStyleScopeMaxCells / columns));
  const result: StyleArea[] = [];

  for (let i = 0; i < rowKeys.length; i += perChunk) {
    result.push({
      rowKeys: rowKeys.slice(i, i + perChunk),
      ...(area.columnCodes === undefined ? { allColumns: true } : { columnCodes: area.columnCodes }),
    });
  }

  return result;
}

/**
 * Cells of the selected rectangle (indices — in the data, not in the grid) for which the
 * person has write permission. `range === null` — nothing selected.
 */
export function colourableCells(
  slice: TableSliceDto,
  range: GridSelection['range'] | null,
  labelOffset: number,
  limit: number = Number.POSITIVE_INFINITY,
): { rowKey: string; columnCode: string }[] {
  if (range === null || slice.rows.length === 0 || slice.columns.length === 0) return [];

  const fromColumn = Math.max(0, range.fromColumn - labelOffset);
  const toColumn = Math.min(slice.columns.length - 1, range.toColumn - labelOffset);
  const toRow = Math.min(slice.rows.length - 1, range.toRow);
  const cells: { rowKey: string; columnCode: string }[] = [];

  for (let r = Math.max(0, range.fromRow); r <= toRow; r++) {
    const row = slice.rows[r];
    if (row === undefined) continue;

    for (let c = fromColumn; c <= toColumn; c++) {
      const column = slice.columns[c];
      if (column === undefined) continue;

      if (canColourCell(slice, row.rowKey, column.code)) {
        cells.push({ rowKey: row.rowKey, columnCode: column.code });
        if (cells.length >= limit) return cells;
      }
    }
  }

  return cells;
}

export { StandardColours, ThemeColours, ThemeShades, isHexColour } from '@/shared/theme/cellPalette';
// ✎ Grid chunk budget: the colour write (optimistic update, batches, rollback) lives in `cellStylePatches.ts`, loaded only by
// `useCellStyles` during a write; here — only what is needed for display.
