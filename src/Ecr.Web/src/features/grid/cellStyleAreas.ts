import type { TableSliceDto } from '@/api/types';
import type { GridSelection } from './selection';
import { colourableCells } from './colourScope';
import type { CellStylePatch, StyleScope } from './userCellStyle';

/*
 * What a colour click sends (`cellStylesMutation.ts` re-exports it): needed only on the click, so not in the grid chunk.
 */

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

/** Write variables for `style` on the selection extended to `scope`; `range` - its rectangle (`scopeRange`). */
export function colourVariables(
  slice: TableSliceDto,
  selection: GridSelection['range'] | null,
  range: GridSelection['range'] | null,
  labelOffset: number,
  scope: StyleScope,
  style: Pick<CellStylePatch, 'backgroundHex' | 'foregroundHex'>,
): { cells: CellStylePatch[]; areas: StyleArea[] | null; style: typeof style } {
  const area = areaOf(slice, selection, labelOffset, scope);
  // Optimistic update — only for small areas; a large one waits for the server response and the slice re-read.
  const cells = colourableCells(slice, range, labelOffset, area === null ? Number.POSITIVE_INFINITY : OptimisticMaxCells + 1);

  return {
    cells: area !== null && cells.length > OptimisticMaxCells ? [] : cells.map((cell) => ({ ...cell, ...style })),
    // Row/column/table — one PATCH with `scope` (the server expands it and gives a partial refusal).
    areas: area === null ? null : areaChunks(slice, area),
    style,
  };
}
