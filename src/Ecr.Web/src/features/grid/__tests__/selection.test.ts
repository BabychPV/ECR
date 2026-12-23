import { describe, expect, it, vi } from 'vitest';
import {
  clampSelection,
  focusedCellOfEvent,
  globalColumnOf,
  selectionOfFocusEvent,
  selectionOfRangeEvent,
  trackFocusedCell,
  trackSelection,
  viewportOfColumn,
} from '../selection';

/**
 * Parsing of RevoGrid selection events (audit §10.1).
 *
 * ⚠ A pure module is verified without the grid, the same as `clipboard.ts` and
 * `undo.ts`, and for the same reason: these very indexes determine which cells
 * the paste lands in, whereas logic hidden in a web-component callback would be verified
 * only through its shadow tree.
 *
 * ⚠ The shape of `detail` is verbatim what the library types say:
 * `focuscell` -> `ApplyFocusEvent & FocusRenderEvent` (`focus`/`end` of type `Cell
 * {x, y}`, plus `rowType`/`colType`), `setrange` -> `RangeArea & { type }`
 * (`{x, y, x1, y1}`).
 */
describe('selectionOfFocusEvent: клік по комірці', () => {
  it('дає якір і вироджений діапазон зі самої комірки', () => {
    const selection = selectionOfFocusEvent({
      rowType: 'rgRow',
      colType: 'rgCol',
      focus: { x: 2, y: 49 },
      end: { x: 2, y: 49 },
    });

    expect(selection).toEqual({
      anchor: { rowIndex: 49, columnIndex: 2 },
      range: { fromRow: 49, toRow: 49, fromColumn: 2, toColumn: 2 },
    });
  });

  it('без `end` діапазон усе одно є — це сама сфокусована комірка', () => {
    expect(selectionOfFocusEvent({ focus: { x: 1, y: 1 } })?.range).toEqual({
      fromRow: 1,
      toRow: 1,
      fromColumn: 1,
      toColumn: 1,
    });
  });

  it('виділення вгору/вліво нормалізується: `from` завжди менший кут', () => {
    // Shift+Up: focus stays in the cell where it started, and `end` is above it.
    const selection = selectionOfFocusEvent({
      focus: { x: 3, y: 7 },
      end: { x: 1, y: 4 },
    });

    expect(selection?.range).toEqual({ fromRow: 4, toRow: 7, fromColumn: 1, toColumn: 3 });

    // ⚠ The anchor is the corner of the rectangle, not the focus cell: paste from the
    // "lower" end of the selection would go in the direction opposite to the visible one.
    expect(selection?.anchor).toEqual({ rowIndex: 4, columnIndex: 1 });
  });

  it('подія закріплених РЯДКІВ і колонок справа ІГНОРУЄТЬСЯ', () => {
    // ⛔ Indexes there are counted from their own section, not from the slice: accepting them
    // as ordinary ones would write the paste into a completely different row.
    expect(
      selectionOfFocusEvent({ rowType: 'rowPinStart', colType: 'rgCol', focus: { x: 0, y: 0 } }),
    ).toBeNull();
    expect(
      selectionOfFocusEvent({ rowType: 'rgRow', colType: 'colPinEnd', focus: { x: 0, y: 0 } }),
    ).toBeNull();
  });

  it('закріплені колонки зліва: `colPinStart` -> x, `rgCol` -> x + кількість закріплених', () => {
    // ⛔ `x` is counted from the start of ITS viewport. Without the offset a click on the 3rd scrollable column
    // with 2 pinned would point to the 1st (global index 0 instead of 2).
    const pinned = selectionOfFocusEvent(
      { rowType: 'rgRow', colType: 'colPinStart', focus: { x: 1, y: 4 }, end: { x: 1, y: 4 } },
      3,
    );
    expect(pinned?.anchor).toEqual({ rowIndex: 4, columnIndex: 1 });

    const scrolled = selectionOfFocusEvent(
      { rowType: 'rgRow', colType: 'rgCol', focus: { x: 0, y: 4 }, end: { x: 2, y: 5 } },
      3,
    );
    expect(scrolled).toEqual({
      anchor: { rowIndex: 4, columnIndex: 3 },
      range: { fromRow: 4, toRow: 5, fromColumn: 3, toColumn: 5 },
    });
  });

  it('globalColumnOf і viewportOfColumn - взаємно зворотні на межі закріплення', () => {
    expect(globalColumnOf('colPinStart', 2, 3)).toBe(2);
    expect(globalColumnOf('rgCol', 0, 3)).toBe(3);
    expect(globalColumnOf(undefined, 4, 3)).toBe(7);
    expect(globalColumnOf('colPinEnd', 0, 3)).toBeNull();
    expect(globalColumnOf('rgCol', -1, 3)).toBeNull();

    expect(viewportOfColumn(2, 3)).toEqual({ colType: 'colPinStart', x: 2 });
    expect(viewportOfColumn(3, 3)).toEqual({ colType: 'rgCol', x: 0 });
    expect(viewportOfColumn(5, 0)).toEqual({ colType: 'rgCol', x: 5 });
  });

  it('подія без координат або з неціліми/від\'ємними — `null`, а не (0,0)', () => {
    expect(selectionOfFocusEvent(undefined)).toBeNull();
    expect(selectionOfFocusEvent({})).toBeNull();
    expect(selectionOfFocusEvent({ focus: { x: 1 } })).toBeNull();
    expect(selectionOfFocusEvent({ focus: { x: 1.5, y: 2 } })).toBeNull();
    expect(selectionOfFocusEvent({ focus: { x: -1, y: 2 } })).toBeNull();
  });
});

describe('selectionOfRangeEvent: виділення діапазону', () => {
  it('дає прямокутник і якір у його куті', () => {
    expect(selectionOfRangeEvent({ type: 'rgRow', x: 1, y: 1, x1: 2, y1: 3 })).toEqual({
      anchor: { rowIndex: 1, columnIndex: 1 },
      range: { fromRow: 1, toRow: 3, fromColumn: 1, toColumn: 2 },
    });
  });

  it('протягування знизу вгору нормалізується', () => {
    expect(selectionOfRangeEvent({ x: 4, y: 9, x1: 2, y1: 5 })?.range).toEqual({
      fromRow: 5,
      toRow: 9,
      fromColumn: 2,
      toColumn: 4,
    });
  });

  it('неповний прямокутник — `null`', () => {
    expect(selectionOfRangeEvent({ x: 1, y: 1, x1: 2 })).toBeNull();
    expect(selectionOfRangeEvent(null)).toBeNull();
  });

  it('діапазон усередині прокручуваного в\'юпорту зсувається на кількість закріплених, закріпленого - ні', () => {
    expect(selectionOfRangeEvent({ type: 'rgRow', x: 0, y: 1, x1: 1, y1: 2 }, 2, 'rgCol')?.range).toEqual({
      fromRow: 1,
      toRow: 2,
      fromColumn: 2,
      toColumn: 3,
    });
    expect(selectionOfRangeEvent({ type: 'rgRow', x: 0, y: 1, x1: 1, y1: 2 }, 2, 'colPinStart')?.range).toEqual({
      fromRow: 1,
      toRow: 2,
      fromColumn: 0,
      toColumn: 1,
    });
    expect(selectionOfRangeEvent({ x: 0, y: 0, x1: 0, y1: 0 }, 2, 'colPinEnd')).toBeNull();
  });
});

describe('trackSelection: підписка на події, що виходять із тіньового дерева', () => {
  it('ловить `focuscell` і `setrange`, які піднялися з нащадка', () => {
    const container = document.createElement('div');
    const grid = document.createElement('div');
    container.appendChild(grid);
    document.body.appendChild(container);

    const report = vi.fn();
    const stop = trackSelection(container, report);

    // ⚠ Exactly `bubbles: true, composed: true`: this is exactly how
    // `revogr-overlay-selection` declares them, and that is why the listener on the container sees them.
    grid.dispatchEvent(
      new CustomEvent('focuscell', {
        bubbles: true,
        composed: true,
        detail: { rowType: 'rgRow', colType: 'rgCol', focus: { x: 1, y: 2 }, end: { x: 1, y: 2 } },
      }),
    );

    expect(report).toHaveBeenCalledWith({
      anchor: { rowIndex: 2, columnIndex: 1 },
      range: { fromRow: 2, toRow: 2, fromColumn: 1, toColumn: 1 },
    });

    grid.dispatchEvent(
      new CustomEvent('setrange', {
        bubbles: true,
        composed: true,
        detail: { type: 'rgRow', x: 0, y: 0, x1: 1, y1: 1 },
      }),
    );

    expect(report).toHaveBeenLastCalledWith({
      anchor: { rowIndex: 0, columnIndex: 0 },
      range: { fromRow: 0, toRow: 1, fromColumn: 0, toColumn: 1 },
    });

    stop();

    grid.dispatchEvent(
      new CustomEvent('focuscell', {
        bubbles: true,
        composed: true,
        detail: { focus: { x: 5, y: 5 } },
      }),
    );

    // ⚠ After unsubscribing there must be no calls: otherwise switching to another table
    // would leave a live listener on a detached node.
    expect(report).toHaveBeenCalledTimes(2);

    document.body.removeChild(container);
  });

  it('the total row: told apart from the table, and never taken for its first row', () => {
    const container = document.createElement('div');
    document.body.appendChild(container);
    const report = vi.fn();
    const onTotals = vi.fn();
    const stop = trackSelection(container, report, () => 0, onTotals);
    const send = (type: string, detail: unknown): boolean => container.dispatchEvent(new CustomEvent(type, { bubbles: true, detail }));

    send('focuscell', { rowType: 'rowPinEnd', colType: 'rgCol', focus: { x: 2, y: 0 }, end: { x: 2, y: 0 } });
    expect(onTotals).toHaveBeenLastCalledWith({ from: 2, to: 2 });
    send('setrange', { type: 'rowPinEnd', x: 1, y: 0, x1: 3, y1: 0 });
    expect(onTotals).toHaveBeenLastCalledWith({ from: 1, to: 3 });
    expect(report).not.toHaveBeenCalled();

    send('focuscell', { rowType: 'rgRow', colType: 'rgCol', focus: { x: 2, y: 5 }, end: { x: 2, y: 5 } });
    expect(onTotals).toHaveBeenLastCalledWith(null);
    expect(report).toHaveBeenCalledTimes(1);
    stop();
    container.remove();
  });

  it('закріплені колонки: `setrange` бере в\'юпорт зі шляху події, зсув читається щоразу', () => {
    const container = document.createElement('div');
    container.innerHTML =
      '<revogr-viewport-scroll class="colPinStart"><i id="pin"></i></revogr-viewport-scroll>' +
      '<revogr-viewport-scroll class="rgCol"><i id="main"></i></revogr-viewport-scroll>';
    document.body.appendChild(container);
    const pin = container.querySelector('#pin') as HTMLElement;
    const main = container.querySelector('#main') as HTMLElement;

    let pinned = 2;
    const report = vi.fn();
    const stop = trackSelection(container, report, () => pinned);

    const range = { type: 'rgRow', x: 0, y: 3, x1: 1, y1: 4 };
    main.dispatchEvent(new CustomEvent('setrange', { bubbles: true, composed: true, detail: range }));
    expect(report).toHaveBeenLastCalledWith({
      anchor: { rowIndex: 3, columnIndex: 2 },
      range: { fromRow: 3, toRow: 4, fromColumn: 2, toColumn: 3 },
    });

    pin.dispatchEvent(new CustomEvent('setrange', { bubbles: true, composed: true, detail: range }));
    expect(report).toHaveBeenLastCalledWith({
      anchor: { rowIndex: 3, columnIndex: 0 },
      range: { fromRow: 3, toRow: 4, fromColumn: 0, toColumn: 1 },
    });

    // The person changed the pinning: the next event is computed with the new offset.
    pinned = 4;
    main.dispatchEvent(new CustomEvent('setrange', { bubbles: true, composed: true, detail: range }));
    expect(report).toHaveBeenLastCalledWith({
      anchor: { rowIndex: 3, columnIndex: 4 },
      range: { fromRow: 3, toRow: 4, fromColumn: 4, toColumn: 5 },
    });

    stop();
    document.body.removeChild(container);
  });

  it('`setrange` без шляху до в\'юпорту бере в\'юпорт останнього `focuscell`', () => {
    const container = document.createElement('div');
    const report = vi.fn();
    trackSelection(container, report, () => 2);

    container.dispatchEvent(
      new CustomEvent('focuscell', { detail: { rowType: 'rgRow', colType: 'colPinStart', focus: { x: 1, y: 0 } } }),
    );
    container.dispatchEvent(new CustomEvent('setrange', { detail: { type: 'rgRow', x: 0, y: 0, x1: 1, y1: 0 } }));

    expect(report).toHaveBeenLastCalledWith({
      anchor: { rowIndex: 0, columnIndex: 0 },
      range: { fromRow: 0, toRow: 0, fromColumn: 0, toColumn: 1 },
    });
  });

  it('подія без координат не «звалює» виділення в (0,0)', () => {
    const container = document.createElement('div');
    const report = vi.fn();
    trackSelection(container, report);

    container.dispatchEvent(new CustomEvent('focuscell', { detail: {} }));

    expect(report).not.toHaveBeenCalled();
  });
});

describe('focusedCellOfEvent: АКТИВНА комірка, не кут виділення (UI-08)', () => {
  it('віддає саме `focus`, хоч би де був другий кінець діапазону', () => {
    /*
     * ⛔ This is not the same as `GridSelection.anchor`, and the difference is visible.
     * When selecting with Shift+Up from bottom to top, the operator leaves focus in the cell they
     * started from, i.e. at the LOWER end; the anchor is the top-left corner. The formula bar
     * shows what the cursor is on, as in Excel; otherwise it would label
     * a cell the cursor is not in.
     *
     * ⚠ Mutation this catches: `focusedCellOfEvent = selectionOfFocusEvent(…)
     * ?.anchor` fails with `expected { rowIndex: 4, … } to equal { rowIndex: 7, … }`.
     */
    expect(focusedCellOfEvent({ focus: { x: 3, y: 7 }, end: { x: 1, y: 4 } })).toEqual({
      rowIndex: 7,
      columnIndex: 3,
    });
  });

  it('подія закріпленого рядка (підсумки) і колонок справа ігнорується — індекси там від своєї секції', () => {
    // ⛔ Row 0 of the bottom-pinned section is the TOTALS row (`UI-08`), not the
    // first row of the table.
    expect(
      focusedCellOfEvent({ rowType: 'rowPinEnd', colType: 'rgCol', focus: { x: 1, y: 0 } }),
    ).toBeNull();
    expect(
      focusedCellOfEvent({ rowType: 'rgRow', colType: 'colPinEnd', focus: { x: 0, y: 0 } }),
    ).toBeNull();
  });

  it('закріплені колонки: фокус у `colPinStart` -> x, у `rgCol` -> x + кількість закріплених', () => {
    expect(focusedCellOfEvent({ rowType: 'rgRow', colType: 'colPinStart', focus: { x: 1, y: 2 } }, 3)).toEqual({
      rowIndex: 2,
      columnIndex: 1,
    });
    expect(focusedCellOfEvent({ rowType: 'rgRow', colType: 'rgCol', focus: { x: 0, y: 2 } }, 3)).toEqual({
      rowIndex: 2,
      columnIndex: 3,
    });
  });

  it('trackFocusedCell читає зсув закріплення в момент події', () => {
    const container = document.createElement('div');
    let pinned = 1;
    const report = vi.fn();
    trackFocusedCell(container, report, () => pinned);

    const detail = { rowType: 'rgRow', colType: 'rgCol', focus: { x: 2, y: 0 } };
    container.dispatchEvent(new CustomEvent('focuscell', { detail }));
    pinned = 3;
    container.dispatchEvent(new CustomEvent('focuscell', { detail }));

    expect(report).toHaveBeenNthCalledWith(1, { rowIndex: 0, columnIndex: 3 });
    expect(report).toHaveBeenNthCalledWith(2, { rowIndex: 0, columnIndex: 5 });
  });

  it('подія без координат — `null`, а не (0,0)', () => {
    expect(focusedCellOfEvent(undefined)).toBeNull();
    expect(focusedCellOfEvent({})).toBeNull();
    expect(focusedCellOfEvent({ focus: { x: 1 } })).toBeNull();
    expect(focusedCellOfEvent({ focus: { x: -1, y: 0 } })).toBeNull();
  });
});

describe('trackFocusedCell: підписка лише на `focuscell`', () => {
  it('ловить `focuscell` і НЕ реагує на `setrange`', () => {
    /*
     * ⛔ `setrange` carries no focus coordinates at all (`{x, y, x1, y1}` is a
     * rectangle), so taking its corner as the active cell would mean
     * moving the formula bar to where the cursor never stood.
     */
    const container = document.createElement('div');
    const grid = document.createElement('div');
    container.appendChild(grid);
    document.body.appendChild(container);

    const report = vi.fn();
    const stop = trackFocusedCell(container, report);

    grid.dispatchEvent(
      new CustomEvent('focuscell', {
        bubbles: true,
        composed: true,
        detail: { rowType: 'rgRow', colType: 'rgCol', focus: { x: 2, y: 5 } },
      }),
    );

    expect(report).toHaveBeenCalledWith({ rowIndex: 5, columnIndex: 2 });

    grid.dispatchEvent(
      new CustomEvent('setrange', {
        bubbles: true,
        composed: true,
        detail: { type: 'rgRow', x: 0, y: 0, x1: 1, y1: 1 },
      }),
    );

    expect(report).toHaveBeenCalledTimes(1);

    stop();

    grid.dispatchEvent(
      new CustomEvent('focuscell', {
        bubbles: true,
        composed: true,
        detail: { focus: { x: 9, y: 9 } },
      }),
    );

    expect(report).toHaveBeenCalledTimes(1);

    document.body.removeChild(container);
  });
});

describe('clampSelection: виділення не переживає зменшення зрізу', () => {
  it('обрізає межі по справжньому розміру', () => {
    expect(clampSelection({ fromRow: 1, toRow: 9, fromColumn: 0, toColumn: 5 }, 3, 2)).toEqual({
      fromRow: 1,
      toRow: 2,
      fromColumn: 0,
      toColumn: 1,
    });
  });

  it('якір за межами зрізу підтягується до останнього рядка/колонки', () => {
    expect(clampSelection({ fromRow: 7, toRow: 7, fromColumn: 7, toColumn: 7 }, 2, 2)).toEqual({
      fromRow: 1,
      toRow: 1,
      fromColumn: 1,
      toColumn: 1,
    });
  });

  it('порожній зріз не має виділення взагалі', () => {
    expect(clampSelection({ fromRow: 0, toRow: 0, fromColumn: 0, toColumn: 0 }, 0, 3)).toBeNull();
    expect(clampSelection({ fromRow: 0, toRow: 0, fromColumn: 0, toColumn: 0 }, 3, 0)).toBeNull();
  });
});
