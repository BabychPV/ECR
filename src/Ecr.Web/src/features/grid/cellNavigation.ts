import { useSyncExternalStore } from 'react';
import { registerCellNavigator } from './cellNavigationPort';
import { viewportOfColumn } from './selection';

/**
 * Navigation from a validation finding to a grid cell (`FR-5.6`).
 *
 * ⛔ The findings panel (`ValidationPanel`) lives in the PAGE chunk, while the grids live in
 * the lazy `SheetTables` chunk (`D-132`: `RevoGrid` is 79 % of the route weight,
 * budget 250 KB gzip). There is no direct link between them and there cannot be: the grid
 * of the target table may not exist yet at click time — it is mounted on
 * scroll (`SheetTables.tsx`) or lies on another sheet. So the navigation
 * request lives in a module store, not in a prop: the page puts it here
 * (via `import()`, so this module does not land in its chunk), `SheetTables`
 * mounts and scrolls the table slot, and the grid itself, after waiting for the slice, puts
 * focus on the cell and highlights it.
 *
 * ⚠ There is ONE request — the last. A new click replaces the previous one, even if it
 * has not completed yet: the person wants to go where they just clicked, not into a queue.
 */

/** Where to go: the finding address as the server returns it (`ValidationFindingDto`). */
export interface CellNavigationTarget {
  readonly tableDefId: number;
  /**
   * The exact table instance, if known (a held grid edit, AN-28 P2-1);
   * without it - the first instance with `tableDefId` on the sheet.
   */
  readonly tableInstanceId?: number;
  /** `null` — a finding on the table: navigate to the table itself only. */
  readonly rowKey: string | null;
  /** `null` — a finding on a row: focus the first data column. */
  readonly columnCode: string | null;
  /**
   * ✎ fx-live-b70-meds AC-2: `true` — the page stays in place, only the grid scrolls to the cell ("Go to" from Issues:
   * `keepInUpperThird` shifted the whole page by 251 px, the document header went off screen). Without the flag — as before (rows banner).
   */
  readonly keepPage?: boolean;
}

/**
 * Navigation request with a sequence number.
 *
 * ⚠ The number is there so that a repeated click on the SAME finding also works:
 * the person scrolled away and wants to go back. Comparing by address would say
 * "already done" and do nothing.
 */
export interface CellNavigationRequest extends CellNavigationTarget {
  readonly seq: number;
}

let current: CellNavigationRequest | null = null;
let sequence = 0;
const listeners = new Set<() => void>();

function notify(): void {
  for (const listener of listeners) listener();
}

/** Sets a navigation request; the previous, unfinished one is discarded. */
export function requestCellNavigation(target: CellNavigationTarget): void {
  sequence += 1;
  current = {
    tableDefId: target.tableDefId,
    ...(target.tableInstanceId === undefined ? {} : { tableInstanceId: target.tableInstanceId }),
    rowKey: target.rowKey,
    columnCode: target.columnCode,
    ...(target.keepPage === true ? { keepPage: true } : {}),
    seq: sequence,
  };
  notify();
}

/** Current request; `null` — nowhere to navigate. */
export function currentCellNavigation(): CellNavigationRequest | null {
  return current;
}

/**
 * Marks the request as done.
 *
 * ⚠ Only if it is STILL the same request: a grid that finished an old navigation
 * after a new click must not erase the new one.
 */
export function completeCellNavigation(seq: number): void {
  if (current === null || current.seq !== seq) return;

  current = null;
  notify();
}

/** Resets an unfinished request: the page has gone, and a later mount must not "jump". */
export function clearCellNavigation(): void {
  if (current === null) return;

  current = null;
  notify();
}

export function subscribeCellNavigation(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Current navigation request as React state. */
export function useCellNavigation(): CellNavigationRequest | null {
  return useSyncExternalStore(subscribeCellNavigation, currentCellNavigation, currentCellNavigation);
}

/**
 * ✎ Review M4 (4): "first slice row" — navigation to a COLUMN without a specific row (a link to a month of the yearly
 * document: the month column). A server row key cannot look like this (control character).
 */
export const FirstRowKey = '\u0000first-row';

/** Cell coordinates in the RENDERED grid columns (`x`) and rows (`y`). */
export interface GridCellCoordinate {
  readonly x: number;
  readonly y: number;
}

/**
 * Grid coordinates of an address; `null` — there is no such row in the slice.
 *
 * ⛔ `x` is the index of the RENDERED column, not `slice.columns`: when there are row
 * labels, the grid inserts the label column FIRST (`DocumentGrid.gridColumns`),
 * and without the shift focus would land on a column left of the finding address — the same
 * defect class that audit §10.1 closed for paste (`dataColumnIndexOf`).
 *
 * ⚠ An unknown column (renamed in a new template version, hidden) is not a
 * failure but a navigation to the row: the row is known, and showing it is more honest than
 * nothing.
 */
export function cellCoordinateOf(
  slice: {
    readonly rows: readonly { readonly rowKey: string }[];
    readonly columns: readonly { readonly code: string }[];
  },
  hasRowLabelColumn: boolean,
  rowKey: string,
  columnCode: string | null,
): GridCellCoordinate | null {
  const y = rowKey === FirstRowKey ? (slice.rows.length > 0 ? 0 : -1) : slice.rows.findIndex((row) => row.rowKey === rowKey);
  if (y < 0) return null;

  const column = columnCode === null ? -1 : slice.columns.findIndex((c) => c.code === columnCode);
  const shift = hasRowLabelColumn ? 1 : 0;

  return { x: Math.max(0, column) + shift, y };
}

/** The part of the `revo-grid` element API that navigation uses. */
interface RevoGridNavigable {
  componentOnReady?: () => Promise<unknown>;
  scrollToCoordinate?: (cell: { x?: number; y?: number }) => Promise<void>;
  /** Scroll to a column by the `rgCol` viewport INDEX (`scrollToCoordinate` works in pixels). */
  scrollToColumnIndex?: (coordinate?: number) => Promise<void>;
  /** Scroll to a row by the `rgRow` viewport INDEX. */
  scrollToRow?: (coordinate?: number) => Promise<void>;
  setCellsFocus?: (start?: GridCellCoordinate, end?: GridCellCoordinate, colType?: string) => Promise<void>;
}

/**
 * Scrolls the grid to the cell and puts RevoGrid focus on it.
 *
 * ⚠ Via the public methods of the web component, not via the cell DOM: RevoGrid
 * virtualizes rows, and cells outside the visible window are simply not in the DOM.
 *
 * ⛔ `coordinate.x` is the GLOBAL grid column index; `pinnedStart` is how many columns are pinned on the left
 * (`frozenColumns.ts`). RevoGrid sets focus in the coordinates of ITS viewport: for a pinned column
 * this is `colPinStart` with `x` unchanged, for the rest `rgCol` with `x - pinnedStart`; only
 * `rgCol` scrolls (pinned columns do not scroll, so for them only the row).
 *
 * @returns `false` if there is no grid element in the container.
 */
export async function revealGridCell(
  container: ParentNode,
  coordinate: GridCellCoordinate,
  pinnedStart = 0,
  /** ✎ integ-fx-grid-freshness AC-4: a grid key (Home/End/PageDown) leaves the page in place — no "upper third". */
  upperThird = true,
  /** ✎ fx-live-b70-meds AC-2: "Go to" from Issues — the page does not move, even if RevoGrid itself scrolled it to the focus frame. */
  holdPage = false,
): Promise<boolean> {
  const grid = container.querySelector('revo-grid') as (Element & RevoGridNavigable) | null;
  if (grid === null) return false;
  if (holdPage) holdPageScroll(window);

  const target = viewportOfColumn(coordinate.x, pinnedStart);
  const local: GridCellCoordinate = { x: target.x, y: coordinate.y };

  // ✎ Review b11 (F, c): a new jump cancels the previous one's background watcher (D-461 step by step).
  revealSeq += 1;
  const seq = revealSeq;

  await grid.componentOnReady?.();
  // ✎ Review M4 (4) / b11 (F): RevoGrid `scrollToCoordinate` takes PIXELS (`viewport.scrollToCell` → `proxyScroll`), not
  // indexes: a column outside the window (M10 of 12) did not scroll (e2e-stand 45310768143), and `{ y: rowIndex }` scrolled
  // by rowIndex pixels. `scrollToColumnIndex`/`scrollToRow` scroll by index — and only when the target is not in the window
  // (a: a visible one is not yanked to the edge). A grid without these methods (old test mocks) — as before.
  const byIndex = grid.scrollToColumnIndex !== undefined || grid.scrollToRow !== undefined;
  // ⚠ DATA rows only (`type="rgRow"`): the totals row (`rowPinEnd`) has the same indexes from 0.
  const rowHidden = !cellVisible(grid, `revogr-data[type="rgRow"] [data-rgrow="${String(coordinate.y)}"]`, 'y');
  if (target.colType === 'colPinStart') {
    if (!byIndex) await grid.scrollToCoordinate?.({ y: coordinate.y });
    else if (rowHidden) await scrollRow(grid, coordinate.y);
    await grid.setCellsFocus?.(local, local, 'colPinStart');
  } else if (!byIndex) {
    await grid.scrollToCoordinate?.(local);
    await grid.setCellsFocus?.(local, local);
  } else {
    if (rowHidden) await scrollRow(grid, coordinate.y);
    const columnHidden = local.x > 0 && !cellVisible(grid, `[data-rgcol="${String(local.x)}"]`, 'x');
    if (columnHidden) await grid.scrollToColumnIndex?.(local.x);
    await grid.setCellsFocus?.(local, local);
    // (b) the watcher runs in the background: focus, vertical scroll and navigation completion do not wait for it.
    if (columnHidden && grid.scrollToColumnIndex !== undefined) void keepColumnScrolled(grid, local.x, seq);
  }

  // ✎ fg6 F13: the row navigated to sits in the upper third of the window, not at the bottom edge (person: banner and grid
  // "must not take the whole window"). The RevoGrid focus frame (`revogr-focus`) appears after a frame.
  // ⚠ Not `revogr-focus` itself: its host has a zero rectangle (top 0 — "already at the top"), and there was no scroll
  // (F13 proof: y≈650 unchanged). The target is the highlighted navigation cell or the visible focus frame, otherwise the whole grid.
  if (upperThird) keepInUpperThird(() => visibleTargetOf(grid));

  return true;
}

/** How long the page is held in place after navigation. */
const HoldPageMs = 1500;

/**
 * ✎ fx-live-b70-meds AC-2: `RevogrFocus.componentDidRender` calls `scrollIntoView({ block: 'nearest' })` on the focus frame —
 * natively shifting the PAGE (live: +251 px, the document header went off screen). The grid scrolls with its own viewport, so
 * for the duration of navigation we restore the page to the saved position. A person who scrolled themselves (wheel, touch, key, click) is
 * more important: the hold is released. Returns a release function.
 */
export function holdPageScroll(
  win: Pick<Window, 'scrollX' | 'scrollY' | 'scrollTo' | 'addEventListener' | 'removeEventListener'>,
  ms = HoldPageMs,
): () => void {
  const left = win.scrollX;
  const top = win.scrollY;
  const user = ['wheel', 'touchstart', 'keydown', 'mousedown'] as const;
  let timer = 0;
  const onScroll = (): void => {
    if (win.scrollX !== left || win.scrollY !== top) win.scrollTo({ left, top });
  };
  const release = (): void => {
    window.clearTimeout(timer);
    win.removeEventListener('scroll', onScroll);
    for (const type of user) win.removeEventListener(type, release);
  };
  win.addEventListener('scroll', onScroll, { passive: true });
  for (const type of user) win.addEventListener(type, release, { passive: true, once: true });
  timer = window.setTimeout(release, ms);

  return release;
}

const ColumnScrollChecks = 8;
const ColumnScrollCheckMs = 120;

/** Number of the last jump — the watcher of an older one exits (review b11, F c). */
let revealSeq = 0;

/** Row by index (`scrollToRow`); without the method — pixels, as before. */
async function scrollRow(grid: Element & RevoGridNavigable, row: number): Promise<void> {
  if (grid.scrollToRow !== undefined) await grid.scrollToRow(row);
  else await grid.scrollToCoordinate?.({ y: row });
}

/**
 * Whether the rendered cell/header with this index is FULLY inside the visible `rgCol` viewport along the axis (RevoGrid virtualizes:
 * outside the window it is not in the DOM or is in the buffer past the edge). Unknown (no viewport or element) — "not visible".
 */
function cellVisible(grid: Element, selector: string, axis: 'x' | 'y'): boolean {
  const viewport = grid.querySelector('revogr-viewport-scroll.rgCol');
  const element = viewport?.querySelector(selector) ?? null;
  if (viewport === null || element === null) return false;
  const box = viewport.getBoundingClientRect();
  const own = element.getBoundingClientRect();
  if (own.width === 0 && own.height === 0) return false;

  return axis === 'x'
    ? own.left >= box.left - 1 && own.right <= box.right + 1
    : own.top >= box.top - 1 && own.bottom <= box.bottom + 1;
}

/**
 * ✎ Review M4 (4): RevoGrid resets the horizontal scroll of the `rgCol` viewport to 0 when the grid right after navigation
 * repaints columns (target highlight — column `cellProperties`; e2e-stand: `scrollLeft` 0 300 ms after
 * navigation, although a manual `scrollToColumnIndex(9)` scrolls). Several short checks: if reset — scroll again.
 */
async function keepColumnScrolled(grid: Element & RevoGridNavigable, column: number, seq: number): Promise<void> {
  for (let attempt = 0; attempt < ColumnScrollChecks; attempt += 1) {
    await new Promise((resolve) => setTimeout(resolve, ColumnScrollCheckMs));
    if (seq !== revealSeq) return;
    const viewport = grid.querySelector('revogr-viewport-scroll.rgCol');
    if (viewport === null) return;
    if (viewport.scrollLeft === 0) await grid.scrollToColumnIndex?.(column);
  }
}

/** First visible (non-zero rectangle) candidate for the "navigation row"; otherwise the grid itself. */
function visibleTargetOf(grid: Element): Element {
  for (const selector of ['.ecr-cell-nav-target', 'revogr-focus .focused-cell', 'revogr-focus > *']) {
    const candidate = grid.querySelector(selector);
    if (candidate === null) continue;
    const rect = candidate.getBoundingClientRect();
    if (rect.width > 0 || rect.height > 0) return candidate;
  }

  return grid;
}


/**
 * Puts the element into the upper third of the window in the NEXT frame (the RevoGrid focus frame appears after a frame).
 *
 * ✎ debt-1109 x7: previously — a repeat of 40 frames in a row: table selection (`navigate(?table=, replace)`) produced a new
 * `location.key`, and `<ScrollRestoration/>` did `scrollTo(0, 0)` AFTER focus. Now the restoration key is the path
 * (`scrollRestorationKey`), a change of only the query does not reset scroll, and the hold is not needed. A person who managed to
 * scroll themselves (wheel, touch, key, click) is more important: the frame is cancelled.
 */
export function keepInUpperThird(target: () => Element): void {
  let frame = 0;
  const userScroll = ['wheel', 'touchstart', 'keydown', 'mousedown'] as const;
  const stop = (): void => {
    window.cancelAnimationFrame(frame);
    for (const type of userScroll) window.removeEventListener(type, stop);
  };
  for (const type of userScroll) window.addEventListener(type, stop, { passive: true, once: true });
  frame = window.requestAnimationFrame(() => {
    stop();
    scrollIntoUpperThird(target());
  });
}

/**
 * Scrolls the PAGE so the top of the element sits at a third of the window height — if it is currently not in the top 40 %
 * (or is above the edge). An element already visible at the top is not yanked.
 */
export function scrollIntoUpperThird(element: Element, win: Window = window): void {
  const height = win.innerHeight;
  if (height <= 0) return;

  const top = element.getBoundingClientRect().top;
  if (top >= 0 && top <= height * 0.4) return;

  win.scrollBy({ top: top - height / 3 });
}

/** How long the target cell highlight lasts. */
export const NavigationHighlightMs = 4000;

// ✎ b18 D-132: needsInputStore comes here through a port without a static import of this module.
registerCellNavigator(requestCellNavigation);
