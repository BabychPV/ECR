import { BasePlugin } from '@revolist/revogrid';
import type { CellProps, ColumnRegular, PluginProviders } from '@revolist/revogrid';

/**
 * The document grid's ARIA markup: one `grid` with header rows, data rows and cells, numbered from one.
 *
 * ✎ RevoGrid 4.35 (lane integ-deps-2612-revogrid): the built-in `WCAGPlugin` was rewritten into a second, parallel
 * model - a hidden `role=treegrid` layer (`.rg-semantic-treegrid`) that owns header cells and `revogr-data` rowgroups
 * through `aria-owns`. Layered over the markup below it nested a treegrid inside our grid and a rowgroup inside a
 * rowgroup (axe `aria-required-children`, critical), and the grid host lost its `tabindex`, so focusing the grid no
 * longer reached the keyboard path. The document grid therefore runs with `accessible={false}` (no `WCAGPlugin`) and
 * this plugin owns the whole markup, including what the 4.11 `WCAGPlugin` used to add: cell and header roles, the
 * host's Tab stop and focusing the cell after `afterfocus` (the grid's keyboard path depends on it).
 *
 * What it fixes compared with the library's own 4.11 markup (axe on the document page, 3 critical rules):
 * 1. `aria-colindex` / `aria-rowindex` start from zero; ARIA requires one-based
 *    (`aria-valid-attr-value`).
 * 2. Header cells `role=columnheader` lie in `div.header-rgRow` without a role —
 *    they have no parent `row` (`aria-required-parent`).
 * 3. `role=treegrid`, although there is no row hierarchy, and the attribution link
 *    inside the grid is an extra Tab stop and a forbidden descendant
 *    (`aria-required-children`). We do not hide the attribution (a licence condition) —
 *    we only remove it from the accessibility tree and the Tab order; it is clickable with the mouse.
 *    The scrollable `rgCol` area with `tabindex` (CL-17) without a role was a disallowed
 *    child of `grid` — it gets `role=rowgroup` (P2-1).
 * 4. `aria-rowcount` is overwritten by each source (main, pinned
 *    total) — the length of the last one remained.
 *
 * Row numbering: header — 1, data rows — 2…N+1, totals rows — after them.
 * Attribute values are strings: since 4.35 `CellProps` types `aria-*` as `string | boolean`.
 */
export class GridAriaPlugin extends BasePlugin {
  private readonly counts = { rgRow: 0, rowPinStart: 0, rowPinEnd: 0 };
  private readonly observer: MutationObserver;
  private frame = 0;
  private headerRows = 1;
  /** The cell a person's step goes to and that is not drawn yet. */
  private step: string | null = null;

  constructor(revogrid: HTMLRevoGridElement, providers: PluginProviders) {
    super(revogrid, providers);
    revogrid.setAttribute('role', 'grid');
    revogrid.setAttribute('aria-keyshortcuts', 'Enter');
    revogrid.setAttribute('aria-multiselectable', 'true');
    // The grid itself is the Tab stop that leads into the cells (arrows move from there).
    revogrid.setAttribute('tabindex', '0');

    this.addEventListener('beforesourceset', ({ detail }) => {
      const type = detail.type as keyof GridAriaPlugin['counts'];
      if (type in this.counts) this.counts[type] = detail.source.length;
      revogrid.setAttribute('aria-rowcount', String(this.headerRows + this.counts.rowPinStart + this.counts.rgRow + this.counts.rowPinEnd));
    });

    this.addEventListener('beforecolumnsset', ({ detail }) => {
      // Header rows: group header levels + the column row.
      const grouping = detail.columnGrouping as Partial<typeof detail.columnGrouping> | undefined;
      const levels = [...(grouping?.colPinStart ?? []), ...(grouping?.rgCol ?? []), ...(grouping?.colPinEnd ?? [])].map(
        (group) => group.level + 1,
      );
      this.headerRows = 1 + Math.max(0, ...levels);
      revogrid.setAttribute('aria-rowcount', String(this.headerRows + this.counts.rowPinStart + this.counts.rgRow + this.counts.rowPinEnd));
      const columns: ColumnRegular[] = [...detail.columns.colPinStart, ...detail.columns.rgCol, ...detail.columns.colPinEnd];
      revogrid.setAttribute('aria-colcount', String(columns.length));
      columns.forEach((column, index) => {
        const header = column.columnProperties;
        const cell = column.cellProperties;
        column.columnProperties = (...args): CellProps => {
          const props: CellProps = { ...(header?.(...args) as CellProps | undefined) };
          props.role = 'columnheader';
          props['aria-colindex'] = String(index + 1);
          return props;
        };
        column.cellProperties = (...args): CellProps => {
          // The column's own props (class, style, a custom role) win over the defaults, as with the 4.11 `WCAGPlugin`.
          const props: CellProps = { ...(cell?.(...args) as CellProps | undefined) };
          props.role ??= 'gridcell';
          props['tabindex'] ??= '-1';
          props['aria-colindex'] = String(index + 1);
          props['aria-rowindex'] = String(this.rowIndexOf(args[0].type, args[0].rowIndex));
          return props;
        };
      });
    });

    this.addEventListener('beforerowrender', ({ detail }) => {
      detail.node.$attrs$ = {
        ...detail.node.$attrs$,
        role: 'row',
        'aria-rowindex': String(this.rowIndexOf(detail.rowType, detail.item.itemIndex)),
      };
    });

    // Before the library's own listener of `afterfocus`, which asks for `defaultPrevented`.
    revogrid.addEventListener('mousedown', this.onMouseDown, true);
    revogrid.addEventListener('applyfocus', this.onStep, true);
    revogrid.addEventListener('afterfocus', this.onStepDrawn, true);
    // The focused cell takes the DOM focus, so the keyboard path and screen readers follow the grid's own focus.
    this.addEventListener('afterfocus', (event) => {
      if (event.defaultPrevented) return;
      const { rowType, colType, rowIndex, colIndex } = event.detail;
      const cell = revogrid.querySelector(
        `revogr-data[type="${rowType}"][col-type="${colType}"] [data-rgrow="${String(rowIndex)}"][data-rgcol="${String(colIndex)}"]`,
      );
      if (cell instanceof HTMLElement) cell.focus();
    });

    // Stencil draws the header and attribution itself, there are no events for them — we add
    // attributes after each DOM change (no more often than once per frame).
    this.observer = new MutationObserver(() => {
      if (this.frame !== 0) return;
      this.frame = requestAnimationFrame(() => {
        this.frame = 0;
        this.patchStatic();
      });
    });
    this.observer.observe(revogrid, { childList: true, subtree: true });
    this.patchStatic();
  }

  /** The grid stops the browser from moving the focus at a click: what had it lets it go here, so that a control outside with the focus is one gone to since. */
  private readonly onMouseDown = (): void => {
    const active = document.activeElement;
    if (active instanceof HTMLElement && active !== document.body && !this.revogrid.contains(active)) active.blur();
  };

  private readonly onStep = (event: Event): void => {
    const { range, rowType, colType } = (event as CustomEvent<{ range: { x: number; y: number }; rowType: string; colType: string }>).detail;
    this.step = [rowType, colType, range.y, range.x].join(':');
  };

  /**
   * fx-grid-late-focus: the library gives a cell the browser's focus only once the cursor is drawn, a frame after a click and ~70 ms after an arrow
   * or Enter; in a heavy table later. A person who has gone to another control since (Ctrl+Shift+L, a click on a button) lost it to the cell,
   * and the next keys were typed into the table. ⛔ Only a person's own step: a jump from outside («Go to») is there to bring the focus in.
   */
  private readonly onStepDrawn = (event: Event): void => {
    const { rowType, colType, rowIndex, colIndex } = (event as CustomEvent<{ rowType: string; colType: string; rowIndex: number; colIndex: number }>).detail;
    const own = this.step === [rowType, colType, rowIndex, colIndex].join(':');
    const active = document.activeElement;
    if (own && active !== null && active !== document.body && !this.revogrid.contains(active)) event.preventDefault();
    this.step = null;
  };

  private rowIndexOf(type: string, index: number): number {
    const first = this.headerRows + 1;
    if (type === 'rowPinStart') return first + index;
    if (type === 'rowPinEnd') return first + this.counts.rowPinStart + this.counts.rgRow + index;
    return first + this.counts.rowPinStart + index;
  }

  private patchStatic(): void {
    // Header rows are numbered top to bottom within each section (group levels, then the column row).
    for (const header of this.revogrid.querySelectorAll('revogr-header')) {
      let position = 0;
      for (const row of header.querySelectorAll('.header-rgRow')) {
        position += 1;
        // Group `.header-rgRow.group` rows are not `row`s: the whole `.group-rgRow` block is one (below). In 4.11 they were
        // EMPTY spacers (the cells of all levels lay in `.group-rgRow` itself); since 4.35 each level row holds its own
        // group cells. An empty one is hidden from the accessibility tree; one with cells stays a plain wrapper, as
        // hiding it would hide its group headers too.
        if (row.classList.contains('group')) {
          if (row.hasAttribute('role')) row.removeAttribute('role');
          const empty = ![...row.querySelectorAll('.rgHeaderCell')].some((cell) => (cell.textContent ?? '').trim().length > 0);
          if (empty && row.getAttribute('aria-hidden') !== 'true') row.setAttribute('aria-hidden', 'true');
          if (!empty && row.hasAttribute('aria-hidden')) row.removeAttribute('aria-hidden');
          continue;
        }
        if (row.getAttribute('role') !== 'row') row.setAttribute('role', 'row');
        if (row.getAttribute('aria-rowindex') !== String(position)) row.setAttribute('aria-rowindex', String(position));
      }

      // The library draws group cells without a role (columns have one), and `aria-colspan` on a `div` without a role is not allowed.
      // The `.group-rgRow` block is one `row` (aria-rowindex 1), a group is a `columnheader` with its own `aria-rowindex` (level).
      // Empty cells above a column without a group (the column itself covers them) are hidden from the accessibility tree.
      const block = header.querySelector('.group-rgRow');
      // PB2-P2-1: without column groups the block is empty (or only empty cells) — a `row` without any visible
      // `columnheader` is again `aria-required-children`. Then the block is not a `row` but hidden from the accessibility tree.
      const hasGroups =
        block !== null &&
        [...block.querySelectorAll('.rgHeaderCell')].some((cell) => (cell.textContent ?? '').trim().length > 0);
      if (block !== null && !hasGroups) {
        if (block.hasAttribute('role')) block.removeAttribute('role');
        if (block.hasAttribute('aria-rowindex')) block.removeAttribute('aria-rowindex');
        if (block.getAttribute('aria-hidden') !== 'true') block.setAttribute('aria-hidden', 'true');
      }
      if (block !== null && hasGroups) {
        if (block.hasAttribute('aria-hidden')) block.removeAttribute('aria-hidden');
        if (block.getAttribute('role') !== 'row') block.setAttribute('role', 'row');
        if (block.getAttribute('aria-rowindex') !== '1') block.setAttribute('aria-rowindex', '1');
        for (const cell of block.querySelectorAll('.rgHeaderCell')) {
          if (cell.getAttribute('role') !== 'columnheader') cell.setAttribute('role', 'columnheader');
          const empty = (cell.textContent ?? '').trim().length === 0;
          if (empty && cell.getAttribute('aria-hidden') !== 'true') cell.setAttribute('aria-hidden', 'true');
          if (!empty && cell.hasAttribute('aria-hidden')) cell.removeAttribute('aria-hidden');
        }
      }
    }
    // CL-17 (B-2): the scrollable data area (`rgCol`; pinned `colPinStart`/`colPinEnd` do not scroll themselves)
    // must accept focus, otherwise a keyboard user cannot scroll it with arrows (WCAG 2.1.1, axe
    // `scrollable-region-focusable`). One Tab stop; arrows on the area itself scroll natively, and on a cell they are,
    // as before, handled by the grid.
    //
    // AU-13 N2: it is not the viewport itself that scrolls vertically but its `.vertical-inner` (data rows) — both in `rgCol` and in
    // the pinned `colPinStart`/`colPinEnd`. So the Tab stop is the `.vertical-inner` of each viewport with columns;
    // the outer `rgCol` (horizontal scroll) passes axe through its focusable content and is no longer a stop.
    // P2-1: axe counts a focusable element without a role as a disallowed child of `role=grid` (`aria-required-children`,
    // critical), so `.vertical-inner` is a `rowgroup` (inside it the same `row`s of data rows); the header is a `row` in `grid`.
    for (const viewport of this.revogrid.querySelectorAll('revogr-viewport-scroll')) {
      if (viewport.getAttribute('tabindex') !== null) viewport.removeAttribute('tabindex');
      if (viewport.getAttribute('role') !== null) viewport.removeAttribute('role');
      const rows = viewport.querySelector('.vertical-inner');
      if (rows === null) continue;
      const hasColumns = viewport.querySelector('[role="columnheader"], .rgHeaderCell') !== null;
      if (!hasColumns) {
        if (rows.hasAttribute('tabindex')) rows.removeAttribute('tabindex');
        if (rows.hasAttribute('role')) rows.removeAttribute('role');
        continue;
      }
      if (rows.getAttribute('tabindex') !== '0') rows.setAttribute('tabindex', '0');
      if (rows.getAttribute('role') !== 'rowgroup') rows.setAttribute('role', 'rowgroup');
    }
    const attribution = this.revogrid.querySelector('revogr-attribution');
    if (attribution === null) return;
    if (attribution.getAttribute('aria-hidden') !== 'true') attribution.setAttribute('aria-hidden', 'true');
    for (const link of attribution.querySelectorAll('a')) {
      if (link.getAttribute('tabindex') !== '-1') link.setAttribute('tabindex', '-1');
    }
  }

  override destroy(): void {
    this.observer.disconnect();
    this.revogrid.removeEventListener('mousedown', this.onMouseDown, true);
    this.revogrid.removeEventListener('applyfocus', this.onStep, true);
    this.revogrid.removeEventListener('afterfocus', this.onStepDrawn, true);
    if (this.frame !== 0) cancelAnimationFrame(this.frame);
    super.destroy();
  }
}
