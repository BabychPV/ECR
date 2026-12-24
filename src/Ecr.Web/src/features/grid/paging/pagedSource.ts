import type { RowDto, TableSliceDto } from '@/api/types';
import { rowKeyOfCellKey } from '../permissions';
import { sliceReadAt } from '../sliceReadTime';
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

/** Cell class of a placeholder row (`placeholderRows.css`): grey, «loading» cursor, no lock - it is on its way, not forbidden. */
export const PlaceholderCellClass = 'ecr-cell-placeholder';

type CellMap = 'cellPermissions' | 'cellConfirmations' | 'cellFormats' | 'cellStyles' | 'calcErrors' | 'dependentMonths' | 'sourceCells';
const CellMaps: readonly CellMap[] = ['cellPermissions', 'cellConfirmations', 'cellFormats', 'cellStyles', 'calcErrors', 'dependentMonths', 'sourceCells'];

/**
 * Frame + loaded pages → the `TableSliceDto` the grid renders: `rows.length === frame.totalRows` always, loaded rows at their
 * position, `PlaceholderRow` elsewhere; per-cell maps are the union of the loaded pages (keys are `rowKey:code`, so pages never collide).
 */
export function composeSlice(frame: SliceFrame, pages: ReadonlyMap<number, SlicePage>): TableSliceDto {
  const rows: RowDto[] = new Array<RowDto>(frame.totalRows).fill(PlaceholderRow);
  for (const page of pages.values()) {
    page.slice.rows.forEach((row, i) => {
      const at = page.from + i;
      if (at < rows.length) rows[at] = row;
    });
  }

  const slice = withPageMaps(frame, [...pages.values()], rows);
  orders.set(slice, frame.rowsetToken);

  return slice;
}

/** The order (`rowsetToken`) the positions of a slice of `composeSlice` belong to. */
const orders = new WeakMap<TableSliceDto, string>();
export const orderOf = (slice: TableSliceDto): string | undefined => orders.get(slice);

/**
 * The view of a server query: rows in ITS order (`rowKey`s), each from any loaded page, `PlaceholderRow` where the row is not loaded.
 * Later pages win, so the view's own go last.
 */
export function composeView(frame: SliceFrame, order: readonly string[], pages: readonly SlicePage[]): TableSliceDto {
  const loaded = new Map<string, RowDto>();
  for (const page of pages) for (const row of page.slice.rows) loaded.set(row.rowKey, row);

  return withPageMaps(frame, pages, order.map((rowKey) => loaded.get(rowKey) ?? PlaceholderRow));
}

/** Positions of the rows of a slice built by `loadedSliceOf` (rows read by key have none). */
const positions = new WeakMap<TableSliceDto, ReadonlyMap<string, number>>();

/**
 * Frame + the LOADED rows only (pages of the natural order in position order, then rows read by key that no page holds):
 * what edits, dialogs and names read instead of the whole slice. Not for display: positions are not indexes here
 * (`rowPositionIn`).
 */
export function mergeLoaded(frame: SliceFrame, ordered: readonly SlicePage[], keyed: readonly SlicePage[]): TableSliceDto {
  const rows: RowDto[] = [];
  const at = new Map<string, number>();
  for (const page of [...ordered].sort((a, b) => a.from - b.from)) {
    page.slice.rows.forEach((row, i) => {
      if (at.has(row.rowKey)) return;
      at.set(row.rowKey, page.from + i);
      rows.push(row);
    });
  }
  const seen = new Set(at.keys());
  for (const page of keyed) {
    for (const row of page.slice.rows) {
      if (seen.has(row.rowKey)) continue;
      seen.add(row.rowKey);
      rows.push(row);
    }
  }
  const slice = withPageMaps(frame, [...keyed, ...ordered], rows);
  positions.set(slice, at);

  return slice;
}

/**
 * 0-based position of the row in the natural order: from `mergeLoaded` when the slice came from there (`-1` - read by key, position
 * unknown), otherwise its index.
 */
export function rowPositionIn(slice: TableSliceDto | undefined, rowKey: string): number {
  if (slice === undefined) return -1;
  const known = positions.get(slice);
  if (known !== undefined) return known.get(rowKey) ?? -1;

  return slice.rows.findIndex((row) => row.rowKey === rowKey);
}

/**
 * The page with the latest read of each row; `null` - no row is in two pages, so nothing has to be chosen (the natural order alone).
 * ⛔ A mark says something by its ABSENCE too: a union with a page read earlier kept a lock or an error the server had taken away.
 */
function latestPages(pages: readonly SlicePage[]): ReadonlyMap<string, SlicePage> | null {
  const latest = new Map<string, SlicePage>();
  let shared = false;
  for (const page of pages) {
    for (const { rowKey } of page.slice.rows) {
      const known = latest.get(rowKey);
      if (known !== undefined) shared = true;
      if (known === undefined || sliceReadAt(page.slice) >= sliceReadAt(known.slice)) latest.set(rowKey, page);
    }
  }

  return shared ? latest : null;
}

const isLatest = (latest: ReadonlyMap<string, SlicePage>, page: SlicePage, key: string): boolean => (latest.get(rowKeyOfCellKey(key)) ?? page) === page;

function withPageMaps(frame: SliceFrame, pages: readonly SlicePage[], rows: RowDto[]): TableSliceDto {
  // ⛔ Per-cell maps (keys `rowKey:code`) come from the PAGES only. The frame of an open response still carries page 0's maps, and
  // an edit (colour reset, patch) rewrites the page, not the frame: seeding from the frame brought removed keys back (e2e
  // `cellColorGrid`: a reset row stayed filled).
  // A map the table has none of stays absent (`null`), as the server sends it.
  const maps: Record<string, object | null | undefined> = {};
  for (const name of CellMaps) maps[name] = frame.slice[name] == null ? frame.slice[name] : {};
  const outOfWindow: string[] = [];
  const manual: Record<string, unknown> = {};
  const latest = latestPages(pages);

  for (const page of pages) {
    const own = <T extends object>(map: T): T =>
      latest === null ? map : (Object.fromEntries(Object.entries(map).filter(([key]) => isLatest(latest, page, key))) as T);
    for (const name of CellMaps) {
      const map = page.slice[name];
      if (map != null) maps[name] = Object.assign(maps[name] ?? {}, own(map));
    }
    outOfWindow.push(...(page.slice.outOfWindowCells ?? []).filter((key) => latest === null || isLatest(latest, page, key)));
    Object.assign(manual, own(page.slice.formulaOverride?.manualCells ?? {}));
  }
  const override = frame.slice.formulaOverride;

  return {
    ...frame.slice,
    ...maps,
    rows,
    outOfWindowCells: [...new Set(outOfWindow)],
    formulaOverride: override == null ? override : { ...override, manualCells: manual },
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

/** Visible pages asked at once, whatever the options and the screen: at the smallest page of the server (20 rows) this is 960 rows. */
export const MaxWanted = 48;

/**
 * DESIGN §1 prefetch: the visible pages first, then ±1 page around them, then ONE more page in the scroll direction.
 * `direction`: +1 down, −1 up, 0 unknown (no extra page).
 */
export function wantedPages(
  first: number,
  last: number,
  pageRows: number,
  totalRows: number,
  direction: -1 | 0 | 1,
): { visible: number[]; ahead: number[] } {
  const visible = pagesOfRange(first, last, pageRows, totalRows).slice(0, MaxWanted);
  if (visible.length === 0) return { visible, ahead: [] };
  const lastPage = Math.floor((totalRows - 1) / pageRows);
  const lo = visible[0] ?? 0;
  const hi = visible[visible.length - 1] ?? lo;
  const candidates = direction < 0 ? [lo - 1, hi + 1, lo - 2] : direction > 0 ? [hi + 1, lo - 1, hi + 2] : [hi + 1, lo - 1];
  const ahead = candidates.filter((n) => n >= 0 && n <= lastPage && !visible.includes(n));

  return { visible, ahead: [...new Set(ahead)] };
}
