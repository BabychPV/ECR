import type { GridCellCoordinate } from './cellNavigation';
import { CellsChosenEvent, viewportOfColumn } from './selection';

// Apart from `cellNavigation.ts` (grid chunk budget): needed only when a person goes to a cell. `DocumentGrid` loads it when it mounts.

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
  /** The other corner of a chosen range, on the same side of the frozen edge as `coordinate`. */
  end?: GridCellCoordinate,
): Promise<boolean> {
  const grid = container.querySelector('revo-grid') as (Element & RevoGridNavigable) | null;
  if (grid === null) return false;
  if (holdPage) holdPageScroll(window);

  const target = viewportOfColumn(coordinate.x, pinnedStart);
  const local: GridCellCoordinate = { x: target.x, y: coordinate.y };
  const localEnd: GridCellCoordinate = end === undefined ? local : { x: viewportOfColumn(end.x, pinnedStart).x, y: end.y };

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
    await grid.setCellsFocus?.(local, localEnd, 'colPinStart');
  } else if (!byIndex) {
    await grid.scrollToCoordinate?.(local);
    await grid.setCellsFocus?.(local, localEnd);
  } else {
    if (rowHidden) await scrollRow(grid, coordinate.y);
    const columnHidden = local.x > 0 && !cellVisible(grid, `[data-rgcol="${String(local.x)}"]`, 'x');
    if (columnHidden) await grid.scrollToColumnIndex?.(local.x);
    await grid.setCellsFocus?.(local, localEnd);
    // (b) the watcher runs in the background: focus, vertical scroll and navigation completion do not wait for it.
    if (columnHidden && grid.scrollToColumnIndex !== undefined) void keepColumnScrolled(grid, local.x, seq);
  }

  grid.dispatchEvent(new CustomEvent(CellsChosenEvent, { bubbles: true }));

  // ✎ fg6 F13: the row navigated to sits in the upper third of the window, not at the bottom edge (person: banner and grid
  // "must not take the whole window"). The RevoGrid focus frame (`revogr-focus`) appears after a frame.
  // ⚠ Not `revogr-focus` itself: its host has a zero rectangle (top 0 — "already at the top"), and there was no scroll
  // (F13 proof: y≈650 unchanged). The target is the highlighted navigation cell or the visible focus frame, otherwise the whole grid.
  if (upperThird) keepInUpperThird(() => visibleTargetOf(grid));

  return true;
}

/** Brings a column into the window of the grid, if it is not there; the focus and the rows stay. */
export async function showGridColumn(container: ParentNode, x: number, pinnedStart = 0): Promise<void> {
  const grid = container.querySelector('revo-grid') as (Element & RevoGridNavigable) | null;
  const target = viewportOfColumn(x, pinnedStart);
  if (grid === null || target.colType === 'colPinStart') return;
  revealSeq += 1;
  const seq = revealSeq;
  await grid.componentOnReady?.();
  if (cellVisible(grid, `[data-rgcol="${String(target.x)}"]`, 'x')) return;
  await grid.scrollToColumnIndex?.(target.x);
  // A table that has only just come is not laid out yet, or drops its scroll with the next drawing.
  if (grid.scrollToColumnIndex !== undefined) void keepColumnScrolled(grid, target.x, seq);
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
