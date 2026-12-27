/**
 * Current RevoGrid selection - in terms of slice indices (audit §10.1).
 *
 * ⛔ The module exists because before the audit NOBODY READ the selection: `onPaste`
 * passed a hard-coded anchor `{ rowIndex: 0, columnIndex:
 * 0 }` to `planPaste`, and `onCopy` serialized `data.rows.map(...)` - the whole table. An operator
 * would click row 50, column "C3", paste a block from Excel - and the values landed from
 * row 1, column 1, silently overwriting other, already correct data; Ctrl+C
 * after selecting two cells put thousands into the clipboard.
 *
 * ⛔ DOM listeners, not React props, and this is not a style choice. `focuscell` and `setrange`
 * are declared on `revogr-overlay-selection` - a component INSIDE the shadow
 * tree of `revo-grid` - so the root element types (`JSX.RevoGrid`,
 * where the React wrapper takes its props from) have no `onFocuscell`/`onSetrange`
 * at all. Both events are declared `bubbles: true, composed: true`
 * (verified in `@revolist/revogrid/dist/collection/.../revogr-overlay-selection.js`),
 * i.e. they leave the shadow tree and reach our container - by the same
 * path that already works for Enter normalization (`keyboardCompat.ts`).
 *
 * ⛔ And synchronously. `getFocused()`/`getSelectedRange()` of the root element
 * return PROMISES, and `onCopy` cannot wait: after the handler finishes
 * `event.clipboardData` no longer accepts writes. So the selection is tracked
 * ahead of time rather than queried at copy time.
 *
 * ⚠ A pure module next to `clipboard.ts`/`undo.ts` and for the same reason:
 * event parsing can be tested without the web component's DOM, while logic hidden in a
 * RevoGrid callback would be testable only through it - i.e. never.
 */

/** Selection rectangle in slice indices; bounds are inclusive. */
interface SelectionRange {
  readonly fromRow: number;
  readonly toRow: number;
  readonly fromColumn: number;
  readonly toColumn: number;
}

/** What is currently selected in the grid. */
export interface GridSelection {
  /**
   * Anchor cell - the one paste is laid out from.
   *
   * ⛔ This is the TOP-LEFT corner of the selection, not the focus cell, and the difference is
   * visible: when selecting with the mouse (or Shift+↑) bottom to top, the operator leaves focus in
   * the cell they STARTED from, i.e. at the bottom end of the range. Pasting from it
   * would go down from the visible selection - not where the highlight
   * on screen points. Excel pastes from the corner; so do we.
   */
  readonly anchor: { readonly rowIndex: number; readonly columnIndex: number };

  /** Selected rectangle; for a single cell - degenerate to it. */
  readonly range: SelectionRange;
}

/** Default anchor: the table corner. */
export const TableCornerAnchor = { rowIndex: 0, columnIndex: 0 } as const;

/** Non-negative integer or `null`. */
function indexOf(value: unknown): number | null {
  return typeof value === 'number' && Number.isInteger(value) && value >= 0 ? value : null;
}

/**
 * Whether the event concerns the REGULAR table body.
 *
 * ⛔ Indices in pinned row/column events are counted from their OWN
 * section, not from the slice. This grid does not use pins, but accepting
 * such an event as a regular one would write the paste into the row with the same
 * number in a completely different section - exactly the class of defect §10.1
 * describes, only deeper.
 */
function isMainRowViewport(detail: { rowType?: unknown }): boolean {
  return detail.rowType === undefined || detail.rowType === 'rgRow';
}

/**
 * Column index in the event's `x` -> GLOBAL grid column index.
 *
 * ⛔ Pinned columns (`pin: 'colPinStart'`, `frozenColumns.ts`) live in their own viewport, and the event's `x`
 * is counted from the START OF THAT viewport: `colPinStart` -> `x`, `rgCol` -> `x + pinnedStart`
 * (pinned columns come first, so the scrollable part starts after them). Without the shift a click on the
 * third scrollable column with two pinned would point at the first - and the paste would land in
 * columns left of the visible ones.
 *
 * ⚠ `colPinEnd` is not used: an event from it is `null`, as before.
 *
 * @returns `null` if the viewport is unsupported or `x` is not an index.
 */
export function globalColumnOf(colType: unknown, x: unknown, pinnedStart: number): number | null {
  const index = indexOf(x);
  if (index === null) return null;
  if (colType === 'colPinStart') return index;
  if (colType === undefined || colType === 'rgCol') return index + Math.max(0, pinnedStart);

  return null;
}

/** Where to go for a global column index: the viewport and `x` inside it. */
export function viewportOfColumn(
  globalColumn: number,
  pinnedStart: number,
): { readonly colType: 'colPinStart' | 'rgCol'; readonly x: number } {
  const pinned = Math.max(0, pinnedStart);

  return globalColumn < pinned
    ? { colType: 'colPinStart', x: globalColumn }
    : { colType: 'rgCol', x: globalColumn - pinned };
}

/**
 * The column viewport the event came from, by its DOM path (`colPinStart`/`rgCol`/`colPinEnd`).
 *
 * ⚠ `setrange` does not carry `colType`, but is emitted from `revogr-overlay-selection` INSIDE
 * `revogr-viewport-scroll.<colType>`. `null` - the path is unavailable (closed shadow tree) or
 * contains no viewport; then the tracker takes the viewport of the last `focuscell`.
 */
export function viewportOfEvent(event: Event): 'colPinStart' | 'rgCol' | 'colPinEnd' | null {
  for (const node of event.composedPath()) {
    if (!(node instanceof Element) || node.localName !== 'revogr-viewport-scroll') continue;

    for (const type of ['colPinStart', 'rgCol', 'colPinEnd'] as const) {
      if (node.classList.contains(type)) return type;
    }
  }

  return null;
}

/** Normalizes a pair of corners into a rectangle with inclusive bounds. */
function rangeOf(x: number, y: number, x1: number, y1: number): SelectionRange {
  return {
    fromRow: Math.min(y, y1),
    toRow: Math.max(y, y1),
    fromColumn: Math.min(x, x1),
    toColumn: Math.max(x, x1),
  };
}

/**
 * Parses the `detail` of a `focuscell` event (`ApplyFocusEvent & FocusRenderEvent`).
 *
 * @returns `null` if the event is not about the table body or carries no coordinates.
 */
export function selectionOfFocusEvent(detail: unknown, pinnedStart = 0): GridSelection | null {
  if (typeof detail !== 'object' || detail === null) return null;

  const event = detail as {
    rowType?: unknown;
    colType?: unknown;
    focus?: { x?: unknown; y?: unknown };
    end?: { x?: unknown; y?: unknown };
  };

  if (!isMainRowViewport(event)) return null;

  const x = globalColumnOf(event.colType, event.focus?.x, pinnedStart);
  const y = indexOf(event.focus?.y);
  if (x === null || y === null) return null;

  // ⚠ `end` is the opposite corner of the selection; it may be missing (a plain click),
  // and then the range degenerates into the cell itself. A RevoGrid range does not cross the viewport
  // boundary (each viewport has its own selection), so `end` is in the same viewport as `focus`.
  const x1 = globalColumnOf(event.colType, event.end?.x, pinnedStart) ?? x;
  const y1 = indexOf(event.end?.y) ?? y;
  const range = rangeOf(x, y, x1, y1);

  return { anchor: { rowIndex: range.fromRow, columnIndex: range.fromColumn }, range };
}

/**
 * Parses the `detail` of a `setrange` event (`RangeArea & { type }`).
 *
 * ⚠ `detail` does NOT carry `colType` (only `type` - the ROW type), so the viewport is passed separately: the tracker
 * takes it from the event path (`viewportOfEvent`).
 *
 * @returns `null` if the event does not carry a full rectangle.
 */
export function selectionOfRangeEvent(
  detail: unknown,
  pinnedStart = 0,
  colType: unknown = 'rgCol',
): GridSelection | null {
  if (typeof detail !== 'object' || detail === null) return null;

  const event = detail as { x?: unknown; y?: unknown; x1?: unknown; y1?: unknown };

  const x = globalColumnOf(colType, event.x, pinnedStart);
  const y = indexOf(event.y);
  const x1 = globalColumnOf(colType, event.x1, pinnedStart);
  const y1 = indexOf(event.y1);
  if (x === null || y === null || x1 === null || y1 === null) return null;

  const range = rangeOf(x, y, x1, y1);

  // ⚠ The anchor is the rectangle's corner: paste is laid out from it, and
  // "paste into the selection" must start where the selection starts.
  return { anchor: { rowIndex: range.fromRow, columnIndex: range.fromColumn }, range };
}

/** Selected cells of the total rows: the columns, and the rows if it is not only the first one (a column has a total for each unit). */
export interface TotalsSelection {
  readonly from: number;
  readonly to: number;
  readonly rows?: readonly [number, number];
}

interface Corner {
  readonly x?: unknown;
  readonly y?: unknown;
}

/**
 * Subscribes to the grid's selection events within the container.
 *
 * @param node Container that hosts `<RevoGrid>`.
 * @param report Called on every selection change.
 * @param pinnedStart How many columns are pinned on the left AT THE TIME OF THE EVENT (read each time: the user's
 * choice changes, while listeners are attached once).
 * @param onTotals The selection went to the pinned total row (these global columns), `null` - back to the table. ⛔ `report` is silent there, and
 * without this a paste on the total row overwrote the last cell of the table that had been selected.
 * @returns Unsubscribe.
 */
export function trackSelection(
  node: HTMLElement,
  report: (selection: GridSelection) => void,
  pinnedStart: () => number = () => 0,
  onTotals: (columns: TotalsSelection | null) => void = () => undefined,
): () => void {
  // Last viewport that had focus: a fallback if the `setrange` event path did not name one. */
  let lastColType: unknown = 'rgCol';

  const tell = (selection: GridSelection): void => {
    onTotals(null);
    report(selection);
  };
  const totals = (rowType: unknown, colType: unknown, { x, y }: Corner, { x: x1, y: y1 }: Corner): void => {
    if (isMainRowViewport({ rowType })) return;
    const from = globalColumnOf(colType, x, pinnedStart());
    const to = globalColumnOf(colType, x1, pinnedStart()) ?? from;
    if (from === null || to === null) return;
    const rows = [Number(y ?? 0), Number(y1 ?? y ?? 0)].sort((a, b) => a - b) as [number, number];
    onTotals({ from: Math.min(from, to), to: Math.max(from, to), ...(rows[1] === 0 ? {} : { rows }) });
  };

  const onFocus = (event: Event): void => {
    const detail = (event as CustomEvent<unknown>).detail as { colType?: unknown } | null;
    if (detail !== null && typeof detail === 'object' && detail.colType !== undefined) lastColType = detail.colType;

    const selection = selectionOfFocusEvent(detail, pinnedStart());
    if (selection !== null) tell(selection);
    else {
      const { rowType, focus, end } = (detail ?? {}) as { rowType?: unknown; focus?: Corner; end?: Corner };
      totals(rowType, detail?.colType, focus ?? {}, end ?? {});
    }
  };

  const onRange = (event: Event): void => {
    const colType = viewportOfEvent(event) ?? lastColType;
    const detail = (event as CustomEvent<unknown>).detail as { type?: unknown; x?: unknown; y?: unknown; x1?: unknown; y1?: unknown } | null;
    // ⛔ The rows of the total row are counted from its own start: its row 0 is not the first row of the table.
    if (detail !== null && !isMainRowViewport({ rowType: detail.type })) {
      totals(detail.type, colType, detail, { x: detail.x1, y: detail.y1 });
      return;
    }
    const selection = selectionOfRangeEvent(detail, pinnedStart(), colType);
    if (selection !== null) tell(selection);
  };

  node.addEventListener('focuscell', onFocus);
  node.addEventListener('setrange', onRange);

  return () => {
    node.removeEventListener('focuscell', onFocus);
    node.removeEventListener('setrange', onRange);
  };
}

/**
 * The cell that has focus RIGHT NOW - in terms of indices of what the grid received
 * (`UI-08`, formula bar).
 *
 * ⛔ This is not `GridSelection.anchor`. The anchor is the top-left corner of the selection, because paste
 * is laid out from it; the formula bar, however, shows the ACTIVE cell, as in
 * Excel. When selecting with Shift+↑ bottom to top, the operator leaves focus at the bottom end of the
 * range - the anchor points to a different cell there, and the formula bar would show the
 * expression of a column other than the one the cursor is in.
 *
 * ⚠ `columnIndex` is the index among the columns the grid RECEIVED, not among
 * `slice.columns`: when a row label column exists, it is first and shifts the rest by
 * one. Mapping the index to a slice column is done by `formulaBar.ts` against
 * the `ColumnRegular[]` array itself, not by offset arithmetic.
 */
export interface FocusedCell {
  readonly rowIndex: number;
  readonly columnIndex: number;
}

/**
 * Parses the `detail` of a `focuscell` event into the focus cell.
 *
 * ⚠ Deliberately separate from `selectionOfFocusEvent`, not a new field in
 * `GridSelection`: that value is read by `onPaste`/`onCopy` from a `ref`, and it
 * deliberately does NOT trigger a redraw. Focus, on the contrary, must reach
 * React - but only the formula bar (`focusStore.ts`), not the whole grid.
 *
 * @returns `null` if the event is not about the table body or carries no coordinates.
 */
export function focusedCellOfEvent(detail: unknown, pinnedStart = 0): FocusedCell | null {
  if (typeof detail !== 'object' || detail === null) return null;

  const event = detail as { rowType?: unknown; colType?: unknown; focus?: { x?: unknown; y?: unknown } };

  if (!isMainRowViewport(event)) return null;

  const columnIndex = globalColumnOf(event.colType, event.focus?.x, pinnedStart);
  const rowIndex = indexOf(event.focus?.y);
  if (columnIndex === null || rowIndex === null) return null;

  return { rowIndex, columnIndex };
}

/**
 * Subscribes to focus cell changes within the container.
 *
 * ⛔ `focuscell` only. `setrange` carries no focus coordinates at all
 * (`{x, y, x1, y1}` is a rectangle), so taking its corner for the active
 * cell would move the formula bar to where the cursor never stood.
 *
 * @returns Unsubscribe.
 */
export function trackFocusedCell(
  node: HTMLElement,
  report: (cell: FocusedCell) => void,
  pinnedStart: () => number = () => 0,
): () => void {
  const onFocus = (event: Event): void => {
    const cell = focusedCellOfEvent((event as CustomEvent<unknown>).detail, pinnedStart());
    if (cell !== null) report(cell);
  };

  node.addEventListener('focuscell', onFocus);

  return () => {
    node.removeEventListener('focuscell', onFocus);
  };
}

/**
 * Clamps the selection to the real slice bounds.
 *
 * ⛔ Mandatory: the grid could show more rows than remained after the
 * slice re-read (a row deleted in another tab), and the selection
 * survives redraws. Serializing `undefined` as an empty string
 * would put cells that do not exist into the clipboard.
 */
export function clampSelection(
  range: SelectionRange,
  rowCount: number,
  columnCount: number,
): SelectionRange | null {
  if (rowCount <= 0 || columnCount <= 0) return null;

  const fromRow = Math.min(range.fromRow, rowCount - 1);
  const fromColumn = Math.min(range.fromColumn, columnCount - 1);

  return {
    fromRow,
    toRow: Math.min(range.toRow, rowCount - 1),
    fromColumn,
    toColumn: Math.min(range.toColumn, columnCount - 1),
  };
}

/** Sent by the grid when the code chose its cells (a jump, a key of the table): the library tells only of what the person chose. */
export const CellsChosenEvent = 'ecrcellschosen';
