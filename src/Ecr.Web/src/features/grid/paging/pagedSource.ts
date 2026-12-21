import type { RowDto, TableSliceDto } from '@/api/types';
import type { SliceFrame, SlicePage } from './pageFetch';

/**
 * Owner decision 21.12 (DESIGN §1): RevoGrid 4.11 gets a FULL-LENGTH `source`; a row that is not loaded is ONE shared grey
 * placeholder, not editable until its page lands. Scrolling is never blocked: the length comes from the frame alone (R7).
 *
 * ⚠ Identity, not a field: `row === PlaceholderRow`. A row from the server can never be this object, and the empty `rowKey`
 * matches no edit, permission or style key, so a placeholder can never be written.
 */
export const PlaceholderRow: RowDto = Object.freeze({
  rowKey: '',
  ordinal: 0,
  rowKind: 'Placeholder',
  label: null,
  rowVersion: '',
  cells: Object.freeze({}) as RowDto['cells'],
  isOrphaned: false,
}) as RowDto;

export function isPlaceholderRow(row: RowDto | undefined): boolean {
  return row === PlaceholderRow;
}

type CellMap = 'cellPermissions' | 'cellConfirmations' | 'cellFormats' | 'cellStyles' | 'calcErrors' | 'dependentMonths' | 'sourceCells';
const CellMaps: readonly CellMap[] = ['cellPermissions', 'cellConfirmations', 'cellFormats', 'cellStyles', 'calcErrors', 'dependentMonths', 'sourceCells'];

/**
 * Frame + loaded pages → the `TableSliceDto` the grid renders: `rows.length === frame.totalRows` always, loaded rows at their
 * position, `PlaceholderRow` elsewhere; per-cell maps are the union of the loaded pages (keys are `rowKey:code`, so pages never collide).
 */
export function composeSlice(frame: SliceFrame, pages: ReadonlyMap<number, SlicePage>): TableSliceDto {
  const rows: RowDto[] = new Array<RowDto>(frame.totalRows).fill(PlaceholderRow);
  const maps: Partial<Record<CellMap, Record<string, unknown>>> = {};
  const outOfWindow: string[] = [...(frame.slice.outOfWindowCells ?? [])];
  let manual: Record<string, unknown> | null = null;

  for (const page of pages.values()) {
    page.slice.rows.forEach((row, i) => {
      const at = page.from + i;
      if (at < rows.length) rows[at] = row;
    });
    for (const name of CellMaps) {
      const map = page.slice[name] as Record<string, unknown> | null | undefined;
      if (map != null) Object.assign((maps[name] ??= { ...(frame.slice[name] as Record<string, unknown> | null | undefined) }), map);
    }
    if (page.slice.outOfWindowCells != null) outOfWindow.push(...page.slice.outOfWindowCells);
    const pageManual = page.slice.formulaOverride?.manualCells;
    if (pageManual != null) Object.assign((manual ??= { ...frame.slice.formulaOverride?.manualCells }), pageManual);
  }

  const formulaOverride =
    manual === null || frame.slice.formulaOverride == null ? frame.slice.formulaOverride : { ...frame.slice.formulaOverride, manualCells: manual };

  return {
    ...frame.slice,
    ...maps,
    cellPermissions: (maps.cellPermissions ?? frame.slice.cellPermissions) as TableSliceDto['cellPermissions'],
    cellConfirmations: (maps.cellConfirmations ?? frame.slice.cellConfirmations) as TableSliceDto['cellConfirmations'],
    rows,
    outOfWindowCells: outOfWindow.length === 0 ? frame.slice.outOfWindowCells : outOfWindow,
    formulaOverride,
  } as TableSliceDto;
}

/** Page numbers holding rows `[first, last]`. */
export function pagesOfRange(first: number, last: number, pageRows: number, totalRows: number): number[] {
  if (totalRows <= 0) return [];
  const lastPage = Math.floor((totalRows - 1) / pageRows);
  const from = Math.max(0, Math.min(lastPage, Math.floor(Math.max(0, first) / pageRows)));
  const to = Math.max(from, Math.min(lastPage, Math.floor(Math.max(0, last) / pageRows)));
  const out: number[] = [];
  for (let n = from; n <= to; n += 1) out.push(n);

  return out;
}

/**
 * DESIGN §1 prefetch: the visible pages first, then ±1 page around them, then ONE more page in the scroll direction.
 * `direction`: +1 down, −1 up, 0 unknown (no extra page).
 */
export function wantedPages(first: number, last: number, pageRows: number, totalRows: number, direction: -1 | 0 | 1): { visible: number[]; ahead: number[] } {
  const visible = pagesOfRange(first, last, pageRows, totalRows);
  if (visible.length === 0) return { visible, ahead: [] };
  const lastPage = Math.floor((totalRows - 1) / pageRows);
  const lo = visible[0] ?? 0;
  const hi = visible[visible.length - 1] ?? lo;
  const candidates = direction < 0 ? [lo - 1, hi + 1, lo - 2] : direction > 0 ? [hi + 1, lo - 1, hi + 2] : [hi + 1, lo - 1];
  const ahead = candidates.filter((n) => n >= 0 && n <= lastPage && !visible.includes(n));

  return { visible, ahead: [...new Set(ahead)] };
}
