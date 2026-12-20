import { isContainerRendered } from './containerRendered';
import { focusedCellOfEvent, type FocusedCell } from './selection';

/**
 * ✎ integ-fx-grid-freshness AC-4 (tester A-15): Home/End/PageUp/PageDown/Ctrl+Home/Ctrl+End did not work in the grid - RevoGrid 4.11
 * does not know them (`KeyboardService`: arrows, Tab, Enter, characters), and End/PageDown scrolled the PAGE. Now, like Excel:
 *  - Home / End - first / last cell of the row;
 *  - Ctrl+Home / Ctrl+End - first / last cell of the table;
 *  - PageUp / PageDown - by a page of rows (height of the grid's visible window) up / down, in the same column.
 * The page is not scrolled (`preventDefault`). In an open editor the keys go to the text cursor, as before.
 *
 * ⚠ DOM focus after a click or commit sometimes stays on `<body>` (RevoGrid swallows `mousedown`, `keyCommitGate.ts` T5-03),
 * while the grid still drives the keyboard - so a key from `<body>` belongs to the grid that was worked with last.
 */

const EditWrapper = '.edit-input-wrapper';

/** How many rows are in a "page" if the grid window height could not be measured. */
export const FallbackPageRows = 10;

/** Grid size: data rows, columns (global, including pinned ones) and rows per page. */
export interface GridExtent {
  readonly rows: number;
  readonly columns: number;
  readonly pageRows: number;
}

type NavKey = Pick<KeyboardEvent, 'key' | 'ctrlKey' | 'metaKey' | 'altKey' | 'shiftKey'>;

/** Where the key leads from the focus cell; `null` - this is not a grid navigation key. */
export function keyNavTarget(event: NavKey, focus: FocusedCell, extent: GridExtent): FocusedCell | null {
  if (event.altKey || event.shiftKey || extent.rows <= 0 || extent.columns <= 0) return null;
  const ctrl = event.ctrlKey || event.metaKey;
  const lastRow = extent.rows - 1;
  const lastColumn = extent.columns - 1;
  const page = Math.max(1, extent.pageRows);

  switch (event.key) {
    case 'Home':
      return ctrl ? { rowIndex: 0, columnIndex: 0 } : { rowIndex: Math.min(focus.rowIndex, lastRow), columnIndex: 0 };
    case 'End':
      return ctrl ? { rowIndex: lastRow, columnIndex: lastColumn } : { rowIndex: Math.min(focus.rowIndex, lastRow), columnIndex: lastColumn };
    case 'PageDown':
      return ctrl ? null : { rowIndex: Math.min(lastRow, focus.rowIndex + page), columnIndex: Math.min(focus.columnIndex, lastColumn) };
    case 'PageUp':
      return ctrl ? null : { rowIndex: Math.max(0, focus.rowIndex - page), columnIndex: Math.min(focus.columnIndex, lastColumn) };
    default:
      return null;
  }
}

/** How many rows are visible in the grid window (a row is `rowSize` pixels). */
export function pageRowsOf(container: ParentNode, rowSize: number): number {
  const viewport = container.querySelector('revogr-viewport-scroll.rgCol');
  const height = viewport instanceof HTMLElement ? viewport.clientHeight : 0;
  if (height <= 0 || rowSize <= 0) return FallbackPageRows;

  return Math.max(1, Math.floor(height / rowSize) - 1);
}

interface GridKeyNavOptions {
  /** Current grid size; `null` - no slice yet. */
  readonly extent: () => GridExtent | null;
  /** How many columns are pinned on the left (for `focuscell` coordinates). */
  readonly pinnedStart: () => number;
  /** Go to a cell (scroll + RevoGrid focus). */
  readonly go: (cell: FocusedCell) => void;
}

/** The page's last grid where a cell was focused or clicked (shared across all installs). */
let lastFocusedGrid: object | null = null;

/** Installs Home/End/PageUp/PageDown on the grid container; returns an unsubscribe function. */
export function installGridKeyNav(container: HTMLElement, options: GridKeyNavOptions): () => void {
  const doc = container.ownerDocument;
  const token = {};
  let focus: FocusedCell | null = null;
  let localActive = false;
  // ✎ integ-fx-grid-requests AC-5: "keys from <body> are its" only for the last grid where a cell was focused (there are several on the page).
  const active = (): boolean => localActive && lastFocusedGrid === token;

  const onFocusCell = (event: Event): void => {
    const cell = focusedCellOfEvent((event as CustomEvent<unknown>).detail, options.pinnedStart());
    if (cell === null) return;
    focus = cell;
    localActive = true;
    lastFocusedGrid = token;
  };

  // A click or focus outside the grid (not `<body>`) - keys from `<body>` are no longer its.
  const onOutside = (event: Event): void => {
    const target = event.target;
    if (target === doc.body || target === doc.documentElement) return;
    localActive = target instanceof Node && container.contains(target);
    if (localActive) lastFocusedGrid = token;
  };

  const onKeyDown = (event: KeyboardEvent): void => {
    if (event.defaultPrevented || event.isComposing || focus === null) return;
    const target = event.target;
    const inside = target instanceof Node && container.contains(target);
    const detached = target === doc.body || target === doc.documentElement;
    if (!inside && !(detached && active() && isContainerRendered(container))) return;
    if (target instanceof Element && target.closest(EditWrapper) !== null) return;
    if (container.querySelector(EditWrapper) !== null) return;

    const extent = options.extent();
    if (extent === null) return;
    const next = keyNavTarget(event, focus, extent);
    if (next === null) return;

    event.preventDefault();
    focus = next;
    options.go(next);
  };

  container.addEventListener('focuscell', onFocusCell);
  doc.addEventListener('mousedown', onOutside, true);
  doc.addEventListener('focusin', onOutside, true);
  doc.addEventListener('keydown', onKeyDown);

  return () => {
    container.removeEventListener('focuscell', onFocusCell);
    doc.removeEventListener('mousedown', onOutside, true);
    doc.removeEventListener('focusin', onOutside, true);
    doc.removeEventListener('keydown', onKeyDown);
  };
}
