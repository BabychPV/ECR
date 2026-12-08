import { afterEach, describe, expect, it, vi } from 'vitest';
import { installGridKeyNav, keyNavTarget, pageRowsOf, FallbackPageRows } from '../gridKeyNav';

/**
 * ✎ integ-fx-grid-freshness AC-4 (тестер A-15): Home/End/Ctrl+Home/Ctrl+End/PageUp/PageDown у сітці не працювали, End і PageDown
 * прокручували сторінку. Тепер — переходи в межах сітки, як в Excel; сторінка на місці.
 */
const extent = { rows: 40, columns: 6, pageRows: 10 };
const key = (name: string, ctrl = false) => ({ key: name, ctrlKey: ctrl, metaKey: false, altKey: false, shiftKey: false });

describe('keyNavTarget', () => {
  const focus = { rowIndex: 12, columnIndex: 3 };

  it.each([
    ['Home — початок рядка', key('Home'), { rowIndex: 12, columnIndex: 0 }],
    ['End — кінець рядка', key('End'), { rowIndex: 12, columnIndex: 5 }],
    ['Ctrl+Home — перша комірка', key('Home', true), { rowIndex: 0, columnIndex: 0 }],
    ['Ctrl+End — остання комірка', key('End', true), { rowIndex: 39, columnIndex: 5 }],
    ['PageDown — на сторінку вниз', key('PageDown'), { rowIndex: 22, columnIndex: 3 }],
    ['PageUp — на сторінку вгору', key('PageUp'), { rowIndex: 2, columnIndex: 3 }],
  ])('%s', (_name, event, expected) => {
    expect(keyNavTarget(event, focus, extent)).toEqual(expected);
  });

  it('PageDown/PageUp не виходять за межі сітки', () => {
    expect(keyNavTarget(key('PageDown'), { rowIndex: 35, columnIndex: 1 }, extent)).toEqual({ rowIndex: 39, columnIndex: 1 });
    expect(keyNavTarget(key('PageUp'), { rowIndex: 4, columnIndex: 1 }, extent)).toEqual({ rowIndex: 0, columnIndex: 1 });
  });

  it('інші клавіші, Shift/Alt і порожня сітка — не перехід', () => {
    expect(keyNavTarget(key('ArrowDown'), focus, extent)).toBeNull();
    expect(keyNavTarget({ ...key('End'), shiftKey: true }, focus, extent)).toBeNull();
    expect(keyNavTarget({ ...key('Home'), altKey: true }, focus, extent)).toBeNull();
    expect(keyNavTarget(key('End'), focus, { rows: 0, columns: 6, pageRows: 10 })).toBeNull();
  });

  it('висоти вікна не виміряти (jsdom) — запасна сторінка', () => {
    expect(pageRowsOf(document.createElement('div'), 28)).toBe(FallbackPageRows);
  });
});

describe('installGridKeyNav', () => {
  afterEach(() => {
    document.body.innerHTML = '';
  });

  function mount(): { container: HTMLElement; cell: HTMLElement; go: ReturnType<typeof vi.fn>; dispose: () => void } {
    const container = document.createElement('div');
    const cell = document.createElement('div');
    cell.tabIndex = 0;
    container.appendChild(cell);
    document.body.appendChild(container);
    const go = vi.fn();
    const dispose = installGridKeyNav(container, { extent: () => extent, pinnedStart: () => 0, go });
    // Фокус RevoGrid на комірці (рядок 12, колонка 3).
    container.dispatchEvent(new CustomEvent('focuscell', { bubbles: true, detail: { rowType: 'rgRow', colType: 'rgCol', focus: { x: 3, y: 12 } } }));

    return { container, cell, go, dispose };
  }

  const press = (target: EventTarget, name: string, ctrl = false): KeyboardEvent => {
    const event = new KeyboardEvent('keydown', { key: name, ctrlKey: ctrl, bubbles: true, cancelable: true });
    target.dispatchEvent(event);
    return event;
  };

  it('End у сітці — остання колонка рядка, сторінка не прокручується (preventDefault)', () => {
    const grid = mount();
    const event = press(grid.cell, 'End');

    expect(event.defaultPrevented).toBe(true);
    expect(grid.go).toHaveBeenCalledWith({ rowIndex: 12, columnIndex: 5 });
    // Наступна клавіша рахується від нової комірки.
    press(grid.cell, 'PageDown');
    expect(grid.go).toHaveBeenLastCalledWith({ rowIndex: 22, columnIndex: 5 });
    grid.dispose();
  });

  it('фокус DOM на <body> (після кліку по сітці) — клавіша однаково веде сітку', () => {
    const grid = mount();
    const event = press(document.body, 'Home', true);

    expect(event.defaultPrevented).toBe(true);
    expect(grid.go).toHaveBeenCalledWith({ rowIndex: 0, columnIndex: 0 });
    grid.dispose();
  });

  it('AC-5: дві сітки на сторінці — клавіша з <body> веде лише ту, де фокусувалась комірка останньою', () => {
    const first = mount();
    const second = mount();
    press(document.body, 'Home', true);

    expect(second.go).toHaveBeenCalledTimes(1);
    expect(first.go).not.toHaveBeenCalled();
    first.dispose();
    second.dispose();
  });

  it('відкритий редактор — Home/End курсору тексту; клік поза сіткою — клавіші з <body> не її', () => {
    const grid = mount();
    const wrapper = document.createElement('div');
    wrapper.className = 'edit-input-wrapper';
    const input = document.createElement('input');
    wrapper.appendChild(input);
    grid.container.appendChild(wrapper);

    expect(press(input, 'End').defaultPrevented).toBe(false);
    wrapper.remove();

    const outside = document.createElement('button');
    document.body.appendChild(outside);
    outside.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    expect(press(document.body, 'End').defaultPrevented).toBe(false);
    expect(grid.go).not.toHaveBeenCalled();
    grid.dispose();
  });
});
