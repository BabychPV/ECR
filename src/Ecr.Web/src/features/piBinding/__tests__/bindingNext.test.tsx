import { useState } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { renderWithQuery } from '@/test/render';
import type { TemplateTable } from '@/features/templates/ctor/ctorModel';
import type { CellBinding, CellWindow, CellWindowPreviewRequest } from '../bindingApi';

const fetchCellBindings = vi.fn<(tableDefId: number) => Promise<unknown>>();
const fetchCellBindingSupport = vi.fn<(tableDefId: number) => Promise<unknown>>();
const previewCellWindow = vi.fn<(request: CellWindowPreviewRequest) => Promise<unknown>>();
const createCellBindings = vi.fn<(request: unknown) => Promise<unknown>>();
vi.mock('@/features/piBinding/bindingApi', () => ({
  fetchCellBindings: (id: number) => fetchCellBindings(id),
  fetchCellBindingSupport: (id: number) => fetchCellBindingSupport(id),
  previewCellWindow: (request: CellWindowPreviewRequest) => previewCellWindow(request),
  createCellBindings: (request: unknown) => createCellBindings(request),
  deactivateCellBinding: vi.fn(),
  updateCellBinding: vi.fn(),
}));
vi.mock('@/features/piData/api', () => ({ fetchRawTags: async () => ({ tags: [] }) }));
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: async () => [{ id: 7, code: 'FLARE_T', displayName: 'Flare stack T', dataSourceCode: 'PI_AIR', isActive: true }],
}));

import { BindingModal } from '../BindingModal';
import type { BindingMonthColumn, BindingTarget } from '../bindingModel';
import { TableBindingsPanel } from '../TableBindingsPanel';
import { CalendarWindow, MonthEndWindow } from '../windowPresets';
import { WindowEditor } from '../WindowEditor';

const months: BindingMonthColumn[] = Array.from({ length: 12 }, (_, i) => ({
  id: 101 + i,
  code: `M${String(i + 1)}`,
  monthNumber: i + 1,
  isFormula: false,
  isNumeric: true,
}));

const table = {
  id: 40,
  code: 'Flares',
  nameL10n: { values: { en: 'Flares' } },
  ordinal: 1,
  rowMode: 'Fixed',
  rows: [{ rowKey: 'FLARE_01', label: 'Flare 1', ordinal: 0 }],
  columns: months.map((m) => ({ id: m.id, code: m.code, dataType: 'Decimal', isMonthColumn: true, monthNumber: m.monthNumber })),
} as unknown as TemplateTable;

const bindingOf = (month: number, over: Partial<CellBinding> = {}): CellBinding =>
  ({
    id: 300 + month,
    rowKey: 'FLARE_01',
    columnDefId: 100 + month,
    columnCode: `M${String(month)}`,
    monthNumber: month,
    sourceEntityId: 7,
    sourceField: 'FlareDailyReport_V',
    aggregation: 'Sum',
    isStep: false,
    allowManualOverride: true,
    isActive: true,
    rowVersion: 'AA==',
    tableDefId: 40,
    entityFieldMapId: 5,
    window: CalendarWindow,
    ...over,
  }) as CellBinding;

/** Межі за ВІКНОМ запиту: календарний місяць — «CAL-…», будь-яке інше — «END-…». */
function yearFor(request: CellWindowPreviewRequest) {
  const calendar = request.window === null || request.window === undefined || request.window.startDay === 1;
  return {
    year: request.year,
    timeZoneId: 'UTC',
    months: Array.from({ length: 12 }, (_, i) => ({
      month: i + 1,
      localFrom: calendar ? `CAL-${String(i + 1)}` : `END-${String(i + 1)}`,
      localTo: calendar ? `CAL-${String(i + 2)}` : `END-${String(i + 2)}`,
      fromUtc: '',
      toUtc: '',
    })),
  };
}

beforeEach(() => {
  fetchCellBindings.mockReset();
  fetchCellBindingSupport.mockReset();
  previewCellWindow.mockReset();
  createCellBindings.mockReset();
  fetchCellBindingSupport.mockResolvedValue({ bindable: true, reasonKey: null, table: 'Flares' });
  previewCellWindow.mockImplementation(async (request) => yearFor(request));
});

/**
 * ✎ integ-pi-binding-next: дефекти тестерів b88/b89 у вкладці «PI» і діалозі прив'язки.
 *
 * Мутації: у `TableBindingsPanel` `canBind = canManage` (без `bindable`) — червоніє «таблиця Q-17»; `groupBindings` →
 * по групі на прив'язку — червоніє «12 місяців — одна група»; у `WindowEditor` `settled = true` — червоніє «без блимання».
 */
describe('features/piBinding — integ-pi-binding-next', () => {
  it('AC-1: таблиця Q-17 (рішення сервера) — пояснення, жодного «Прив\'язати до PI…» і переводу', async () => {
    fetchCellBindings.mockResolvedValue([]);
    fetchCellBindingSupport.mockResolvedValue({ bindable: false, reasonKey: 'piBinding.routedTable', table: 'LAND_T1' });
    renderWithQuery(<TableBindingsPanel table={table} canManage templateVersionId={7} />);

    const alert = await screen.findByTestId('pi-bindings-not-supported');
    expect(alert.textContent).toContain('piBinding.routedTable');
    expect(alert.textContent).toContain('LAND_T1');
    expect(fetchCellBindingSupport).toHaveBeenCalledWith(40);
    expect(screen.queryByRole('button', { name: /piBinding\.bindRow/ })).toBeNull();
    expect(screen.queryByTestId('pi-bindings-convert-legacy')).toBeNull();
  });

  it('AC-1: діалог з сітки на таблиці Q-17 — пояснення одразу, без форми й без «Перевірити»', async () => {
    fetchCellBindingSupport.mockResolvedValue({ bindable: false, reasonKey: 'piBinding.routedTable', table: 'LAND_T1' });
    const target: BindingTarget = { tableDefId: 40, rowKey: 'FLARE_01', monthColumns: months, columnDefId: 101 };
    renderWithQuery(
      <MemoryRouter>
        <BindingModal target={target} opened onClose={vi.fn()} />
      </MemoryRouter>,
    );

    expect((await screen.findByTestId('binding-not-supported')).textContent).toContain('LAND_T1');
    expect(screen.queryByTestId('binding-check')).toBeNull();
    expect(screen.queryByTestId('window-editor')).toBeNull();
  });

  it('AC-R: таблиця без маршрутизації — дія рядка є', async () => {
    fetchCellBindings.mockResolvedValue([]);
    renderWithQuery(<TableBindingsPanel table={table} canManage />);

    expect(await screen.findByRole('button', { name: /piBinding\.bindRow/ })).toBeTruthy();
    expect(screen.queryByTestId('pi-bindings-not-supported')).toBeNull();
  });

  it('AC-2: 12 місяців з тим самим тегом і вікном — одна група «M1–M12», розгортається по місяцях', async () => {
    fetchCellBindings.mockResolvedValue([
      ...Array.from({ length: 12 }, (_, i) => bindingOf(i + 1)),
      bindingOf(5, { id: 999, sourceField: 'Other_V', columnDefId: 999, columnCode: 'X5' }),
    ]);
    renderWithQuery(<TableBindingsPanel table={table} canManage />);

    await screen.findByTestId('pi-bindings-list');
    const groups = document.querySelectorAll('[data-binding-group]');
    expect(groups).toHaveLength(2);
    expect(groups[0]!.getAttribute('data-binding-count')).toBe('12');
    expect(groups[0]!.textContent).toContain('M1–M12');
    expect(document.querySelectorAll('[data-binding]')).toHaveLength(0);

    fireEvent.click(screen.getByTestId('pi-bindings-group-toggle'));
    expect(document.querySelectorAll('[data-binding]')).toHaveLength(12);
    expect(screen.getByRole('button', { name: /piBinding\.group\.removeAll/ })).toBeTruthy();
  });

  it('AC-2: правка однієї комірки — назва сутності, не id, і межі лише її місяця', async () => {
    const binding = bindingOf(4);
    renderWithQuery(
      <MemoryRouter>
        <BindingModal
          target={{ tableDefId: 40, rowKey: 'FLARE_01', monthColumns: months, columnDefId: 104, binding }}
          opened
          onClose={vi.fn()}
        />
      </MemoryRouter>,
    );

    await waitFor(() => expect(screen.getByTestId('binding-source').textContent).toContain('Flare stack T'));
    const preview = await screen.findByTestId('window-preview');
    expect(preview.querySelectorAll('tbody tr')).toHaveLength(1);
    expect(preview.querySelector('tbody')!.textContent).toContain('M4');
  });

  it('AC-2: після «Перевірити» результат прокручується в поле зору й отримує фокус', async () => {
    const scroll = vi.spyOn(HTMLElement.prototype, 'scrollIntoView');
    createCellBindings.mockResolvedValue({
      dryRun: true,
      bindings: [],
      fieldMap: { created: false, id: 5, isActive: true, sourceEntityId: 7, sourceField: 'FlareDailyReport_V' },
      windowPreview: { year: 2026, timeZoneId: 'UTC', months: [] },
      columns: months.map((m) => ({
        columnDefId: m.id,
        columnCode: m.code,
        monthNumber: m.monthNumber,
        ok: true,
        errorCode: null,
        messageKey: null,
        params: null,
      })),
    });
    const target: BindingTarget = {
      tableDefId: 40,
      rowKey: 'FLARE_01',
      monthColumns: months,
      columnDefId: null,
      initialSource: { sourceEntityId: 7, sourceField: 'FlareDailyReport_V' },
    };
    renderWithQuery(
      <MemoryRouter>
        <BindingModal target={target} opened onClose={vi.fn()} />
      </MemoryRouter>,
    );

    const check = await screen.findByTestId('binding-check');
    await waitFor(() => expect((check as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(check);
    const result = await screen.findByTestId('binding-check-result');
    await waitFor(() => expect(scroll).toHaveBeenCalled());
    expect(scroll.mock.contexts.at(-1)).toBe(result);
    expect(document.activeElement).toBe(result);
    scroll.mockRestore();
  });

  it('AC-4 (LOW): одразу після вибору «N днів» таблиця не показує межі календарного місяця', async () => {
    function Harness() {
      const [value, setValue] = useState<CellWindow>(CalendarWindow);
      return <WindowEditor value={value} tableDefId={40} onChange={setValue} />;
    }
    renderWithQuery(<Harness />);
    await screen.findByText('CAL-1');

    fireEvent.click(screen.getByTestId('window-preset-monthEnd'));
    expect(screen.queryByText('CAL-1')).toBeNull();
    await screen.findByText('END-1');
    expect(previewCellWindow.mock.calls.at(-1)![0].window).toEqual(MonthEndWindow);
  });

  it('AC-4 (MED): N = 45 — повідомлення з межею й підказка діапазону, вікно не змінюється', () => {
    const onChange = vi.fn();
    renderWithQuery(<WindowEditor value={MonthEndWindow} tableDefId={40} onChange={onChange} />);

    const start = screen.getByTestId('window-month-end-start');
    expect(screen.getAllByText(/piBinding\.window\.daysBeforeEndHint/)).toHaveLength(2);
    fireEvent.change(start, { target: { value: '45' } });

    expect(onChange).not.toHaveBeenCalled();
    expect(screen.getByText(/piBinding\.window\.daysBeforeEndRange.*max=28/)).toBeTruthy();
    fireEvent.blur(start);
    expect((start as HTMLInputElement).value).toBe('45');
  });
});
