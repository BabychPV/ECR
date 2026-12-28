import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { h } from '@revolist/revogrid';
import type { ColumnDataSchemaModel, EditCell, EditorBase, EditorCtrCallable, VNode } from '@revolist/revogrid';
import type { ColumnDto, RegistryEntryDto, TableSliceDto } from '@/api/types';
import { gridColumns } from '../DocumentGrid';
import { NoLocalFlags } from '../cellState';
import { coerce } from '../edits';
import { listEditorPiece } from '../gridPieces';
import { unitTextsOf } from '@/features/units/unitTexts';
import { entryTextsOf } from '../pastedIdentifier';

/** `EditorBase.render` is typed as a UNION (`VNode | VNode[] | string | void`) — the editor here always returns exactly a `VNode`, so the test narrows it once here rather than in every call. */
function renderOf(instance: EditorBase): VNode {
  return instance.render(h) as VNode;
}

/**
 * Directive `docs/build/directive-registry-lookup-and-cell-style.md`, PR A4:
 * a `CellDataType.Lookup` cell is a dropdown of registry entries, not an ordinary
 * text input.
 *
 * ⚠ `gridColumns` is a pure function that builds column descriptions, so it can be
 * unit-tested without mounting the RevoGrid web component (the same approach
 * as `gridColumns.requiredIndicator.test.ts`/`gridColumns.saveError.test.ts`).
 * The editor itself (`LookupCellEditor.createLookupCellEditor`) is tested here
 * THROUGH the returned `column.editor` — called with the REAL `h` (stencil),
 * not a stub, to prove the actual VNode shape that RevoGrid will see.
 */

// The grid asks for the list as soon as it is on the screen.
beforeAll(async () => void (await listEditorPiece.get()));

function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'C1',
    header: 'Країна',
    dataType: 'Decimal',
    ordinal: 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    displayFormat: null,
    defaultValue: null,
    lookupRegistryDefId: null,
    unitId: null,
    unitSymbol: null,
    ...overrides,
  };
}

function slice(overrides: Partial<TableSliceDto> = {}): TableSliceDto {
  return {
    tableInstanceId: 1,
    periodKey: 202609,
    columns: [column()],
    rows: [
      { rowKey: 'R1', ordinal: 1, rowKind: 'Item', label: null, rowVersion: '0x01', cells: {}, isOrphaned: false },
    ],
    cellPermissions: {},
    cellConfirmations: {},
    ...overrides,
  };
}

function entry(overrides: Partial<RegistryEntryDto> = {}): RegistryEntryDto {
  return {
    id: 1,
    code: 'KZ',
    display: 'Казахстан',
    parentEntryId: null,
    validFrom: null,
    validTo: null,
    ...overrides,
  };
}

const noRequiredInput = { blocked: new Map<string, string>(), warning: new Map<string, string>() };

/** Opens the editor the way RevoGrid does: `render` → `element` → `componentDidRender`. */
function openEditor(editor: EditorCtrCallable, value: unknown, save: (value?: unknown, preventFocus?: boolean) => void): HTMLElement {
  const instance = editor(
    { prop: 'C1', model: { __rowKey: 'R1' }, value } as unknown as ColumnDataSchemaModel,
    save,
    vi.fn(),
  );
  const node = document.createElement('div');
  node.className = 'ecr-test-host';
  document.body.append(node);

  instance.editCell = { val: value } as unknown as EditCell;
  renderOf(instance);
  instance.element = node;
  instance.componentDidRender?.();

  return node;
}

function optionValues(_host: HTMLElement): (string | null)[] {
  return [...document.querySelectorAll('[role="option"]')].map((item) => item.getAttribute('data-value'));
}

function optionLabels(_host: HTMLElement): (string | null | undefined)[] {
  return [...document.querySelectorAll('[role="option"]')].map((item) => item.firstElementChild?.textContent);
}

function press(node: HTMLElement, key: string): void {
  node.querySelector('input')?.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
}


function lookupColumnOf(columns: ReturnType<typeof gridColumns>) {
  const found = columns.find((c) => c.prop === 'C1');
  if (found === undefined) throw new Error('Немає колонки C1');
  return found;
}

/** The editor's list lives in `document.body` (`listCellEditor.ts`) — remove it between tests. */
afterEach(() => {
  for (const node of document.querySelectorAll('.ecr-list-editor-list, .ecr-test-host')) node.remove();
});

describe('gridColumns — Lookup-колонка: dropdown записів довідника (директива registry-lookup, PR A4)', () => {
  it('звичайна (не-Lookup) колонка не отримує ані editor, ані cellTemplate', () => {
    // ✎ 2026-09-21: the column here was changed from `Decimal` to `String`. After
    // `e470777a` a DECIMAL column does get a `cellTemplate` — display of the
    // decimal string (`cellValue.cellDisplay`), because the server no longer returns a
    // number, and `"5.0000000000"` would be drawn as is. This test's assertion is
    // about `Lookup`, so it has to be checked on a column to which neither
    // template has any relation.
    const plain = slice({ columns: [column({ dataType: 'String' })] });
    const columns = gridColumns(plain, false, NoLocalFlags, {}, noRequiredInput, new Map(), new Map());
    const found = lookupColumnOf(columns);

    expect(found.editor).toBeUndefined();
    expect(found.cellTemplate).toBeUndefined();
  });

  it('десяткова колонка має показ, але НЕ має Lookup-редактора', () => {
    // ⚠ A mirror of the previous one: decimal display and the registry dropdown are
    // different things, and the disappearance of one must not drag the other with it.
    const columns = gridColumns(slice(), false, NoLocalFlags, {}, noRequiredInput, new Map(), new Map());
    const found = lookupColumnOf(columns);

    expect(found.editor).toBeUndefined();
    expect(found.cellTemplate).toBeTypeOf('function');
  });

  it('Lookup-колонка з lookupRegistryDefId — редактор і показ підключені', () => {
    const withLookup = slice({ columns: [column({ dataType: 'Lookup', lookupRegistryDefId: 7 })] });
    const entries = new Map([[7, [entry()]]]);
    const columns = gridColumns(withLookup, false, NoLocalFlags, {}, noRequiredInput, new Map(), entries);
    const found = lookupColumnOf(columns);

    expect(found.editor).toBeTypeOf('function');
    expect(found.cellTemplate).toBeTypeOf('function');
  });

  /*
   * ✎ `X-13`: the editor is no longer a `<select>` saving on `onChange`, but a
   * list editor (`listCellEditor.ts`) — a search field and a list, mounted
   * in `componentDidRender`. The tests below open it the same way as
   * RevoGrid: `render` → `element` → `componentDidRender`.
   */
  it('редактор показує «очистити» і по одному варіанту на запис', () => {
    const entries = [entry({ id: 1, display: 'Казахстан' }), entry({ id: 2, code: 'UZ', display: 'Узбекистан' })];
    const withLookup = slice({ columns: [column({ dataType: 'Lookup', lookupRegistryDefId: 7 })] });
    const columns = gridColumns(
      withLookup, false, NoLocalFlags, {}, noRequiredInput, new Map(), new Map([[7, entries]]),
    );

    const node = openEditor(lookupColumnOf(columns).editor as EditorCtrCallable, undefined, vi.fn());

    expect(optionValues(node)).toEqual(['', '1', '2']);
    expect(optionLabels(node)).toEqual(['⟦grid.listClear⟧', 'Казахстан', 'Узбекистан']);
  });

  it('вибір запису шле в save() ідентифікатор запису, не текст показу', () => {
    const entries = [entry({ id: 5, display: 'Казахстан' })];
    const withLookup = slice({ columns: [column({ dataType: 'Lookup', lookupRegistryDefId: 7 })] });
    const columns = gridColumns(
      withLookup, false, NoLocalFlags, {}, noRequiredInput, new Map(), new Map([[7, entries]]),
    );
    const save = vi.fn();
    const node = openEditor(lookupColumnOf(columns).editor as EditorCtrCallable, undefined, save);

    press(node, 'ArrowDown');
    press(node, 'Enter');

    // ⚠ An identifier string: `coerce(raw, 'Lookup')` makes it a number.
    expect(save).toHaveBeenCalledWith('5', false);
    expect(save).not.toHaveBeenCalledWith('Казахстан', false);
    expect(coerce('5', 'Lookup')).toBe(5);
  });

  it('«очистити» шле порожній рядок — прибрати вибір, а не «нічого не сталося»', () => {
    const entries = [entry({ id: 5 })];
    const withLookup = slice({ columns: [column({ dataType: 'Lookup', lookupRegistryDefId: 7 })] });
    const columns = gridColumns(
      withLookup, false, NoLocalFlags, {}, noRequiredInput, new Map(), new Map([[7, entries]]),
    );
    const save = vi.fn();
    const node = openEditor(lookupColumnOf(columns).editor as EditorCtrCallable, 5, save);

    press(node, 'ArrowUp');
    press(node, 'Enter');

    expect(save).toHaveBeenCalledWith('', false);
    expect(coerce('', 'Lookup')).toBeNull();
  });

  it('поточне значення комірки — виділений варіант', () => {
    const entries = [entry({ id: 1, display: 'Казахстан' }), entry({ id: 2, code: 'UZ', display: 'Узбекистан' })];
    const withLookup = slice({ columns: [column({ dataType: 'Lookup', lookupRegistryDefId: 7 })] });
    const editor = lookupColumnOf(
      gridColumns(withLookup, false, NoLocalFlags, {}, noRequiredInput, new Map(), new Map([[7, entries]])),
    ).editor as EditorCtrCallable;

    openEditor(editor, 2, vi.fn());

    expect(document.querySelector('[aria-selected="true"]')?.getAttribute('data-value')).toBe('2');
  });

  it('cellTemplate показує entry.Display, не сирий ValueRegistryEntryId', () => {
    const entries = [entry({ id: 1, display: 'Казахстан' })];
    const withLookup = slice({ columns: [column({ dataType: 'Lookup', lookupRegistryDefId: 7 })] });
    const found = lookupColumnOf(
      gridColumns(withLookup, false, NoLocalFlags, {}, noRequiredInput, new Map(), new Map([[7, entries]])),
    );

    const template = found.cellTemplate as (h: unknown, props: { value?: unknown }) => unknown;

    expect(template(h, { value: 1 })).toBe('Казахстан');
    expect(template(h, { value: undefined })).toBe('');
  });

  it('перелік записів ще їде — редактор каже «завантаження», а не «порожньо», і не падає', () => {
    const withLookup = slice({ columns: [column({ dataType: 'Lookup', lookupRegistryDefId: 7 })] });
    // ⚠ A map WITHOUT key 7 and the registry among those still in flight: what the
    // first render of `DocumentGrid` sees while `useQueries` for entries is in flight.
    const found = lookupColumnOf(
      gridColumns(
        withLookup, false, NoLocalFlags, {}, noRequiredInput, new Map(), new Map(), new Map(), new Set([7]),
      ),
    );

    openEditor(found.editor as EditorCtrCallable, undefined, vi.fn());

    expect(document.body.textContent).toContain('grid.listLoading');
    expect((found.cellTemplate as (h: unknown, props: { value?: unknown }) => unknown)(h, { value: undefined })).toBe('');
  });

  it('довідник приїхав порожнім — «нічого не знайдено», а не «завантаження»', () => {
    const withLookup = slice({ columns: [column({ dataType: 'Lookup', lookupRegistryDefId: 7 })] });
    const found = lookupColumnOf(
      gridColumns(withLookup, false, NoLocalFlags, {}, noRequiredInput, new Map(), new Map([[7, []]])),
    );

    const node = openEditor(found.editor as EditorCtrCallable, undefined, vi.fn());

    expect(document.body.textContent).not.toContain('grid.listLoading');
    expect(optionValues(node)).toEqual(['']);
  });
});

/**
 * C1-03: Excel paste looked up a registry entry/unit with a linear `find` for EVERY cell. Now the index
 * is built once per array; the matching rule is the same (code before name, the first entry wins).
 *
 * ⚠ The array is wrapped in a `Proxy` that counts element reads: 2000 lookups over 1000 entries with linear
 * search — millions of reads, with the index — on the order of the registry size.
 */
describe('C1-03: пошук запису довідника й одиниці за текстом вставки', () => {
  function counted<T>(items: T[]): { list: readonly T[]; reads: () => number } {
    let reads = 0;
    const list = new Proxy(items, {
      get(target, key, receiver) {
        if (typeof key === 'string' && /^\d+$/.test(key)) reads += 1;

        return Reflect.get(target, key, receiver) as unknown;
      },
    });

    return { list, reads: () => reads };
  }

  const entries = (count: number): RegistryEntryDto[] =>
    Array.from({ length: count }, (_, i) => ({ id: i + 1, code: `K${String(i)}`, display: `Name ${String(i)}` }) as RegistryEntryDto);

  it('правило збігу: код і назва рівноцінні, спершу точний регістр; два записи — обидва, невідоме — жодного', () => {
    const list = [
      { id: 1, code: 'KZ', display: 'Казахстан' },
      { id: 2, code: 'kz', display: 'Дубль' },
      { id: 3, code: 'X', display: 'KZ' },
    ] as RegistryEntryDto[];

    // ⛔ Was 1, the first of three, without a word: which one was meant is not in the text.
    expect(entryTextsOf(list).find('Kz')).toEqual([1, 2, 3]);
    expect(entryTextsOf(list).find('kz')).toEqual([2]);
    expect(entryTextsOf(list).optionsOf([1, 2, 3])).toBe('Казахстан, Дубль, X');
    expect(entryTextsOf(list).find('казахстан')).toEqual([1]);
    expect(entryTextsOf(list).find('дубль')).toEqual([2]);
    expect(entryTextsOf(list).find('нема')).toEqual([]);
  });

  it('показ «143 — назва»: голий код з Excel збігається за частиною до « — », лише якщо вона єдина', () => {
    const list = [
      { id: 1, code: 'E143', display: '143 — Aluminium oxide' },
      { id: 2, code: 'E200', display: '200 — First' },
      { id: 3, code: 'E201', display: '200 — Second' },
      { id: 4, code: '143', display: 'Точний код' },
    ] as RegistryEntryDto[];
    const single = list.slice(0, 3);

    expect(entryTextsOf(single).find('143')).toEqual([1]);
    expect(entryTextsOf(single).find('200')).toEqual([2, 3]); // two entries with the same left part — ambiguous
    expect(entryTextsOf(single).find('143 — aluminium oxide')).toEqual([1]); // exact display
    expect(entryTextsOf(single).find('E143')).toEqual([1]); // exact code
    expect(entryTextsOf(list).find('143')).toEqual([4]); // exact code before the left part of the display
  });

  it('2000 вставлених комірок по довіднику з 1000 записів не читають його 2000 разів', () => {
    const { list, reads } = counted(entries(1000));

    for (let i = 0; i < 2000; i += 1) expect(entryTextsOf(list).find(`k${String(i % 1000)}`)).toEqual([(i % 1000) + 1]);

    // ⛔ Mutation: return `entries.find(...)` — millions of reads.
    expect(reads()).toBeLessThan(10_000);
  });

  it('те саме для одиниць', () => {
    const units = Array.from({ length: 1000 }, (_, i) => ({ id: i + 1, code: `u${String(i)}` }));
    const { list, reads } = counted(units as never[]);

    for (let i = 0; i < 2000; i += 1) expect(unitTextsOf(list as never).find(`U${String(i % 1000)}`)).toEqual([(i % 1000) + 1]);

    expect(reads()).toBeLessThan(10_000);
  });
});
