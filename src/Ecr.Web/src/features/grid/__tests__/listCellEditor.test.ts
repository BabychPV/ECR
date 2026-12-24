import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { h } from '@revolist/revogrid';
import type { ColumnDataSchemaModel, EditCell } from '@revolist/revogrid';
import { listEditorPiece } from '../gridPieces';
import { createListCellEditor, type ListOption } from '../listCellEditor';
import { filterOptions, MaxShownOptions, mountListEditor } from '../listEditorField';

/**
 * Cell list editor (`X-13`, `R-01`): arrows MOVE, Enter and click
 * CONFIRM, typing SEARCHES.
 *
 * ⛔ What was broken, live on the stand: the `Lookup`/`Bool` editors were a bare
 * `<select>` saving on `onChange`. Focus did not move into it
 * (`autoFocus` in a RevoGrid VNode does not work), and the very first Down arrow
 * changed the value — and `onChange` saved it and closed the editor. That is,
 * "look at the options" meant "overwrite the cell with the neighboring entry".
 */

const Options: readonly ListOption[] = [
  { value: null, label: '(clear)' },
  { value: '1', label: 'Natural gas', hint: 'GAS' },
  { value: '2', label: 'Diesel fuel', hint: 'DSL' },
  { value: '3', label: 'Fuel oil', hint: 'MZT' },
];

function host(): HTMLDivElement {
  const node = document.createElement('div');
  document.body.append(node);

  return node;
}

function key(input: HTMLInputElement, name: string): KeyboardEvent {
  const event = new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true });
  input.dispatchEvent(event);

  return event;
}

function type(input: HTMLInputElement, text: string): void {
  input.value = text;
  input.dispatchEvent(new Event('input', { bubbles: true }));
}

function activeLabel(_host: HTMLElement): string | null | undefined {
  return document.querySelector('[role="option"][aria-selected="true"]')?.firstElementChild?.textContent;
}

afterEach(() => {
  document.body.replaceChildren();
  vi.useRealTimers();
});

describe('mountListEditor — клавіатура', () => {
  it('стрілка вниз лише переміщує виділення і НІЧОГО не зберігає', () => {
    const onCommit = vi.fn();
    const node = host();
    const { input } = mountListEditor(node, {
      options: Options, selected: '1', initialQuery: '', ariaLabel: 'Fuel', onCommit,
    });

    // Start from the cell's current value.
    expect(activeLabel(node)).toBe('Natural gas');

    const event = key(input, 'ArrowDown');

    expect(event.defaultPrevented).toBe(true);
    expect(activeLabel(node)).toBe('Diesel fuel');
    expect(onCommit).not.toHaveBeenCalled();

    key(input, 'ArrowUp');
    key(input, 'ArrowUp');
    expect(activeLabel(node)).toBe('(clear)');
    expect(onCommit).not.toHaveBeenCalled();
  });

  it('Enter підтверджує виділений варіант', () => {
    const onCommit = vi.fn();
    const node = host();
    const { input } = mountListEditor(node, {
      options: Options, selected: '1', initialQuery: '', ariaLabel: 'Fuel', onCommit,
    });

    key(input, 'ArrowDown');
    key(input, 'Enter');

    expect(onCommit).toHaveBeenCalledOnce();
    expect(onCommit).toHaveBeenCalledWith('2', false);
  });

  it('друк шукає за назвою І кодом без урахування регістру, Enter бере перший збіг', () => {
    const onCommit = vi.fn();
    const node = host();
    const { input } = mountListEditor(node, {
      options: Options, selected: null, initialQuery: '', ariaLabel: 'Fuel', onCommit,
    });

    type(input, 'FUEL');
    expect([...document.querySelectorAll('[role="option"]')].map((item) => item.firstElementChild?.textContent))
      .toEqual(['Diesel fuel', 'Fuel oil']);

    type(input, 'mzt');
    key(input, 'Enter');

    expect(onCommit).toHaveBeenCalledWith('3', false);
  });

  it('клік по варіанту підтверджує його', () => {
    const onCommit = vi.fn();
    const node = host();
    mountListEditor(node, { options: Options, selected: null, initialQuery: '', ariaLabel: 'Fuel', onCommit });

    const diesel = [...document.querySelectorAll<HTMLElement>('[role="option"]')].find(
      (item) => item.firstElementChild?.textContent === 'Diesel fuel',
    );
    diesel?.click();

    expect(onCommit).toHaveBeenCalledWith('2', false);
  });

  it('Enter без жодного збігу НЕ стирає комірку', () => {
    const onCommit = vi.fn();
    const node = host();
    const { input } = mountListEditor(node, {
      options: Options, selected: '1', initialQuery: '', ariaLabel: 'Fuel', onCommit,
    });

    type(input, 'uranium');
    key(input, 'Enter');

    expect(onCommit).not.toHaveBeenCalled();
    expect(document.body.textContent).toContain('grid.listNothingFound');
  });

  it('Tab без вибору нічого не змінює; Tab після стрілки — підтверджує й іде далі', () => {
    const onCommit = vi.fn();
    const node = host();
    const { input } = mountListEditor(node, {
      options: Options, selected: '1', initialQuery: '', ariaLabel: 'Fuel', onCommit,
    });

    key(input, 'Tab');
    expect(onCommit).not.toHaveBeenCalled();

    key(input, 'ArrowDown');
    key(input, 'Tab');
    expect(onCommit).toHaveBeenCalledWith('2', true);
  });

  it('фокус переходить у поле пошуку після кадру', () => {
    vi.useFakeTimers();
    const node = host();
    const { input } = mountListEditor(node, {
      options: Options, selected: null, initialQuery: '', ariaLabel: 'Fuel', onCommit: vi.fn(),
    });

    vi.runAllTimers();

    expect(document.activeElement).toBe(input);
    expect(input.getAttribute('role')).toBe('combobox');
    expect(input.getAttribute('aria-label')).toBe('Fuel');
  });
});

describe('mountListEditor — довгі мітки (PA4-U-03)', () => {
  // Mutation proof: remove `item.title`/the `ecr-list-editor-label` class - the test turns red, a long label of a group picker
  // would again push the code beyond the edge of the list without the full text.
  it('опція має клас обрізання мітки і title з повним текстом (мітка + код)', () => {
    const long = 'KZ79-0001 — Hot and cold water intake from surface sources (2026-01-01)';
    mountListEditor(host(), {
      options: [{ value: '1', label: long, hint: 'KZ79-0001' }, { value: '2', label: 'Short' }],
      selected: null, initialQuery: '', ariaLabel: 'Permit', onCommit: vi.fn(),
    });

    const [first, second] = [...document.querySelectorAll<HTMLElement>('[role="option"]')];
    expect(first?.title).toBe(`${long} (KZ79-0001)`);
    expect(first?.firstElementChild?.className).toBe('ecr-list-editor-label');
    expect(second?.title).toBe('Short');
  });
});

describe('mountListEditor — великий довідник і завантаження', () => {
  it('показує не більше MaxShownOptions і каже, скільки лишилось', () => {
    const many: ListOption[] = Array.from({ length: 50_000 }, (_, index) => ({
      value: String(index + 1),
      label: `Entry ${String(index + 1)}`,
    }));
    const node = host();
    mountListEditor(node, { options: many, selected: null, initialQuery: '', ariaLabel: 'Big', onCommit: vi.fn() });

    expect(document.querySelectorAll('[role="option"]')).toHaveLength(MaxShownOptions);
    expect(document.body.textContent).toContain(`count=${String(50_000 - MaxShownOptions)}`);
  });

  it('довідник, що ще їде, — «завантаження», а не порожній перелік', () => {
    const onCommit = vi.fn();
    const node = host();
    const { input } = mountListEditor(node, {
      options: null, selected: null, initialQuery: '', ariaLabel: 'Fuel', onCommit,
    });

    expect(document.body.textContent).toContain('grid.listLoading');
    expect(document.querySelector('[role="listbox"]')?.getAttribute('aria-busy')).toBe('true');

    key(input, 'Enter');
    expect(onCommit).not.toHaveBeenCalled();
  });
});

describe('filterOptions', () => {
  it('кожне слово запиту — у будь-якому порядку', () => {
    expect(filterOptions(Options, 'oil fuel').map((option) => option.value)).toEqual(['3']);
  });
});

describe('createListCellEditor — як його бачить RevoGrid', () => {
  // The grid asks for the list when it is drawn.
  beforeAll(async () => void (await listEditorPiece.get()));

  it('редагування, почате з літери, одразу стає пошуком', () => {
    const save = vi.fn();
    const editor = createListCellEditor(() => ({ options: Options }), 'Fuel')(
      { value: '1' } as unknown as ColumnDataSchemaModel,
      save,
    );

    editor.editCell = { val: 'd' } as unknown as EditCell;
    editor.render(h);
    editor.element = host();
    editor.componentDidRender?.();

    const input = editor.element.querySelector('input') as HTMLInputElement;
    expect(input.value).toBe('d');

    key(input, 'Enter');

    // ⚠ An empty string is clearing (`coerce` → `null`); "Diesel" is chosen here.
    expect(save).toHaveBeenCalledWith('2', false);
  });

  it('«очистити» зберігає порожній рядок — `coerce` зробить із нього `null`', () => {
    const save = vi.fn();
    const editor = createListCellEditor(() => ({ options: Options }), 'Fuel')(
      { value: '1' } as unknown as ColumnDataSchemaModel,
      save,
    );

    editor.editCell = { val: '1' } as unknown as EditCell;
    editor.element = host();
    editor.componentDidRender?.();

    const input = editor.element.querySelector('input') as HTMLInputElement;
    key(input, 'ArrowUp');
    key(input, 'Enter');

    expect(save).toHaveBeenCalledWith('', false);
  });
});

describe('mountListEditor — перф пошуку', () => {
  /**
   * Options that count every read of `label`. The query below matches
   * nothing, so list rows are not drawn, and `label` is read only by building the
   * haystack — one read per option per build.
   */
  function countedOptions(size: number): { options: readonly ListOption[]; reads: () => number } {
    let reads = 0;
    const options: ListOption[] = [{ value: null, label: '(clear)' }];
    for (let index = 0; index < size; index += 1) {
      options.push({
        value: String(index),
        get label(): string {
          reads += 1;
          return `Entry ${String(index)}`;
        },
      });
    }

    return { options, reads: () => reads };
  }

  it('два натискання поспіль з тими самими варіантами — haystack будується один раз', () => {
    const { options, reads } = countedOptions(100);
    const { input } = mountListEditor(host(), {
      options, selected: null, initialQuery: '', ariaLabel: 'Source', onCommit: vi.fn(),
    });

    // An empty search draws the first options — that is not a search, we count from zero.
    const baseline = reads();

    type(input, 'z');
    const afterFirst = reads() - baseline;
    type(input, 'zz');
    const afterSecond = reads() - baseline;

    expect(afterFirst).toBe(100);
    // ⛔ Mutation proof: return `props.options.filter((o) => o.value !== null)`
    // on every keystroke — the array is new, `WeakMap` misses, it becomes 200.
    expect(afterSecond).toBe(100);
  });
});
