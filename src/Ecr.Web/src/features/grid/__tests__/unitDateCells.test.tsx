import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDataSchemaModel, EditCell, EditorBase, EditorCtrCallable } from '@revolist/revogrid';
import type { ColumnDto, TableSliceDto, UnitRef } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { NoLocalFlags } from '../cellState';
import { captureEdit, coerce } from '../edits';
import { resetPending } from '../pendingStore';
import { DocumentGrid, gridColumns } from '../DocumentGrid';
import { listEditorPiece } from '../gridPieces';
import { unitTextsOf } from '@/features/units/unitTexts';
import { entryTextsOf } from '../pastedIdentifier';
import { unitCellDisplay } from '../UnitCellEditor';
import { PickerChangeWindowMs } from '../DateCellEditor';

/**
 * `R-01` - a unit cell is edited with a unit list, not a number in a
 * text field; `R-02` - a date cell has a date field with a calendar.
 *
 * ⛔ What broke, live on the stand: in the `Unit` column the operator typed `kg`, and the
 * server refused "expects the identifier" - there was no separate editor, and
 * the person does not know the unit number. A date was edited as text in the
 * storage format.
 */

// The grid asks for the list as soon as it is on the screen.
beforeAll(async () => void (await listEditorPiece.get()));

const Units: UnitRef[] = [
  { id: 21, code: 'kg', dimensionCode: 'Mass', dimensionId: 1, factorToBase: '1', offsetToBase: '0', isBase: true },
  { id: 22, code: 't', dimensionCode: 'Mass', dimensionId: 1, factorToBase: '1000', offsetToBase: '0', isBase: false },
  { id: 31, code: 'm3', dimensionCode: 'Volume', dimensionId: 2, factorToBase: '1', offsetToBase: '0', isBase: true },
];

function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'U1',
    header: 'Unit',
    dataType: 'Unit',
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

function slice(columns: ColumnDto[]): TableSliceDto {
  return {
    tableInstanceId: 1,
    periodKey: 202609,
    columns,
    rows: [{ rowKey: 'R1', ordinal: 1, rowKind: 'Item', label: null, rowVersion: 'v1', cells: {}, isOrphaned: false }],
    cellPermissions: {},
    cellConfirmations: {},
  };
}

const noRequiredInput = { blocked: new Map<string, string>(), warning: new Map<string, string>() };

function columnsWith(dataColumn: ColumnDto, units: UnitRef[] | null) {
  const found = gridColumns(
    slice([dataColumn]), false, NoLocalFlags, {}, noRequiredInput, new Map(), new Map(), new Map(), new Set(), units,
  ).find((candidate) => candidate.prop === dataColumn.code);
  if (found === undefined) throw new Error('немає колонки');

  return found;
}

function open(editor: EditorCtrCallable, value: unknown, save = vi.fn()): { node: HTMLElement; instance: EditorBase } {
  const instance = editor({ value } as unknown as ColumnDataSchemaModel, save, vi.fn());
  const node = document.createElement('div');
  document.body.append(node);
  hosts.push(node);

  instance.editCell = { val: value } as unknown as EditCell;
  instance.render(((tag: string) => ({ tag })) as never);
  instance.element = node;
  instance.componentDidRender?.();

  return { node, instance };
}

function press(input: Element | null, key: string): void {
  input?.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
}

/** Nodes the test added itself: foreign ones (React container) are removed by the library. */
const hosts: HTMLElement[] = [];

afterEach(() => {
  for (const node of hosts.splice(0)) node.remove();
  for (const node of document.querySelectorAll('.ecr-list-editor-list')) node.remove();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('R-01: комірка Unit', () => {
  it('редактор — перелік одиниць за кодом із розмірністю, збереження — ідентифікатор', () => {
    const save = vi.fn();
    const { node } = open(columnsWith(column(), Units).editor as EditorCtrCallable, 21, save);

    expect([...document.querySelectorAll('[role="option"]')].map((item) => item.textContent)).toEqual([
      '⟦grid.listClear⟧',
      'kgMass',
      'tMass',
      'm³Volume',
    ]);

    const input = node.querySelector('input');
    press(input, 'ArrowDown');
    press(input, 'Enter');

    expect(save).toHaveBeenCalledWith('22', false);
    expect(coerce('22', 'Unit')).toBe(22);
  });

  it('показ комірки — код одиниці, а не номер', () => {
    const template = columnsWith(column(), Units).cellTemplate as (h: unknown, props: { value?: unknown }) => string;

    expect(template(null, { value: 21 })).toBe('kg');
    expect(template(null, { value: null })).toBe('');
    // The unit is not in the list.
    // Never the identifier (owner 23.12, fx-head-preview-raw-codes): in words, or «…» while the list is on its way.
    expect(unitCellDisplay(99, Units)).toBe('⟦grid.nameUnknown⟧');
    expect(unitCellDisplay(99, null)).toBe('…');
  });

  it('F310: a unit has one name in a cell, in its list and in a paste; its code still finds it', () => {
    const units = [
      ...Units,
      { ...Units[1]!, id: 23, code: 'tonne_uk', symbolL10n: { en: 't' } },
      { ...Units[2]!, id: 32, code: 'kg_per_m3' },
    ] as UnitRef[];
    expect([21, 22, 23, 31, 32].map((id) => unitCellDisplay(id, units))).toEqual(['kg', 't [t]', 't [tonne_uk]', 'm³', 'kg/m³']);

    const { node } = open(columnsWith(column(), units).editor as EditorCtrCallable, null);
    const input = node.querySelector('input')!;
    const found = (text: string): (string | null)[] => {
      input.value = text;
      input.dispatchEvent(new Event('input', { bubbles: true }));
      return [...document.querySelectorAll('[role="option"]')].map((item) => item.textContent);
    };
    expect(found('kg_per_m3')).toEqual(['kg/m³Volume']);
    expect(found('kg/m3')).toEqual(['kg/m³Volume']);
    expect(found('tonne_uk')).toEqual(['t [tonne_uk]Mass']);

    const paste = unitTextsOf(units);
    for (const id of [21, 22, 23, 31, 32]) expect(paste.find(unitCellDisplay(id, units))).toEqual([id]);
    expect(paste.find('tonne_uk')).toEqual([23]);
    // The code of one unit and the symbol of another: a file carries codes.
    expect(paste.find('t')).toEqual([22]);
    // Two units with one symbol that is nobody's code: not guessed.
    const twins = [{ ...Units[0]!, id: 1, code: 'lb_a', symbolL10n: { en: 'lb' } }, { ...Units[0]!, id: 2, code: 'lb_b', symbolL10n: { en: 'lb' } }] as UnitRef[];
    expect(unitTextsOf(twins).find('lb')).toEqual([1, 2]);
  });

  it('перелік одиниць ще їде — «завантаження»', () => {
    open(columnsWith(column(), null).editor as EditorCtrCallable, null);

    expect(document.body.textContent).toContain('grid.listLoading');
  });

  it('код одиниці й запису довідника з Excel розпізнається лише ТОЧНО', () => {
    expect(unitTextsOf(Units).find('KG')).toEqual([21]);
    expect(unitTextsOf(Units).find('kilo')).toEqual([]);

    const entries = [{ id: 5, code: 'KZ', display: 'Казахстан', parentEntryId: null, validFrom: null, validTo: null }];
    expect(entryTextsOf(entries).find('kz')).toEqual([5]);
    expect(entryTextsOf(entries).find('казахстан')).toEqual([5]);
    expect(entryTextsOf(entries).find('Казах')).toEqual([]);
  });
});

describe('R-02: комірка Date', () => {
  it('поле дати з поточною датою без години сховища; Enter зберігає yyyy-MM-dd', () => {
    const save = vi.fn();
    const { node } = open(
      columnsWith(column({ code: 'D1', dataType: 'Date' }), null).editor as EditorCtrCallable,
      '2026-09-15T00:00:00',
      save,
    );

    const input = node.querySelector('input') as HTMLInputElement;
    expect(input.type).toBe('date');
    expect(input.value).toBe('2026-09-15');

    input.value = '2026-09-30';
    press(input, 'Enter');

    expect(save).toHaveBeenCalledWith('2026-09-30', false);
  });

  it('порожнє поле дати — «не заповнено», а не порожній рядок, і не правка порожньої комірки', () => {
    expect(coerce('', 'Date')).toBeNull();
    expect(coerce('2026-09-15', 'Date')).toBe('2026-09-15');

    const dated = slice([column({ code: 'D1', dataType: 'Date' })]);
    expect(captureEdit(dated, { rowKey: 'R1', columnCode: 'D1', raw: '' })).toBeNull();
  });

  it('A1-02: недонабрана/неіснуюча дата — НЕ збереження порожнього (стерло б комірку), а відмова в полі', () => {
    const save = vi.fn();
    const { node, instance } = open(
      columnsWith(column({ code: 'D1', dataType: 'Date' }), null).editor as EditorCtrCallable,
      '2026-09-15T00:00:00',
      save,
    );
    const input = node.querySelector('input') as HTMLInputElement;

    // A native field with typed `31.02.2026` or just a day: `badInput`, and `value` is an empty string.
    let bad = true;
    Object.defineProperty(input, 'validity', { configurable: true, get: () => ({ badInput: bad }) as ValidityState });
    input.value = '';

    press(input, 'Enter');
    expect(save).not.toHaveBeenCalled();
    expect(input.validationMessage).toBe('⟦dates.incomplete⟧');
    expect(input.getAttribute('aria-invalid')).toBe('true');

    const tab = new KeyboardEvent('keydown', { key: 'Tab', bubbles: true, cancelable: true });
    input.dispatchEvent(tab);
    expect(save).not.toHaveBeenCalled();
    expect(tab.defaultPrevented).toBe(true);

    // A click outside the editor (`applyOnClose`) - the cell stays as it was, not erased.
    expect(instance.getValue?.()).toBeUndefined();

    // The person fixed the date - the refusal is lifted, Enter saves.
    bad = false;
    input.value = '2026-09-28';
    input.dispatchEvent(new Event('input'));
    expect(input.validationMessage).toBe('');
    expect(input.hasAttribute('aria-invalid')).toBe(false);
    press(input, 'Enter');
    expect(save).toHaveBeenCalledWith('2026-09-28', false);
  });

  it('вибір дня в календарі (change без клавіші) зберігає; change від друку — ні', () => {
    vi.useFakeTimers();
    try {
      const save = vi.fn();
      const { node } = open(
        columnsWith(column({ code: 'D1', dataType: 'Date' }), null).editor as EditorCtrCallable,
        null,
        save,
      );
      const input = node.querySelector('input') as HTMLInputElement;

      // Typing a digit - `change` right after a key: the person is still typing.
      press(input, '2');
      input.value = '2026-01-02';
      input.dispatchEvent(new Event('change'));
      expect(save).not.toHaveBeenCalled();

      // A click in the calendar - `change` without a key before it.
      vi.advanceTimersByTime(PickerChangeWindowMs + 50);
      input.value = '2026-01-20';
      input.dispatchEvent(new Event('change'));
      expect(save).toHaveBeenCalledWith('2026-01-20', false);
    } finally {
      vi.useRealTimers();
    }
  });
});

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => <div data-testid="revogrid-stub" />,
}));

describe('R-01: вставка з Excel — код одиниці стає ідентифікатором', () => {
  it('«kg» у колонці Unit їде на сервер як 21', async () => {
    const patches: unknown[] = [];

    vi.stubGlobal(
      'fetch',
      vi.fn(async (path: string, init?: RequestInit) => {
        if (init?.method === 'PATCH') {
          patches.push(JSON.parse(String(init.body)));

          return new Response(JSON.stringify({ appliedCells: 1, rowVersions: { R1: 'v2' }, validation: [] }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          });
        }

        const body = path.includes('/api/v1/units') ? Units : slice([column()]);

        return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }),
    );

    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <MantineProvider>
        <QueryClientProvider client={client}>
          <DocumentGrid
            documentId={1}
            tableInstanceId={1}
            tableDefId={1}
            periodKey={202609}
            readOnly={false}
            allowsDynamicRows={false}
            maxDynamicRows={null}
          />
        </QueryClientProvider>
      </MantineProvider>,
    );

    const stub = await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(client.getQueryData(['units'])).toBeDefined());

    fireEvent.paste(stub, { clipboardData: { getData: () => 'kg\n', setData: vi.fn() } });

    await waitFor(() => expect(patches).toHaveLength(1));

    const request = patches[0] as { rows: { cells: { columnCode: string; value: unknown }[] }[] };
    expect(request.rows[0]?.cells[0]).toMatchObject({ columnCode: 'U1', value: 21 });
  });
});
