import type { TableSliceDto } from '@/api/types';
import { cellKey } from './permissions';
import type { GridSelection } from './selection';
import type { StyleScope } from './userCellStyle';

/*
 * Which cells a colour reaches and which of them may be painted. Grid chunk budget (PSS-20): needed by the colour menu only, so it comes with it.
 */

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

/**
 * F07: why the parts of a calculated number of this cell may not be changed; `null` - they may, or the server has not said. The rule is the one
 * for the colour: the edit decision without «the number is calculated». `''` - the server closed the row or the column without naming why.
 */
export function partsRefusalOf(slice: TableSliceDto | undefined, rowKey: string, columnCode: string): string | null {
  const access = slice?.styleAccess;
  if (slice === undefined || access === null || access === undefined || canColourCell(slice, rowKey, columnCode)) return null;

  return access.styleDeniedCells[cellKey(rowKey, columnCode)] ?? access.deniedReason ?? '';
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
